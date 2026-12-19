"""Offline unit tests for Wave 6B Seam 3 (`idefTruncated` propagation)."""

from __future__ import annotations

import asyncio
import json
from pathlib import Path
from typing import Any, Mapping

from rook.reconcile.baseline import load_local_snapshot, save_local_snapshot
from rook.reconcile.intake import run_classify_and_tag
from rook.reconcile.live_bridge import capture_live_rhino_snapshot
from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics


def _make_mock_rhino(objects: list[dict[str, Any]], sg_nodes: list[dict[str, Any]]):
    async def _call(path: str, method: str = "GET", data: Mapping[str, Any] | None = None):
        if path == "/document":
            return {
                "success": True,
                "data": {
                    "documentSerialNumber": 42,
                    "hostGenerationId": "gen-wave6b",
                    "units": "Meters",
                    "name": "wave6b_test.3dm",
                    "path": "",
                },
            }
        if path == "/objects":
            return {
                "success": True,
                "data": {
                    "objects": objects,
                    "totalCount": len(objects),
                    "total": len(objects),
                },
            }
        if path == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": sg_nodes,
                    "edges": [],
                },
            }
        if path == "/scene/features":
            return {"success": True, "data": {"features": []}}
        if path == "/bim/datums":
            return {"success": False, "error": "unavailable"}
        return {"success": True, "data": {}}

    return _call


def _wire_obj(guid: str, obj_type: str = "InstanceReference", layer: str = "Default") -> dict[str, Any]:
    return {
        "id": guid,
        "type": obj_type,
        "layer": layer,
        "isLocked": False,
        "isLayerLocked": False,
        "bbox": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 2.0]},
        "userStrings": {},
        "blockName": "NestedBlock - Type-12345" if obj_type == "InstanceReference" else "",
    }


def test_live_bridge_clears_topology_on_truncated_idef_and_handles_valid_false():
    g_trunc = "00000000-0000-0000-0000-000000000001"
    g_invalid_trunc = "00000000-0000-0000-0000-000000000002"
    g_clean = "00000000-0000-0000-0000-000000000003"

    objects = [
        _wire_obj(g_trunc, "InstanceReference"),
        _wire_obj(g_invalid_trunc, "InstanceReference"),
        _wire_obj(g_clean, "Brep"),
    ]
    sg_nodes = [
        {
            "id": g_trunc,
            "obb": {
                "valid": True,
                "extents": [1.0, 1.0, 2.0],
                "pitchDeg": 0.0,
                "normalPitchDeg": 0.0,
                "yawDeg": 0.0,
                "volume": 2.0,
                "idefTruncated": True,
            },
            "topology": {
                "valid": True,
                "isSolid": True,
                "isClosed": True,
                "facePlanarityKnown": True,
                "planarFaceRatio": 0.8,
                "curvedFaceRatio": 0.2,
                "idefTruncated": True,
            },
        },
        {
            "id": g_invalid_trunc,
            "obb": {"valid": False, "idefTruncated": True},
            "topology": {"valid": False, "isSolid": False, "idefTruncated": True},
        },
        {
            "id": g_clean,
            "obb": {
                "valid": True,
                "extents": [1.0, 1.0, 2.0],
                "volume": 2.0,
                "idefTruncated": False,
            },
            "topology": {
                "valid": True,
                "isSolid": True,
                "isClosed": True,
                "facePlanarityKnown": True,
                "planarFaceRatio": 1.0,
                "curvedFaceRatio": 0.0,
                "idefTruncated": False,
            },
        },
    ]

    snap = asyncio.run(capture_live_rhino_snapshot(_make_mock_rhino(objects, sg_nodes)))
    by_id = {r.rhino_object_guid: r for r in snap.records}

    r_trunc = by_id[g_trunc]
    assert r_trunc.obb_idef_truncated is True
    assert r_trunc.topo_idef_truncated is True
    # Sampled OBB remains intact, while unreliable topology fields are cleared to None.
    assert r_trunc.obb_extents == (1.0, 1.0, 2.0)
    assert r_trunc.is_solid is None
    assert r_trunc.is_closed is None
    assert r_trunc.planar_face_ratio is None
    assert r_trunc.curved_face_ratio is None
    assert snap.scene_node_meta[g_trunc]["topology"] is None

    r_inv = by_id[g_invalid_trunc]
    assert r_inv.obb_idef_truncated is True
    assert r_inv.topo_idef_truncated is True
    assert r_inv.is_solid is None
    assert r_inv.is_closed is None
    assert snap.scene_node_meta[g_invalid_trunc]["topology"] is None

    r_clean = by_id[g_clean]
    assert r_clean.obb_idef_truncated is False
    assert r_clean.topo_idef_truncated is False
    assert r_clean.is_solid is True
    assert r_clean.is_closed is True
    assert r_clean.planar_face_ratio == 1.0
    assert r_clean.curved_face_ratio == 0.0
    assert snap.scene_node_meta[g_clean]["topology"] is not None


def test_baseline_roundtrip_and_forged_topology_clearing(tmp_path: Path):
    snap_path = tmp_path / "last_reconcile_snapshot.json"
    g_trunc = "00000000-0000-0000-0000-000000000011"
    g_clean = "00000000-0000-0000-0000-000000000012"
    sh = ShapeMetrics(bbox_min=(0.0, 0.0, 0.0), bbox_max=(1.0, 1.0, 2.0), area=10.0, volume=2.0)

    save_local_snapshot(
        snap_path,
        [
            CanonicalSnapshotRecord(
                canonical_id=g_trunc,
                rhino_object_guid=g_trunc,
                geometry_type="InstanceReference",
                shape=sh,
                obb_idef_truncated=True,
                topo_idef_truncated=True,
                is_solid=None,
                is_closed=None,
            ),
            CanonicalSnapshotRecord(
                canonical_id=g_clean,
                rhino_object_guid=g_clean,
                geometry_type="Brep",
                shape=sh,
                is_solid=True,
                is_closed=True,
                obb_idef_truncated=False,
                topo_idef_truncated=False,
            ),
        ],
        epoch=1,
        document_serial=42,
    )

    raw = json.loads(snap_path.read_text(encoding="utf-8"))
    raw_by_id = {r["canonicalId"]: r for r in raw["records"]}
    assert raw_by_id[g_trunc]["obbIdefTruncated"] is True
    assert raw_by_id[g_trunc]["topoIdefTruncated"] is True
    assert "obbIdefTruncated" not in raw_by_id[g_clean]
    assert "topoIdefTruncated" not in raw_by_id[g_clean]

    # Forge unreliable topology booleans/ratios onto truncated record and confirm reload clears them.
    raw_by_id[g_trunc]["isSolid"] = True
    raw_by_id[g_trunc]["isClosed"] = True
    raw_by_id[g_trunc]["planarFaceRatio"] = 0.75
    raw_by_id[g_trunc]["curvedFaceRatio"] = 0.25
    snap_path.write_text(json.dumps(raw), encoding="utf-8")

    reloaded, _meta = load_local_snapshot(snap_path)
    by_id = {r.canonical_id: r for r in reloaded}

    rt = by_id[g_trunc]
    assert rt.obb_idef_truncated is True
    assert rt.topo_idef_truncated is True
    assert rt.is_solid is None
    assert rt.is_closed is None
    assert rt.planar_face_ratio is None
    assert rt.curved_face_ratio is None

    rc = by_id[g_clean]
    assert rc.obb_idef_truncated is False
    assert rc.topo_idef_truncated is False
    assert rc.is_solid is True
    assert rc.is_closed is True


def test_intake_reports_idef_truncated_counts_and_warning_full_and_early_return():
    g_trunc = "00000000-0000-0000-0000-000000000021"
    g_clean = "00000000-0000-0000-0000-000000000022"
    objects = [
        _wire_obj(g_trunc, "InstanceReference"),
        _wire_obj(g_clean, "Brep"),
    ]
    sg_nodes = [
        {
            "id": g_trunc,
            "obb": {"valid": True, "extents": [1.0, 1.0, 2.0], "volume": 2.0, "idefTruncated": True},
            "topology": {"valid": True, "isSolid": True, "isClosed": True, "idefTruncated": True},
        },
        {
            "id": g_clean,
            "obb": {"valid": True, "extents": [1.0, 1.0, 2.0], "volume": 2.0, "idefTruncated": False},
            "topology": {"valid": True, "isSolid": True, "isClosed": True, "idefTruncated": False},
        },
    ]

    # Full return (clusters present, unconfigured provider)
    res_full = asyncio.run(
        run_classify_and_tag(
            _make_mock_rhino(objects, sg_nodes),
            {"dry_run": True, "use_decision_provider": False},
        )
    )
    assert res_full["success"] is True
    d_full = res_full["data"]
    assert d_full["idef_truncated_obb_count"] == 1
    assert d_full["idef_truncated_topology_count"] == 1
    assert any("Instance-definition traversal hit cap" in w for w in d_full["warnings"])

    # Early return (no clusters match layer_filter)
    res_early = asyncio.run(
        run_classify_and_tag(
            _make_mock_rhino(objects, sg_nodes),
            {"dry_run": True, "layer": "NonExistentLayer", "use_decision_provider": False},
        )
    )
    assert res_early["success"] is True
    d_early = res_early["data"]
    assert d_early["cluster_count"] == 0
    assert d_early["idef_truncated_obb_count"] == 1
    assert d_early["idef_truncated_topology_count"] == 1
    assert any("Instance-definition traversal hit cap" in w for w in d_early["warnings"])


def test_asymmetric_obb_only_truncation_preserves_topology_and_accurate_warning():
    g_obb = "00000000-0000-0000-0000-000000000031"
    objects = [_wire_obj(g_obb, "InstanceReference")]
    sg_nodes = [
        {
            "id": g_obb,
            "obb": {"valid": True, "extents": [1.0, 1.0, 2.0], "volume": 2.0, "idefTruncated": True},
            "topology": {
                "valid": True,
                "isSolid": True,
                "isClosed": True,
                "facePlanarityKnown": True,
                "planarFaceRatio": 1.0,
                "curvedFaceRatio": 0.0,
                "idefTruncated": False,
            },
        }
    ]
    snap = asyncio.run(capture_live_rhino_snapshot(_make_mock_rhino(objects, sg_nodes)))
    rec = snap.records[0]
    assert rec.obb_idef_truncated is True
    assert rec.topo_idef_truncated is False
    assert rec.is_solid is True
    assert rec.is_closed is True
    assert rec.planar_face_ratio == 1.0
    assert snap.scene_node_meta[g_obb]["topology"] is not None

    res = asyncio.run(
        run_classify_and_tag(
            _make_mock_rhino(objects, sg_nodes),
            {"dry_run": True, "use_decision_provider": False},
        )
    )
    data = res["data"]
    assert data["idef_truncated_obb_count"] == 1
    assert data["idef_truncated_topology_count"] == 0
    trunc_warns = [w for w in data["warnings"] if "Instance-definition traversal hit cap" in w]
    assert len(trunc_warns) == 1
    assert "partial traversal" in trunc_warns[0]
    assert "cleared to unknown" not in trunc_warns[0]


def test_baseline_save_strips_contradictory_topology_when_topo_truncated(tmp_path: Path):
    snap_path = tmp_path / "contradictory_snapshot.json"
    g_bad = "00000000-0000-0000-0000-000000000041"
    sh = ShapeMetrics(bbox_min=(0.0, 0.0, 0.0), bbox_max=(1.0, 1.0, 2.0), area=10.0, volume=2.0)

    save_local_snapshot(
        snap_path,
        [
            CanonicalSnapshotRecord(
                canonical_id=g_bad,
                rhino_object_guid=g_bad,
                geometry_type="InstanceReference",
                shape=sh,
                topo_idef_truncated=True,
                is_solid=True,
                is_closed=True,
                planar_face_ratio=0.9,
                curved_face_ratio=0.1,
            )
        ],
        epoch=1,
        document_serial=42,
    )
    raw = json.loads(snap_path.read_text(encoding="utf-8"))
    row = raw["records"][0]
    assert row["topoIdefTruncated"] is True
    assert "isSolid" not in row
    assert "isClosed" not in row
    assert "planarFaceRatio" not in row
    assert "curvedFaceRatio" not in row
