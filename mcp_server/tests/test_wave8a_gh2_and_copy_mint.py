"""Wave 8A unit tests: FL-020 copy_mint provenance stripping + FL-017/FL-019 schemas."""

from __future__ import annotations

import asyncio
from pathlib import Path
from typing import Any

from rook.reconcile.constants import (
    KEY_CANONICAL_ID,
    KEY_FIELD_NOTE,
    KEY_GH2_BAKE_TIME,
    KEY_GH2_PROVENANCE,
    KEY_IDENTITY_SOURCE,
)
from rook.reconcile.engine import reconcile_changes
from rook.reconcile.models import CanonicalSnapshotRecord, MatchOutcome, ShapeMetrics
from rook.reconcile.review import _serialize_outcome
from rook.reconcile import save_local_snapshot
from rook.reconcile.workflow import run_reconcile_changes
from rook.schemas.gh import GH2_TOOLS


def _shape(mn: tuple[float, float, float], mx: tuple[float, float, float]) -> ShapeMetrics:
    return ShapeMetrics(bbox_min=mn, bbox_max=mx)


def _rec(
    cid: str,
    guid: str,
    *,
    mn: tuple[float, float, float] = (0.0, 0.0, 0.0),
    mx: tuple[float, float, float] = (1.0, 1.0, 1.0),
    user_strings: dict[str, str] | None = None,
    bake_object_guid: str | None = None,
) -> CanonicalSnapshotRecord:
    return CanonicalSnapshotRecord(
        canonical_id=cid,
        rhino_object_guid=guid,
        geometry_type="Brep",
        layer_path="Canopy::SteelVStruts",
        subsystem="structure",
        role="column",
        shape=_shape(mn, mx),
        user_strings=dict(user_strings or {}),
        bake_object_guid=bake_object_guid,
    )


def test_pass1_copy_mint_strips_provenance_and_field_note_preserves_owner() -> None:
    owner_cid = "589897e6-882d-424b-acdb-01bb7b793c2e"
    owner_guid = "a3c01256-6a9a-4c44-8171-a6b91088a17a"
    clone_guid = "eb491ac6-f282-49cd-8bc8-a33f016b1cfe"
    prov = '{"v":1,"bk":"canopy_steel_v_struts","path":"{0;0}","idx":51}'

    before = [
        _rec(
            owner_cid,
            owner_guid,
            user_strings={
                KEY_CANONICAL_ID: owner_cid,
                KEY_IDENTITY_SOURCE: "human_confirmed",
                KEY_FIELD_NOTE: "Verify bracing pin",
                KEY_GH2_PROVENANCE: prov,
                KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z",
            },
        )
    ]
    after = [
        _rec(
            owner_cid,
            owner_guid,
            user_strings={
                KEY_CANONICAL_ID: owner_cid,
                KEY_IDENTITY_SOURCE: "human_confirmed",
                KEY_FIELD_NOTE: "Verify bracing pin",
                KEY_GH2_PROVENANCE: prov,
                KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z",
            },
        ),
        _rec(
            owner_cid,
            clone_guid,
            mn=(3.2, 0.0, 0.0),
            mx=(4.2, 1.0, 1.0),
            user_strings={
                KEY_CANONICAL_ID: owner_cid,
                KEY_IDENTITY_SOURCE: "human_confirmed",
                KEY_FIELD_NOTE: "Verify bracing pin",
                KEY_GH2_PROVENANCE: prov,
                KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z",
                "BakeObjectGuid": owner_guid,
            },
        ),
    ]

    report = reconcile_changes(before, after, epoch=3)
    assert len(report.matched) == 1
    assert report.matched[0].after_uuid == owner_guid
    assert owner_guid in report.unchanged_ids

    assert len(report.copy_minted) == 1
    cm = report.copy_minted[0]
    assert cm.after_uuid == clone_guid
    assert cm.canonical_id != owner_cid
    assert cm.identity_source == "copy_mint"
    assert cm.derived_from == (owner_cid,)
    assert cm.stripped_field_note is True
    assert cm.stripped_provenance is True

    clone_muts = [m for m in report.mutations if m.object_id == clone_guid]
    assert len(clone_muts) == 1
    del_keys = set(clone_muts[0].delete_keys)
    assert del_keys == {KEY_FIELD_NOTE, KEY_GH2_PROVENANCE, KEY_GH2_BAKE_TIME}
    assert "BakeObjectGuid" not in del_keys
    assert "rook:bake_object_guid" not in del_keys


def test_pass1_copy_mint_strips_provenance_without_field_note() -> None:
    owner_cid = "11111111-1111-4111-8111-111111111111"
    owner_guid = "22222222-2222-4222-8222-222222222222"
    clone_guid = "33333333-3333-4333-8333-333333333333"
    prov = '{"v":1,"bk":"canopy_purlins","path":"{0;0}","idx":2}'

    before = [
        _rec(
            owner_cid,
            owner_guid,
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov},
        )
    ]
    after = [
        before[0],
        _rec(
            owner_cid,
            clone_guid,
            mn=(2.0, 0.0, 0.0),
            mx=(3.0, 1.0, 1.0),
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov},
        ),
    ]

    report = reconcile_changes(before, after, epoch=2)
    assert len(report.copy_minted) == 1
    cm = report.copy_minted[0]
    assert cm.stripped_field_note is False
    assert cm.stripped_provenance is True
    assert report.mutations[0].delete_keys == (KEY_GH2_PROVENANCE,)


def test_pass1_gh2_detached_clone_mint_strips_provenance() -> None:
    owner_cid = "44444444-4444-4444-8444-444444444444"
    owner_guid = "55555555-5555-4555-8555-555555555555"
    clone_guid = "66666666-6666-4666-8666-666666666666"
    prov = '{"v":1,"bk":"canopy_steel_v_struts","path":"{0;0}","idx":9}'

    before = [
        _rec(
            owner_cid,
            owner_guid,
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov},
        )
    ]
    after = [
        before[0],
        _rec(
            clone_guid,
            clone_guid,
            mn=(4.0, 0.0, 0.0),
            mx=(5.0, 1.0, 1.0),
            bake_object_guid=owner_guid,
            user_strings={
                KEY_GH2_PROVENANCE: prov,
                KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z",
            },
        ),
    ]

    report = reconcile_changes(before, after, epoch=2)
    assert len(report.copy_minted) == 1
    cm = report.copy_minted[0]
    assert cm.reason == "pass1_gh2_detached_clone_mint"
    assert cm.stripped_provenance is True
    assert set(report.mutations[0].delete_keys) == {KEY_GH2_PROVENANCE, KEY_GH2_BAKE_TIME}


def test_serialize_outcome_includes_stripped_provenance() -> None:
    out = MatchOutcome(
        after_uuid="aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
        canonical_id="bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
        identity_source="copy_mint",
        before_canonical_id="cccccccc-cccc-4ccc-8ccc-cccccccccccc",
        derived_from=("cccccccc-cccc-4ccc-8ccc-cccccccccccc",),
        stripped_field_note=True,
        stripped_provenance=True,
        reason="pass1_copy_mint",
    )
    ser = _serialize_outcome(out)
    assert ser["stripped_field_note"] is True
    assert ser["stripped_provenance"] is True


def test_pass1_copy_mint_strips_bake_time_only() -> None:
    owner_cid = "77777777-7777-4777-8777-777777777777"
    owner_guid = "88888888-8888-4888-8888-888888888888"
    clone_guid = "99999999-9999-4999-8999-999999999999"

    before = [
        _rec(
            owner_cid,
            owner_guid,
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z"},
        )
    ]
    after = [
        before[0],
        _rec(
            owner_cid,
            clone_guid,
            mn=(2.5, 0.0, 0.0),
            mx=(3.5, 1.0, 1.0),
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_BAKE_TIME: "2026-12-20T15:00:00Z"},
        ),
    ]

    report = reconcile_changes(before, after, epoch=2)
    assert len(report.copy_minted) == 1
    cm = report.copy_minted[0]
    assert cm.stripped_field_note is False
    assert cm.stripped_provenance is True
    assert report.mutations[0].delete_keys == (KEY_GH2_BAKE_TIME,)


def test_run_reconcile_changes_reports_stripped_cloned_provenance(tmp_path: Path) -> None:
    proj = tmp_path / "proj"
    snap_file = proj / ".rook" / "last_reconcile_snapshot.json"
    owner_cid = "12121212-1212-4212-8212-121212121212"
    clone_guid = "34343434-3434-4434-8434-343434343434"
    prov = '{"v":1,"bk":"canopy_glazing","path":"{0;0}","idx":0}'

    before_recs = [
        _rec(
            owner_cid,
            owner_cid,
            user_strings={KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov},
        )
    ]
    save_local_snapshot(
        snap_file,
        before_recs,
        epoch=1,
        document_serial=42,
        host_generation_id="gen-wave8a",
        last_lineage_seq=0,
    )

    async def live_call(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 42, "hostGenerationId": "gen-wave8a", "units": "Meters", "name": "Test.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 2,
                    "objects": [
                        {"id": owner_cid, "type": "Brep", "layer": "Canopy::SteelVStruts", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]}, "userStrings": {KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov}},
                        {"id": clone_guid, "type": "Brep", "layer": "Canopy::SteelVStruts", "mode": "normal", "layerLocked": False, "bbox": {"min": [3, 0, 0], "max": [4, 1, 1]}, "userStrings": {KEY_CANONICAL_ID: owner_cid, KEY_GH2_PROVENANCE: prov}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        if endpoint == "/session/lineage":
            return {"success": True, "data": {"latestSeq": 0, "frames": []}}
        raise AssertionError(f"Unexpected {endpoint}")

    dry_res = asyncio.run(run_reconcile_changes(live_call, {"dry_run": True, "project_root": str(proj)}))["data"]
    alerts = dry_res["auto_reconciled"]["copy_dedup_alerts"]
    assert len(alerts) == 1
    assert alerts[0]["after_uuid"] == clone_guid
    assert alerts[0]["stripped_cloned_provenance"] is True


def test_gh2_schemas_expose_wave8a_fields() -> None:
    tools = {t.name: t for t in GH2_TOOLS}
    doc_props = tools["gh2_document"].inputSchema["properties"]
    assert "show_on_canvas" in doc_props
    assert doc_props["show_on_canvas"]["type"] == "boolean"

    edit_desc = tools["gh2_edit"].description or ""
    assert "set_slider (object_id, value?, min?, max?, decimals?)" in edit_desc
