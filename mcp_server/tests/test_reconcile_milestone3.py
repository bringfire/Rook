"""Headless CI tests for Rook 2.0 Milestone 3 (Pillar 3 live bridge, intake, workflows & MCP)."""

from __future__ import annotations

import asyncio
from pathlib import Path
from typing import Any

import pytest

from rook.reconcile import (
    LiveBridgeError,
    ShapeMetrics,
    TagMutationItem,
    apply_tag_mutations_async,
    capture_live_rhino_snapshot,
    fetch_lineage_frames,
    load_local_snapshot,
    load_project_conventions,
    resolve_conventions_path,
    resolve_unit_scale_to_meters,
    save_local_snapshot,
)
from rook.speckle.paths import SpecklePathError


def test_baseline_snapshot_persists_lineage_seq_and_host_gen(tmp_path: Path) -> None:
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    save_local_snapshot(
        snap_path,
        [],
        epoch=4,
        document_serial=77,
        host_generation_id="gen-abc-123",
        last_lineage_seq=19,
    )
    recs, meta = load_local_snapshot(snap_path)
    assert recs == []
    assert meta["epoch"] == 4
    assert meta["documentSerialNumber"] == 77
    assert meta["hostGenerationId"] == "gen-abc-123"
    assert meta["lastLineageSeq"] == 19


def test_live_bridge_unit_scaling_adaptive_pagination_scene_overlap_and_locks() -> None:
    calls: list[tuple[str, str, Any]] = []
    uid1 = "11111111-1111-4111-8111-111111111111"
    uid2 = "22222222-2222-4222-8222-222222222222"
    uid_locked = "33333333-3333-4333-8333-333333333333"
    budget_hit = False

    async def mock_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        nonlocal budget_hit
        calls.append((method, endpoint, data))
        if endpoint == "/document":
            return {
                "success": True,
                "data": {
                    "documentSerialNumber": 42,
                    "hostGenerationId": "gen-r8",
                    "name": "FeetModel.3dm",
                    "path": "C:\\proj\\FeetModel.3dm",
                    "units": "Feet",
                    "objectCount": 3,
                },
            }
        if endpoint == "/objects":
            assert data is not None and data["strictDocumentSerial"] == "true"
            assert data["documentSerialNumber"] == 42
            if not budget_hit and int(data["limit"]) == 500:
                budget_hit = True
                return {"success": False, "data": {"errorCode": "user_strings_budget_exceeded", "error": "too big"}}
            off = int(data["offset"])
            if off == 0:
                return {
                    "success": True,
                    "data": {
                        "totalCount": 3,
                        "objects": [
                            {
                                "id": uid1,
                                "type": "Brep",
                                "layer": "Default",
                                "mode": "normal",
                                "layerLocked": False,
                                "bbox": {"min": [0.0, 0.0, 0.0], "max": [10.0, 2.0, 1.0]},
                                "userStrings": {"field_note": "Keep existing pin detail"},
                            },
                            {
                                "id": uid2,
                                "type": "Extrusion",
                                "layer": "Default",
                                "mode": "normal",
                                "layerLocked": False,
                                "bbox": {"min": [10.0, 0.0, 0.0], "max": [20.0, 2.0, 1.0]},
                                "userStrings": {"rook:field_note": "Legacy key"},
                            },
                        ],
                    },
                }
            return {
                "success": True,
                "data": {
                    "totalCount": 3,
                    "objects": [
                        {
                            "id": uid_locked,
                            "type": "Brep",
                            "layer": "05-COORDINATION",
                            "mode": "locked",
                            "layerLocked": False,
                            "bbox": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 1.0]},
                            "userStrings": {},
                        }
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": [
                        {
                            "id": uid1,
                            "shapeClass": "Beam",
                            "metrics": {"volume": 20.0, "floorArea": 20.0, "primaryAxis": "X"},
                        },
                        {
                            "id": uid2,
                            "shapeClass": "Beam",
                            "metrics": {"volume": 10.0, "floorArea": 10.0, "primaryAxis": "X"},
                        },
                    ],
                    "edges": [{"sourceId": uid1, "targetId": uid2, "relationship": "adjacent", "distance": 1.0}],
                },
            }
        if endpoint == "/bim/document-catalog":
            return {
                "success": True,
                "data": {
                    "levels": {
                        "totalCount": 1,
                        "returned": 1,
                        "truncated": False,
                        "items": [{"id": "lvl-1", "name": "Terrace", "elevationMeters": 58.90}],
                    }
                },
            }
        if endpoint == "/session/lineage":
            return {
                "success": True,
                "data": {
                    "latestSeq": 5,
                    "frames": [
                        {
                            "seq": 5,
                            "documentSerialNumber": 42,
                            "source": "user",
                            "commandName": "Move",
                            "deleted": [
                                {
                                    "uuid": uid1,
                                    "geometryType": "Brep",
                                    "bboxMin": [0.0, 0.0, 0.0],
                                    "bboxMax": [10.0, 2.0, 1.0],
                                }
                            ],
                            "added": [],
                        }
                    ],
                },
            }
        if endpoint == "/usertext/object-set-batch":
            assert len(data["items"]) == 1
            assert data["items"][0]["id"] == uid1
            return {"success": True, "data": {"updated": 1}}
        raise AssertionError(f"Unexpected call: {method} {endpoint}")

    assert resolve_unit_scale_to_meters("Feet") == pytest.approx(0.3048)
    with pytest.raises(LiveBridgeError, match="Unsupported"):
        resolve_unit_scale_to_meters("UnknownUnit")

    snap = asyncio.run(capture_live_rhino_snapshot(mock_call))
    assert snap.unit_scale == pytest.approx(0.3048)
    assert len(snap.records) == 3
    assert uid_locked in snap.locked_object_ids
    r1 = next(r for r in snap.records if r.rhino_object_guid == uid1)
    assert r1.shape is not None
    assert r1.shape.bbox_max[0] == pytest.approx(3.048)
    assert r1.shape.volume == pytest.approx(20.0 * (0.3048 ** 3))
    assert r1.shape.area == pytest.approx(20.0 * (0.3048 ** 2))
    assert r1.field_note == "Keep existing pin detail"
    r2 = next(r for r in snap.records if r.rhino_object_guid == uid2)
    assert r2.field_note == "Legacy key"
    assert snap.revit_datums == {"Terrace": 58.9}

    frames, latest = asyncio.run(
        fetch_lineage_frames(mock_call, document_serial_number=42, unit_scale=snap.unit_scale)
    )
    assert latest == 5 and len(frames) == 1
    assert frames[0].deleted[0].bbox_max[0] == pytest.approx(3.048)

    batch_res = asyncio.run(
        apply_tag_mutations_async(
            mock_call,
            document_serial_number=42,
            locked_object_ids=snap.locked_object_ids,
            mutations=[
                TagMutationItem(uid1, {"role": "Beam"}),
                TagMutationItem(uid_locked, {"role": "LockedSkip"}),
            ],
        )
    )
    assert batch_res["committed_count"] == 1
    assert batch_res["skipped_locked_ids"] == [uid_locked]


def test_scene_graph_stale_overlap_discarded_and_mid_read_doc_swap_aborts() -> None:
    doc_calls = 0

    async def doc_swap_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        nonlocal doc_calls
        if endpoint == "/document":
            doc_calls += 1
            return {
                "success": True,
                "data": {
                    "documentSerialNumber": 1 if doc_calls == 1 else 2,
                    "hostGenerationId": "g1",
                    "name": "A.3dm",
                    "path": "",
                    "units": "Meters",
                },
            }
        return {"success": True, "data": {"totalCount": 0, "objects": []}}

    with pytest.raises(LiveBridgeError, match="document changed during read"):
        asyncio.run(capture_live_rhino_snapshot(doc_swap_call))


def test_conventions_loader_schema_and_path_containment(tmp_path: Path) -> None:
    proj = tmp_path / "proj"
    (proj / ".rook").mkdir(parents=True)
    conv = proj / ".rook" / "conventions.yaml"
    conv.write_text(
        """
schema_version: 1
name: "Nordic Timber Test"
document:
  units: meters
categories:
  - name: "01-ARCHITECTURE"
    role: materials
    material_layers:
      - "A-GLULAM"
      - "S-GALVANIZED"
taxonomy:
  roles:
    VaultRib: "Curved arrival canopy rib"
""",
        encoding="utf-8",
    )
    tax = load_project_conventions(project_root=str(proj))
    assert tax.source_name == "Nordic Timber Test"
    assert tax.units_hint == "meters"
    assert "VaultRib" in tax.role_options and "UNCLASSIFIED" in tax.role_options
    assert "A-GLULAM" in tax.material_options and "S-GALULAM" not in tax.material_options
    assert "S-GALVANIZED" in tax.material_options

    with pytest.raises(SpecklePathError):
        resolve_conventions_path(conventions_path=str(tmp_path / "outside.yaml"), project_root=str(proj))


class _FakeDecisionProvider:
    def __init__(self, *, provider_id: str, calibrated: bool, answers_fn: Any) -> None:
        self.provider_id = provider_id
        self.model_id = f"{provider_id}-model"
        self.calibrated = calibrated
        from rook.decisions import ProviderCalibrationProfile

        self.calibration_profile = ProviderCalibrationProfile(
            provider_id=provider_id,
            model_id=self.model_id,
            calibrated=calibrated,
            tau_auto=0.90 if calibrated else 1.01,
            tau_review=0.50 if calibrated else 0.0,
            delta_auto=0.70 if calibrated else 1.01,
            include_images_default=False,
        )
        self._answers_fn = answers_fn
        self.closed = False

    def evaluate_many(self, items, *, max_concurrency=4):
        return [self._answers_fn(st, qs, idx) for idx, (st, qs) in enumerate(items)]

    def close(self) -> None:
        self.closed = True

    def __enter__(self):
        return self

    def __exit__(self, *args):
        self.close()


def test_intake_clustering_calibrated_auto_and_uncalibrated_batch_gate(tmp_path: Path) -> None:
    from rook.decisions import DecisionAnswer, DecisionBatchResult
    from rook.reconcile import run_classify_and_tag

    # Two repeating louvers (cluster_1) + 1 vault rib (cluster_2) on Default layer
    l1 = "aaaaaaaa-aaaa-4aaa-8aaa-000000000001"
    l2 = "aaaaaaaa-aaaa-4aaa-8aaa-000000000002"
    r1 = "bbbbbbbb-bbbb-4bbb-8bbb-000000000001"
    written_batches: list[dict[str, Any]] = []

    async def fake_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 11, "hostGenerationId": "g11", "units": "Meters", "name": "Test.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 3,
                    "objects": [
                        {"id": l1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 59], "max": [1.5, 0.1, 59.05]}, "userStrings": {}},
                        {"id": l2, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 1, 59], "max": [1.5, 1.1, 59.05]}, "userStrings": {}},
                        {"id": r1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [-5, 0, 59], "max": [0, 0.3, 62]}, "userStrings": {"rook:canonical_id": "cccccccc-cccc-4ccc-8ccc-000000000099", "rook:derived_from": '["dddddddd-dddd-4ddd-8ddd-000000000099"]'}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside", "error": "standalone"}}
        if endpoint == "/usertext/object-set-batch":
            written_batches.append(data or {})
            return {"success": True, "data": {"updated": len((data or {}).get("items") or [])}}
        raise AssertionError(f"Unexpected {endpoint}")

    # 1. Calibrated provider -> dry_run=True writes nothing, classifies 2 clusters for 3 objects
    def cal_ans(_st, qs, _idx):
        if _st.state["member_count"] == 2:
            vals = {"subsystem": "EnvelopeCladding", "role": "SolarLouverOrFin", "material_intent": "Glulam_Timber", "category": "CurtainPanels"}
        else:
            vals = {"subsystem": "PrimaryStructure", "role": "VaultRib", "material_intent": "Glulam_Timber", "category": "StructuralFraming"}
        answers = {}
        for q in qs:
            if q.question_type == "noul":
                answers[q.id] = DecisionAnswer(q.id, "noul", True, 0.96, 0.92, distribution={"true": 0.96, "false": 0.04}, calibrated=True, provider_id="typesafe_jev")
            else:
                answers[q.id] = DecisionAnswer(q.id, "choice", vals[q.id], 0.96, 0.90, calibrated=True, provider_id="typesafe_jev")
        return DecisionBatchResult(
            answers=answers,
            provider_id="typesafe_jev",
            model_id="jev-latest",
            calibrated=True,
        )

    res_dry = asyncio.run(
        run_classify_and_tag(
            fake_rhino,
            {"dry_run": True, "project_root": str(tmp_path), "emit_gh2_handoff": True},
            provider=_FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=cal_ans),
        )
    )
    assert res_dry["success"] is True
    d_dry = res_dry["data"]
    assert d_dry["cluster_count"] == 2 and d_dry["object_count"] == 3
    assert len(d_dry["auto_tagged"]) == 2
    assert written_batches == []
    assert d_dry["gh2_handoff"]["component_type"] == "Pear.MetaData"

    # 2. Uncalibrated fallback -> routes ALL clusters to needs_confirmation, refuses unconfirmed dry_run=False
    def fb_ans(_st, qs, _idx):
        answers = {}
        for q in qs:
            if q.question_type == "noul":
                answers[q.id] = DecisionAnswer(q.id, "noul", True, 0.99, 0.98, distribution={"true": 0.99, "false": 0.01}, calibrated=False, provider_id="structured_fallback")
            else:
                answers[q.id] = DecisionAnswer(q.id, "choice", "VaultRib" if q.id == "role" else q.options[0], 0.99, None, calibrated=False, provider_id="structured_fallback")
        return DecisionBatchResult(
            answers=answers,
            provider_id="structured_fallback",
            model_id="gemini/gemini-3.5-flash-lite",
            calibrated=False,
        )

    fb_prov = _FakeDecisionProvider(provider_id="structured_fallback", calibrated=False, answers_fn=fb_ans)
    res_fb_dry = asyncio.run(run_classify_and_tag(fake_rhino, {"dry_run": True, "project_root": str(tmp_path)}, provider=fb_prov))
    assert len(res_fb_dry["data"]["auto_tagged"]) == 0
    assert len(res_fb_dry["data"]["needs_confirmation"]) == 2

    with pytest.raises(LiveBridgeError, match="await confirmation"):
        asyncio.run(run_classify_and_tag(fake_rhino, {"dry_run": False, "project_root": str(tmp_path)}, provider=fb_prov))

    # 3. Apply calibrated run -> preserves r1's existing rook:canonical_id & rook:derived_from, mints fresh UUIDs for louvers
    res_apply = asyncio.run(
        run_classify_and_tag(
            fake_rhino,
            {"dry_run": False, "project_root": str(tmp_path)},
            provider=_FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=cal_ans),
        )
    )
    assert res_apply["data"]["committed_count"] == 3
    items_by_id = {it["id"]: it["userStrings"] for it in written_batches[0]["items"]}
    assert "rook:canonical_id" in items_by_id[l1]
    assert "rook:canonical_id" not in items_by_id[r1]
    assert "rook:derived_from" not in items_by_id[r1]
    assert (tmp_path / ".rook" / "last_reconcile_snapshot.json").is_file()


def test_reconcile_workflow_seven_mutations_confirmations_and_checkpoint_integrity(tmp_path: Path) -> None:
    from rook.decisions import DecisionAnswer, DecisionBatchResult
    from rook.reconcile import CanonicalSnapshotRecord, run_reconcile_changes

    proj = tmp_path / "nordic_dd"
    snap_file = proj / ".rook" / "last_reconcile_snapshot.json"

    # Baseline canonical objects
    cid_unchanged = "10000000-0000-4000-8000-000000000001"
    cid_trim = "10000000-0000-4000-8000-000000000002"
    cid_copy_orig = "10000000-0000-4000-8000-000000000003"
    cid_bay2_p1 = "10000000-0000-4000-8000-000000000004"
    cid_bay2_p2 = "10000000-0000-4000-8000-000000000005"
    cid_gen_rem = "10000000-0000-4000-8000-000000000006"

    uid_trim_after = "20000000-0000-4000-8000-000000000002"
    uid_copy_clone = "20000000-0000-4000-8000-000000000003"
    uid_bay2_new = "20000000-0000-4000-8000-000000000004"
    uid_locked_trim = "20000000-0000-4000-8000-000000000009"

    before_recs = [
        CanonicalSnapshotRecord(cid_unchanged, cid_unchanged, "Brep", "Default", ShapeMetrics((0, 0, 59), (1, 1, 60)), role="Column", subsystem="Primary"),
        CanonicalSnapshotRecord(cid_trim, cid_trim, "Brep", "Default", ShapeMetrics((2, 0, 59), (4, 0.5, 59.5)), role="VaultRib", subsystem="Primary", field_note="Trimmed rib note"),
        CanonicalSnapshotRecord(cid_copy_orig, cid_copy_orig, "Brep", "Default", ShapeMetrics((6, 0, 59), (8, 0.5, 59.5)), role="VaultRib", subsystem="Primary", field_note="Approve Rib 3"),
        CanonicalSnapshotRecord(cid_bay2_p1, cid_bay2_p1, "Brep", "Default", ShapeMetrics((10, 0, 59), (14, 0.2, 59.3)), role="CanopyPurlin", subsystem="SW", field_note="Field verified bay 2 purlin"),
        CanonicalSnapshotRecord(cid_bay2_p2, cid_bay2_p2, "Brep", "Default", ShapeMetrics((10, 1.5, 59), (14, 1.7, 59.3)), role="CanopyPurlin", subsystem="SW"),
        CanonicalSnapshotRecord(cid_gen_rem, cid_gen_rem, "Brep", "Default", ShapeMetrics((30, 0, 59), (31, 1, 60)), role="Brace", subsystem="SE"),
    ]
    save_local_snapshot(
        snap_file,
        before_recs,
        epoch=1,
        document_serial=88,
        host_generation_id="gen-nordic",
        last_lineage_seq=10,
    )

    committed_batches: list[dict[str, Any]] = []

    async def live_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 88, "hostGenerationId": "gen-nordic", "units": "Meters", "name": "Nordic.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 5,
                    "objects": [
                        {"id": cid_unchanged, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 59], "max": [1, 1, 60]}, "userStrings": {"rook:canonical_id": cid_unchanged, "role": "Column", "subsystem": "Primary"}},
                        {"id": uid_trim_after, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [2, 0, 59], "max": [3.9, 0.5, 59.5]}, "userStrings": {}},
                        {"id": cid_copy_orig, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [6, 0, 59], "max": [8, 0.5, 59.5]}, "userStrings": {"rook:canonical_id": cid_copy_orig, "role": "VaultRib", "subsystem": "Primary", "field_note": "Approve Rib 3"}},
                        {"id": uid_copy_clone, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [18, 0, 59], "max": [20, 0.5, 59.5]}, "userStrings": {"rook:canonical_id": cid_copy_orig, "role": "VaultRib", "subsystem": "Primary", "field_note": "Approve Rib 3"}},
                        {"id": uid_bay2_new, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [10, 0, 59], "max": [14, 1.7, 59.4]}, "userStrings": {"role": "CanopyPurlin", "subsystem": "SW"}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            assert int(data["sinceSeq"]) == 8  # incremental cursor max(0, 10 - 2)
            return {
                "success": True,
                "data": {
                    "latestSeq": 14,
                    "frames": [
                        # Undone Explode (must be ignored by Pass 2)
                        {
                            "seq": 11,
                            "documentSerialNumber": 88,
                            "source": "user",
                            "commandName": "Explode",
                            "revertedByUndo": True,
                            "deleted": [{"uuid": cid_unchanged, "geometryType": "Brep", "bboxMin": [0, 0, 59], "bboxMax": [1, 1, 60]}],
                            "added": [{"uuid": "99999999-0000-4000-8000-000000000099", "geometryType": "Brep", "bboxMin": [0, 0, 59], "bboxMax": [1, 1, 60]}],
                        },
                        # Live Explode -> Join destructive trim preserving cid_trim lineage
                        {
                            "seq": 12,
                            "documentSerialNumber": 88,
                            "source": "user",
                            "commandName": "Explode",
                            "deleted": [{"uuid": cid_trim, "geometryType": "Brep", "bboxMin": [2, 0, 59], "bboxMax": [4, 0.5, 59.5]}],
                            "added": [{"uuid": "30000000-0000-4000-8000-000000000002", "geometryType": "Brep", "bboxMin": [2, 0, 59], "bboxMax": [4, 0.5, 59.5]}],
                        },
                        {
                            "seq": 13,
                            "documentSerialNumber": 88,
                            "source": "user",
                            "commandName": "Join",
                            "deleted": [{"uuid": "30000000-0000-4000-8000-000000000002", "geometryType": "Brep", "bboxMin": [2, 0, 59], "bboxMax": [4, 0.5, 59.5]}],
                            "added": [{"uuid": uid_trim_after, "geometryType": "Brep", "bboxMin": [2, 0, 59], "bboxMax": [3.9, 0.5, 59.5]}],
                        },
                    ],
                },
            }
        if endpoint == "/usertext/object-set-batch":
            committed_batches.append(data or {})
            return {"success": True, "data": {"updated": len((data or {}).get("items") or [])}}
        raise AssertionError(f"Unexpected {endpoint}")

    def bay2_decision(_st, qs, _idx):
        q = qs[0]
        # Stage 1 votes NO on overlapping bay2 with field_note -> fail-closed safety forces human confirmation!
        if q.id == "is_continuation":
            return DecisionBatchResult(
                answers={q.id: DecisionAnswer(q.id, "noul", False, 0.96, 0.92, distribution={"true": 0.04, "false": 0.96}, calibrated=True, provider_id="typesafe_jev")},
                provider_id="typesafe_jev",
                model_id="jev-latest",
                calibrated=True,
            )
        return DecisionBatchResult(
            answers={q.id: DecisionAnswer(q.id, "choice", "ESCALATE", 0.96, 0.92, calibrated=True, provider_id="typesafe_jev")},
            provider_id="typesafe_jev",
            model_id="jev-latest",
            calibrated=True,
        )

    prov = _FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=bay2_decision)
    dry_res = asyncio.run(
        run_reconcile_changes(live_call, {"dry_run": True, "project_root": str(proj)}, provider=prov)
    )["data"]

    assert dry_res["summary"]["unchanged_zero_write_count"] == 2
    assert dry_res["auto_reconciled"]["counts_by_source"]["exact_uuid"] == 2
    assert dry_res["auto_reconciled"]["counts_by_source"]["command_lineage"] == 1
    assert dry_res["auto_reconciled"]["counts_by_source"]["copy_mint"] == 1
    assert dry_res["auto_reconciled"]["copy_dedup_alerts"][0]["stripped_cloned_field_note"] is True
    assert len(dry_res["needs_confirmation"]) == 1
    assert dry_res["needs_confirmation"][0]["after_uuid"] == uid_bay2_new
    assert dry_res["needs_confirmation"][0]["has_field_note_conflict"] is True
    assert dry_res["speckle_handoff"]["ready_for_publish"] is False
    assert set(dry_res["speckle_handoff"].keys()) >= {"ids", "document_serial_number", "expected_host_generation_id"}

    # Stale confirmation & missing carry_field_note must fail cleanly
    with pytest.raises(LiveBridgeError, match="no longer unresolved"):
        asyncio.run(
            run_reconcile_changes(
                live_call,
                {"dry_run": False, "project_root": str(proj), "confirmations": [{"after_uuid": uid_locked_trim, "action": "new_element"}]},
                provider=prov,
            )
        )
    with pytest.raises(LiveBridgeError, match="explicit boolean 'carry_field_note'"):
        asyncio.run(
            run_reconcile_changes(
                live_call,
                {"dry_run": False, "project_root": str(proj), "confirmations": [{"after_uuid": uid_bay2_new, "action": "match", "before_canonical_id": cid_bay2_p1}]},
                provider=prov,
            )
        )
    # Claiming already-matched cid_trim triggers global 1:1 collision error
    with pytest.raises(LiveBridgeError, match="global 1:1"):
        asyncio.run(
            run_reconcile_changes(
                live_call,
                {
                    "dry_run": False,
                    "project_root": str(proj),
                    "confirmations": [{"after_uuid": uid_bay2_new, "action": "match", "before_canonical_id": cid_trim, "allow_arbitrary_before": True, "carry_field_note": False}],
                },
                provider=prov,
            )
        )

    # Valid explicit 1-click confirmation commits atomically AND updates snapshot with committed mutations + lastLineageSeq=14
    apply_res = asyncio.run(
        run_reconcile_changes(
            live_call,
            {
                "dry_run": False,
                "project_root": str(proj),
                "confirmations": [{"after_uuid": uid_bay2_new, "action": "match", "before_canonical_id": cid_bay2_p1, "carry_field_note": True}],
            },
            provider=prov,
        )
    )["data"]
    assert apply_res["summary"]["ready_for_publish"] is True
    assert apply_res["summary"]["finalize_snapshot"] is True
    assert apply_res["auto_reconciled"]["counts_by_source"]["human_confirmed"] == 1
    assert cid_gen_rem in apply_res["added_removed"]["removed_canonical_ids"]
    assert cid_bay2_p1 not in apply_res["added_removed"]["removed_canonical_ids"]

    saved_recs, saved_meta = load_local_snapshot(snap_file)
    assert saved_meta["epoch"] == 2
    assert saved_meta["lastLineageSeq"] == 14
    saved_by_guid = {r.rhino_object_guid: r for r in saved_recs}
    assert saved_by_guid[uid_bay2_new].canonical_id == cid_bay2_p1
    assert saved_by_guid[uid_bay2_new].field_note == "Field verified bay 2 purlin"
    assert saved_by_guid[uid_copy_clone].canonical_id != cid_copy_orig
    assert saved_by_guid[uid_copy_clone].field_note is None
    assert saved_by_guid[uid_trim_after].canonical_id == cid_trim


def test_reconcile_cold_start_and_locked_partial_non_finalize(tmp_path: Path) -> None:
    from rook.reconcile import CanonicalSnapshotRecord, run_reconcile_changes

    proj = tmp_path / "cold"
    u1 = "50000000-0000-4000-8000-000000000001"
    u2_locked = "50000000-0000-4000-8000-000000000002"
    batches: list[dict[str, Any]] = []

    async def cold_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 5, "hostGenerationId": "g5", "units": "Meters", "name": "Cold.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": u1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}},
                        {"id": u2_locked, "type": "Brep", "layer": "Locked", "mode": "locked", "layerLocked": True, "bbox": {"min": [2, 0, 0], "max": [3, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            return {"success": True, "data": {"latestSeq": 0, "frames": []}}
        if endpoint == "/usertext/object-set-batch":
            batches.append(data or {})
            return {"success": True, "data": {"updated": len((data or {}).get("items") or [])}}
        raise AssertionError(f"Unexpected {endpoint}")

    miss = asyncio.run(run_reconcile_changes(cold_call, {"dry_run": True, "project_root": str(proj)}))["data"]
    assert miss["status"] == "baseline_missing"

    init = asyncio.run(
        run_reconcile_changes(
            cold_call,
            {"dry_run": False, "initialize_baseline": True, "project_root": str(proj)},
        )
    )["data"]
    # u2_locked prevents finalizing snapshot & is excluded from batch write
    assert init["status"] == "baseline_partial_locked"
    assert init["committed_count"] == 1
    assert init["skipped_locked_ids"] == [u2_locked]
    assert init["finalize_snapshot"] is False
    assert not (proj / ".rook" / "last_reconcile_snapshot.json").is_file()


def test_mcp_tool_wiring_profiles_targeting_and_external_audit(monkeypatch: pytest.MonkeyPatch) -> None:
    import json
    from rook import server, targeting
    from rook.agent.external_mcp import collect_wire_dispatch_evidence, reconcile_external_mcp
    from rook.handlers.reconcile import handle_rook_classify_and_tag, handle_rook_reconcile_changes
    from rook.dispatch_registry import DispatchContext

    for tool_name in ("rook_classify_and_tag", "rook_reconcile_changes"):
        pol = targeting.policy_for_tool(tool_name)
        assert pol.requires_rhino is True and pol.risk == "mutate"

    # Full profile exposes both schemas with session parameter projected by targeting
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.delenv("ROOK_ENABLE_INTERACTIVE_COMMAND_LEARNING", raising=False)
    full_tools = {t.name: t for t in asyncio.run(server.list_tools())}
    assert "rook_classify_and_tag" in full_tools and "rook_reconcile_changes" in full_tools
    assert "session" in (full_tools["rook_classify_and_tag"].inputSchema.get("properties") or {})
    assert "session" in (full_tools["rook_reconcile_changes"].inputSchema.get("properties") or {})

    # Lean hides both behind progressive discovery (`rook_tools_search` + `rook_tools_read`)
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    lean_names = {t.name for t in asyncio.run(server.list_tools())}
    assert "rook_classify_and_tag" not in lean_names
    assert "rook_reconcile_changes" not in lean_names
    search_raw = asyncio.run(server.call_tool("rook_tools_search", {"query": "rook_reconcile_changes", "limit": 5}))
    assert any(x["name"] == "rook_reconcile_changes" for x in json.loads(search_raw[0].text))
    read_raw = asyncio.run(server.call_tool("rook_tools_read", {"name": "rook_classify_and_tag"}))
    assert json.loads(read_raw[0].text)["mcp_dispatchable"] is True

    # Readonly blocks both via server.call_tool AND handler defense-in-depth
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    ro_names = {t.name for t in asyncio.run(server.list_tools())}
    assert "rook_classify_and_tag" not in ro_names and "rook_reconcile_changes" not in ro_names
    assert "tool_profile_blocked" in asyncio.run(server.call_tool("rook_classify_and_tag", {}))[0].text
    assert "tool_profile_blocked" in asyncio.run(server.call_tool("rook_reconcile_changes", {}))[0].text

    dummy_ctx = DispatchContext(tool_name="rook_classify_and_tag", port=None, call_rhino=lambda *_a, **_k: None)  # type: ignore[arg-type]
    assert asyncio.run(handle_rook_classify_and_tag({}, dummy_ctx))["data"]["errorCode"] == "tool_profile_blocked"
    assert asyncio.run(handle_rook_reconcile_changes({}, dummy_ctx))["data"]["errorCode"] == "tool_profile_blocked"

    # external_mcp static AST parity check sees zero missing/undispatched findings for new tools
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    ev = collect_wire_dispatch_evidence("rook.server")
    assert {"rook_classify_and_tag", "rook_reconcile_changes"} <= set(ev.names)
    resolution = reconcile_external_mcp(full_tools.keys(), ev)
    flagged = {f.tool for f in resolution.findings if f.tool in ("rook_classify_and_tag", "rook_reconcile_changes")}
    assert not flagged, f"Unexpected external_mcp findings: {resolution.findings}"


def test_decisions_first_import_order_has_no_circular_import() -> None:
    import os
    import subprocess
    import sys

    src_dir = str((Path(__file__).resolve().parents[1] / "src").resolve())
    env = dict(os.environ)
    env["PYTHONPATH"] = src_dir
    for stmt in (
        "import rook.decisions; import rook.reconcile; import rook.handlers.reconcile",
        "import rook.server",
    ):
        proc = subprocess.run([sys.executable, "-c", stmt], env=env, capture_output=True, text=True, check=False)
        assert proc.returncode == 0, f"Import failed for {stmt!r}: {proc.stderr}"


def test_astra_round1_p0_p2_fixes_regressions(tmp_path: Path) -> None:
    from rook import server
    from rook.decisions import DecisionAnswer, DecisionBatchResult
    from rook.reconcile import CanonicalSnapshotRecord, run_classify_and_tag, run_reconcile_changes
    from rook.reconcile.conventions import _minimal_yaml_fallback
    from rook.reconcile.intake import _resolve_snapshot_path

    # P0-1 & P1-1: carry_field_note=False emits deleteKeys=['field_note'] AND adjudicator sees lineage_trace
    proj = tmp_path / "p01"
    snap_path = proj / ".rook" / "last_reconcile_snapshot.json"
    c_before = "60000000-0000-4000-8000-000000000001"
    c_b2 = "60000000-0000-4000-8000-000000000002"
    u_after = "70000000-0000-4000-8000-000000000001"
    save_local_snapshot(
        snap_path,
        [
            CanonicalSnapshotRecord(c_before, c_before, "Brep", "Default", ShapeMetrics((0, 0, 0), (4, 0.2, 0.3)), role="Purlin", subsystem="SW", field_note="Old bay note"),
            CanonicalSnapshotRecord(c_b2, c_b2, "Brep", "Default", ShapeMetrics((0, 1.5, 0), (4, 1.7, 0.3)), role="Purlin", subsystem="SW"),
        ],
        epoch=1,
        document_serial=19,
        host_generation_id="g19",
    )

    batches: list[dict[str, Any]] = []
    seen_traces: list[Any] = []

    async def call_fn(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 19, "hostGenerationId": "g19", "units": "Meters", "name": "P01.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 1,
                    "objects": [
                        {
                            "id": u_after,
                            "type": "Brep",
                            "layer": "Default",
                            "mode": "normal",
                            "layerLocked": False,
                            "bbox": {"min": [0, 0, 0], "max": [4, 1.7, 0.4]},
                            # P1-2: > 4096B third-party UserStrings alongside stale field_note
                            "userStrings": {"role": "Purlin", "subsystem": "SW", "field_note": "Stale note to strip", "ext_bim_blob": "X" * 5000},
                        }
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            return {
                "success": True,
                "data": {
                    "latestSeq": 3,
                    "frames": [
                        {
                            "seq": 3,
                            "documentSerialNumber": 19,
                            "source": "user",
                            "commandName": "BooleanUnion",
                            "truncated": False,
                            "deleted": [
                                {"uuid": c_before, "geometryType": "Brep", "bboxMin": [0, 0, 0], "bboxMax": [4, 0.2, 0.3]},
                                {"uuid": c_b2, "geometryType": "Brep", "bboxMin": [0, 1.5, 0], "bboxMax": [4, 1.7, 0.3]},
                            ],
                            "added": [],
                        }
                    ],
                },
            }
        if endpoint == "/usertext/object-set-batch":
            batches.append(data or {})
            return {"success": True, "data": {"updated": 1}}
        raise AssertionError(f"Unexpected {endpoint}")

    # Split deleted c_before & c_b2 with BooleanUnion forces Pass 2 2:1 escalation OR Pass 3 escalation; capture lineage_trace via provider
    def capture_prov(st, qs, _idx):
        seen_traces.append(st.state.get("lineage_trace"))
        q = qs[0]
        if q.id == "is_continuation":
            ans = DecisionAnswer(q.id, "noul", True, 0.96, 0.92, distribution={"true": 0.96, "false": 0.04}, calibrated=True, provider_id="typesafe_jev")
        else:
            ans = DecisionAnswer(q.id, "choice", "C1", 0.70, 0.30, calibrated=True, provider_id="typesafe_jev")
        return DecisionBatchResult(
            answers={q.id: ans},
            provider_id="typesafe_jev",
            model_id="jev-latest",
            calibrated=True,
        )

    prov = _FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=capture_prov)
    res_p01 = asyncio.run(
        run_reconcile_changes(
            call_fn,
            {
                "dry_run": False,
                "project_root": str(proj),
                "confirmations": [{"after_uuid": u_after, "action": "match", "before_canonical_id": c_before, "carry_field_note": False}],
            },
            provider=prov,
        )
    )["data"]
    assert res_p01["summary"]["finalize_snapshot"] is True
    assert seen_traces and len(seen_traces[0]) == 1 and seen_traces[0][0]["command"] == "BooleanUnion"
    assert batches and batches[0]["items"][0].get("deleteKeys") == ["field_note"]
    saved, _meta = load_local_snapshot(snap_path)
    assert saved[0].field_note is None

    # P1-3a: unanchored explicit paths fail closed with SpecklePathError
    with pytest.raises(SpecklePathError):
        resolve_conventions_path(conventions_path=str(tmp_path / "any.yaml"))
    with pytest.raises(SpecklePathError):
        _resolve_snapshot_path(snapshot_path=str(tmp_path / "snap.json"), project_root=None, document_path=None)

    # P1-3b: action="skip" on an auto_tagged cluster removes it from writes
    intake_batches: list[dict[str, Any]] = []

    async def intake_skip_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/objects":
            return {"success": True, "data": {"totalCount": 1, "objects": [{"id": u_after, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}}]}}
        if endpoint == "/usertext/object-set-batch":
            intake_batches.append(data or {})
            return {"success": True, "data": {"updated": len((data or {}).get("items") or [])}}
        return await call_fn(endpoint, method=method, data=data)

    def cal_all(_st, qs, _idx):
        answers = {}
        for q in qs:
            if q.question_type == "noul":
                answers[q.id] = DecisionAnswer(q.id, "noul", True, 0.98, 0.96, distribution={"true": 0.98, "false": 0.02}, calibrated=True, provider_id="typesafe_jev")
            else:
                answers[q.id] = DecisionAnswer(q.id, "choice", "Beam" if q.id == "role" else q.options[0], 0.98, 0.95, calibrated=True, provider_id="typesafe_jev")
        return DecisionBatchResult(
            answers=answers,
            provider_id="typesafe_jev",
            model_id="jev-latest",
            calibrated=True,
        )

    dry_sk = asyncio.run(
        run_classify_and_tag(intake_skip_call, {"dry_run": True, "project_root": str(proj)}, provider=_FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=cal_all))
    )["data"]
    cid_auto = dry_sk["auto_tagged"][0]["cluster_id"]
    app_sk = asyncio.run(
        run_classify_and_tag(
            intake_skip_call,
            {"dry_run": False, "project_root": str(proj), "confirmations": [{"cluster_id": cid_auto, "action": "skip"}]},
            provider=_FakeDecisionProvider(provider_id="typesafe_jev", calibrated=True, answers_fn=cal_all),
        )
    )["data"]
    assert app_sk["committed_count"] == 0 and app_sk["skipped_cluster_ids"] == [cid_auto] and intake_batches == []

    # P1-3c: rook_classify_and_tag schema includes snapshot_path
    schema_props = {t.name: t.inputSchema["properties"] for t in asyncio.run(server.list_tools())}
    assert "snapshot_path" in schema_props["rook_classify_and_tag"]

    # P2-1: _minimal_yaml_fallback parses nested categories -> material_layers lists
    parsed_yaml, fb_warns = _minimal_yaml_fallback(
        'name: "Test"\ncategories:\n  - name: "01-ARCH"\n    role: materials\n    material_layers:\n      - "A-CONCRETE"\n      - "S-STEEL"\n'
    )
    assert fb_warns and parsed_yaml["categories"][0]["material_layers"] == ["A-CONCRETE", "S-STEEL"]


def test_ring4_copy_dedup_survives_prior_orphan_delete() -> None:
    from rook.reconcile import CanonicalSnapshotRecord, LineageFrame, reconcile_changes
    from rook.reconcile.models import LineageObjectSummary

    # 1. Copy-dedup after BOTH a non-baseline orphan delete and a baseline orphan delete
    orig_id = "11111111-1111-4111-8111-000000000001"
    other_base = "11111111-1111-4111-8111-000000000002"
    copy_id = "22222222-2222-4222-8222-000000000001"
    non_base_del = "99999999-9999-4999-8999-000000000099"
    rib_before = "44444444-4444-4444-8444-000000000001"
    rib_after = "44444444-4444-4444-8444-000000000002"
    before = [
        CanonicalSnapshotRecord(orig_id, orig_id, "Brep", "Default", ShapeMetrics((0, 0, 0), (2, 0.2, 0.3)), field_note="Keep original note", user_strings={"rook:canonical_id": orig_id, "field_note": "Keep original note"}),
        CanonicalSnapshotRecord(other_base, other_base, "Brep", "Default", ShapeMetrics((10, 0, 0), (11, 1, 1)), user_strings={"rook:canonical_id": other_base}),
        CanonicalSnapshotRecord(rib_before, rib_before, "Brep", "Default", ShapeMetrics((20, 0, 0), (24, 0.3, 0.4)), field_note="Approved rib", user_strings={"rook:canonical_id": rib_before, "field_note": "Approved rib"}),
    ]
    after = [
        CanonicalSnapshotRecord(orig_id, orig_id, "Brep", "Default", ShapeMetrics((0, 0, 0), (2, 0.2, 0.3)), field_note="Keep original note", user_strings={"rook:canonical_id": orig_id, "field_note": "Keep original note"}),
        CanonicalSnapshotRecord(orig_id, copy_id, "Brep", "Default", ShapeMetrics((0, 5, 0), (2, 5.2, 0.3)), field_note="Keep original note", user_strings={"rook:canonical_id": orig_id, "field_note": "Keep original note"}),
        CanonicalSnapshotRecord(rib_before, rib_after, "Brep", "Default", ShapeMetrics((20, 0, 0), (24, 0.3, 0.4)), field_note="Approved rib", user_strings={"rook:canonical_id": rib_before, "field_note": "Approved rib"}),
    ]
    # Even when BOTH a non-baseline delete and a baseline delete precede the Copy frame within 4 frames,
    # living owner `orig_id` ensures `copy_id` STILL enters Pass 1 Copy-Dedup, while destructive
    # `Explode -> Join` (where parent `rib_before` was deleted) still defers into Pass 2!
    frames = [
        LineageFrame(seq=10, doc_sn=5, timestamp="", source="mcp", command_name="Delete", deleted=(LineageObjectSummary(non_base_del),)),
        LineageFrame(seq=11, doc_sn=5, timestamp="", source="mcp", command_name="Delete", deleted=(LineageObjectSummary(other_base),)),
        LineageFrame(seq=12, doc_sn=5, timestamp="", source="mcp", command_name="Explode", deleted=(LineageObjectSummary(rib_before),), added=(LineageObjectSummary("55555555-5555-4555-8555-000000000001"),)),
        LineageFrame(seq=13, doc_sn=5, timestamp="", source="mcp", command_name="Join", deleted=(LineageObjectSummary("55555555-5555-4555-8555-000000000001"),), added=(LineageObjectSummary(rib_after),)),
        LineageFrame(seq=14, doc_sn=5, timestamp="", source="mcp", command_name="Copy", added=(LineageObjectSummary(copy_id),)),
    ]
    rep = reconcile_changes(before, after, lineage_frames=frames, epoch=2)
    assert len(rep.copy_minted) == 1
    assert rep.copy_minted[0].after_uuid == copy_id and rep.copy_minted[0].stripped_field_note is True
    assert any(m.object_id == copy_id and m.delete_keys == ("field_note",) for m in rep.mutations)
    assert any(m.after_uuid == rib_after and m.canonical_id == rib_before and m.identity_source == "command_lineage" for m in rep.matched)


def test_ring4_polish_cross_frame_field_note_skip_locked_and_mab_guard(tmp_path: Path) -> None:
    from rook.contextual_mab import ContextualMAB
    from rook.reconcile import CanonicalSnapshotRecord, LineageFrame, reconcile_changes, run_reconcile_changes
    from rook.reconcile.models import LineageObjectSummary

    # 1a. Multi-frame manual Delete(p1 with field_note, p2) -> Create(merged) escalates instead of dropping note
    p1 = "61000000-0000-4000-8000-000000000001"
    p2 = "61000000-0000-4000-8000-000000000002"
    merged = "62000000-0000-4000-8000-000000000001"
    rep_esc = reconcile_changes(
        [
            CanonicalSnapshotRecord(p1, p1, "Brep", "Default", ShapeMetrics((0, 0, 59), (3.5, 0.2, 59.35)), role="CanopyPurlin", subsystem="SW", field_note="Bay-2 camber OK", user_strings={"rook:canonical_id": p1, "field_note": "Bay-2 camber OK"}),
            CanonicalSnapshotRecord(p2, p2, "Brep", "Default", ShapeMetrics((0, 1.2, 59), (3.5, 1.4, 59.35)), role="CanopyPurlin", subsystem="SW", user_strings={"rook:canonical_id": p2}),
        ],
        [
            CanonicalSnapshotRecord(merged, merged, "Brep", "Default", ShapeMetrics((0, 0, 58.95), (3.5, 1.42, 59.45)), role="CanopyPurlin", subsystem="SW"),
        ],
        lineage_frames=[
            LineageFrame(seq=20, doc_sn=5, timestamp="", source="mcp", command_name="Delete", deleted=(LineageObjectSummary(p1, bbox_min=(0, 0, 59), bbox_max=(3.5, 0.2, 59.35)), LineageObjectSummary(p2, bbox_min=(0, 1.2, 59), bbox_max=(3.5, 1.4, 59.35)))),
            LineageFrame(seq=21, doc_sn=5, timestamp="", source="mcp", command_name="Create", added=(LineageObjectSummary(merged, bbox_min=(0, 0, 58.95), bbox_max=(3.5, 1.42, 59.45)),)),
        ],
        epoch=2,
    )
    assert len(rep_esc.unresolved) == 1
    assert merged in rep_esc.unresolved[0].after_uuids
    assert set(rep_esc.unresolved[0].before_canonical_ids) == {p1, p2}

    # 1b. Same-frame BooleanUnion (even with field_note) AND multi-frame Delete->Create without field_note remain deterministic
    b1 = "63000000-0000-4000-8000-000000000001"
    b2 = "63000000-0000-4000-8000-000000000002"
    union_obj = "64000000-0000-4000-8000-000000000001"
    rep_auto = reconcile_changes(
        [
            CanonicalSnapshotRecord(b1, b1, "Brep", "Default", ShapeMetrics((10, 0, 59), (11, 0.2, 59.2)), user_strings={"rook:canonical_id": b1}),
            CanonicalSnapshotRecord(b2, b2, "Brep", "Default", ShapeMetrics((10.5, 0, 59), (11.5, 0.2, 59.2)), user_strings={"rook:canonical_id": b2}),
        ],
        [
            CanonicalSnapshotRecord(union_obj, union_obj, "Brep", "Default", ShapeMetrics((10, 0, 59), (11.5, 0.2, 59.2))),
        ],
        lineage_frames=[
            LineageFrame(seq=30, doc_sn=5, timestamp="", source="mcp", command_name="Delete", deleted=(LineageObjectSummary(b1, bbox_min=(10, 0, 59), bbox_max=(11, 0.2, 59.2)), LineageObjectSummary(b2, bbox_min=(10.5, 0, 59), bbox_max=(11.5, 0.2, 59.2)))),
            LineageFrame(seq=31, doc_sn=5, timestamp="", source="mcp", command_name="Create", added=(LineageObjectSummary(union_obj, bbox_min=(10, 0, 59), bbox_max=(11.5, 0.2, 59.2)),)),
        ],
        epoch=2,
    )
    assert not rep_auto.unresolved and len(rep_auto.matched) == 1 and rep_auto.matched[0].reason == "lineage_merge"

    # 2. skip_locked_on_init=True skips locked coordination objects and finalizes baseline cleanly
    proj = tmp_path / "skip_locked"
    proj.mkdir()
    uid_unlocked = "65000000-0000-4000-8000-000000000001"
    uid_locked = "65000000-0000-4000-8000-000000000002"
    written_batches: list[dict[str, Any]] = []

    async def locked_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 42, "hostGenerationId": "g42", "units": "Meters", "name": "L.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": uid_unlocked, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}},
                        {"id": uid_locked, "type": "Brep", "layer": "Revit_Ref", "mode": "normal", "layerLocked": True, "bbox": {"min": [5, 0, 0], "max": [6, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            return {"success": True, "data": {"latestSeq": 2, "frames": []}}
        if endpoint == "/usertext/object-set-batch":
            written_batches.append(data or {})
            return {"success": True, "data": {"updated": len((data or {}).get("items") or [])}}
        raise AssertionError(f"Unexpected {endpoint}")

    init_res = asyncio.run(
        run_reconcile_changes(locked_call, {"dry_run": False, "initialize_baseline": True, "skip_locked_on_init": True, "project_root": str(proj)})
    )["data"]
    assert init_res["status"] == "baseline_initialized"
    assert init_res["finalize_snapshot"] is True
    assert init_res["committed_count"] == 1
    assert written_batches and [i["id"] for i in written_batches[0]["items"]] == [uid_unlocked]

    async def follow_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": uid_unlocked, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": dict(written_batches[0]["items"][0]["userStrings"])},
                        {"id": uid_locked, "type": "Brep", "layer": "Revit_Ref", "mode": "normal", "layerLocked": True, "bbox": {"min": [5, 0, 0], "max": [6, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        return await locked_call(endpoint, method=method, data=data)

    follow = asyncio.run(
        run_reconcile_changes(follow_call, {"dry_run": True, "project_root": str(proj), "use_decision_provider": False})
    )["data"]
    assert follow["summary"]["ready_for_publish"] is True
    assert follow["summary"]["unchanged_zero_write_count"] == 2
    assert follow["summary"]["mutation_item_count"] == 0

    # 3. ContextualMAB disables itself cleanly on stale feature-dimension ValueError
    class _StaleDimMab:
        calls = 0

        def predict_expectations(self, _contexts: Any) -> Any:
            _StaleDimMab.calls += 1
            raise ValueError("XA and XB must have the same number of columns (i.e. feature dimension.)")

    wrapper = ContextualMAB()
    wrapper.mab = _StaleDimMab()  # type: ignore[assignment]
    wrapper._is_fitted = True
    assert wrapper.predict_expectations([0.1, 0.2]) == {}
    assert wrapper.is_fitted is False
    assert wrapper.predict_expectations([0.1, 0.2]) == {}
    assert _StaleDimMab.calls == 1


def test_reconcile_handler_and_bridge_error_envelopes(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    from rook.dispatch_registry import DispatchContext
    from rook.handlers.reconcile import handle_rook_classify_and_tag, handle_rook_reconcile_changes
    from rook.reconcile.live_bridge import _check_response_ok
    from rook.speckle.client import SpeckleClientError

    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)

    # 1. String "data" bridge errors do not crash _check_response_ok or handlers with AttributeError
    with pytest.raises(LiveBridgeError) as exc_info:
        _check_response_ok({"success": False, "data": "No Rhino instance discovered"}, action="get_document")
    assert exc_info.value.code == "get_document_failed"
    assert "No Rhino instance discovered" in str(exc_info.value)

    async def string_error_call_rhino(*_args: Any, **_kwargs: Any) -> dict[str, Any]:
        return {"success": False, "data": "No Rhino instance discovered"}

    ctx_str = DispatchContext(tool_name="rook_classify_and_tag", port=None, call_rhino=string_error_call_rhino)  # type: ignore[arg-type]
    classify_res = asyncio.run(handle_rook_classify_and_tag({"dry_run": True}, ctx_str))
    assert classify_res["success"] is False
    assert classify_res["data"]["errorCode"] == "get_document_failed"
    assert "No Rhino instance discovered" in classify_res["data"]["error"]

    reconcile_str_res = asyncio.run(handle_rook_reconcile_changes({"dry_run": True}, ctx_str))
    assert reconcile_str_res["success"] is False
    assert reconcile_str_res["data"]["errorCode"] == "get_document_failed"
    assert "No Rhino instance discovered" in reconcile_str_res["data"]["error"]

    # 2. SpeckleClientError from cached Parquet baseline resolution is caught cleanly by handle_rook_reconcile_changes
    async def ok_document_call_rhino(endpoint: str, **_kwargs: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 42, "hostGenerationId": "gen-42", "units": "Meters", "name": "A.3dm", "path": ""}}
        if endpoint == "/objects":
            return {"success": True, "data": {"totalCount": 0, "objects": []}}
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected endpoint {endpoint}")

    async def _stub_bind(*_args: Any, **_kwargs: Any) -> tuple[Any, Any, Any]:
        return (None, object(), None)

    def _raise_speckle_client_error(*_args: Any, **_kwargs: Any) -> Any:
        raise SpeckleClientError("unauthorized", "project revoked for token sk-supersecretkey1234567890")

    monkeypatch.setattr("rook.reconcile.workflow._bind_account_and_storage", _stub_bind)
    monkeypatch.setattr("rook.reconcile.workflow.load_cached_bundle_manifest", _raise_speckle_client_error)

    ctx_speckle = DispatchContext(tool_name="rook_reconcile_changes", port=None, call_rhino=ok_document_call_rhino)  # type: ignore[arg-type]
    speckle_err_res = asyncio.run(
        handle_rook_reconcile_changes(
            {
                "dry_run": True,
                "project_root": str(tmp_path),
                "project_id": "proj-1",
                "model_id": "model-1",
                "version_id": "ver-1",
            },
            ctx_speckle,
        )
    )
    assert speckle_err_res["success"] is False
    assert speckle_err_res["data"]["errorCode"] == "unauthorized"
    assert "project revoked" in speckle_err_res["data"]["error"]
    assert "sk-supersecretkey1234567890" not in speckle_err_res["data"]["error"]


def test_wave1_intake_clustering_block_name_z_band_lineage_merge_and_plain_ux(tmp_path: Path) -> None:
    from rook.dispatch_registry import DispatchContext
    from rook.handlers.reconcile import handle_rook_reconcile_changes
    from rook.reconcile import CanonicalSnapshotRecord, LineageFrame, run_reconcile_changes
    from rook.reconcile.intake import _build_intake_state_and_questions, cluster_intake_objects
    from rook.reconcile.conventions import load_project_conventions
    from rook.reconcile.live_bridge import LiveSceneSnapshot, _record_from_wire
    from rook.reconcile.models import LineageObjectSummary

    # 1. Wire parsing preserves blockName + clustering groups rotated identical blocks, slender <=2.2x lengths, and bbox_min z-band
    block_objs = [
        {"id": f"71000000-0000-4000-8000-00000000000{i}", "type": "InstanceReference", "blockName": "CW_Mullion_Bay", "layer": "Default", "mode": "normal", "bbox": {"min": [i * 2.0, 0.0, 0.0], "max": [i * 2.0 + (0.2 if i == 1 else 0.35), 0.25, 3.2]}, "userStrings": {}}
        for i in (1, 2)
    ]
    slender_objs = [
        {"id": "72000000-0000-4000-8000-000000000001", "type": "Brep", "layer": "Default", "mode": "normal", "bbox": {"min": [0, 0, 0], "max": [0.2, 3.0, 0.25]}, "userStrings": {}},
        {"id": "72000000-0000-4000-8000-000000000002", "type": "Brep", "layer": "Default", "mode": "normal", "bbox": {"min": [0, 5, 0], "max": [0.2, 9.2, 0.25]}, "userStrings": {}},
        {"id": "72000000-0000-4000-8000-000000000003", "type": "Brep", "layer": "Default", "mode": "normal", "bbox": {"min": [0, 12, 0], "max": [0.2, 22.0, 0.25]}, "userStrings": {}},
    ]
    recs = [_record_from_wire(o, unit_scale=1.0)[0] for o in [*block_objs, *slender_objs]]
    assert all(r is not None for r in recs)
    live = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g1",
        document_name="T.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=[r for r in recs if r is not None],
    )
    clusters, skipped_locked, deferred = cluster_intake_objects(live)
    assert skipped_locked == [] and deferred == 0
    # 1 block cluster (2 items) + 2 slender clusters ([3.0, 4.2] and [10.0]) = 3 clusters
    assert len(clusters) == 3
    block_cluster = next(c for c in clusters if c.representative.block_name == "CW_Mullion_Bay")
    assert len(block_cluster.member_records) == 2
    assert any(len(c.member_records) == 2 and c.representative.block_name == "" for c in clusters)

    tax = load_project_conventions(project_root=str(tmp_path))
    d_state, _qs = _build_intake_state_and_questions(block_cluster, live, tax, render_images=False)
    for key in ("block_name", "orientation_class", "member_length_range_m", "slenderness_ratio", "extent_ratios", "fill_ratio"):
        assert key in d_state.state
    assert d_state.state["block_name"] == "CW_Mullion_Bay"
    assert d_state.state["orientation_class"] == "vertical"

    # 2. run_reconcile_changes removes NO parents on BooleanUnion (claimed_before_ids credits derived_from) + emits plain message/nextAction
    proj = tmp_path / "bool_proj"
    proj.mkdir()
    u_a = "73000000-0000-4000-8000-000000000001"
    u_b = "73000000-0000-4000-8000-000000000002"
    u_union = "73000000-0000-4000-8000-000000000003"
    saved_snap = proj / ".rook" / "last_reconcile_snapshot.json"
    from rook.reconcile.baseline import save_local_snapshot

    save_local_snapshot(
        saved_snap,
        [
            CanonicalSnapshotRecord(u_a, u_a, "Brep", "Default", ShapeMetrics((0, 0, 0), (2, 0.3, 0.3)), user_strings={"rook:canonical_id": u_a}),
            CanonicalSnapshotRecord(u_b, u_b, "Brep", "Default", ShapeMetrics((1.5, 0, 0), (3.5, 0.3, 0.3)), user_strings={"rook:canonical_id": u_b}),
        ],
        epoch=1,
        document_serial=7,
        host_generation_id="g7",
        last_lineage_seq=0,
    )

    async def bool_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 7, "hostGenerationId": "g7", "units": "Meters", "name": "B.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 1,
                    "objects": [{"id": u_union, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [3.5, 0.3, 0.3]}, "userStrings": {}}],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            return {
                "success": True,
                "data": {
                    "latestSeq": 1,
                    "frames": [
                        {
                            "seq": 1,
                            "documentSerialNumber": 7,
                            "source": "mcp",
                            "commandName": "BooleanUnion",
                            "deleted": [
                                {"uuid": u_a, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 0.3, 0.3]},
                                {"uuid": u_b, "geometryType": "Brep", "bboxValid": True, "bboxMin": [1.5, 0, 0], "bboxMax": [3.5, 0.3, 0.3]},
                            ],
                            "added": [
                                {"uuid": u_union, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3.5, 0.3, 0.3]},
                            ],
                        }
                    ],
                },
            }
        raise AssertionError(f"Unexpected {endpoint}")

    rec_res = asyncio.run(run_reconcile_changes(bool_call, {"dry_run": True, "project_root": str(proj)}))["data"]
    assert rec_res["added_removed"]["removed_canonical_ids"] == []
    assert rec_res["summary"]["removed_count"] == 0
    assert rec_res["message"] and rec_res["nextAction"]

    # 3. SpecklePathError from traversal/escape does not leak filesystem paths
    outside = str(tmp_path.parent / "outside_bundle")
    ctx = DispatchContext(tool_name="rook_reconcile_changes", port=None, call_rhino=bool_call)  # type: ignore[arg-type]
    path_err = asyncio.run(handle_rook_reconcile_changes({"dry_run": True, "speckle_bundle_dir": outside}, ctx))
    assert path_err["success"] is False
    assert "outside_bundle" not in path_err["data"]["message"]
    assert path_err["data"]["nextAction"]


def test_wave1_tapered_louvers_orientation_locked_warning_and_mismatch_ux(tmp_path: Path) -> None:
    from rook.dispatch_registry import DispatchContext
    from rook.handlers.reconcile import handle_rook_classify_and_tag, handle_rook_reconcile_changes
    from rook.reconcile.intake import cluster_intake_objects
    from rook.reconcile.live_bridge import LiveSceneSnapshot, _record_from_wire

    # 1. 24 tapered vertical louvers (1.80..3.18 m) collapse to 1 cluster with datums AND empty datums,
    #    while an identical cross-section horizontal_x beam stays separate.
    louver_recs = []
    for idx in range(24):
        height = 1.80 + (1.38 * idx / 23.0)
        obj = {
            "id": f"81000000-0000-4000-8000-{idx + 1:012d}",
            "type": "Brep",
            "layer": "Default",
            "mode": "normal",
            "bbox": {"min": [idx * 0.4, 0.0, 4.0], "max": [idx * 0.4 + 0.06, 0.20, 4.0 + height]},
            "userStrings": {},
        }
        rec, _ = _record_from_wire(obj, unit_scale=1.0)
        assert rec is not None
        louver_recs.append(rec)

    horiz_rec, _ = _record_from_wire(
        {
            "id": "82000000-0000-4000-8000-000000000001",
            "type": "Brep",
            "layer": "Default",
            "mode": "normal",
            "bbox": {"min": [0.0, 5.0, 4.0], "max": [2.40, 5.06, 4.20]},
            "userStrings": {},
        },
        unit_scale=1.0,
    )
    assert horiz_rec is not None

    for datums in ({"Level 2": 4.0}, {}):
        snap = LiveSceneSnapshot(
            document_serial_number=1,
            host_generation_id="g1",
            document_name="T.3dm",
            document_path="",
            units="Meters",
            unit_scale=1.0,
            records=[*louver_recs, horiz_rec],
            revit_datums=datums,
        )
        cls_list, _, _ = cluster_intake_objects(snap)
        assert len(cls_list) == 2
        assert sorted(len(c.member_records) for c in cls_list) == [1, 24]

    # 2. Targeting locked objects emits plain locked-object warning (seam 5C)
    #    & custody mismatches return plain English message + nextAction without leaking hostGenerationId (seam 5D)
    locked_uid = "83000000-0000-4000-8000-000000000001"

    async def lock_and_mismatch_call(endpoint: str, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 9, "hostGenerationId": "gen-live-9", "units": "Meters", "name": "M.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 1,
                    "objects": [
                        {"id": locked_uid, "type": "Brep", "layer": "Revit_Ref", "mode": "locked", "layerLocked": True, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected {endpoint}")

    ctx_cls = DispatchContext(tool_name="rook_classify_and_tag", port=None, call_rhino=lock_and_mismatch_call)  # type: ignore[arg-type]
    cls_res = asyncio.run(handle_rook_classify_and_tag({"dry_run": True, "ids": [locked_uid], "project_root": str(tmp_path)}, ctx_cls))
    assert cls_res["success"] is True
    assert cls_res["data"]["skipped_locked_ids"] == [locked_uid]
    assert any("locked" in w.lower() and "unlock" in w.lower() for w in cls_res["data"]["warnings"])

    ctx_rec = DispatchContext(tool_name="rook_reconcile_changes", port=None, call_rhino=lock_and_mismatch_call)  # type: ignore[arg-type]
    ser_err = asyncio.run(handle_rook_reconcile_changes({"dry_run": True, "document_serial_number": 999, "project_root": str(tmp_path)}, ctx_rec))
    assert ser_err["success"] is False and ser_err["data"]["errorCode"] == "document_serial_mismatch"
    assert ser_err["data"]["nextAction"]

    gen_err = asyncio.run(handle_rook_reconcile_changes({"dry_run": True, "expected_host_generation_id": "gen-old-1", "project_root": str(tmp_path)}, ctx_rec))
    assert gen_err["success"] is False and gen_err["data"]["errorCode"] == "host_generation_mismatch"
    assert "hostGenerationId" not in gen_err["data"]["message"]
    assert gen_err["data"]["nextAction"]


def test_scene_graph_enrichment_preserves_block_name_and_90deg_rotated_blocks_cluster() -> None:
    from rook.reconcile.intake import cluster_intake_objects
    from rook.reconcile.live_bridge import capture_live_rhino_snapshot

    u_x = "91000000-0000-4000-8000-000000000001"
    u_y = "91000000-0000-4000-8000-000000000002"

    async def sg_block_call(endpoint: str, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 21, "hostGenerationId": "g21", "units": "Meters", "name": "B.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": u_x, "type": "InstanceReference", "blockName": "Beam_W12", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 4.0], "max": [2.0, 0.2, 4.3]}, "userStrings": {}},
                        {"id": u_y, "type": "InstanceReference", "blockName": "Beam_W12", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [5, 0, 4.0], "max": [5.2, 2.0, 4.3]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": [
                        {"id": u_x, "shapeClass": "extrusion", "metrics": {"volume": 0.12, "area": 2.08, "isVertical": False, "isHorizontal": True}},
                        {"id": u_y, "shapeClass": "extrusion", "metrics": {"volume": 0.12, "area": 2.08, "isVertical": False, "isHorizontal": True}},
                    ],
                    "edges": [],
                },
            }
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected {endpoint}")

    live = asyncio.run(capture_live_rhino_snapshot(sg_block_call, include_scene_graph=True, include_revit_datums=False))
    assert len(live.records) == 2
    assert all(r.block_name == "Beam_W12" for r in live.records)
    assert all(r.shape is not None and r.shape.volume == pytest.approx(0.12) for r in live.records)

    # Identical horizontal block rotated 90 deg in plan (horizontal_x vs horizontal_y) still forms 1 cluster
    clusters, _, _ = cluster_intake_objects(live)
    assert len(clusters) == 1
    assert len(clusters[0].member_records) == 2
    assert clusters[0].representative.block_name == "Beam_W12"


def test_wave2_live_bridge_obb_topology_and_enriched_neighbors() -> None:
    from rook.reconcile.live_bridge import (
        capture_live_rhino_snapshot,
        fetch_exact_adjacency_async,
        fetch_geometry_features_async,
    )

    u_beam = "a1000000-0000-4000-8000-000000000001"
    u_locked_slab = "a1000000-0000-4000-8000-000000000002"
    u_open = "a1000000-0000-4000-8000-000000000003"

    async def wave2_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 55, "hostGenerationId": "g55", "units": "Millimeters", "name": "W2.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 3,
                    "objects": [
                        {"id": u_beam, "type": "Extrusion", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [3000, 3000, 400]}, "userStrings": {}},
                        {"id": u_locked_slab, "type": "Brep", "layer": "_REVIT_REF_LOCKED", "mode": "locked", "layerLocked": True, "bbox": {"min": [0, 0, -300], "max": [6000, 6000, 0]}, "userStrings": {}},
                        {"id": u_open, "type": "Extrusion", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [9000, 0, 0], "max": [9300, 300, 3600]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": [
                        {
                            "id": u_beam,
                            "shapeClass": "extrusion",
                            "metrics": {"volume": 3.6e9, "floorArea": 9e6},
                            "obb": {"valid": True, "extents": [250.0, 450.0, 4000.0], "pitchDeg": 89.5, "normalPitchDeg": 0.5, "yawDeg": 35.0, "volume": 4.5e8},
                            "topology": {"valid": True, "isSolid": True, "isClosed": True, "facePlanarityKnown": True, "planarFaceRatio": 1.0, "curvedFaceRatio": 0.0},
                        },
                        {
                            "id": u_locked_slab,
                            "shapeClass": "slab",
                            "metrics": {"volume": 1.08e10, "floorArea": 3.6e7},
                            "obb": {"valid": True, "extents": [300.0, 6000.0, 6000.0], "pitchDeg": 90.0, "normalPitchDeg": 0.0, "yawDeg": 0.0, "volume": 1.08e10},
                            "topology": {"valid": True, "isSolid": True, "isClosed": True, "facePlanarityKnown": True, "planarFaceRatio": 1.0, "curvedFaceRatio": 0.0},
                        },
                        {
                            "id": u_open,
                            "shapeClass": "column",
                            "metrics": {"volume": 3.24e8, "floorArea": 9e4},
                            "obb": {"valid": True, "extents": [300.0, 300.0, 3600.0], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 3.24e8},
                            "topology": {"valid": True, "isSolid": False, "isClosed": False, "facePlanarityKnown": True, "planarFaceRatio": 1.0, "curvedFaceRatio": 0.0},
                        },
                    ],
                    "edges": [
                        {"sourceId": u_beam, "targetId": u_locked_slab, "relationship": "adjacent", "distance": 0.0},
                    ],
                },
            }
        if endpoint == "/scene/graph/geometry/features":
            assert data is not None and data["objectIds"] == [u_beam]
            return {
                "success": True,
                "data": {
                    "items": [
                        {
                            "objectId": u_beam,
                            "geometryType": "Extrusion",
                            "isSolid": True,
                            "isClosed": True,
                            "status": "ok",
                            "hasVolume": True,
                            "trueVolume": 4.5e8,
                            "hasArea": True,
                            "trueArea": 5.825e6,
                            "obbVolume": 4.5e8,
                            "fillRatio": 1.0,
                            "hasFillRatio": True,
                        }
                    ]
                },
            }
        if endpoint == "/scene/graph/adjacency/exact":
            return {
                "success": True,
                "data": {
                    "sourceCapability": "occt",
                    "edges": [{"targetId": u_locked_slab, "relationship": "adjacent_exact", "sharedArea": 25000.0}],
                    "candidates": [],
                    "capped": False,
                    "candidateCount": 1,
                },
            }
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected {method} {endpoint}")

    live = asyncio.run(capture_live_rhino_snapshot(wave2_call, include_scene_graph=True, include_revit_datums=False))
    assert live.unit_scale == pytest.approx(0.001)
    beam = next(r for r in live.records if r.rhino_object_guid == u_beam)
    open_box = next(r for r in live.records if r.rhino_object_guid == u_open)

    # When obb is valid, extents & volume scale by mm -> m and AABB metrics.volume does NOT fake ShapeMetrics.volume
    assert beam.obb_extents == pytest.approx((0.25, 0.45, 4.0))
    assert beam.obb_pitch_deg == pytest.approx(89.5)
    assert beam.obb_volume == pytest.approx(0.45)
    assert beam.shape is not None and beam.shape.volume is None
    assert beam.is_solid is True and beam.curved_face_ratio == pytest.approx(0.0)
    assert open_box.is_solid is False and open_box.is_closed is False

    # Enriched scene_neighbors carry locked & layer provenance
    beam_neighbors = live.scene_neighbors[u_beam]
    assert len(beam_neighbors) == 1
    assert beam_neighbors[0]["neighbor_id"] == u_locked_slab
    assert beam_neighbors[0]["neighbor_is_locked"] is True
    assert beam_neighbors[0]["neighbor_layer"] == "_REVIT_REF_LOCKED"
    assert beam_neighbors[0]["neighbor_shape_class"] == "slab"

    # Tier 2 mass-properties & exact adjacency convert mm^3 -> m^3 and mm^2 -> m^2 cleanly
    gf = asyncio.run(fetch_geometry_features_async(wave2_call, [u_beam], unit_scale=live.unit_scale))
    assert gf[u_beam]["true_volume_m3"] == pytest.approx(0.45)
    assert gf[u_beam]["true_area_m2"] == pytest.approx(5.825)
    assert gf[u_beam]["fill_ratio"] == pytest.approx(1.0)

    adj = asyncio.run(fetch_exact_adjacency_async(wave2_call, u_beam, unit_scale=live.unit_scale))
    assert adj is not None
    assert adj["edges"][0]["shared_area_m2"] == pytest.approx(0.025)


def test_wave2_orthogonal_clustering_contact_split_and_rhythmic_array_merge(tmp_path: Path) -> None:
    from rook.reconcile import CanonicalSnapshotRecord
    from rook.reconcile.conventions import load_project_conventions
    from rook.reconcile.intake import (
        _build_intake_state_and_questions,
        _select_connection_candidates,
        cluster_intake_objects,
    )
    from rook.reconcile.live_bridge import LiveSceneSnapshot
    from rook.reconcile.models import ShapeMetrics

    def _rec(
        idx: int,
        *,
        bmin: tuple[float, float, float],
        bmax: tuple[float, float, float],
        obb_extents: tuple[float, float, float] | None = None,
        pitch: float = 0.0,
        npitch: float = 90.0,
        yaw: float | None = None,
        is_solid: bool | None = True,
        is_closed: bool | None = True,
        curved_ratio: float = 0.0,
    ) -> CanonicalSnapshotRecord:
        gid = f"b1000000-0000-4000-8000-{idx:012d}"
        return CanonicalSnapshotRecord(
            canonical_id=gid,
            rhino_object_guid=gid,
            geometry_type="Extrusion",
            layer_path="Default",
            shape=ShapeMetrics(bbox_min=bmin, bbox_max=bmax),
            obb_extents=obb_extents,
            obb_pitch_deg=pitch,
            obb_normal_pitch_deg=npitch,
            obb_yaw_deg=yaw,
            obb_volume=(obb_extents[0] * obb_extents[1] * obb_extents[2]) if obb_extents else None,
            is_solid=is_solid,
            is_closed=is_closed,
            curved_face_ratio=curved_ratio,
        )

    u_locked = "b9000000-0000-4000-8000-000000000001"
    locked_slab = CanonicalSnapshotRecord(
        canonical_id=u_locked,
        rhino_object_guid=u_locked,
        geometry_type="Brep",
        layer_path="_REVIT_REF_LOCKED",
        shape=ShapeMetrics(bbox_min=(0, 0, -0.3), bbox_max=(10, 10, 0.0)),
        obb_extents=(0.3, 10.0, 10.0),
        obb_pitch_deg=90.0,
        obb_normal_pitch_deg=0.0,
        obb_volume=30.0,
        is_solid=True,
        is_closed=True,
        curved_face_ratio=0.0,
    )

    # G1: 35° & 125° horizontal beams have different inflated AABBs but identical OBB extents & pitch
    beam_35 = _rec(1, bmin=(0, 0, 3), bmax=(3.8, 3.2, 3.45), obb_extents=(0.25, 0.45, 5.0), pitch=90.0, npitch=0.0, yaw=35.0)
    beam_125 = _rec(2, bmin=(10, 0, 3), bmax=(13.2, 3.8, 3.45), obb_extents=(0.25, 0.45, 5.0), pitch=90.0, npitch=0.0, yaw=125.0)

    # G5 vs G1: open non-solid box vs closed solid column with same dimensions
    solid_col = _rec(3, bmin=(20, 0, 0), bmax=(20.3, 0.3, 3.6), obb_extents=(0.30, 0.30, 3.60), pitch=0.0, npitch=90.0, is_solid=True, is_closed=True)
    open_box = _rec(4, bmin=(24, 0, 0), bmax=(24.3, 0.3, 3.6), obb_extents=(0.30, 0.30, 3.60), pitch=0.0, npitch=90.0, is_solid=False, is_closed=False)

    # Curved vs planar separation
    curved_rib = _rec(5, bmin=(30, 0, 0), bmax=(30.3, 0.3, 3.6), obb_extents=(0.30, 0.30, 3.60), pitch=0.0, npitch=90.0, is_solid=True, is_closed=True, curved_ratio=0.75)

    # G4 exact contact split: flush plate vs 50mm gap decoy both have coarse neighbors to locked slab
    flush_plate = _rec(6, bmin=(1.0, 1.0, -0.2), bmax=(1.03, 1.32, 0.22), obb_extents=(0.03, 0.32, 0.42), pitch=0.0, npitch=90.0)
    decoy_plate = _rec(7, bmin=(1.05, 1.0, -0.2), bmax=(1.08, 1.32, 0.22), obb_extents=(0.03, 0.32, 0.42), pitch=0.0, npitch=90.0)

    # G3 variable-height rhythmic louvers (6 fins: 3 shorter, 3 >2.2x taller, uniform 0.55m spacing) + 1 far bay fin (+5.0m gap)
    louvers = [
        _rec(
            10 + k,
            bmin=(50.0 + k * 0.55, 0.0, 0.0),
            bmax=(50.08 + k * 0.55, 0.35, 1.2 + k * 0.6),
            obb_extents=(0.08, 0.35, 1.2 + k * 0.6),
            pitch=0.0,
            npitch=90.0,
        )
        for k in range(6)
    ]
    far_louver = _rec(
        20,
        bmin=(58.0, 0.0, 0.0),
        bmax=(58.08, 0.35, 6.8),
        obb_extents=(0.08, 0.35, 6.8),
        pitch=0.0,
        npitch=90.0,
    )

    scene_neighbors = {
        beam_35.rhino_object_guid: [
            {"neighbor_id": "b1000000-0000-4000-8000-999999999991", "relationship": "adjacent", "neighbor_is_locked": False, "neighbor_layer": "Default", "neighbor_role": "Default", "dist_m": 0.0},
            {"neighbor_id": "b1000000-0000-4000-8000-999999999992", "relationship": "adjacent", "neighbor_is_locked": False, "neighbor_layer": "Default", "neighbor_role": "Default", "dist_m": 0.0},
        ],
        flush_plate.rhino_object_guid: [{"neighbor_id": u_locked, "relationship": "adjacent", "neighbor_is_locked": True, "neighbor_layer": "_REVIT_REF_LOCKED", "neighbor_role": "", "dist_m": 0.0}],
        decoy_plate.rhino_object_guid: [{"neighbor_id": u_locked, "relationship": "near", "neighbor_is_locked": True, "neighbor_layer": "_REVIT_REF_LOCKED", "neighbor_role": "", "dist_m": 0.05}],
    }
    exact_adj = {
        flush_plate.rhino_object_guid: {"edges": [{"target_id": u_locked, "relationship": "adjacent_exact", "shared_area_m2": 0.012}]},
        decoy_plate.rhino_object_guid: {"edges": []},
    }

    live = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g1",
        document_name="W2.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=[locked_slab, beam_35, beam_125, solid_col, open_box, curved_rib, flush_plate, decoy_plate, *louvers, far_louver],
        locked_object_ids={u_locked},
        scene_neighbors=scene_neighbors,
    )
    clusters, skipped, _ = cluster_intake_objects(live, exact_adjacency_by_id=exact_adj)
    assert skipped == []

    by_rep = {c.representative.rhino_object_guid: c for c in clusters}
    member_sets = [({m.rhino_object_guid for m in c.member_records}, c) for c in clusters]

    # Rotated beams clustered together
    assert any({beam_35.rhino_object_guid, beam_125.rhino_object_guid} == ms for ms, _ in member_sets)
    # Open box isolated from solid column, and solid column isolated from curved rib
    assert any({solid_col.rhino_object_guid} == ms for ms, _ in member_sets)
    assert any({open_box.rhino_object_guid} == ms for ms, _ in member_sets)
    assert any({curved_rib.rhino_object_guid} == ms for ms, _ in member_sets)
    # Exact contact split flush plate ("touch", touches_locked_revit=True) from decoy ("decoy", touches_locked_revit=False)
    flush_cls = next(c for ms, c in member_sets if flush_plate.rhino_object_guid in ms)
    decoy_cls = next(c for ms, c in member_sets if decoy_plate.rhino_object_guid in ms)
    assert flush_cls.cluster_id != decoy_cls.cluster_id
    assert flush_cls.exact_contact is not None and flush_cls.exact_contact["status"] == "touch" and flush_cls.exact_contact["touches_locked_revit"] is True
    assert decoy_cls.exact_contact is not None and decoy_cls.exact_contact["status"] == "decoy" and decoy_cls.exact_contact["touches_locked_revit"] is False

    # Variable-height louvers merged into 1 rhythmic cluster while far bay fin > 1.6*s_med stayed separate
    louver_guids = {l.rhino_object_guid for l in louvers}
    louver_cls = next(c for ms, c in member_sets if ms == louver_guids)
    assert louver_cls.array_pattern is not None and louver_cls.array_pattern["member_count"] == 6
    assert louver_cls.z_band_datum == "z0"
    assert any({far_louver.rhino_object_guid} == ms for ms, _ in member_sets)

    # Open box DecisionState never fakes fill_ratio=1.0 from AABB; beam state exposes obb_yaw_deg
    tax = load_project_conventions(project_root=str(tmp_path))
    open_cls = by_rep[open_box.rhino_object_guid]
    d_open, _ = _build_intake_state_and_questions(open_cls, live, tax, render_images=False)
    assert d_open.state["fill_ratio"] is None
    assert d_open.state["is_solid"] is False
    beam_cls = by_rep[beam_35.rhino_object_guid]
    d_beam, _ = _build_intake_state_and_questions(beam_cls, live, tax, render_images=False)
    assert d_beam.state["obb_yaw_deg"] == pytest.approx(35.0)

    # Mesh/SubD touching a locked object with unsupported_geometry falls back to coarse_touch (never "decoy")
    subd_touch = CanonicalSnapshotRecord(
        canonical_id="b2000000-0000-4000-8000-000000000001",
        rhino_object_guid="b2000000-0000-4000-8000-000000000001",
        geometry_type="SubD",
        layer_path="Default",
        shape=ShapeMetrics(bbox_min=(0.5, 0.5, 0.0), bbox_max=(1.0, 1.0, 0.4)),
        obb_extents=(0.4, 0.5, 0.5),
        obb_pitch_deg=90.0,
        obb_normal_pitch_deg=0.0,
        obb_volume=0.1,
        is_solid=True,
        is_closed=True,
    )
    live_subd = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g1",
        document_name="S.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=[locked_slab, subd_touch],
        locked_object_ids={u_locked},
        scene_neighbors={
            subd_touch.rhino_object_guid: [{"neighbor_id": u_locked, "relationship": "adjacent", "neighbor_is_locked": True, "neighbor_layer": "_REVIT_REF_LOCKED", "neighbor_role": "", "dist_m": 0.0}]
        },
    )
    assert _select_connection_candidates([subd_touch], live_subd, max_probe=64) == []
    subd_clusters, _, _ = cluster_intake_objects(
        live_subd,
        exact_adjacency_by_id={subd_touch.rhino_object_guid: {"source_capability": "unsupported_geometry", "edges": []}},
    )
    assert len(subd_clusters) == 1
    assert subd_clusters[0].exact_contact is not None
    assert subd_clusters[0].exact_contact["status"] == "coarse_touch"
    assert subd_clusters[0].exact_contact["touches_locked_revit"] is True

    # _merge_rhythmic_arrays preserves z_band_datum=None when all merged clusters have None
    from rook.reconcile.intake import IntakeCluster, _merge_rhythmic_arrays
    none_clusters = [
        IntakeCluster(
            cluster_id=f"cls_none_{k}",
            representative=louvers[k],
            member_records=(louvers[k],),
            neighbor_roles=(),
            z_band_datum=None,
        )
        for k in range(3)
    ]
    merged_none = _merge_rhythmic_arrays(none_clusters, live, exact_adj, {r.rhino_object_guid: r for r in live.records})
    assert len(merged_none) == 1
    assert merged_none[0].z_band_datum is None

    # Connection candidate priority places compact plates ahead of large objects even if > 64 objects have neighbors
    extra_cols = [_rec(100 + k, bmin=(80 + k, 0, 0), bmax=(80.4 + k, 0.4, 3.6), obb_extents=(0.4, 0.4, 3.6)) for k in range(70)]
    extra_neigh = {
        c.rhino_object_guid: [{"neighbor_id": u_locked, "relationship": "adjacent", "neighbor_is_locked": True, "dist_m": 0.0}]
        for c in extra_cols
    }
    live_big = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g1",
        document_name="B.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=[locked_slab, *extra_cols, flush_plate, decoy_plate],
        locked_object_ids={u_locked},
        scene_neighbors={**extra_neigh, **scene_neighbors},
    )
    selected = _select_connection_candidates([*extra_cols, flush_plate, decoy_plate], live_big, max_probe=64)
    # Wave 5B: non-compact columns (3.6m) are skipped; only compact plates (<= 1.0m) are probed.
    assert set(selected) == {flush_plate.rhino_object_guid, decoy_plate.rhino_object_guid}

    # Verify budget_ms forwarding & clamping in fetch_exact_adjacency_async
    from rook.reconcile.live_bridge import fetch_exact_adjacency_async

    seen_adj_payloads: list[dict[str, Any]] = []

    async def _mock_adj_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        assert endpoint == "/scene/graph/adjacency/exact" and method == "POST"
        seen_adj_payloads.append(dict(data or {}))
        return {"success": True, "data": {"edges": [], "sourceCapability": "exact_brep"}}

    asyncio.run(fetch_exact_adjacency_async(_mock_adj_rhino, flush_plate.rhino_object_guid, max_candidates=16, budget_ms=250))
    asyncio.run(fetch_exact_adjacency_async(_mock_adj_rhino, flush_plate.rhino_object_guid, max_candidates=16, budget_ms=1))
    asyncio.run(fetch_exact_adjacency_async(_mock_adj_rhino, flush_plate.rhino_object_guid, max_candidates=16, budget_ms=99999))
    asyncio.run(fetch_exact_adjacency_async(_mock_adj_rhino, flush_plate.rhino_object_guid, max_candidates=16, budget_ms=None))
    assert seen_adj_payloads[0]["maxCandidates"] == 16 and seen_adj_payloads[0]["budgetMs"] == 250
    assert seen_adj_payloads[1]["budgetMs"] == 10
    assert seen_adj_payloads[2]["budgetMs"] == 30000
    assert "budgetMs" not in seen_adj_payloads[3]

    # Wave 5B Astra #1: partial_exact_brep or capped=True with empty edges must NOT infer "decoy"
    from rook.reconcile.intake import _member_contact_signature

    sig_partial, _ = _member_contact_signature(
        decoy_plate,
        live_big,
        {decoy_plate.rhino_object_guid: {"source_capability": "partial_exact_brep", "capped": False, "edges": []}},
    )
    sig_capped, _ = _member_contact_signature(
        decoy_plate,
        live_big,
        {decoy_plate.rhino_object_guid: {"source_capability": "exact_brep", "capped": True, "edges": []}},
    )
    sig_complete, _ = _member_contact_signature(
        decoy_plate,
        live_big,
        {decoy_plate.rhino_object_guid: {"source_capability": "exact_brep", "capped": False, "edges": []}},
    )
    sig_partial_touch, _ = _member_contact_signature(
        decoy_plate,
        live_big,
        {
            decoy_plate.rhino_object_guid: {
                "source_capability": "partial_exact_brep",
                "capped": True,
                "edges": [{"target_id": u_locked, "shared_area_m2": 0.05}],
            }
        },
    )
    assert sig_partial != "decoy"
    assert sig_capped != "decoy"
    assert sig_complete == "decoy"
    assert sig_partial_touch == "touch"


def test_wave2_scene_graph_geometry_features_schema_and_dispatch(monkeypatch: pytest.MonkeyPatch) -> None:
    from unittest.mock import AsyncMock, patch
    from rook import server, targeting
    from rook.schemas.scene import SCENE_TOOLS

    monkeypatch.setattr(
        targeting,
        "discover_instances",
        lambda: [{"host": "127.0.0.1", "port": 9950, "processId": 7101, "pluginType": "native"}],
    )

    sg_tool = next(t for t in SCENE_TOOLS if t.name == "scene_graph")
    props = sg_tool.inputSchema["properties"]
    assert set(props["action"]["enum"]) == {"graph", "geometry_features"}
    assert "object_ids" in props and "max_objects" in props

    async def _run() -> None:
        with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
            mock.return_value = {"success": True, "data": {"items": []}}
            await server.call_tool(
                "scene_graph",
                {"action": "geometry_features", "object_ids": ["11111111-1111-4111-8111-111111111111"], "max_objects": 12},
            )
            args, _ = mock.call_args
            assert args[0] == "/scene/graph/geometry/features"
            assert args[1] == "POST"
            assert args[2] == {"objectIds": ["11111111-1111-4111-8111-111111111111"], "maxObjects": 12}

            await server.call_tool("scene_graph", {"depth": "full"})
            args2, _ = mock.call_args
            assert args2[0] == "/scene/graph"
            assert args2[1] == "GET"
            assert args2[2] == {"depth": "full"}

    asyncio.run(_run())


def test_wave5a_revit_block_parsing_family_clustering_arrays_and_noise_prefilter(tmp_path: Path) -> None:
    from rook.decisions import DecisionAnswer, DecisionBatchResult
    from rook.decisions.calibration import get_calibration_profile
    from rook.reconcile.intake import (
        _block_cluster_key,
        cluster_intake_objects,
        parse_revit_block_name,
        partition_deterministic_noise,
        run_classify_and_tag,
    )
    from rook.reconcile.live_bridge import LiveSceneSnapshot
    from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics

    # 1. Conservative parser table test (including real Nordic names)
    p1 = parse_revit_block_name("Rectangular Mullion - 50 x 150 mm-3634960-TEMP_ROOK_SOAK_SLICE")
    assert p1 is not None
    assert (p1.family, p1.type_name, p1.element_id, p1.family_key) == (
        "Rectangular Mullion",
        "50 x 150 mm",
        "3634960",
        "Rectangular Mullion - 50 x 150 mm",
    )
    p2 = parse_revit_block_name("LEX Exit Sign - EURO - Ceiling Mounted - OPA-2-3646818-TEMP_ROOK_SOAK_SLICE")
    assert p2 is not None and p2.element_id == "3646818" and p2.family == "LEX Exit Sign"
    p3 = parse_revit_block_name("Puu-alumiini-ikkuna A - IKK-1_16x25-2505759")
    assert p3 is not None and p3.element_id == "2505759" and p3.view_name is None
    assert parse_revit_block_name("CW_Mullion_Bay") is None
    assert parse_revit_block_name("123456-789012") is None
    assert parse_revit_block_name("Beam - W12-12345-Level 1 - Plan") is None  # '-' in view name -> conservative None
    # Pure-digit trailing segment MUST fall through to no-view pattern (not misparse 20240 as ElementId)
    p_code = parse_revit_block_name("Door - 20240-3646818")
    assert p_code is not None
    assert (p_code.family, p_code.type_name, p_code.element_id, p_code.view_name, p_code.family_key) == (
        "Door",
        "20240",
        "3646818",
        None,
        "Door - 20240",
    )

    # 2. Revit family+type collapses distinct ElementIds with matching OBB, keeps distinct lengths separate
    m1 = "81000000-0000-4000-8000-000000000001"
    m2 = "81000000-0000-4000-8000-000000000002"
    m3 = "81000000-0000-4000-8000-000000000003"
    sb1 = "82000000-0000-4000-8000-000000000001"
    ann1 = "82000000-0000-4000-8000-000000000002"
    cv1 = "82000000-0000-4000-8000-000000000003"

    def _blk(uid: str, bname: str, bbox_max: tuple[float, float, float], pitch: float = 0.0, obb_ext=(0.05, 0.15, 3.0)):
        return CanonicalSnapshotRecord(
            canonical_id=uid,
            rhino_object_guid=uid,
            geometry_type="InstanceReference",
            layer_path="A3USLASI",
            shape=ShapeMetrics((0.0, 0.0, 0.0), bbox_max),
            block_name=bname,
            obb_extents=obb_ext,
            obb_pitch_deg=pitch,
            obb_normal_pitch_deg=90.0 - pitch,
        )

    r1 = _blk(m1, "Rectangular Mullion - 50 x 150 mm-3634960-VIEW", (0.05, 0.15, 3.0))
    r2 = _blk(m2, "Rectangular Mullion - 50 x 150 mm-3634961-VIEW", (0.05, 0.15, 3.2), obb_ext=(0.05, 0.15, 3.2))
    r3 = _blk(m3, "Rectangular Mullion - 50 x 150 mm-3634962-VIEW", (0.8, 0.15, 0.05), pitch=90.0, obb_ext=(0.05, 0.15, 0.8))
    assert _block_cluster_key(r1) == _block_cluster_key(r2) == ("revit_family", "Rectangular Mullion - 50 x 150 mm")

    live = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g1",
        document_name="N.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=[r1, r2, r3],
    )
    clusters, _, _ = cluster_intake_objects(live)
    assert len(clusters) == 2
    assert sorted(len(c.member_records) for c in clusters) == [1, 2]
    # Raw block_name preserved untouched
    assert {m.block_name for c in clusters for m in c.member_records} == {r1.block_name, r2.block_name, r3.block_name}

    # 3. Deterministic noise pre-filter handles nested helper layers + annotation types, skips generic curves
    noise_recs = [
        CanonicalSnapshotRecord(sb1, sb1, "Curve", "Revit::Section Boxes", ShapeMetrics((0, 0, 0), (1, 1, 1))),
        CanonicalSnapshotRecord(ann1, ann1, "Annotation", "A3USLASI", ShapeMetrics((0, 0, 0), (0.5, 0.5, 0.0))),
        CanonicalSnapshotRecord(cv1, cv1, "Curve", "A3USLASI", ShapeMetrics((0, 0, 0), (2, 0, 0))),
    ]
    kept, noise_clusters = partition_deterministic_noise(noise_recs)
    assert [r.rhino_object_guid for r in kept] == [cv1]
    assert len(noise_clusters) == 2
    assert all(nc["reason"] == "deterministic_non_3d_noise" for nc in noise_clusters)

    # 4. Early return when layer filter matches ONLY Section Boxes MUST still emit unclassified noise
    sb_locked = "82000000-0000-4000-8000-000000000099"

    async def only_noise_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 5, "hostGenerationId": "g5", "units": "Meters", "name": "N.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": sb1, "type": "Curve", "layer": "Section Boxes", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}},
                        {"id": sb_locked, "type": "Curve", "layer": "Section Boxes", "mode": "locked", "layerLocked": True, "bbox": {"min": [2, 0, 0], "max": [3, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected {endpoint}")

    early = asyncio.run(run_classify_and_tag(only_noise_rhino, {"dry_run": True, "ids": [sb1, sb_locked]}))["data"]
    assert early["cluster_count"] == 0
    assert early["deterministic_noise_cluster_count"] == 1
    assert early["deterministic_noise_object_count"] == 1
    assert early["skipped_locked_ids"] == [sb_locked]
    assert len(early["unclassified"]) == 1
    assert early["unclassified"][0]["object_ids"] == [sb1]
    assert early["unclassified"][0]["reason"] == "deterministic_non_3d_noise"

    # 5. Live run_classify_and_tag surfaces advisory revit_element_ids, never stamps onto UserStrings, and populates Stage 1 block flags
    written_us: list[dict[str, Any]] = []
    seen_s1_state: list[dict[str, Any]] = []
    seen_s1_true_crit: list[str] = []

    async def mixed_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 6, "hostGenerationId": "g6", "units": "Meters", "name": "N.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 3,
                    "objects": [
                        {"id": m1, "type": "InstanceReference", "blockName": r1.block_name, "layer": "A3USLASI", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [0.05, 0.15, 3.0]}, "userStrings": {}},
                        {"id": m2, "type": "InstanceReference", "blockName": r2.block_name, "layer": "A3USLASI", "mode": "normal", "layerLocked": False, "bbox": {"min": [1, 0, 0], "max": [1.05, 0.15, 3.2]}, "userStrings": {}},
                        {"id": sb1, "type": "Curve", "layer": "Section Boxes", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": [
                        {"id": m1, "obb": {"valid": True, "extents": [0.05, 0.15, 3.0], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 0.0225}},
                        {"id": m2, "obb": {"valid": True, "extents": [0.05, 0.15, 3.2], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 0.024}},
                    ],
                    "edges": [],
                },
            }
        if endpoint == "/scene/graph/geometry/features":
            return {"success": False, "data": {"errorCode": "unsupported"}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/usertext/object-set-batch":
            written_us.append(dict(data or {}))
            return {
                "success": True,
                "data": {"updatedCount": 2, "updatedIds": [m1, m2], "skippedLockedIds": []},
            }
        raise AssertionError(f"Unexpected {endpoint}")

    class _JevStub:
        provider_id = "typesafe_jev"
        model_id = "jev-latest"
        calibrated = True
        max_concurrency = 8
        calibration_profile = get_calibration_profile("typesafe_jev")

        def evaluate_many(self, items, *, max_concurrency=None):
            out = []
            for st, qs in items:
                q_ids = [q.id for q in qs]
                if q_ids == ["is_architectural_element"]:
                    seen_s1_state.append(dict(st.state))
                    seen_s1_true_crit.append(qs[0].true_criteria or "")
                    # TypeSafe intake_tau_auto=0.85 -> p_yes=0.90 MUST pass as confident_yes!
                    out.append(
                        DecisionBatchResult(
                            answers={
                                "is_architectural_element": DecisionAnswer("is_architectural_element", "noul", True, 0.90, 0.80, distribution={"true": 0.90, "false": 0.10}, calibrated=True, provider_id="typesafe_jev"),
                            },
                            provider_id="typesafe_jev",
                            model_id="jev-latest",
                            calibrated=True,
                        )
                    )
                elif q_ids == ["role"]:
                    out.append(
                        DecisionBatchResult(
                            answers={
                                "role": DecisionAnswer("role", "choice", "CurtainMullion", 0.95, 0.90, distribution={"CurtainMullion": 0.95, "UNCLASSIFIED": 0.05}, calibrated=True, provider_id="typesafe_jev"),
                            },
                            provider_id="typesafe_jev",
                            model_id="jev-latest",
                            calibrated=True,
                        )
                    )
                else:
                    ans_map = {
                        q.id: DecisionAnswer(q.id, "choice", q.options[0], 0.95, 0.90, distribution={q.options[0]: 0.95, "UNCLASSIFIED": 0.05}, calibrated=True, provider_id="typesafe_jev")
                        for q in qs
                    }
                    out.append(DecisionBatchResult(answers=ans_map, provider_id="typesafe_jev", model_id="jev-latest", calibrated=True))
            return out

        def close(self):
            pass

    conv_dir = tmp_path / ".rook"
    conv_dir.mkdir()
    (conv_dir / "conventions.yaml").write_text(
        """schema_version: 1
name: "W5A"
taxonomy:
  subsystems:
    Enclosure: "Curtain wall"
  roles:
    CurtainMullion: "Mullion"
  categories:
    CurtainPanels: "Panels"
  material_intents:
    Aluminum: "Aluminum"
  role_defaults:
    CurtainMullion:
      category: CurtainPanels
      material_intent: Aluminum
""",
        encoding="utf-8",
    )
    res_w5 = asyncio.run(
        run_classify_and_tag(mixed_rhino, {"dry_run": False, "project_root": str(tmp_path)}, provider=_JevStub())
    )["data"]
    assert res_w5["cluster_count"] == 1 and res_w5["object_count"] == 2
    assert res_w5["deterministic_noise_cluster_count"] == 1 and res_w5["deterministic_noise_object_count"] == 1
    assert len(res_w5["auto_tagged"]) == 1
    assert res_w5["auto_tagged"][0]["revit_element_ids"] == ["3634960", "3634961"]
    assert res_w5["auto_tagged"][0]["revit_element_id_count"] == 2
    assert seen_s1_state[0]["is_block_instance"] is True
    assert seen_s1_state[0]["block_family"] == "Rectangular Mullion"
    assert "NORMAL for blocks" in seen_s1_true_crit[0]
    # Hard invariant: NEVER stamp revit_element_id onto Rhino UserStrings!
    assert len(written_us) == 1
    for batch in written_us:
        for item in batch.get("items") or []:
            assert not any("revit" in k.lower() for k in (item.get("userStrings") or {}))

    # Verify rhythmic array merging across distinct Revit ElementIds of matching family_key
    from rook.reconcile.intake import IntakeCluster, _merge_rhythmic_arrays

    arr_recs = [
        _blk(
            f"83000000-0000-4000-8000-00000000000{i}",
            f"Rectangular Mullion - 50 x 150 mm-363497{i}-VIEW",
            (i * 1.5 + 0.05, 0.15, 3.0 if i < 2 else 5.0),
            obb_ext=(0.05, 0.15, 3.0 if i < 2 else 5.0),
        )
        for i in range(3)
    ]
    arr_recs = [
        CanonicalSnapshotRecord(
            canonical_id=r.rhino_object_guid,
            rhino_object_guid=r.rhino_object_guid,
            geometry_type=r.geometry_type,
            layer_path=r.layer_path,
            shape=ShapeMetrics((i * 1.5, 0.0, -(1.5 if i < 2 else 2.5)), (i * 1.5 + 0.05, 0.15, (1.5 if i < 2 else 2.5))),
            block_name=r.block_name,
            obb_extents=r.obb_extents,
            obb_pitch_deg=0.0,
            obb_normal_pitch_deg=90.0,
        )
        for i, r in enumerate(arr_recs)
    ]
    live_arr = LiveSceneSnapshot(1, "g1", "N.3dm", "", "Meters", 1.0, records=arr_recs)
    merged = _merge_rhythmic_arrays(
        [
            IntakeCluster("c_a", arr_recs[0], (arr_recs[0], arr_recs[1]), (), None),
            IntakeCluster("c_b", arr_recs[2], (arr_recs[2],), (), None),
        ],
        live_arr,
        None,
        {r.rhino_object_guid: r for r in arr_recs},
    )
    assert len(merged) == 1 and len(merged[0].member_records) == 3
    assert merged[0].array_pattern is not None


def test_wave6a_layer_hints_parsing_fallback_and_precedence(tmp_path: Path) -> None:
    from rook.reconcile.conventions import _minimal_yaml_fallback, _normalize_layer_hints, load_project_conventions

    conv_dir = tmp_path / ".rook"
    conv_dir.mkdir()
    yaml_text = '''schema_version: 1
name: "Studio Test"
taxonomy:
  roles:
    Column: "Vertical post"
    Wall: "Vertical wall"
    Glazing: "Glass panel"
    UNCLASSIFIED: "Unclassified"
  subsystems:
    Structure: "Primary structure"
    Enclosure: "Envelope"
    UNCLASSIFIED: "Unclassified"
  layer_hints:
    "01-ARCH::A-WALL":
      meaning: "Scoped exterior wall #1"
      role_hint: Wall
      subsystem_hint: Enclosure
    "A-WALL": "Generic wall layer"
    "a-wall": "Duplicate case-folded key ignored"
    "*-GLAZ*":
      meaning: "Glazing layer\\nwith newline"
      role_hint: Glazing
      subsystem_hint: UnknownSubsystem
    "*-GLAZ-SPEC*":
      meaning: "Specific glazing layer"
      role_hint: Glazing
    "A-COL[0-9]":
      meaning: "Bracketed column code"
      role_hint: Column
    "A-BAD-SCALAR":
      meaning: 12345
    "A-BAD-ROLE":
      meaning: "Bad role dropped but meaning kept"
      role_hint: NotARole
'''
    (conv_dir / "conventions.yaml").write_text(yaml_text, encoding="utf-8")

    tax = load_project_conventions(project_root=str(tmp_path))
    # Precedence: exact full path > exact leaf > longest-literal glob
    assert tax.resolve_layer_hint("01-ARCH::A-WALL") == {
        "meaning": "Scoped exterior wall #1",
        "role_hint": "Wall",
        "subsystem_hint": "Enclosure",
    }
    assert tax.resolve_layer_hint("02-OTHER::a-wall") == {"meaning": "Generic wall layer"}
    assert tax.resolve_layer_hint("01-ARCH::CURT-GLAZ-SPEC-01") == {
        "meaning": "Specific glazing layer",
        "role_hint": "Glazing",
    }
    assert tax.resolve_layer_hint("01-ARCH::CURT-GLAZ-01") == {
        "meaning": "Glazing layer with newline",
        "role_hint": "Glazing",
    }
    assert tax.resolve_layer_hint("A-COL3") == {
        "meaning": "Bracketed column code",
        "role_hint": "Column",
    }
    assert tax.resolve_layer_hint("A-BAD-ROLE") == {"meaning": "Bad role dropped but meaning kept"}
    assert tax.resolve_layer_hint("A-BAD-SCALAR") is None
    assert tax.resolve_layer_hint("UNMATCHED-LAYER") is None

    # Returned dict must be a copy (mutation-safe)
    h = tax.resolve_layer_hint("A-WALL")
    assert h is not None
    h["meaning"] = "MUTATED"
    assert tax.resolve_layer_hint("A-WALL")["meaning"] == "Generic wall layer"  # type: ignore[index]

    # Warnings emitted for duplicate key, bad subsystem, non-string meaning, bad role
    warn_blob = "\n".join(tax.warnings)
    assert "duplicate case-folded" in warn_blob
    assert "UnknownSubsystem" in warn_blob
    assert "non-empty string" in warn_blob
    assert "NotARole" in warn_blob

    # Stdlib fallback parity for quoted/unquoted Rhino `::` keys, `#` inside tokens, and `\n` escapes
    fb_doc, _fb_warns = _minimal_yaml_fallback(
        yaml_text + '    02-OTHER::A-DOOR: Door#1\n'
    )
    fb_hints = fb_doc["taxonomy"]["layer_hints"]
    assert fb_hints["01-ARCH::A-WALL"]["meaning"] == "Scoped exterior wall #1"
    assert fb_hints["01-ARCH::A-WALL"]["role_hint"] == "Wall"
    assert fb_hints["A-WALL"] == "Generic wall layer"
    assert fb_hints["*-GLAZ*"]["meaning"] == "Glazing layer\nwith newline"
    assert fb_hints["*-GLAZ*"]["role_hint"] == "Glazing"
    assert fb_hints["02-OTHER::A-DOOR"] == "Door#1"

    # Cap enforcement (> 256 entries)
    big_map = {f"L{i:03d}": f"Layer {i}" for i in range(270)}
    capped, cap_warns = _normalize_layer_hints(big_map, tax.roles, tax.subsystems)
    assert len(capped) == 256
    assert any("exceeded cap" in w for w in cap_warns)






