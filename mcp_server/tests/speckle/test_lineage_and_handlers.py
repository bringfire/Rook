"""Tests for GraphRoots lineage sidecars, exact markers, revocation filtering, and Phase 1 handlers."""

from __future__ import annotations

import json
import sqlite3
from pathlib import Path

import duckdb
import httpx
import pytest

from rook.speckle import (
    PHASE1_HANDLERS,
    PHASE1_SPECKLE_TOOL_NAMES,
    PHASE2A_HANDLERS,
    PHASE2A_SPECKLE_TOOL_NAMES,
    PHASE2B2A_HANDLERS,
    PHASE2B2A_SPECKLE_TOOL_NAMES,
    get_phase1_speckle_schemas,
    get_phase2a_speckle_schemas,
    get_phase2b2a_speckle_schemas,
)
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
from rook.speckle.paths import atomic_write_json
from rook.speckle.principals import PrincipalStorage, record_revocation


def _seed_account(userdata_parent: Path, *, user_id: str = "uid-1", token: str = "tok-1") -> None:
    db = userdata_parent / "Speckle" / "Accounts.db"
    db.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(db)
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


def _parquet_bytes(sql: str) -> bytes:
    import tempfile

    with tempfile.TemporaryDirectory() as td:
        p = Path(td) / "out.parquet"
        c = duckdb.connect(":memory:")
        try:
            c.execute(sql)
            c.execute(f"COPY t TO '{p.as_posix()}' (FORMAT PARQUET)")
        finally:
            c.close()
        return p.read_bytes()


def test_phase1_schema_and_handler_inventory_parity() -> None:
    schemas = get_phase1_speckle_schemas()
    assert {s.name for s in schemas} == PHASE1_SPECKLE_TOOL_NAMES
    assert set(PHASE1_HANDLERS.keys()) == PHASE1_SPECKLE_TOOL_NAMES
    assert len(schemas) == 8

    schemas_2a = get_phase2a_speckle_schemas()
    assert {s.name for s in schemas_2a} == PHASE2A_SPECKLE_TOOL_NAMES
    assert set(PHASE2A_HANDLERS.keys()) == PHASE2A_SPECKLE_TOOL_NAMES
    assert len(schemas_2a) == 10

    schemas_2b2a = get_phase2b2a_speckle_schemas()
    assert {s.name for s in schemas_2b2a} == PHASE2B2A_SPECKLE_TOOL_NAMES
    assert set(PHASE2B2A_HANDLERS.keys()) == PHASE2B2A_SPECKLE_TOOL_NAMES
    assert len(schemas_2b2a) == 11


@pytest.mark.asyncio
async def test_lineage_exact_marker_nullable_assembly_and_cross_project_ledger(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-a", token="tok-a")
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
        libraries=[{"origin": "Grasshopper", "libraryId": "lib-1", "version": "1.0", "assemblyVersion": None}],
    )
    assert gr["libraries"][0]["assemblyVersion"] is None
    assert gr["edges"][0] == {"versionId": "gr-ver-1", "sourcePortId": "port-out-1", "targetPortId": "port-in-2"}

    sidecar = build_lineage_sidecar(
        storage=storage_a,
        operation_id="op-1",
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-1",
        payload_format="parquet_v4",
        units="m",
        graphroots=gr,
    )
    write_lineage_sidecar(storage_a, sidecar)

    # Ledger belonging to proj-other must NOT be disclosed when inspecting proj-1
    storage_a.ensure_dirs()
    atomic_write_json(
        storage_a.op_ledger_path("op-cross"),
        {
            "operationId": "op-cross",
            "principalKey": storage_a.principal_key,
            "projectId": "proj-other",
            "modelId": "mod-other",
            "state": "pending_reconciliation",
        },
        storage_a.speckle_root,
    )

    # Remote versions contain ONLY `rook-op:op-10` (must NOT match `op-1`!)
    remote_versions = [
        {"id": "ver-10", "referencedObject": "bundle.proj-1.mod-1.ver-10", "message": "rook-op:op-10"}
    ]

    def api_handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(
            200,
            json={
                "data": {
                    "project": {
                        "model": {
                            "id": "mod-1",
                            "name": "rook/opt-1",
                            "versions": {"cursor": None, "items": remote_versions},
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

    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}

    # Online check when remote version is missing must NOT return `verified`
    missing_remote = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-1", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert missing_remote["success"] is True
    assert missing_remote["data"]["reconciliationState"] == "remote_version_not_found"
    assert missing_remote["data"]["stale"] == "unknown"

    # Once ver-1 with exact marker `rook-op:op-1` exists, returns verified and stale=True (head is ver-10)
    remote_versions.append(
        {"id": "ver-1", "referencedObject": "bundle.proj-1.mod-1.ver-1", "message": "rook-op:op-1"}
    )
    verified = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-1", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert verified["success"] is True
    assert verified["data"]["reconciliationState"] == "verified"
    assert verified["data"]["stale"] is True

    # Cross-project ledger lookup returns not_found (never leaks proj-other ledger)
    cross = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-cross", "online": False},
        env=env,
        data_root=data_root,
    )
    assert cross["success"] is True
    assert cross["data"]["reconciliationState"] == "not_found"


@pytest.mark.asyncio
async def test_online_model_mismatch_status_revocation_filter_and_env_probe(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}

    bundle_files = {
        "v1.eav.objects.parquet": _parquet_bytes(
            "CREATE TABLE t (object_index INTEGER, application_id VARCHAR); INSERT INTO t VALUES (0, 'wall-1')"
        ),
        "v1.eav.paths.parquet": _parquet_bytes(
            "CREATE TABLE t (path_index INTEGER, path VARCHAR); INSERT INTO t VALUES (0, 'category')"
        ),
        "v1.eav.eav.parquet": _parquet_bytes(
            "CREATE TABLE t (object_index INTEGER, path_index INTEGER, value_string VARCHAR, "
            "value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR); "
            "INSERT INTO t VALUES (0, 0, 'Walls', NULL, NULL, NULL, NULL)"
        ),
        "v1.envelope.nodes.parquet": _parquet_bytes(
            "CREATE TABLE t (id INTEGER, kind INTEGER, name VARCHAR, def_ref INTEGER, transform VARCHAR, "
            "units VARCHAR, subtype VARCHAR, elevation DOUBLE, gh_topology VARCHAR); "
            "INSERT INTO t VALUES (0, 1, 'Root', NULL, NULL, 'm', 'Model', NULL, NULL)"
        ),
        "v1.envelope.relations.parquet": _parquet_bytes(
            "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER, ord INTEGER); "
            "INSERT INTO t VALUES (1, 0, 0, 0)"
        ),
        "v1.envelope.rel_types.parquet": _parquet_bytes(
            "CREATE TABLE t (rel INTEGER, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR); "
            "INSERT INTO t VALUES (1, 'IN_MODEL', 'object', 'node')"
        ),
        "v1.envelope.node_kinds.parquet": _parquet_bytes(
            "CREATE TABLE t (kind INTEGER, name VARCHAR); "
            "INSERT INTO t VALUES (1, 'Model')"
        ),
        "v1.envelope.meta.parquet": _parquet_bytes(
            "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR); "
            "INSERT INTO t VALUES ('1.5.0', 'test')"
        ),
    }

    def api_handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/api/v2/projects/p1/models/m1/versions/v1/artifacts":
            return httpx.Response(
                200,
                json={"files": [{"name": n, "url": f"https://cdn.example.test/{n}"} for n in bundle_files]},
            )
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "activeUser { id" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-env", "email": "e@x.com", "name": "Env"}}})
        if "projects(" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-1", "projects": {"items": [{"id": "p1", "name": "Tower"}]}}}})
        if "models(" in q:
            return httpx.Response(200, json={"data": {"project": {"id": "p1", "models": {"items": [{"id": "m1", "name": "rook/main"}]}}}})
        if "versions(" in q:
            return httpx.Response(
                200,
                json={"data": {"project": {"model": {"id": "m1", "name": "rook/main", "versions": {"cursor": None, "items": [{"id": "v1", "referencedObject": "bundle.p1.m1.v1"}]}}}}},
            )
        if "version(" in q:
            return httpx.Response(
                200,
                json={"data": {"project": {"version": {"id": "v1", "referencedObject": "bundle.p1.m1.v1", "model": {"id": "m1", "name": "rook/main"}}}}},
            )
        return httpx.Response(404)

    def artifact_handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, content=bundle_files[request.url.path.lstrip("/")])

    def factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(api_handler),
            artifact_transport=httpx.MockTransport(artifact_handler),
        )

    # Online env probe resolves userId + principalKey cleanly
    env_acc = await handle_speckle_accounts(
        {},
        env={"ROOK_SPECKLE_SERVER": "https://app.speckle.systems", "ROOK_SPECKLE_TOKEN": "tok-env", "SPECKLE_USERDATA_PATH": str(tmp_path / "empty")},
        client_factory=factory,
        probe_env=True,
    )
    assert env_acc["success"] and env_acc["data"]["accounts"][0]["userId"] == "uid-env"
    assert env_acc["data"]["accounts"][0]["identityState"] == "resolved"

    # Mismatched model_id in query must be refused
    bad_model = await handle_speckle_query(
        {"project_id": "p1", "model_id": "wrong-model", "version_id": "v1"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert bad_model["success"] is False
    assert bad_model["data"]["errorCode"] == "unauthorized"

    assert (await handle_speckle_projects({}, env=env, data_root=data_root, client_factory=factory))["success"]
    assert (await handle_speckle_models({"project_id": "p1"}, env=env, data_root=data_root, client_factory=factory))["success"]
    assert (await handle_speckle_versions({"project_id": "p1", "model_id": "m1"}, env=env, data_root=data_root, client_factory=factory))["success"]

    q_res = await handle_speckle_query(
        {"project_id": "p1", "model_id": "m1", "version_id": "v1", "filters": [{"field": "category", "op": "eq", "value": "Walls"}]},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert q_res["success"] and q_res["data"]["count"] == 1

    d_res = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v1", "target_version_id": "v1"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert d_res["success"] and d_res["data"]["summary"]["unchangedCount"] == 1

    st_before = await handle_speckle_status({}, env=env, data_root=data_root)
    assert st_before["success"] and st_before["data"]["cachedBundleCount"] == 1

    # Project-level revocation excludes p1's cached bundle from speckle_status count
    storage_1 = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    record_revocation(storage_1, project_id="p1", reason="revoked", status_code=403)
    st_after = await handle_speckle_status({}, env=env, data_root=data_root)
    assert st_after["success"] and st_after["data"]["cachedBundleCount"] == 0
    assert st_after["data"]["projectAccessState"] == "unverified_offline"
    assert st_after["data"]["stale"] == "unknown"


@pytest.mark.asyncio
async def test_lineage_conflict_status_identity_check_and_offline_stale_unknown(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )

    gr = build_graphroots_computational_record(
        gh_document_id="gh-1",
        document_hash="doc-hash",
        graphroots_document_id="gr-doc",
        graphroots_version_id="gr-ver",
        nodes=[],
        ports=[],
        edges=[],
        libraries=[],
    )
    write_lineage_sidecar(
        storage,
        build_lineage_sidecar(
            storage=storage,
            operation_id="op-c",
            project_id="p1",
            model_id="m1",
            version_id="v1",
            payload_format="graphql_legacy",
            units="m",
            graphroots=gr,
        ),
    )

    scenario = "conflict"

    def api_handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "activeUser { id" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-WRONG", "email": "x@y.z", "name": "Wrong"}}})
        if "version(" in q:
            # Legacy version missing model.id must be rejected!
            return httpx.Response(200, json={"data": {"project": {"version": {"id": "v-nomodel", "referencedObject": "obj123"}}}})
        items = []
        if scenario == "conflict":
            items = [{"id": "v2", "message": "rook-op:op-c"}]
        elif scenario == "duplicate":
            items = [
                {"id": "v1", "message": "rook-op:op-c"},
                {"id": "v2", "message": "rook-op:op-c"},
            ]
        elif scenario == "missing_marker":
            items = [{"id": "v1", "message": "manual edit"}]
        return httpx.Response(
            200,
            json={"data": {"project": {"model": {"id": "m1", "versions": {"cursor": None, "items": items}}}}},
        )

    def factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(api_handler),
        )

    # 1. Lineage conflict (sidecar v1 + marker on v2)
    res_conf = await handle_speckle_lineage(
        {"project_id": "p1", "model_id": "m1", "operation_id": "op-c", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_conf["success"] is True
    assert res_conf["data"]["reconciliationState"] == "conflicting_remote_evidence"
    assert res_conf["data"]["stale"] == "unknown"

    # 2. Duplicate markers with sidecar
    scenario = "duplicate"
    res_dup = await handle_speckle_lineage(
        {"project_id": "p1", "model_id": "m1", "operation_id": "op-c", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_dup["success"] is True
    assert res_dup["data"]["reconciliationState"] == "ambiguous_remote_markers"

    # 3. Recorded version present without operation marker
    scenario = "missing_marker"
    res_miss = await handle_speckle_lineage(
        {"project_id": "p1", "model_id": "m1", "operation_id": "op-c", "online": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_miss["success"] is True
    assert res_miss["data"]["reconciliationState"] == "marker_missing_on_recorded_version"

    # 4. Missing model.id on online query version must fail closed
    res_nomod = await handle_speckle_query(
        {"project_id": "p1", "model_id": "m1", "version_id": "v-nomodel"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_nomod["success"] is False
    assert res_nomod["data"]["errorCode"] == "unauthorized"

    # 5. speckle_accounts defaults to probing env account when no Desktop account
    res_env = await handle_speckle_accounts(
        {},
        env={"ROOK_SPECKLE_SERVER": "https://app.speckle.systems", "ROOK_SPECKLE_TOKEN": "tok-env", "SPECKLE_USERDATA_PATH": str(tmp_path / "empty")},
        client_factory=factory,
    )
    assert res_env["success"] is True
    assert res_env["data"]["accounts"][0]["userId"] == "uid-WRONG"
    assert res_env["data"]["accounts"][0]["principalKey"] != ""

    # 6. speckle_status(require_online_auth=True) rejects mismatched activeUser.id vs bound uid-1
    res_mismatch = await handle_speckle_status(
        {"require_online_auth": True},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_mismatch["success"] is False
    assert res_mismatch["data"]["errorCode"] == "unauthorized"

    # 7. Empty envelope alone exceeding max_response_bytes fails with response_limit_exceeded
    empty_match = await handle_speckle_query(
        {"project_id": "p" * 400, "model_id": "m1", "version_id": "v-nomodel"},
        env=env,
        data_root=data_root,
        max_response_bytes=100,
        client_factory=lambda acct, st: SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(
                lambda req: httpx.Response(
                    200,
                    json={
                        "data": {
                            "project": {
                                "version": {
                                    "id": "v-ok",
                                    "referencedObject": "obj-1",
                                    "model": {"id": "m1"},
                                }
                            }
                        }
                    },
                )
                if "version(" in req.content.decode("utf-8")
                else httpx.Response(200, json={"data": {"project": {"object": {"id": "obj-1", "data": {}}}}})
            ),
        ),
    )
    assert empty_match["success"] is False
    assert empty_match["data"]["errorCode"] == "response_limit_exceeded"
