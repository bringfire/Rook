"""Offline tests for GH2 Level 1 in-place bake, preserved artifacts, commutative SQLite replay, and staleness."""

from __future__ import annotations

import itertools
import json
import sqlite3
import uuid
from pathlib import Path
from unittest.mock import patch

import pytest

from rook import server
from rook.gh2_graphroots import ledger, models, service, staleness


def _receipt(
    *,
    exec_id: str,
    doc_id: str,
    version_id: str,
    created_utc: str,
    rhino_doc_serial: int = 1,
    host_gen: str | None = "hg-1",
    bake_key: str | None = "k1",
    update_mode: str = "replace",
    stamp_provenance: bool = True,
    inputs_digest: str = "digest-1",
    rhino_refs: list[dict] | None = None,
    target_param_ids: list[str] | None = None,
    deleted_guids: list[str] | None = None,
    preserved_aids: list[str] | None = None,
    preserved_guids: list[str] | None = None,
    artifacts: list[tuple[str, str, str]] | None = None,  # (guid, param_id, geom_sha)
    source_file_path: str | None = None,
) -> dict:
    art_entries = []
    for guid, param_id, sha in (artifacts or []):
        aid = models.compute_artifact_id(exec_id, guid)
        art_entries.append(
            {
                "artifactId": aid,
                "rhinoObjectGuid": guid,
                "sourceObjectId": str(uuid.uuid4()),
                "sourceParamId": param_id,
                "bakeKey": bake_key,
                "treePath": "{0}",
                "leafIndex": 0,
                "layer": "Canopy",
                "name": "rib",
                "geometryType": "Brep",
                "outputGeometrySha256": sha,
                "stampedUserString": stamp_provenance,
            }
        )
    unchanged_cnt = len(preserved_aids or []) + len(preserved_guids or [])
    return {
        "executionId": exec_id,
        "operationId": f"op-{exec_id[:8]}",
        "hostGenerationId": host_gen,
        "gh2DocIdentity": doc_id,
        "versionId": version_id,
        "versionBasis": "canonical_live_graph",
        "extractionSource": "live_rhino9",
        "epoch": 1,
        "solveGeneration": 1,
        "solveState": "settled",
        "rhinoDocSerial": rhino_doc_serial,
        "rhinoUndoSerial": 10,
        "bakeKey": bake_key,
        "updateMode": update_mode,
        "stampProvenance": stamp_provenance,
        "changed": bool(art_entries or deleted_guids),
        "bakedCount": len(art_entries),
        "replacedCount": 0,
        "unchangedCount": unchanged_cnt,
        "removedCount": len(deleted_guids or []),
        "skippedCount": 0,
        "inputsDigestSha256": inputs_digest,
        "createdUtc": created_utc,
        "targetParamIds": list(target_param_ids or []),
        "warnings": [],
        "stampWarnings": [],
        "inputs": [],
        "rhinoRefs": list(rhino_refs or []),
        "deletedRhinoGuids": list(deleted_guids or []),
        "bakedArtifacts": art_entries,
        "preservedArtifactIds": list(preserved_aids or []),
        "preservedRhinoGuids": list(preserved_guids or []),
        "sourceFilePath": source_file_path,
    }


def _live_doc_data(
    *,
    doc_id: str,
    version_id: str,
    inputs_digest: str,
    rhino_serial: int = 1,
    host_gen: str = "hg-1",
    objects: list[dict] | None = None,
    refs: list[dict] | None = None,
    bake_owners: list[dict] | None = None,
    source_file_path: str | None = None,
    resolved_for_doc_id: str | None = None,
) -> dict:
    doc_entry: dict[str, object] = {
        "docIdentity": doc_id,
        "isLoaded": True,
        "versionId": version_id,
        "versionBasis": "canonical_live_graph",
        "inputsDigestSha256": inputs_digest,
        "rhinoRefs": list(refs or []),
    }
    if source_file_path is not None:
        doc_entry["sourceFilePath"] = source_file_path
    if resolved_for_doc_id is not None:
        doc_entry["resolvedForDocIdentity"] = resolved_for_doc_id
        doc_entry["reopenedMatch"] = True
    return {
        "rhinoDocSerial": rhino_serial,
        "hostGenerationId": host_gen,
        "documents": [doc_entry],
        "objects": list(objects or []),
        "rhinoRefs": list(refs or []),
        "bakeKeys": list(bake_owners or []),
    }


def test_legacy_sqlite_readonly_immutable_and_idempotent_migration(tmp_path: Path) -> None:
    db_path = ledger.provenance_db_path(tmp_path)
    db_path.parent.mkdir(parents=True, exist_ok=True)
    exec_id = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    guid = str(uuid.uuid4())
    aid = models.compute_artifact_id(exec_id, guid)

    # Seed pre-upgrade schema (no unchanged_count / preserved_* / target_param_ids / verified_by_execution_id)
    conn = sqlite3.connect(db_path)
    try:
        conn.executescript(
            """
            CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE graph_snapshots (
                doc_id TEXT NOT NULL, version_id TEXT NOT NULL, extraction_source TEXT NOT NULL,
                version_basis TEXT NOT NULL, file_path TEXT, file_sha256 TEXT, snapshot_json TEXT,
                created_utc TEXT NOT NULL, PRIMARY KEY (doc_id, version_id, extraction_source)
            );
            CREATE TABLE executions (
                execution_id TEXT PRIMARY KEY, operation_id TEXT, doc_id TEXT NOT NULL, version_id TEXT NOT NULL,
                version_basis TEXT NOT NULL, extraction_source TEXT NOT NULL, source_file_path TEXT,
                source_file_sha256 TEXT, epoch INTEGER, solve_generation INTEGER, solve_id TEXT, solve_state TEXT,
                rhino_doc_serial INTEGER NOT NULL, rhino_undo_serial INTEGER, bake_key TEXT, update_mode TEXT NOT NULL,
                stamp_provenance INTEGER NOT NULL, inputs_digest_sha256 TEXT NOT NULL, inputs_json TEXT NOT NULL,
                rhino_refs_json TEXT NOT NULL, deleted_rhino_guids_json TEXT NOT NULL, warnings_json TEXT NOT NULL,
                stamp_warnings_json TEXT NOT NULL, baked_count INTEGER NOT NULL, replaced_count INTEGER NOT NULL,
                removed_count INTEGER NOT NULL, skipped_count INTEGER NOT NULL, created_utc TEXT NOT NULL
            );
            CREATE TABLE baked_artifacts (
                artifact_id TEXT PRIMARY KEY, execution_id TEXT NOT NULL, doc_id TEXT NOT NULL, version_id TEXT NOT NULL,
                rhino_doc_serial INTEGER NOT NULL, rhino_object_guid TEXT NOT NULL, source_object_id TEXT NOT NULL,
                source_param_id TEXT NOT NULL, bake_key TEXT, tree_path TEXT, leaf_index INTEGER, layer TEXT,
                name TEXT, geometry_type TEXT, output_geometry_sha256 TEXT, stamped_userstring INTEGER NOT NULL,
                stamp_error TEXT, stamp_utf8_bytes INTEGER, external_artifact_refs_json TEXT NOT NULL DEFAULT '[]',
                superseded_by_execution_id TEXT, deleted_by_execution_id TEXT, created_utc TEXT NOT NULL
            );
            """
        )
        conn.execute(
            """
            INSERT INTO executions VALUES (
                ?, 'op1', ?, ?, 'canonical_live_graph', 'live_rhino9', NULL, NULL, 1, 1, 's1', 'settled',
                1, 10, 'k1', 'replace', 1, 'd1', '[]', '[]', '[]', '[]', '[]', 1, 0, 0, 0, '2026-12-09T00:00:00Z'
            )
            """,
            (exec_id, doc_id, ver_id),
        )
        conn.execute(
            """
            INSERT INTO baked_artifacts VALUES (
                ?, ?, ?, ?, 1, ?, 's1', ?, 'k1', '{0}', 0, 'Default', NULL, 'Brep', 'sha1', 1, NULL, 100, '[]', NULL, NULL, '2026-12-09T00:00:00Z'
            )
            """,
            (aid, exec_id, doc_id, ver_id, guid, param_id),
        )
        conn.commit()
    finally:
        conn.close()

    # Unmigrated DB opened read-only immutable=1 works cleanly without errors or sidecars
    art, ex, db_exists = ledger.lookup_artifact(artifact_id=aid, storage_root=tmp_path)
    assert db_exists is True and art is not None and ex is not None
    assert art["verifiedByExecutionId"] is None
    assert ex["unchangedCount"] == 0
    assert ex["preservedArtifactIds"] == []
    arts_batch, exs_batch, db_exists2 = ledger.lookup_artifacts_ownership_batch(artifact_ids=[aid], storage_root=tmp_path)
    assert db_exists2 is True and arts_batch[aid]["verifiedByExecutionId"] is None and exec_id in exs_batch
    assert ledger.lookup_execution(exec_id, include_preserved=True, storage_root=tmp_path)[0] is not None

    # Writing a new receipt runs idempotent migration and preserves legacy row
    e2 = str(uuid.uuid4())
    r2 = _receipt(
        exec_id=e2,
        doc_id=doc_id,
        version_id=ver_id,
        created_utc="2026-12-10T00:00:00Z",
        preserved_aids=[aid],
        target_param_ids=[param_id],
    )
    res = ledger.record_execution_receipt(r2, storage_root=tmp_path)
    assert res["ledgerStatus"] == "recorded"

    art_after, _, _ = ledger.lookup_artifact(artifact_id=aid, storage_root=tmp_path)
    assert art_after is not None
    assert art_after["verifiedByExecutionId"] == e2
    assert art_after["supersededByExecutionId"] is None


@pytest.mark.parametrize("order", list(itertools.permutations([0, 1, 2])))
def test_stamped_out_of_order_replay_is_strictly_commutative(tmp_path: Path, order: tuple[int, ...]) -> None:
    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    g0 = str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    e1, e2, e3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    a0_e1 = models.compute_artifact_id(e1, g0)
    a1_e1 = models.compute_artifact_id(e1, g1)
    a1_e3 = models.compute_artifact_id(e3, g1)

    # E1 creates g0 & g1; E2 preserves BOTH (100% unchanged, bakedArtifacts=[]);
    # E3 preserves g0 and replaces g1 in place (new AID on g1).
    receipts = [
        _receipt(
            exec_id=e1,
            doc_id=doc_id,
            version_id=str(uuid.uuid4()),
            created_utc="2026-12-10T01:00:00Z",
            target_param_ids=[param_id],
            artifacts=[(g0, param_id, "sha-g0"), (g1, param_id, "sha-g1-v1")],
        ),
        _receipt(
            exec_id=e2,
            doc_id=doc_id,
            version_id=str(uuid.uuid4()),
            created_utc="2026-12-10T02:00:00Z",
            target_param_ids=[param_id],
            preserved_aids=[a0_e1, a1_e1],
            artifacts=[],
        ),
        _receipt(
            exec_id=e3,
            doc_id=doc_id,
            version_id=str(uuid.uuid4()),
            created_utc="2026-12-10T03:00:00Z",
            target_param_ids=[param_id],
            preserved_aids=[a0_e1],
            artifacts=[(g1, param_id, "sha-g1-v2")],
        ),
    ]

    for idx in order:
        ledger.record_execution_receipt(receipts[idx], storage_root=tmp_path)

    row_a0, _, _ = ledger.lookup_artifact(artifact_id=a0_e1, storage_root=tmp_path)
    row_a1_old, _, _ = ledger.lookup_artifact(artifact_id=a1_e1, storage_root=tmp_path)
    row_a1_new, _, _ = ledger.lookup_artifact(artifact_id=a1_e3, storage_root=tmp_path)

    assert row_a0 is not None and row_a0["verifiedByExecutionId"] == e3 and row_a0["supersededByExecutionId"] is None
    assert row_a1_old is not None and row_a1_old["verifiedByExecutionId"] == e2 and row_a1_old["supersededByExecutionId"] == e3
    assert row_a1_old["deletedByExecutionId"] is None
    assert row_a1_new is not None and row_a1_new["supersededByExecutionId"] is None


@pytest.mark.parametrize("order", list(itertools.permutations([0, 1, 2])))
def test_unstamped_preserved_rhino_guids_commutative_across_in_place_replace(tmp_path: Path, order: tuple[int, ...]) -> None:
    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    e1, e2, e3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    a1 = models.compute_artifact_id(e1, g1)
    a2 = models.compute_artifact_id(e2, g1)

    # stamp_provenance=false: E1 creates A1(G1), E2 replaces G1 in-place -> A2(G1), E3 preserves G1 via preservedRhinoGuids.
    # Even when E1 -> E3 -> E2 arrives out of order, E3 MUST bind to A2 (not A1).
    receipts = [
        _receipt(
            exec_id=e1, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T01:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], artifacts=[(g1, param_id, "sha-1")],
        ),
        _receipt(
            exec_id=e2, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T02:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], artifacts=[(g1, param_id, "sha-2")],
        ),
        _receipt(
            exec_id=e3, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T03:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], preserved_guids=[g1], artifacts=[],
        ),
    ]

    for idx in order:
        ledger.record_execution_receipt(receipts[idx], storage_root=tmp_path)

    row_a1, _, _ = ledger.lookup_artifact(artifact_id=a1, storage_root=tmp_path)
    row_a2, _, _ = ledger.lookup_artifact(artifact_id=a2, storage_root=tmp_path)
    assert row_a1 is not None and row_a1["supersededByExecutionId"] == e2 and row_a1["verifiedByExecutionId"] is None
    assert row_a2 is not None and row_a2["supersededByExecutionId"] is None and row_a2["verifiedByExecutionId"] == e3


def test_shrink_to_empty_rhino_undo_readoption_and_host_generation_isolation(tmp_path: Path) -> None:
    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    g_other_session = str(uuid.uuid4())
    e1, e2, e3, e4 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    e_other_hg = str(uuid.uuid4())
    a1 = models.compute_artifact_id(e1, g1)
    a2 = models.compute_artifact_id(e2, g1)
    a_other = models.compute_artifact_id(e_other_hg, g_other_session)

    # 1. Create A1 -> E2 deletes g1 -> Rhino Undo restores g1 -> E3 preserves A1 (clears E2 deletion/supersession)
    # 2. Shrink-to-empty E4 (bakedArtifacts=[], preserved=[]) supersedes A1 cleanly via targetParamIds
    # 3. Different hostGenerationId on same serial=1 NEVER interferes
    for r in [
        _receipt(exec_id=e_other_hg, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T00:00:00Z", host_gen="hg-old", target_param_ids=[param_id], artifacts=[(g_other_session, param_id, "s0")]),
        _receipt(exec_id=e1, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T01:00:00Z", host_gen="hg-new", target_param_ids=[param_id], artifacts=[(g1, param_id, "s1")]),
        _receipt(exec_id=e2, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T02:00:00Z", host_gen="hg-new", target_param_ids=[param_id], deleted_guids=[g1], artifacts=[(g1, param_id, "s2")]),
        _receipt(exec_id=e3, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T03:00:00Z", host_gen="hg-new", target_param_ids=[param_id], preserved_aids=[a1]),
    ]:
        ledger.record_execution_receipt(r, storage_root=tmp_path)

    row_a1, _, _ = ledger.lookup_artifact(artifact_id=a1, storage_root=tmp_path)
    row_a2, _, _ = ledger.lookup_artifact(artifact_id=a2, storage_root=tmp_path)
    row_other, _, _ = ledger.lookup_artifact(artifact_id=a_other, storage_root=tmp_path)
    assert row_a1 is not None and row_a1["verifiedByExecutionId"] == e3
    assert row_a1["supersededByExecutionId"] is None and row_a1["deletedByExecutionId"] is None
    assert row_a2 is not None and row_a2["supersededByExecutionId"] == e3
    assert row_other is not None and row_other["supersededByExecutionId"] is None

    # Shrink-to-empty replace at E4 marks A1 superseded even with bakedArtifacts=[]
    ledger.record_execution_receipt(
        _receipt(exec_id=e4, doc_id=doc_id, version_id=str(uuid.uuid4()), created_utc="2026-12-10T04:00:00Z", host_gen="hg-new", target_param_ids=[param_id], deleted_guids=[g1]),
        storage_root=tmp_path,
    )
    row_a1_shrunk, _, _ = ledger.lookup_artifact(artifact_id=a1, storage_root=tmp_path)
    assert row_a1_shrunk is not None and row_a1_shrunk["supersededByExecutionId"] == e4 and row_a1_shrunk["deletedByExecutionId"] == e4


@pytest.mark.asyncio
async def test_staleness_mixed_exec_siblings_verifier_refs_and_service_recovery(monkeypatch, tmp_path: Path) -> None:
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    v1, v2, v3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    e1, e2, e3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    g0, g1 = str(uuid.uuid4()), str(uuid.uuid4())
    ref2 = str(uuid.uuid4())

    # E1 creates g0, g1 at v1/d1.
    # E2 (v2/d2) preserves g0 untouched, replaces g1 in place, and introduces ref2!
    r1 = _receipt(
        exec_id=e1, doc_id=doc_id, version_id=v1, created_utc="2026-12-10T01:00:00Z",
        inputs_digest="d1", target_param_ids=[param_id],
        artifacts=[(g0, param_id, "sha-g0"), (g1, param_id, "sha-g1-v1")],
    )
    r2 = _receipt(
        exec_id=e2, doc_id=doc_id, version_id=v2, created_utc="2026-12-10T02:00:00Z",
        inputs_digest="d2", target_param_ids=[param_id],
        rhino_refs=[{"paramId": str(uuid.uuid4()), "nodeId": str(uuid.uuid4()), "rhinoObjectGuid": ref2, "existsInActiveDoc": True, "geometrySha256": "ref2-sha"}],
        preserved_aids=[models.compute_artifact_id(e1, g0)],
        artifacts=[(g1, param_id, "sha-g1-v2")],
    )
    ledger.record_execution_receipt(r1)
    ledger.record_execution_receipt(r2)

    # Default lookup_execution returns created only; include_preserved=True returns both g1(E2) and g0(E1)
    _, created_only, _ = ledger.lookup_execution(e2)
    _, with_preserved, _ = ledger.lookup_execution(e2, include_preserved=True)
    assert len(created_only) == 1 and len(with_preserved) == 2

    # Live check against E2 sees g0 (original E1 stamp!) + g1 (E2 stamp) both fresh!
    live_v2 = _live_doc_data(
        doc_id=doc_id,
        version_id=v2,
        inputs_digest="d2",
        objects=[
            {
                "rhinoObjectGuid": g0,
                "exists": True,
                "liveOutputGeometrySha256": "sha-g0",
                "parsedStamp": {"v": 1, "doc": doc_id, "ver": v1, "exec": e1, "aid": models.compute_artifact_id(e1, g0), "bk": "k1"},
            },
            {
                "rhinoObjectGuid": g1,
                "exists": True,
                "liveOutputGeometrySha256": "sha-g1-v2",
                "parsedStamp": {"v": 1, "doc": doc_id, "ver": v2, "exec": e2, "aid": models.compute_artifact_id(e2, g1), "bk": "k1"},
            },
        ],
        refs=[{"rhinoObjectGuid": ref2, "exists": True, "geometrySha256": "ref2-sha"}],
        bake_owners=[
            {
                "docId": doc_id,
                "sourceParamId": param_id,
                "bakeKey": "k1",
                "aliveOwners": [
                    {"rhinoObjectGuid": g0, "exec": e1, "aid": models.compute_artifact_id(e1, g0)},
                    {"rhinoObjectGuid": g1, "exec": e2, "aid": models.compute_artifact_id(e2, g1)},
                ],
            }
        ],
    )

    exec_st = staleness.evaluate_execution_staleness(e2, live_data=live_v2, live_verified=True)
    assert exec_st["status"] == "fresh" and len(exec_st["objects"]) == 2
    g0_res = next(o for o in exec_st["objects"] if o["rhinoObjectGuid"] == g0)
    assert g0_res["executionId"] == e1  # preserves creator for stampPointer.exec parity
    assert g0_res["originExecutionId"] == e1
    assert g0_res["verifiedByExecutionId"] == e2
    assert g0_res["recordedVersionId"] == v2

    # E3 creates g1_v3 (superseding g1@E2); then user Rhino Undo restores g1@E2!
    # Preserved older sibling g0(exec=e1) MUST NOT falsely mark g1@E2 stale as superseded_by_rebake!
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e3, doc_id=doc_id, version_id=v3, created_utc="2026-12-10T03:00:00Z",
            inputs_digest="d3", target_param_ids=[param_id], preserved_aids=[models.compute_artifact_id(e1, g0)],
            artifacts=[(g1, param_id, "sha-g1-v3")],
        )
    )
    live_after_undo_to_v2 = _live_doc_data(
        doc_id=doc_id, version_id=v2, inputs_digest="d2",
        objects=live_v2["objects"], refs=live_v2["rhinoRefs"],
        bake_owners=[
            {
                "docId": doc_id, "sourceParamId": param_id, "bakeKey": "k1",
                "aliveOwners": [
                    {"rhinoObjectGuid": g0, "exec": e1, "aid": models.compute_artifact_id(e1, g0)},
                    {"rhinoObjectGuid": g1, "exec": e2, "aid": models.compute_artifact_id(e2, g1)},
                ],
            }
        ],
    )
    g1_undo_res = staleness.evaluate_object_provenance(
        g1,
        live_obj=live_after_undo_to_v2["objects"][1],
        refs_by_guid={ref2: {"rhinoObjectGuid": ref2, "exists": True, "geometrySha256": "ref2-sha"}},
        bake_owners={(doc_id, param_id, "k1"): live_after_undo_to_v2["bakeKeys"][0]["aliveOwners"]},
        docs_by_id={doc_id: live_after_undo_to_v2["documents"][0]},
        live_verified=True,
    )
    assert g1_undo_res["status"] == "fresh"
    assert "superseded_by_rebake" not in g1_undo_res["reasons"]

    # service.py: handle_provenance(rhino_object_ids=[g0]) must pre-harvest ref2 from verifier_exec E2, not creator E1!
    captured_verify_payloads: list[dict] = []

    async def _fake_call_rhino(route: str, method: str, payload: dict, **_kwargs) -> dict:
        captured_verify_payloads.append(dict(payload))
        return {"success": True, "data": {**live_v2, "objects": [live_v2["objects"][0]]}}

    fake_inst = {
        "host": "127.0.0.1", "port": 50009, "processId": 99, "pluginType": "native",
        "rhinoMajorVersion": 9, "capabilities": {"hostGenerationId": "hg-1", "domainSummary": [{"domainId": "gh2.bridge", "ready": True}]},
    }
    with patch("rook.gh2_graphroots.service._resolve_live_target", return_value=(None, "hg-1", 50009, fake_inst)):
        class _Ctx:
            call_rhino = staticmethod(_fake_call_rhino)

        res_prov = await service.handle_provenance({"rhino_object_ids": [g0], "verify_live": True}, _Ctx())
        assert res_prov["success"] is True
        # Note g0 is now verified by E3, so E3's version v3 != v2 in live_v2, confirming staleness ran against verifier E3!
        assert res_prov["data"]["objects"][0]["status"] == "stale"
        assert "gh2_graph_version_changed" in res_prov["data"]["objects"][0]["reasons"]

    # Check handle_provenance(execution_id=e2) pre-harvests ref2 (verified by E2) & evaluates g0 and g1
    captured_verify_payloads.clear()
    with patch("rook.gh2_graphroots.service._resolve_live_target", return_value=(None, "hg-1", 50009, fake_inst)):
        class _Ctx2:
            call_rhino = staticmethod(_fake_call_rhino)

        res_exec = await service.handle_provenance({"execution_id": e2, "verify_live": True}, _Ctx2())
        assert res_exec["success"] is True
        assert ref2 in captured_verify_payloads[0]["expected_ref_guids"]

    # Check 7-section _fetch_live_execution_receipt reassembly & dropped-response recovery parity
    e_page = str(uuid.uuid4())
    pages = [
        {
            "section": "executionHeader", "hasMore": True, "nextCursor": "5:0",
            "items": [{"executionId": e_page, "operationId": "op-p", "gh2DocIdentity": doc_id, "versionId": v2, "unchangedCount": 3, "targetParamIds": [param_id], "createdUtc": "2026-12-10T05:00:00Z"}],
        },
        {"section": "preservedArtifactIds", "hasMore": True, "nextCursor": "6:0", "items": ["aid-a", "aid-b"]},
        {"section": "preservedRhinoGuids", "hasMore": False, "nextCursor": None, "items": ["guid-c"]},
    ]

    async def _paged_call(_route, _method, _payload, **_kw):
        return {"success": True, "data": pages.pop(0)}

    full_rec, summary_only, fetch_err = await service._fetch_live_execution_receipt(
        e_page, port=50009, verified_instance=fake_inst, host_gen="hg-1", call_rhino_fn=_paged_call
    )
    assert fetch_err is None and summary_only is None and full_rec is not None
    assert full_rec["unchangedCount"] == 3
    assert full_rec["preservedArtifactIds"] == ["aid-a", "aid-b"]
    assert full_rec["preservedRhinoGuids"] == ["guid-c"]


def test_zero_artifact_execution_verifies_live_doc_and_refs(tmp_path: Path) -> None:
    doc_id = str(uuid.uuid4())
    v1, v2 = str(uuid.uuid4()), str(uuid.uuid4())
    e_empty = str(uuid.uuid4())
    ref1 = str(uuid.uuid4())
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e_empty,
            doc_id=doc_id,
            version_id=v1,
            created_utc="2026-12-10T01:00:00Z",
            target_param_ids=[str(uuid.uuid4())],
            rhino_refs=[{"paramId": str(uuid.uuid4()), "nodeId": str(uuid.uuid4()), "rhinoObjectGuid": ref1, "existsInActiveDoc": True, "geometrySha256": "r1"}],
        ),
        storage_root=tmp_path,
    )

    live_fresh = _live_doc_data(
        doc_id=doc_id, version_id=v1, inputs_digest="digest-1",
        refs=[{"rhinoObjectGuid": ref1, "exists": True, "geometrySha256": "r1"}],
    )
    assert staleness.evaluate_execution_staleness(e_empty, live_data=live_fresh, live_verified=True, storage_root=tmp_path)["status"] == "fresh"

    live_stale_ver = _live_doc_data(
        doc_id=doc_id, version_id=v2, inputs_digest="digest-1",
        refs=[{"rhinoObjectGuid": ref1, "exists": True, "geometrySha256": "r1"}],
    )
    st = staleness.evaluate_execution_staleness(e_empty, live_data=live_stale_ver, live_verified=True, storage_root=tmp_path)
    assert st["status"] == "stale" and "gh2_graph_version_changed" in st["reasons"]


@pytest.mark.asyncio
@pytest.mark.parametrize("stamped", [True, False])
async def test_prior_execution_and_lookup_artifact_report_stale_after_inplace_replace(
    monkeypatch, tmp_path: Path, stamped: bool
) -> None:
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    v1, v2 = str(uuid.uuid4()), str(uuid.uuid4())
    e1, e2 = str(uuid.uuid4()), str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    a1 = models.compute_artifact_id(e1, g1)
    a2 = models.compute_artifact_id(e2, g1)

    ledger.record_execution_receipt(
        _receipt(
            exec_id=e1, doc_id=doc_id, version_id=v1, created_utc="2026-12-10T01:00:00Z",
            stamp_provenance=stamped, target_param_ids=[param_id], artifacts=[(g1, param_id, "sha-1")],
        )
    )
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e2, doc_id=doc_id, version_id=v2, created_utc="2026-12-10T02:00:00Z",
            stamp_provenance=stamped, target_param_ids=[param_id], artifacts=[(g1, param_id, "sha-2")],
        )
    )

    live_obj = {"rhinoObjectGuid": g1, "exists": True, "liveOutputGeometrySha256": "sha-2"}
    if stamped:
        live_obj["parsedStamp"] = {"v": 1, "doc": doc_id, "ver": v2, "exec": e2, "aid": a2, "bk": "k1"}

    live_e2 = _live_doc_data(
        doc_id=doc_id,
        version_id=v2,
        inputs_digest="digest-1",
        objects=[live_obj],
        bake_owners=[
            {
                "docId": doc_id, "sourceParamId": param_id, "bakeKey": "k1",
                "aliveOwners": [{"rhinoObjectGuid": g1, "exec": e2 if stamped else "", "aid": a2 if stamped else ""}],
            }
        ],
    )

    # Evaluating old execution E1 MUST report stale (superseded_by_rebake), NOT fresh!
    st_e1 = staleness.evaluate_execution_staleness(e1, live_data=live_e2, live_verified=True)
    assert st_e1["status"] == "stale"
    assert st_e1["objects"][0]["artifactId"] == a1
    assert "superseded_by_rebake" in st_e1["objects"][0]["reasons"]

    # lookup_artifact(artifact_id=A1, verify_live=True) MUST also report stale (superseded_by_rebake), NOT fresh!
    fake_inst = {
        "host": "127.0.0.1", "port": 50009, "processId": 99, "pluginType": "native",
        "rhinoMajorVersion": 9, "capabilities": {"hostGenerationId": "hg-1", "domainSummary": [{"domainId": "gh2.bridge", "ready": True}]},
    }

    async def _fake_call_rhino(_route, _method, _payload, **_kw):
        return {"success": True, "data": live_e2}

    with patch("rook.gh2_graphroots.service._resolve_live_target", return_value=(None, "hg-1", 50009, fake_inst)):
        class _Ctx:
            call_rhino = staticmethod(_fake_call_rhino)

        res_lookup = await service.handle_provenance(
            {"action": "lookup_artifact", "artifact_id": a1, "verify_live": True},
            _Ctx(),
        )
        assert res_lookup["success"] is True
        assert res_lookup["data"]["status"] == "stale"
        assert res_lookup["data"]["evaluation"]["artifactId"] == a1
        assert "superseded_by_rebake" in res_lookup["data"]["evaluation"]["reasons"]

    # If user ran Rhino Undo restoring G1 back to stamped A1 (and bake_owners no longer shows E2), A1 is fresh!
    if stamped:
        live_undo_e1 = _live_doc_data(
            doc_id=doc_id,
            version_id=v1,
            inputs_digest="digest-1",
            objects=[
                {
                    "rhinoObjectGuid": g1,
                    "exists": True,
                    "liveOutputGeometrySha256": "sha-1",
                    "parsedStamp": {"v": 1, "doc": doc_id, "ver": v1, "exec": e1, "aid": a1, "bk": "k1"},
                }
            ],
            bake_owners=[
                {
                    "docId": doc_id, "sourceParamId": param_id, "bakeKey": "k1",
                    "aliveOwners": [{"rhinoObjectGuid": g1, "exec": e1, "aid": a1}],
                }
            ],
        )
        st_undo = staleness.evaluate_execution_staleness(e1, live_data=live_undo_e1, live_verified=True)
        assert st_undo["status"] == "fresh"
        assert st_undo["objects"][0]["artifactId"] == a1


@pytest.mark.asyncio
async def test_cross_session_ghz_reopen_ledger_staleness_and_live_doc_resolution(
    monkeypatch, tmp_path: Path
) -> None:
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    d1, d2 = str(uuid.uuid4()), str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    v1, v2 = str(uuid.uuid4()), str(uuid.uuid4())
    e1, e2, e3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    g1, g2 = str(uuid.uuid4()), str(uuid.uuid4())
    a1 = models.compute_artifact_id(e1, g1)
    a2 = models.compute_artifact_id(e2, g2)
    a3 = models.compute_artifact_id(e3, g2)
    src_path = str(tmp_path / "demo_reopen.ghz")
    Path(src_path).write_bytes(b"fake-ghz-bytes-v1")

    # Case B: Unstamped SkipUnchanged across reopen (D1 -> D2) preserves A1(g1) via preservedRhinoGuids
    # Case A: Unstamped replace across reopen (D1 -> D2) supersedes A2(g2) by E3 -> A3(g2)
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e1, doc_id=d1, version_id=v1, created_utc="2026-12-10T01:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], bake_key="veil",
            source_file_path=src_path,
            artifacts=[(g1, param_id, "sha-g1")],
        )
    )
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e2, doc_id=d2, version_id=v1, created_utc="2026-12-10T02:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], bake_key="veil",
            source_file_path=src_path,
            preserved_guids=[g1],
            artifacts=[],
        )
    )

    row_a1, _, _ = ledger.lookup_artifact(artifact_id=a1)
    assert row_a1 is not None
    assert row_a1["verifiedByExecutionId"] == e2
    assert row_a1["supersededByExecutionId"] is None
    _, e2_arts, _ = ledger.lookup_execution(e2, include_preserved=True)
    assert [a["artifactId"] for a in e2_arts] == [a1]

    # Case C & D: gh2_provenance(verify_live=True) sends doc_hints for historical D1 -> reopened D2 as fresh
    g_direct = str(uuid.uuid4())
    e_direct = str(uuid.uuid4())
    a_direct = models.compute_artifact_id(e_direct, g_direct)
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e_direct, doc_id=d1, version_id=v1, created_utc="2026-12-10T01:30:00Z",
            stamp_provenance=False, target_param_ids=[param_id], bake_key="veil_direct",
            source_file_path=src_path,
            artifacts=[(g_direct, param_id, "sha-gdirect")],
        )
    )

    captured_payloads: list[dict] = []
    live_d2_for_gdirect = _live_doc_data(
        doc_id=d2,
        resolved_for_doc_id=d1,
        version_id=v1,
        inputs_digest="digest-1",
        source_file_path=src_path,
        objects=[{"rhinoObjectGuid": g_direct, "exists": True, "liveOutputGeometrySha256": "sha-gdirect"}],
    )
    fake_inst = {
        "host": "127.0.0.1", "port": 50009, "processId": 99, "pluginType": "native",
        "rhinoMajorVersion": 9, "capabilities": {"hostGenerationId": "hg-1", "domainSummary": [{"domainId": "gh2.bridge", "ready": True}]},
    }

    async def _fake_call_rhino(_route, _method, payload, **_kw):
        captured_payloads.append(payload)
        return {"success": True, "data": live_d2_for_gdirect}

    with patch("rook.gh2_graphroots.service._resolve_live_target", return_value=(None, "hg-1", 50009, fake_inst)):
        class _Ctx:
            call_rhino = staticmethod(_fake_call_rhino)

        res_e_direct = await service.handle_provenance(
            {"action": "check_staleness", "execution_id": e_direct, "verify_live": True},
            _Ctx(),
        )
        assert res_e_direct["success"] is True
        assert res_e_direct["data"]["status"] == "fresh"

    assert captured_payloads
    hints = captured_payloads[0].get("doc_hints") or []
    assert any(
        h.get("doc_id") == d1 and h.get("source_file_path") == src_path and param_id in (h.get("source_param_ids") or [])
        for h in hints
    )

    # Also verify staleness.evaluate_execution_staleness resolves via sourceFilePath fallback even without resolvedForDocIdentity,
    # AND fails closed when two loaded documents share the exact same sourceFilePath.
    live_path_only = _live_doc_data(
        doc_id=d2,
        version_id=v1,
        inputs_digest="digest-1",
        source_file_path=src_path.replace("\\", "/").upper(),
        objects=[{"rhinoObjectGuid": g_direct, "exists": True, "liveOutputGeometrySha256": "sha-gdirect"}],
    )
    assert staleness.evaluate_execution_staleness(e_direct, live_data=live_path_only, live_verified=True)["status"] == "fresh"

    d3 = str(uuid.uuid4())
    live_ambiguous = _live_doc_data(
        doc_id=d2,
        version_id=v1,
        inputs_digest="digest-1",
        source_file_path=src_path,
        objects=[{"rhinoObjectGuid": g_direct, "exists": True, "liveOutputGeometrySha256": "sha-gdirect"}],
    )
    live_ambiguous["documents"].append(
        {
            "docIdentity": d3,
            "isLoaded": True,
            "versionId": v1,
            "versionBasis": "canonical_live_graph",
            "inputsDigestSha256": "digest-1",
            "sourceFilePath": src_path,
            "rhinoRefs": [],
        }
    )
    assert staleness.evaluate_execution_staleness(e_direct, live_data=live_ambiguous, live_verified=True)["status"] == "unknown_source_unloaded"

    # Case A: Replace-mode supersession across D1 -> D2 (separate bake_key='canopy' so g1/g_direct stay untouched)
    e_can1, e_can2 = str(uuid.uuid4()), str(uuid.uuid4())
    a_can1 = models.compute_artifact_id(e_can1, g2)
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e_can1, doc_id=d1, version_id=v1, created_utc="2026-12-10T03:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], bake_key="canopy",
            source_file_path=src_path,
            artifacts=[(g2, param_id, "sha-g2-v1")],
        )
    )
    ledger.record_execution_receipt(
        _receipt(
            exec_id=e_can2, doc_id=d2, version_id=v2, created_utc="2026-12-10T04:00:00Z",
            stamp_provenance=False, target_param_ids=[param_id], bake_key="canopy",
            source_file_path=src_path,
            artifacts=[(g2, param_id, "sha-g2-v2")],
        )
    )
    row_can1, _, _ = ledger.lookup_artifact(artifact_id=a_can1)
    assert row_can1 is not None and row_can1["supersededByExecutionId"] == e_can2
    live_can2 = _live_doc_data(
        doc_id=d2,
        resolved_for_doc_id=d1,
        version_id=v2,
        inputs_digest="digest-1",
        source_file_path=src_path,
        objects=[{"rhinoObjectGuid": g2, "exists": True, "liveOutputGeometrySha256": "sha-g2-v2"}],
        bake_owners=[{"docId": d1, "sourceParamId": param_id, "bakeKey": "canopy", "aliveOwners": [{"rhinoObjectGuid": g2, "exec": "", "aid": ""}]}],
    )
    st_can1 = staleness.evaluate_execution_staleness(e_can1, live_data=live_can2, live_verified=True)
    assert st_can1["status"] == "stale"
    assert st_can1["objects"][0]["artifactId"] == a_can1
    assert "superseded_by_rebake" in st_can1["objects"][0]["reasons"]
    _ = a_direct
