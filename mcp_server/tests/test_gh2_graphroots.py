"""Tests for Slice 3 Phase 3.1: GraphRoots v2 vectors, routing, Strangler Fig parity, and transport."""

from __future__ import annotations

import asyncio
import json
import os
import subprocess
import sys
from pathlib import Path
from unittest.mock import patch

import httpx
import pytest

from rook import dispatch_registry, server, targeting
from rook.agent.external_mcp import collect_wire_dispatch_evidence
from rook.gh2_graphroots import (
    CLUSTER_VERSION_NAMESPACE,
    DOCUMENT_VERSION_NAMESPACE,
    ExtensionPropertiesValidator,
    GraphQlSnapshotEncoder,
    GraphRootsValidationError,
    ImportSnapshotValidator,
    uuid5_bytes,
    uuid5_text,
)
from rook.mcp_tool_profiles import PUBLIC_LEAN_TOOL_NAMES, PUBLIC_READONLY_TOOL_NAMES

_REPO_ROOT = Path(__file__).resolve().parents[2]
_VECTORS_DIR = _REPO_ROOT / "gh2" / "contracts" / "graphroots-vectors"


def _inst(port: int, pid: int, name: str, major: int = 9) -> dict:
    inst = {
        "host": "127.0.0.1",
        "port": port,
        "processId": pid,
        "pluginType": "native",
        "hostGenerationId": f"gen-{pid}",
        "documentName": name,
        "rhinoMajorVersion": major,
    }
    if major >= 9:
        inst["capabilities"] = {
            "hostGenerationId": f"gen-{pid}",
            "rhinoMajorVersion": major,
            "domainSummary": [
                {"domainId": "gh2.bridge", "ready": True, "state": "ready", "reasonCode": "gh2_bridge_registered"}
            ],
        }
    return inst


@pytest.fixture(autouse=True)
def _reset_targeting():
    targeting.reset_targeting_state_for_tests()
    yield
    targeting.reset_targeting_state_for_tests()


def test_uuid5_vectors_match_shared_corpus():
    data = json.loads((_VECTORS_DIR / "uuid5_vectors.json").read_text(encoding="utf-8"))
    assert data["namespaces"]["documentVersion"] == str(DOCUMENT_VERSION_NAMESPACE)
    assert data["namespaces"]["clusterVersion"] == str(CLUSTER_VERSION_NAMESPACE)
    for case in data["cases"]:
        ns_str = case["namespace"]
        ns = DOCUMENT_VERSION_NAMESPACE if ns_str == str(DOCUMENT_VERSION_NAMESPACE) else CLUSTER_VERSION_NAMESPACE
        if case["kind"] == "utf8":
            assert uuid5_text(ns, case["input"]) == case["expected"], case["name"]
        else:
            assert uuid5_bytes(ns, bytes.fromhex(case["inputHex"])) == case["expected"], case["name"]


def test_extension_vectors_match_shared_corpus():
    data = json.loads((_VECTORS_DIR / "extension_vectors.json").read_text(encoding="utf-8"))
    for case in data["cases"]:
        if case["valid"]:
            actual = ExtensionPropertiesValidator.validate_and_flatten(case["extensions"], case["entityType"])
            assert actual == case["expectedFlattened"], case["name"]
        else:
            with pytest.raises(GraphRootsValidationError):
                ExtensionPropertiesValidator.validate_and_flatten(case["extensions"], case["entityType"])


def test_snapshot_validation_vectors_and_dense_entity_cap():
    data = json.loads((_VECTORS_DIR / "snapshot_validation_vectors.json").read_text(encoding="utf-8"))
    for case in data["cases"]:
        if case["valid"]:
            ImportSnapshotValidator.validate(case["snapshot"])
        else:
            with pytest.raises(GraphRootsValidationError):
                ImportSnapshotValidator.validate(case["snapshot"])

    # Dense cap 100,000 pass vs 100,001 across nested cluster reject
    root_ver = "11111111-1111-5111-8111-111111111111"
    child_ver = "22222222-2222-5222-8222-222222222222"

    def _build_cap(root_count: int, child_count: int) -> dict:
        nodes = [
            {"documentId": "dr", "versionId": root_ver, "nodeId": f"r-{i}", "origin": "grasshopper", "typeId": "t1"}
            for i in range(root_count)
        ] + [
            {"documentId": "dc", "versionId": child_ver, "nodeId": f"c-{i}", "origin": "grasshopper", "typeId": "t1"}
            for i in range(child_count)
        ]
        return {
            "documents": [
                {"documentId": "dr", "versionId": root_ver, "origin": "grasshopper", "isNested": False},
                {"documentId": "dc", "versionId": child_ver, "origin": "grasshopper", "isNested": True},
            ],
            "nodes": nodes,
            "ports": [],
            "edges": [],
            "groupMemberships": [],
            "nests": [
                {
                    "parentDocumentId": "dr",
                    "parentVersionId": root_ver,
                    "childDocumentId": "dc",
                    "childVersionId": child_ver,
                }
            ],
            "libraries": [],
            "libraryVersions": [],
            "nodeTypes": [{"origin": "grasshopper", "typeId": "t1"}],
            "usedBy": [],
        }

    ImportSnapshotValidator.validate(_build_cap(99_990, 10))
    with pytest.raises(GraphRootsValidationError) as exc_info:
        ImportSnapshotValidator.validate(_build_cap(99_990, 11))
    assert exc_info.value.code == "result_too_large"


def test_graphql_encoding_vectors_match_shared_corpus():
    data = json.loads((_VECTORS_DIR / "graphql_encoding_vectors.json").read_text(encoding="utf-8"))
    actual = GraphQlSnapshotEncoder.encode(data["portableSnapshot"])
    assert actual == data["expectedGraphQlInput"]


def test_strangler_fig_registration_profiles_and_fresh_process(monkeypatch):
    slice3 = {"gh2_graphroots_snapshot", "gh2_graphroots_push", "gh2_provenance"}
    evidence = collect_wire_dispatch_evidence("rook.server")
    assert slice3 <= set(evidence.names)
    assert slice3 <= set(dispatch_registry.TOOL_HANDLERS)

    monkeypatch.delenv("ROOK_ENABLE_INTERACTIVE_COMMAND_LEARNING", raising=False)
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    full_names = {t.name for t in asyncio.run(server.list_tools())}
    assert slice3 <= full_names
    assert {"gh2_graphroots_snapshot", "gh2_provenance"} <= PUBLIC_READONLY_TOOL_NAMES
    assert "gh2_graphroots_push" not in PUBLIC_READONLY_TOOL_NAMES
    assert slice3.isdisjoint(PUBLIC_LEAN_TOOL_NAMES)

    # Fresh subprocess check to ensure server startup registers handlers cleanly without pre-imports.
    code = (
        "import asyncio, json; "
        "from rook import dispatch_registry, server; "
        "tools = {t.name for t in asyncio.run(server.list_tools())}; "
        "print(json.dumps({'handlers': sorted(dispatch_registry.TOOL_HANDLERS), 'slice3_in_list': sorted({'gh2_graphroots_snapshot','gh2_graphroots_push','gh2_provenance'} & tools)}))"
    )
    env = dict(os.environ)
    env["PYTHONPATH"] = str(_REPO_ROOT / "mcp_server" / "src")
    proc = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, check=True, env=env)
    parsed = json.loads(proc.stdout.strip().splitlines()[-1])
    assert slice3 <= set(parsed["handlers"])
    assert set(parsed["slice3_in_list"]) == slice3


def test_readonly_wall_blocks_graphroots_push_direct_and_via_meta(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    direct = json.loads(asyncio.run(server.call_tool("gh2_graphroots_push", {"snapshot": {"documents": []}}))[0].text.removeprefix("Error: "))
    assert direct["code"] == "tool_profile_blocked"
    assert direct["tool"] == "gh2_graphroots_push"

    meta = json.loads(
        asyncio.run(
            server.call_tool("rook_tools_call", {"name": "gh2_graphroots_push", "arguments": {"snapshot": {"documents": []}}})
        )[0].text.removeprefix("Error: ")
    )
    assert meta["code"] == "tool_profile_blocked"
    assert meta["tool"] == "gh2_graphroots_push"


@pytest.mark.asyncio
async def test_mode_aware_routing_two_sessions_and_context_pinning(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    inst1 = _inst(50001, 1111, "A.3dm", major=9)
    inst2 = _inst(50002, 2222, "B.3dm", major=9)

    with patch("rook.targeting.discover_instances", return_value=[inst1, inst2]):
        # Live snapshot without selector refuses multiple_rhino_instances instead of silently picking instance 0
        raw = await server.call_tool("gh2_graphroots_snapshot", {"doc_identity": "11111111-1111-4111-8111-111111111111"})
        payload = json.loads(raw[0].text.removeprefix("Error: "))
        assert payload["error"] == "multiple_rhino_instances"

        # Offline path rejects session even while 2 instances exist
        raw_off_s = await server.call_tool("gh2_graphroots_snapshot", {"path": str(tmp_path / "a.ghz"), "session": "rhino-2222"})
        payload_off_s = json.loads(raw_off_s[0].text.removeprefix("Error: "))
        assert payload_off_s["error"] == "session_not_targetable"

        # Explicit session="rhino-2222" pins non-null port=50002 + verified_instance into DispatchContext
        seen_calls: list[dict] = []

        async def _fake_call_rhino(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
            seen_calls.append({"endpoint": endpoint, "port": port, "verified_instance": verified_instance, "payload": payload})
            return {
                "success": True,
                "data": {
                    "snapshotToken": "tok-1",
                    "docIdentity": "11111111-1111-4111-8111-111111111111",
                    "versionId": "22222222-2222-5222-8222-222222222222",
                    "epoch": 3,
                    "versionBasis": "canonical_live_graph",
                    "extractionSource": "live_rhino9",
                    "section": "documents",
                    "items": [
                        {
                            "documentId": "11111111-1111-4111-8111-111111111111",
                            "versionId": "22222222-2222-5222-8222-222222222222",
                            "origin": "grasshopper",
                            "isNested": False,
                        }
                    ],
                    "hasMore": False,
                    "nextCursor": None,
                },
            }

        with patch("rook.server.call_rhino", side_effect=_fake_call_rhino):
            raw_pinned = await server.call_tool(
                "gh2_graphroots_snapshot",
                {"doc_identity": "11111111-1111-4111-8111-111111111111", "session": "rhino-2222"},
            )
            ok_data = json.loads(raw_pinned[0].text)
            assert ok_data["snapshot"]["documents"][0]["versionId"] == "22222222-2222-5222-8222-222222222222"
            assert seen_calls[0]["port"] == 50002
            assert seen_calls[0]["verified_instance"]["processId"] == 2222

    # Offline invalid-zip path runs cleanly with zero Rhino instances and returns ghz_reader_refused
    sample_ghz = tmp_path / "sample.ghz"
    sample_ghz.write_bytes(b"placeholder")
    with patch("rook.targeting.discover_instances", return_value=[]):
        raw_zero = await server.call_tool("gh2_graphroots_snapshot", {"path": str(sample_ghz)})
        zero_err = json.loads(raw_zero[0].text.removeprefix("Error: "))
        assert zero_err["error"] == "ghz_reader_refused"
        assert zero_err["refusalCode"] == "not_a_zip"


@pytest.mark.asyncio
async def test_provenance_verify_live_fallback_vs_refusal(monkeypatch):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)

    # 1. Zero instances -> clean offline fallback
    with patch("rook.targeting.discover_instances", return_value=[]):
        res = json.loads((await server.call_tool("gh2_provenance", {"verify_live": True}))[0].text)
        assert res["fallbackApplied"] is True
        assert res["fallbackReason"] == "rhino9_not_running"

    # 2. Sole Rhino 8 unselected -> clean offline fallback
    with patch("rook.targeting.discover_instances", return_value=[_inst(50008, 8888, "R8.3dm", major=8)]):
        res = json.loads((await server.call_tool("gh2_provenance", {"verify_live": True}))[0].text)
        assert res["fallbackApplied"] is True
        assert res["fallbackReason"] == "rhino9_unavailable_only_rhino8"

    # 3. Two instances -> refuse loudly, never silently fall back
    with patch("rook.targeting.discover_instances", return_value=[_inst(50001, 1, "A.3dm", 9), _inst(50002, 2, "B.3dm", 9)]):
        err = json.loads((await server.call_tool("gh2_provenance", {"verify_live": True}))[0].text.removeprefix("Error: "))
        assert err["error"] == "multiple_rhino_instances"

    # 4. Panel config error -> refuse loudly, never silently fall back
    targeting._PANEL_TARGET_CONFIG_ERROR = {"error": "panel_target_config_error", "message": "corrupt"}
    err_panel = json.loads((await server.call_tool("gh2_provenance", {"verify_live": True}))[0].text.removeprefix("Error: "))
    assert err_panel["error"] == "panel_target_config_error"


@pytest.mark.asyncio
async def test_live_snapshot_oversized_600kib_overflow_recovery(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    overflow_dir = tmp_path / "data" / "snapshot-overflow"
    overflow_dir.mkdir(parents=True, exist_ok=True)
    overflow_file = overflow_dir / "tok-ov.json"
    big_source = "x" * 615_000
    full_snap = json.loads((_VECTORS_DIR / "graphql_encoding_vectors.json").read_text(encoding="utf-8"))["portableSnapshot"]
    full_snap["nodes"][1]["source"] = big_source
    overflow_file.write_text(json.dumps(full_snap), encoding="utf-8")

    inst9 = _inst(50009, 9999, "R9.3dm", major=9)

    async def _overflow_call(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "snapshotToken": "tok-ov",
                "docIdentity": "doc-1",
                "versionId": "11111111-1111-5111-8111-111111111111",
                "epoch": 1,
                "versionBasis": "canonical_live_graph",
                "extractionSource": "live_rhino9",
                "overflowFilePath": str(overflow_file),
                "hasMore": False,
            },
        }

    with patch("rook.targeting.discover_instances", return_value=[inst9]), patch("rook.server.call_rhino", side_effect=_overflow_call):
        res = json.loads((await server.call_tool("gh2_graphroots_snapshot", {"doc_identity": "doc-1"}))[0].text)
        assert len(res["snapshot"]["nodes"][1]["source"]) == 615_000
        assert not overflow_file.exists()


@pytest.mark.asyncio
async def test_push_output_path_no_network_containment_and_partial_graphql_security(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "data"
    data_dir.mkdir(parents=True, exist_ok=True)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    snap = json.loads((_VECTORS_DIR / "graphql_encoding_vectors.json").read_text(encoding="utf-8"))["portableSnapshot"]

    # 1. output_path alone writes atomically with ZERO network calls
    out_file = tmp_path / "exports" / "snap.json"
    with patch("httpx.AsyncClient") as mocked_client:
        res = json.loads((await server.call_tool("gh2_graphroots_push", {"snapshot": snap, "output_path": str(out_file)}))[0].text)
        mocked_client.assert_not_called()
        assert res["fileResult"]["ok"] is True
        assert out_file.is_file()

    # 2. Cannot write inside ROOK_GH2_DATA_DIR
    protected = data_dir / "trusted-roots.json"
    err = json.loads(
        (await server.call_tool("gh2_graphroots_push", {"snapshot": snap, "output_path": str(protected)}))[0].text.removeprefix("Error: ")
    )
    assert err["fileResult"]["ok"] is False
    assert err["fileResult"]["error"] == "protected_rook_path"

    # 3. Remote URL blocked by default; HTTP non-SSL remote blocked even with allow=1
    monkeypatch.delenv("ROOK_GRAPHROOTS_ALLOW_REMOTE", raising=False)
    err_remote = json.loads(
        (await server.call_tool("gh2_graphroots_push", {"snapshot": snap, "graphql_url": "https://example.com/graphql"}))[0].text.removeprefix("Error: ")
    )
    assert err_remote["graphqlResult"]["ok"] is False
    assert err_remote["graphqlResult"]["error"] == "remote_graphql_blocked"

    # 4. Combined push + HTTP 200 GraphQL "errors" returns partial success + checks headers + follow_redirects=False
    seen_clients: list[dict] = []

    class _FakeResp:
        status_code = 200
        text = ""

        @staticmethod
        def json():
            return {"errors": [{"message": "constraint failed", "extensions": {"code": "BAD_GRAPH"}}]}

    class _FakeAsyncClient:
        def __init__(self, *, follow_redirects=None, timeout=None, trust_env=None):
            seen_clients.append({"follow_redirects": follow_redirects, "timeout": timeout, "trust_env": trust_env})

        async def __aenter__(self):
            return self

        async def __aexit__(self, *args):
            return False

        async def post(self, url, json=None, headers=None):
            seen_clients[-1]["url"] = url
            seen_clients[-1]["headers"] = headers
            return _FakeResp()

    out_file2 = tmp_path / "exports" / "snap2.json"
    with patch("rook.gh2_graphroots.graphql_client.httpx.AsyncClient", _FakeAsyncClient):
        combined_err = json.loads(
            (
                await server.call_tool(
                    "gh2_graphroots_push",
                    {
                        "snapshot": snap,
                        "output_path": str(out_file2),
                        "push_graphql": True,
                        "graphql_url": "http://127.0.0.1:5088/graphql",
                    },
                )
            )[0].text.removeprefix("Error: ")
        )
        assert combined_err["fileResult"]["ok"] is True
        assert out_file2.is_file()
        assert combined_err["graphqlResult"]["ok"] is False
        assert combined_err["graphqlResult"]["error"] == "BAD_GRAPH"
        assert seen_clients[0]["follow_redirects"] is False
        assert seen_clients[0]["trust_env"] is False
        assert list(seen_clients[0]["headers"].keys()) == ["Content-Type"]


@pytest.mark.asyncio
async def test_verified_instance_rejects_unready_gh2_bridge_and_spoofed_overflow_path(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    # 1. Unready gh2.bridge instance must be rejected before call_rhino runs
    unready_r9 = _inst(50009, 9999, "R9.3dm", major=9)
    unready_r9["capabilities"]["domainSummary"] = [
        {"domainId": "gh2.bridge", "ready": False, "state": "degraded", "reasonCode": "gh2_not_loaded"}
    ]
    with (
        patch("rook.targeting.discover_instances", return_value=[unready_r9]),
        patch("rook.bridge.discover_instances", return_value=[unready_r9]),
        patch("rook.server.call_rhino") as mocked_rhino,
    ):
        raw_unready = await server.call_tool("gh2_graphroots_snapshot", {"doc_identity": "doc-1"})
        assert raw_unready[0].text.startswith("Error: ")
        err_unready = json.loads(raw_unready[0].text.removeprefix("Error: "))
        assert err_unready.get("error")
        mocked_rhino.assert_not_called()

    # 2. Spoofed snapshot overflowFilePath outside snapshot-overflow/ must fail WITHOUT unlinking target
    victim = tmp_path / "victim.json"
    victim.write_text('{"secret": true}', encoding="utf-8")
    ready_r9 = _inst(50009, 9999, "R9.3dm", major=9)
    traversal = (tmp_path / "data" / "snapshot-overflow" / ".." / ".." / "victim.json")

    for bad_path in (str(victim), str(traversal)):
        async def _spoofed_ov(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None, _p=bad_path):
            return {
                "success": True,
                "data": {
                    "snapshotToken": "tok-spoof",
                    "docIdentity": "doc-1",
                    "versionId": "11111111-1111-5111-8111-111111111111",
                    "overflowFilePath": _p,
                    "hasMore": False,
                },
            }

        with (
            patch("rook.targeting.discover_instances", return_value=[ready_r9]),
            patch("rook.bridge.discover_instances", return_value=[ready_r9]),
            patch("rook.server.call_rhino", side_effect=_spoofed_ov),
        ):
            raw_sp = await server.call_tool("gh2_graphroots_snapshot", {"doc_identity": "doc-1"})
            err_sp = json.loads(raw_sp[0].text.removeprefix("Error: "))
            assert err_sp["error"] == "invalid_overflow_path"
            assert victim.is_file()


@pytest.mark.asyncio
async def test_graphql_client_trust_env_loopback_vs_remote(monkeypatch):
    monkeypatch.setenv("ROOK_GRAPHROOTS_ALLOW_REMOTE", "1")
    snap = json.loads((_VECTORS_DIR / "graphql_encoding_vectors.json").read_text(encoding="utf-8"))["portableSnapshot"]
    from rook.gh2_graphroots import graphql_client

    recorded_clients: list[dict] = []

    class _FakeResp:
        status_code = 200
        text = ""

        @staticmethod
        def json():
            return {"data": {"importSnapshot": {"ok": True}}}

    class _RecordingClient:
        def __init__(self, *, follow_redirects=None, timeout=None, trust_env=None):
            recorded_clients.append({"follow_redirects": follow_redirects, "trust_env": trust_env})

        async def __aenter__(self):
            return self

        async def __aexit__(self, *args):
            return False

        async def post(self, url, json=None, headers=None):
            recorded_clients[-1]["url"] = url
            return _FakeResp()

    with patch("rook.gh2_graphroots.graphql_client.httpx.AsyncClient", _RecordingClient):
        for loopback_url in (
            "http://127.0.0.1:5000/graphql",
            "http://localhost:5000/graphql",
            "http://[::1]:5000/graphql",
        ):
            res_lb = await graphql_client.import_snapshot_graphql(snap, graphql_url=loopback_url)
            assert res_lb["ok"] is True
            assert recorded_clients[-1]["trust_env"] is False

        res_remote = await graphql_client.import_snapshot_graphql(snap, graphql_url="https://graphroots.example.com/graphql")
        assert res_remote["ok"] is True
        assert recorded_clients[-1]["trust_env"] is True


def test_append_external_artifact_refs_idempotent_non_creating_and_isolated(tmp_path):
    import sqlite3
    from rook.gh2_graphroots import ledger

    root_no_db = tmp_path / "empty_gh2_root"
    sample_ref = {
        "system": "speckle",
        "canonicalOrigin": "https://app.speckle.systems",
        "projectId": "proj-1",
        "modelId": "mod-1",
        "versionId": "ver-1",
        "applicationId": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
        "operationId": "op-1",
    }

    # 1. Missing ledger DB must return no_ledger WITHOUT creating any files or directories
    res_no = ledger.append_external_artifact_refs({"aid-1": [sample_ref]}, storage_root=root_no_db)
    assert res_no["status"] == "no_ledger"
    assert not root_no_db.exists()

    # 2. Legacy DB without external_artifact_refs_json column returns incompatible_schema
    legacy_root = tmp_path / "legacy_gh2_root"
    legacy_db = ledger.provenance_db_path(legacy_root)
    legacy_db.parent.mkdir(parents=True, exist_ok=True)
    with sqlite3.connect(legacy_db) as conn:
        conn.execute("CREATE TABLE baked_artifacts (artifact_id TEXT PRIMARY KEY)")
        conn.commit()
    res_incompat = ledger.append_external_artifact_refs({"aid-1": [sample_ref]}, storage_root=legacy_root)
    assert res_incompat["status"] == "incompatible_schema"

    # 3. Real schema: idempotent merge + corrupt JSON row isolation + missing AID reporting
    real_root = tmp_path / "real_gh2_root"
    db_path = ledger.provenance_db_path(real_root)
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(db_path)
    try:
        ledger.ensure_writable_schema(conn)
        conn.execute(
            """
            INSERT INTO executions (
                execution_id, doc_id, version_id, version_basis, extraction_source,
                rhino_doc_serial, update_mode, stamp_provenance, inputs_digest_sha256,
                inputs_json, rhino_refs_json, deleted_rhino_guids_json, warnings_json,
                stamp_warnings_json, baked_count, replaced_count, removed_count, skipped_count,
                created_utc
            )
            VALUES (
                'exec-1', 'doc-1', 'ver-1', 'v2', 'test',
                1, 'replace', 1, 'digest-1',
                '[]', '[]', '[]', '[]',
                '[]', 2, 0, 0, 0,
                '2026-12-10T00:00:00Z'
            )
            """
        )
        conn.execute(
            """
            INSERT INTO baked_artifacts (
                artifact_id, execution_id, doc_id, version_id, rhino_doc_serial,
                rhino_object_guid, source_object_id, source_param_id, stamped_userstring,
                external_artifact_refs_json, created_utc
            )
            VALUES
              ('11111111-1111-1111-1111-111111111111', 'exec-1', 'doc-1', 'ver-1', 1, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', 'src-1', 'param-1', 1, '[]', '2026-12-10T00:00:00Z'),
              ('22222222-2222-2222-2222-222222222222', 'exec-1', 'doc-1', 'ver-1', 1, 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', 'src-2', 'param-1', 1, '{not-json', '2026-12-10T00:00:00Z')
            """
        )
        conn.commit()
    finally:
        conn.close()

    res1 = ledger.append_external_artifact_refs(
        {
            "11111111-1111-1111-1111-111111111111": [sample_ref],
            "22222222-2222-2222-2222-222222222222": [sample_ref],
            "33333333-3333-3333-3333-333333333333": [sample_ref],
        },
        storage_root=real_root,
    )
    assert res1["status"] == "committed"
    assert res1["updatedCount"] == 1
    assert res1["alreadyLinkedCount"] == 0
    assert res1["corruptAids"] == ["22222222-2222-2222-2222-222222222222"]
    assert res1["missingAids"] == ["33333333-3333-3333-3333-333333333333"]

    art1, _ex, exists = ledger.lookup_artifact(
        artifact_id="11111111-1111-1111-1111-111111111111",
        storage_root=real_root,
    )
    assert exists is True
    assert art1 is not None and len(art1["externalArtifactRefs"]) == 1
    assert art1["externalArtifactRefs"][0]["versionId"] == "ver-1"

    # Repeat call is idempotent
    res2 = ledger.append_external_artifact_refs(
        {"11111111-1111-1111-1111-111111111111": [sample_ref]},
        storage_root=real_root,
    )
    assert res2["status"] == "committed"
    assert res2["updatedCount"] == 0
    assert res2["alreadyLinkedCount"] == 1
