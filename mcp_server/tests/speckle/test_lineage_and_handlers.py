"""Tests for GraphRoots lineage sidecars, offline revocation, and all 8 Phase 1 MCP handlers."""

from __future__ import annotations

import json
import sqlite3
from pathlib import Path
from typing import Any

import duckdb
import httpx
import pytest

from rook.speckle import PHASE1_HANDLERS, PHASE1_SPECKLE_TOOL_NAMES, get_phase1_speckle_schemas
from rook.speckle.accounts import SpeckleAccount
from rook.speckle.client import SpeckleClient
from rook.speckle.impl import (
    handle_speckle_accounts,
    handle_speckle_diff,
    handle_speckle_lineage,
    handle_speckle_models,
    handle_speckle_projects,
    handle_speckle_query,
    handle_speckle_status,
    handle_speckle_versions,
)
from rook.speckle.lineage import (
    build_graphroots_computational_record,
    build_lineage_sidecar,
    write_lineage_sidecar,
)
from rook.speckle.paths import atomic_write_json, opaque_key
from rook.speckle.principals import PrincipalStorage, record_revocation


def _seed_account(userdata: Path, *, user_id: str = "uid-1", token: str = "tok-1") -> None:
    userdata.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(userdata / "Accounts.db")
    try:
        conn.execute("CREATE TABLE IF NOT EXISTS objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
        rec = json.dumps(
            {
                "token": token,
                "isDefault": True,
                "serverInfo": {"url": "https://app.speckle.systems"},
                "userInfo": {"id": user_id, "email": f"{user_id}@example.com", "name": user_id},
            }
        )
        conn.execute("INSERT OR REPLACE INTO objects VALUES (?, ?)", (f"h-{user_id}", rec))
        conn.commit()
    finally:
        conn.close()


def test_phase1_schema_and_handler_inventory_parity() -> None:
    schemas = get_phase1_speckle_schemas()
    schema_names = {s.name for s in schemas}
    assert schema_names == PHASE1_SPECKLE_TOOL_NAMES
    assert set(PHASE1_HANDLERS.keys()) == PHASE1_SPECKLE_TOOL_NAMES
    assert len(schemas) == 8


@pytest.mark.asyncio
async def test_lineage_graphroots_equality_and_read_only_reconciliation(tmp_path: Path) -> None:
    userdata = tmp_path / "SpeckleData"
    _seed_account(userdata, user_id="uid-a", token="tok-a")
    data_root = tmp_path / "rook_data"
    storage_a = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=data_root
    )

    gr = build_graphroots_computational_record(
        gh_document_id="gh-doc-1",
        document_hash="sha256-doc",
        graphroots_document_id="gr-doc-1",
        graphroots_version_id="gr-ver-1",
        nodes=[{"nodeInstanceId": "node-inst-1", "componentTypeGuid": "comp-guid-1"}],
        ports=[{"versionId": "gr-ver-1", "portId": "port-out-1", "nodeInstanceId": "node-inst-1"}],
        edges=[{"versionId": "gr-ver-1", "sourcePortId": "port-out-1", "targetPortId": "port-in-2"}],
        libraries=[{"origin": "McNeel", "libraryId": "lib-1", "version": "1.0", "assemblyVersion": "1.0.0.0"}],
        gh_state_hash="state-hash-1",
        caller_trace_id="trace-1",
        solve_readiness_receipt="receipt-1",
        accepted_payload_digest="digest-1",
    )
    assert gr["documentVersion"] == {
        "graphRootsVersionState": "versioned",
        "documentId": "gr-doc-1",
        "versionId": "gr-ver-1",
        "ghDocumentId": "gh-doc-1",
        "documentHash": "sha256-doc",
    }
    assert gr["ghStateHash"]["status"] == "proposal_stage"

    unsaved = build_graphroots_computational_record(
        gh_document_id="gh-doc-unsaved",
        document_hash="sha256-unsaved",
    )
    assert unsaved["documentVersion"]["graphRootsVersionState"] == "unsaved_local"
    assert "versionId" not in unsaved["documentVersion"]

    sidecar = build_lineage_sidecar(
        storage=storage_a,
        operation_id="op-verified-1",
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-1",
        payload_format="parquet_v4",
        units="m",
        graphroots=gr,
    )
    write_lineage_sidecar(storage_a, sidecar)

    # Also write an un-reconciled operation ledger for op-pending-2
    storage_a.ensure_dirs()
    atomic_write_json(
        storage_a.op_ledger_path("op-pending-2"),
        {"operationId": "op-pending-2", "principalKey": storage_a.principal_key, "state": "pending_reconciliation"},
        storage_a.speckle_root,
    )

    def api_handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(
            200,
            json={
                "data": {
                    "project": {
                        "model": {
                            "id": "mod-1",
                            "name": "rook/opt-1",
                            "versions": {
                                "items": [
                                    {"id": "ver-2", "referencedObject": "bundle.p1.m1.ver-2", "schemaVersion": 3, "message": "rook-op:op-pending-2"},
                                    {"id": "ver-1", "referencedObject": "bundle.p1.m1.ver-1", "schemaVersion": 3, "message": "rook-op:op-verified-1"},
                                ]
                            },
                        }
                    }
                }
            },
        )

    def factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(api_handler),
        )

    env = {"SPECKLE_USERDATA_PATH": str(userdata)}

    # Offline read returns unverified_offline & stale="unknown"
    off = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-verified-1", "online": False},
        env=env,
        data_root=data_root,
    )
    assert off["success"] is True
    assert off["data"]["authorizationState"] == "unverified_offline"
    assert off["data"]["stale"] == "unknown"

    # require_online_auth=true while offline fails closed
    off_strict = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-verified-1", "online": False, "require_online_auth": True},
        env=env,
        data_root=data_root,
    )
    assert off_strict["success"] is False
    assert off_strict["data"]["errorCode"] == "unauthorized"

    # Online read-only inspection sees committed remote marker without creating a sidecar on disk
    pending = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-pending-2", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert pending["success"] is True
    assert pending["data"]["reconciliationState"] == "committed_remote_sidecar_pending"
    assert not storage_a.lineage_sidecar_path("proj-1", "mod-1", "op-pending-2").exists()

    # Account switch A -> B cannot read A's sidecar; revocation tombstone blocks A's offline reads
    userdata_b = tmp_path / "SpeckleDataB"
    _seed_account(userdata_b, user_id="uid-b", token="tok-b")
    switch_b = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-verified-1", "online": False},
        env={"SPECKLE_USERDATA_PATH": str(userdata_b)},
        data_root=data_root,
    )
    assert switch_b["success"] is True
    assert switch_b["data"]["reconciliationState"] == "not_found"

    record_revocation(storage_a, project_id="proj-1", reason="revoked_in_test", status_code=403)
    revoked_read = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-verified-1", "online": False},
        env=env,
        data_root=data_root,
    )
    assert revoked_read["success"] is False
    assert revoked_read["data"]["errorCode"] == "unauthorized"


@pytest.mark.asyncio
async def test_remaining_phase1_handlers_end_to_end(tmp_path: Path) -> None:
    userdata = tmp_path / "SpeckleData"
    _seed_account(userdata, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata)}

    # Build real parquet shard in temp bytes
    shard_src = tmp_path / "src.parquet"
    c = duckdb.connect(":memory:")
    c.execute("CREATE TABLE objs (bundleRowId VARCHAR, applicationId VARCHAR, category VARCHAR)")
    c.execute("INSERT INTO objs VALUES ('b1', 'wall-1', 'Walls')")
    c.execute(f"COPY objs TO '{shard_src.as_posix()}' (FORMAT PARQUET)")
    c.close()
    shard_bytes = shard_src.read_bytes()

    def api_handler(request: httpx.Request) -> httpx.Response:
        if request.url.path.endswith("/artifacts"):
            return httpx.Response(
                200,
                json={
                    "items": [
                        {
                            "id": "s1",
                            "name": "objects.parquet",
                            "format": "parquet",
                            "downloadUrl": "https://cdn.example.test/objects.parquet",
                        }
                    ]
                },
            )
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "projects(" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"projects": {"items": [{"id": "p1", "name": "Tower"}]}}}})
        if "models(" in q:
            return httpx.Response(200, json={"data": {"project": {"id": "p1", "models": {"items": [{"id": "m1", "name": "rook/main"}]}}}})
        if "versions(" in q:
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "model": {
                                "id": "m1",
                                "name": "rook/main",
                                "versions": {
                                    "items": [{"id": "v1", "referencedObject": "bundle.p1.m1.v1", "schemaVersion": 3}]
                                },
                            }
                        }
                    }
                },
            )
        if "version(" in q:
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "version": {
                                "id": "v1",
                                "referencedObject": "bundle.p1.m1.v1",
                                "schemaVersion": 3,
                            }
                        }
                    }
                },
            )
        return httpx.Response(404)

    def artifact_handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(200, content=shard_bytes)

    def factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(api_handler),
            artifact_transport=httpx.MockTransport(artifact_handler),
        )

    assert (await handle_speckle_accounts({}, env=env, userdata_dir=userdata))["success"] is True
    proj = await handle_speckle_projects({}, env=env, data_root=data_root, client_factory=factory)
    assert proj["success"] and proj["data"]["count"] == 1
    mods = await handle_speckle_models({"project_id": "p1"}, env=env, data_root=data_root, client_factory=factory)
    assert mods["success"] and mods["data"]["count"] == 1
    vers = await handle_speckle_versions({"project_id": "p1", "model_id": "m1"}, env=env, data_root=data_root, client_factory=factory)
    assert vers["success"] and vers["data"]["versions"][0]["readerFormat"] == "parquet_v4"

    q_res = await handle_speckle_query(
        {"project_id": "p1", "model_id": "m1", "version_id": "v1", "filters": [{"field": "category", "op": "eq", "value": "Walls"}]},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert q_res["success"] and q_res["data"]["count"] == 1
    assert q_res["data"]["authorizationState"] == "verified_online"

    d_res = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v1", "target_version_id": "v1"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert d_res["success"] and d_res["data"]["summary"]["unchangedCount"] == 1

    st_res = await handle_speckle_status({}, env=env, data_root=data_root)
    assert st_res["success"]
    assert st_res["data"]["duckdbAvailable"] is True
    assert st_res["data"]["cachedBundleCount"] == 1
    assert st_res["data"]["authorizationState"] == "unverified_offline"
