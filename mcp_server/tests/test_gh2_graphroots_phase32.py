"""Phase 3.2 tests: recoverable bake receipts, bounded aid stamps, sidecar-safe SQLite & staleness."""

from __future__ import annotations

import hashlib
import json
import sqlite3
import uuid
from pathlib import Path
from unittest.mock import patch

import pytest

from rook import bridge, server, targeting
from rook.gh2_graphroots import ledger, models


def _inst9(port: int = 50009, pid: int = 9001, doc_title: str = "Phase32.3dm") -> dict:
    return {
        "host": "127.0.0.1",
        "port": port,
        "processId": pid,
        "pluginType": "native",
        "rhinoMajorVersion": 9,
        "rhinoVersion": "9.1",
        "activeDocTitle": doc_title,
        "capabilities": {
            "hostGenerationId": "gen-r9-p32",
            "rhinoMajorVersion": 9,
            "domainSummary": [
                {"domainId": "gh2.bridge", "ready": True, "state": "ready", "reasonCode": "gh2_bridge_registered"}
            ],
        },
    }


def _make_receipt(
    *,
    execution_id: str,
    doc_id: str,
    version_id: str,
    rhino_obj_guid: str,
    source_obj_id: str | None = None,
    source_param_id: str | None = None,
    bake_key: str | None = "k1",
    update_mode: str = "replace",
    stamp_provenance: bool = True,
    stamped_userstring: bool = True,
    stamp_error: str | None = None,
    version_basis: str = "canonical_live_graph",
    source_file_path: str | None = None,
    source_file_sha256: str | None = None,
    inputs_digest: str | None = None,
    output_geom_sha: str | None = None,
    rhino_refs: list[dict] | None = None,
    deleted_guids: list[str] | None = None,
    layer: str = "Default",
    created_utc: str = "2026-12-09T12:00:00Z",
) -> dict:
    src_obj = source_obj_id or str(uuid.uuid4())
    src_param = source_param_id or str(uuid.uuid4())
    aid = models.compute_artifact_id(execution_id, rhino_obj_guid)
    stamp_warnings = [f"Failed stamping '{rhino_obj_guid}': {stamp_error}"] if stamp_error else []
    return {
        "executionId": execution_id,
        "operationId": f"op-{execution_id[:8]}",
        "gh2DocIdentity": doc_id,
        "versionId": version_id,
        "versionBasis": version_basis,
        "extractionSource": "live_rhino9",
        "sourceFilePath": source_file_path,
        "sourceFileSha256": source_file_sha256,
        "epoch": 4,
        "solveGeneration": 6,
        "solveId": "sol-1",
        "solveState": "settled",
        "rhinoDocSerial": 7,
        "rhinoUndoSerial": 101,
        "bakeKey": bake_key,
        "updateMode": update_mode,
        "layer": layer,
        "name": "baked-item",
        "stampProvenance": stamp_provenance,
        "changed": True,
        "bakedCount": 1,
        "replacedCount": 1 if deleted_guids else 0,
        "removedCount": 0,
        "skippedCount": 0,
        "inputsDigestSha256": inputs_digest or ("a" * 64),
        "createdUtc": created_utc,
        "warnings": [],
        "stampWarnings": stamp_warnings,
        "inputs": [{"nodeId": src_obj, "kind": "slider", "digestSha256": "b" * 64, "summaryJson": "{}"}],
        "rhinoRefs": rhino_refs or [],
        "deletedRhinoGuids": deleted_guids or [],
        "bakedArtifacts": [
            {
                "artifactId": aid,
                "rhinoObjectGuid": rhino_obj_guid,
                "sourceObjectId": src_obj,
                "sourceParamId": src_param,
                "bakeKey": bake_key,
                "treePath": "{0;0}",
                "leafIndex": 0,
                "layer": layer,
                "name": "baked-item",
                "geometryType": "Brep",
                "outputGeometrySha256": output_geom_sha or ("c" * 64),
                "stampedUserString": stamped_userstring,
                "stampError": stamp_error,
                "stampUtf8Bytes": 215 if stamped_userstring else None,
                "externalArtifactRefs": [],
            }
        ],
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("lookup", ["committed", "unavailable", "other_execution", "in_progress"])
async def test_lost_bake_response_preserves_execution_id_and_checks_commit(monkeypatch, tmp_path, lookup):
    from rook.gh2_graphroots.service import dispatch_gh2_bake

    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    instance = _inst9()
    doc_id = str(uuid.uuid4())
    calls = []

    async def host(endpoint, method, payload, **kwargs):
        calls.append((endpoint, payload["execution_id"]))
        if endpoint == "/gh2/bake":
            if lookup == "in_progress":
                return {"success": False, "data": {
                    "error": "ui_dispatch_in_progress", "changed": None, "operationId": "op-1",
                    "nextAction": "Poll gh2_status before retrying.",
                }}
            return {"success": False, "data": {"code": "rook_native_request_timeout"}}
        assert payload["action"] == "fetch_execution_receipt"
        if lookup == "in_progress":
            return {"success": False, "data": {"error": "receipt_not_found"}}
        if lookup == "unavailable":
            return {"success": False, "data": "response could not be decoded"}
        summary = {
            "executionId": payload["execution_id"] if lookup == "committed" else str(uuid.uuid4()),
            "gh2DocIdentity": doc_id, "operationId": "op-1", "bakedCount": 2,
        }
        return {"success": True, "data": {"summaryOnly": True, "summary": summary}}

    result = await dispatch_gh2_bake(
        {"doc_identity": doc_id, "expected_epoch": 4, "object_ids": [str(uuid.uuid4())]},
        port=instance["port"], verified_instance=instance, call_rhino_fn=host,
    )
    execution_id = calls[0][1]
    assert calls == [("/gh2/bake", execution_id), ("/gh2/provenance-check", execution_id)]
    data = result["data"]
    assert data["executionId"] == execution_id
    if lookup == "committed":
        assert result["success"] and data["summaryOnly"]
        assert data["bakedCount"] == 2
        assert data["ledgerStatus"] == "summary_only_unrecorded"
    else:
        assert not result["success"] and data["retryable"] is False
        assert data["outcome"] == "indeterminate"
        assert execution_id in data["recoveryHint"]
        if lookup == "in_progress":
            assert data["operationId"] == "op-1" and "gh2_status" in data["nextAction"]


@pytest.mark.asyncio
async def test_bake_pre_dispatch_exec_id_inflight_dropped_response_and_restart_replay(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    obj_id = str(uuid.uuid4())
    rhino_guid = str(uuid.uuid4())
    exec_id = str(uuid.uuid4())
    inst = _inst9()

    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    # 1. Dropped HTTP response after C# committed & wrote pending receipt (with stamp_provenance=False)
    receipt = _make_receipt(
        execution_id=exec_id,
        doc_id=doc_id,
        version_id=ver_id,
        rhino_obj_guid=rhino_guid,
        source_obj_id=obj_id,
        stamp_provenance=False,
        stamped_userstring=False,
    )
    pending_file = ledger.pending_receipt_file_path(exec_id)
    seen_calls: list[dict] = []

    async def _drop_after_commit(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        seen_calls.append({"endpoint": endpoint, "payload": payload})
        if endpoint == "/gh2/bake":
            assert payload["execution_id"] == exec_id
            assert payload["stamp_provenance"] is False
            pending_file.parent.mkdir(parents=True, exist_ok=True)
            pending_file.write_text(json.dumps(receipt), encoding="utf-8")
            raise ConnectionError("socket reset after C# commit")
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt":
            pending_file.unlink(missing_ok=True)
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected endpoint {endpoint}")

    with patch("rook.server.call_rhino", side_effect=_drop_after_commit):
        raw = await server.call_tool(
            "gh2_bake",
            {
                "doc_identity": doc_id,
                "expected_epoch": 4,
                "object_ids": [obj_id],
                "execution_id": exec_id,
                "stamp_provenance": False,
            },
        )
        res = json.loads(raw[0].text)
        assert res["recoveredFromPendingReceipt"] is True
        assert res["executionId"] == exec_id
        assert res["ledgerStatus"] == "recorded"
        assert res["bakedCount"] == 1
        assert not pending_file.exists()

    # 2. Retry same execution_id after ACK + simulated Rhino restart (summaryOnly replay)
    async def _post_restart_replay(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        assert endpoint == "/gh2/bake"
        return {
            "success": True,
            "data": {
                "replayed": True,
                "changed": False,
                "executionId": exec_id,
                "receiptComplete": False,
                "summaryOnly": True,
                "bakedCount": 1,
            },
        }

    with patch("rook.server.call_rhino", side_effect=_post_restart_replay):
        raw_re = await server.call_tool(
            "gh2_bake",
            {
                "doc_identity": doc_id,
                "expected_epoch": 4,
                "object_ids": [obj_id],
                "execution_id": exec_id,
            },
        )
        res_re = json.loads(raw_re[0].text)
        assert res_re["replayed"] is True
        assert res_re["changed"] is False
        assert res_re["ledgerStatus"] == "already_recorded"

    history, db_ok = ledger.list_history(doc_id=doc_id)
    assert db_ok is True
    assert len(history) == 1
    assert history[0]["executionId"] == exec_id
    assert len(history[0]["bakedArtifacts"]) == 1

    # 3. Concurrent in-flight retry with auto-generated pre-dispatch execution_id returns 202 inFlight
    async def _inflight_resp(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        assert endpoint == "/gh2/bake"
        uuid.UUID(payload["execution_id"])  # pre-dispatch UUIDv4 assigned by MCP
        return {
            "success": True,
            "data": {
                "inFlight": True,
                "changed": False,
                "executionId": payload["execution_id"],
                "operationId": "op-running-1",
                "state": "running",
            },
        }

    with patch("rook.server.call_rhino", side_effect=_inflight_resp):
        raw_if = await server.call_tool(
            "gh2_bake",
            {"doc_identity": doc_id, "expected_epoch": 4, "object_ids": [obj_id]},
        )
        res_if = json.loads(raw_if[0].text)
        assert res_if["inFlight"] is True
        assert res_if["changed"] is False


@pytest.mark.asyncio
async def test_504_413_and_600kib_paged_and_overflow_receipt_recovery(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    # Case A: 504 timeout -> live paged fetch across sections <= 512 KiB -> ack_execution_receipt
    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    obj_id = str(uuid.uuid4())
    r_guid = str(uuid.uuid4())
    exec_504 = str(uuid.uuid4())
    full_504 = _make_receipt(execution_id=exec_504, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=r_guid, source_obj_id=obj_id)
    header_504 = {k: v for k, v in full_504.items() if k not in ("inputs", "rhinoRefs", "deletedRhinoGuids", "bakedArtifacts")}
    acks: list[str] = []

    async def _timeout_then_paged(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {"success": False, "data": {"error": "ui_dispatch_in_progress", "changed": True, "operationId": "op-504"}}
        assert endpoint == "/gh2/provenance-check"
        act = payload.get("action")
        if act == "fetch_execution_receipt":
            cur = payload.get("cursor")
            if cur is None:
                return {"success": True, "data": {"executionId": exec_504, "section": "executionHeader", "items": [header_504], "hasMore": True, "nextCursor": "1:0"}}
            if cur == "1:0":
                return {"success": True, "data": {"executionId": exec_504, "section": "inputs", "items": full_504["inputs"], "hasMore": True, "nextCursor": "4:0"}}
            if cur == "4:0":
                return {"success": True, "data": {"executionId": exec_504, "section": "bakedArtifacts", "items": full_504["bakedArtifacts"], "hasMore": False, "nextCursor": None}}
        if act == "ack_execution_receipt":
            acks.append(payload["execution_id"])
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected call {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_timeout_then_paged):
        res_raw = await server.call_tool(
            "gh2_bake",
            {"doc_identity": doc_id, "expected_epoch": 4, "object_ids": [obj_id], "execution_id": exec_504},
        )
        res_504 = json.loads(res_raw[0].text)
        assert res_504["recoveredFromPendingReceipt"] is True
        assert res_504["ledgerStatus"] == "recorded"
        assert acks == [exec_504]

    # Case B: Single 600 KiB oversized artifact + 413 -> overflowFilePath -> SQLite commits & unlinks pending file
    exec_ov = str(uuid.uuid4())
    r_guid_ov = str(uuid.uuid4())
    full_ov = _make_receipt(
        execution_id=exec_ov,
        doc_id=doc_id,
        version_id=ver_id,
        rhino_obj_guid=r_guid_ov,
        source_obj_id=obj_id,
        layer="L" * (615 * 1024),
    )
    ov_path = ledger.pending_receipt_file_path(exec_ov)

    async def _overflow_flow(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {"success": False, "data": {"error": "response_exceeded_1mib_cap", "changed": True}}
        act = payload.get("action")
        if act == "fetch_execution_receipt":
            ov_path.parent.mkdir(parents=True, exist_ok=True)
            ov_path.write_text(json.dumps(full_ov), encoding="utf-8")
            return {"success": True, "data": {"executionId": exec_ov, "overflowFilePath": str(ov_path), "hasMore": False}}
        if act == "ack_execution_receipt":
            ov_path.unlink(missing_ok=True)
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected {payload}")

    with patch("rook.server.call_rhino", side_effect=_overflow_flow):
        res_ov_raw = await server.call_tool(
            "gh2_bake",
            {"doc_identity": doc_id, "expected_epoch": 4, "object_ids": [obj_id], "execution_id": exec_ov},
        )
        res_ov = json.loads(res_ov_raw[0].text)
        assert res_ov["recoveredFromPendingReceipt"] is True
        assert res_ov["ledgerStatus"] == "recorded"
        assert not ov_path.exists()


@pytest.mark.asyncio
async def test_replace_undo_redo_copied_object_and_forced_stamp_failure_staleness(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    doc_id = str(uuid.uuid4())
    ver1 = str(uuid.uuid4())
    ver2 = str(uuid.uuid4())
    src_obj = str(uuid.uuid4())
    src_param = str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    g2 = str(uuid.uuid4())
    exec1 = str(uuid.uuid4())
    exec2 = str(uuid.uuid4())
    ref_guid = str(uuid.uuid4())

    r1 = _make_receipt(
        execution_id=exec1,
        doc_id=doc_id,
        version_id=ver1,
        rhino_obj_guid=g1,
        source_obj_id=src_obj,
        source_param_id=src_param,
        bake_key="panels",
        update_mode="replace",
        inputs_digest="1" * 64,
        output_geom_sha="2" * 64,
        rhino_refs=[{"paramId": src_param, "nodeId": src_obj, "rhinoObjectGuid": ref_guid, "existsInActiveDoc": True, "objectType": "Curve", "geometrySha256": "9" * 64}],
        created_utc="2026-12-09T12:00:00Z",
    )
    r2 = _make_receipt(
        execution_id=exec2,
        doc_id=doc_id,
        version_id=ver1,
        rhino_obj_guid=g2,
        source_obj_id=src_obj,
        source_param_id=src_param,
        bake_key="panels",
        update_mode="replace",
        inputs_digest="1" * 64,
        output_geom_sha="3" * 64,
        deleted_guids=[g1],
        created_utc="2026-12-09T12:05:00Z",
    )
    assert ledger.record_execution_receipt(r1)["ledgerStatus"] == "recorded"
    assert ledger.record_execution_receipt(r2)["ledgerStatus"] == "recorded"

    aid1 = models.compute_artifact_id(exec1, g1)
    aid2 = models.compute_artifact_id(exec2, g2)
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])

    # Scenario A: After Replace -> Rhino Undo restored g1 (exec1 owns bakeKey live, ref & geom match)
    async def _undo_restored_live(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 7,
                "objects": [
                    {
                        "rhinoObjectGuid": g1,
                        "exists": True,
                        "isDeleted": False,
                        "parsedStamp": {"v": 1, "doc": doc_id, "ver": ver1, "exec": exec1, "aid": aid1, "path": "{0;0}", "idx": 0, "bk": "panels"},
                        "liveOutputGeometrySha256": "2" * 64,
                    }
                ],
                "rhinoRefs": [{"rhinoObjectGuid": ref_guid, "exists": True, "geometrySha256": "9" * 64}],
                "bakeKeys": [{"docId": doc_id, "sourceParamId": src_param, "bakeKey": "panels", "aliveOwners": [{"rhinoObjectGuid": g1, "stamped": True, "exec": exec1, "aid": aid1}]}],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver1, "inputsDigestSha256": "1" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_undo_restored_live):
        raw_undo = await server.call_tool("gh2_provenance", {"rhino_object_ids": [g1], "doc_identity": doc_id, "verify_live": True})
        res_undo = json.loads(raw_undo[0].text)
        assert res_undo["status"] == "fresh"
        assert res_undo["objects"][0]["supersededInLedger"] is True
        assert res_undo["objects"][0]["supersededByExecutionId"] == exec2
        assert res_undo["objects"][0]["matchSource"] == "userstring_aid"

    # Scenario B: Redo restored g2, checking deleted g1 -> stale with object_deleted_in_rhino + superseded_by_rebake
    async def _redo_active_rebake(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 7,
                "objects": [{"rhinoObjectGuid": g1, "exists": False, "isDeleted": True}],
                "rhinoRefs": [{"rhinoObjectGuid": ref_guid, "exists": True, "geometrySha256": "9" * 64}],
                "bakeKeys": [{"docId": doc_id, "sourceParamId": src_param, "bakeKey": "panels", "aliveOwners": [{"rhinoObjectGuid": g2, "stamped": True, "exec": exec2, "aid": aid2}]}],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver1, "inputsDigestSha256": "1" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_redo_active_rebake):
        raw_redo = await server.call_tool("gh2_provenance", {"rhino_object_ids": [g1], "doc_identity": doc_id, "verify_live": True})
        res_redo = json.loads(raw_redo[0].text)
        assert res_redo["status"] == "stale"
        assert "object_deleted_in_rhino" in res_redo["reasons"]
        assert "superseded_by_rebake" in res_redo["reasons"]

    # Scenario C: Restored g1 after GH2 version + input + ref geometry changed -> stale with concrete reasons
    async def _undo_then_mutated_live(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 7,
                "objects": [
                    {
                        "rhinoObjectGuid": g1,
                        "exists": True,
                        "isDeleted": False,
                        "parsedStamp": {"v": 1, "doc": doc_id, "ver": ver1, "exec": exec1, "aid": aid1},
                        "liveOutputGeometrySha256": "8" * 64,
                    }
                ],
                "rhinoRefs": [{"rhinoObjectGuid": ref_guid, "exists": True, "geometrySha256": "f" * 64}],
                "bakeKeys": [{"docId": doc_id, "sourceParamId": src_param, "bakeKey": "panels", "aliveOwners": [{"rhinoObjectGuid": g1, "exec": exec1, "aid": aid1}]}],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver2, "inputsDigestSha256": "7" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_undo_then_mutated_live):
        raw_mut = await server.call_tool("gh2_provenance", {"rhino_object_ids": [g1], "doc_identity": doc_id, "verify_live": True})
        res_mut = json.loads(raw_mut[0].text)
        assert res_mut["status"] == "stale"
        assert set(res_mut["reasons"]) >= {
            "output_geometry_modified",
            "gh2_graph_version_changed",
            "gh2_inputs_changed",
            "rhino_ref_geometry_changed",
        }

    # Scenario D: Copied object in another .3dm with NEW Rhino GUID resolves aid1 via userstring_copy!
    copied_guid = str(uuid.uuid4())

    async def _copied_obj_live(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 88,
                "objects": [
                    {
                        "rhinoObjectGuid": copied_guid,
                        "exists": True,
                        "isDeleted": False,
                        "parsedStamp": {"v": 1, "doc": doc_id, "ver": ver1, "exec": exec1, "aid": aid1},
                        "liveOutputGeometrySha256": "2" * 64,
                    }
                ],
                "rhinoRefs": [{"rhinoObjectGuid": ref_guid, "exists": True, "geometrySha256": "9" * 64}],
                "bakeKeys": [{"docId": doc_id, "sourceParamId": src_param, "bakeKey": "panels", "aliveOwners": []}],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver1, "inputsDigestSha256": "1" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_copied_obj_live):
        raw_copy = await server.call_tool("gh2_provenance", {"rhino_object_ids": [copied_guid], "doc_identity": doc_id, "verify_live": True})
        res_copy = json.loads(raw_copy[0].text)
        assert res_copy["status"] == "fresh"
        assert res_copy["objects"][0]["matchSource"] == "userstring_copy"
        assert res_copy["objects"][0]["artifactId"] == aid1

    # Scenario E: Workstation without ledger returns unknown_ledger_missing + parsed pointer
    unknown_aid = str(uuid.uuid4())
    unknown_guid = str(uuid.uuid4())

    async def _foreign_workstation_live(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 99,
                "objects": [
                    {
                        "rhinoObjectGuid": unknown_guid,
                        "exists": True,
                        "isDeleted": False,
                        "parsedStamp": {
                            "v": 1,
                            "doc": doc_id,
                            "ver": ver1,
                            "exec": str(uuid.uuid4()),
                            "aid": unknown_aid,
                            "path": "{0;2}",
                            "idx": 5,
                        },
                    }
                ],
                "rhinoRefs": [],
                "bakeKeys": [],
                "documents": [],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_foreign_workstation_live):
        raw_miss = await server.call_tool("gh2_provenance", {"rhino_object_ids": [unknown_guid], "verify_live": True})
        res_miss = json.loads(raw_miss[0].text)
        assert res_miss["status"] == "unknown_ledger_missing"
        assert res_miss["objects"][0]["stampPointer"]["aid"] == unknown_aid
        assert res_miss["objects"][0]["stampPointer"]["path"] == "{0;2}"
        assert res_miss["objects"][0]["stampPointer"]["idx"] == 5

    # Scenario F: Forced stamp failure keeps bake usable via guid_ledger + records stampError/stampWarnings
    exec_sf = str(uuid.uuid4())
    g_sf = str(uuid.uuid4())
    r_sf = _make_receipt(
        execution_id=exec_sf,
        doc_id=doc_id,
        version_id=ver1,
        rhino_obj_guid=g_sf,
        source_obj_id=src_obj,
        source_param_id=src_param,
        bake_key=None,
        update_mode="append",
        stamped_userstring=False,
        stamp_error="Forced Attributes.SetUserString failure",
    )
    assert ledger.record_execution_receipt(r_sf)["ledgerStatus"] == "recorded"

    async def _unstamped_fallback_live(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 7,
                "objects": [{"rhinoObjectGuid": g_sf, "exists": True, "isDeleted": False, "liveOutputGeometrySha256": "c" * 64}],
                "rhinoRefs": [],
                "bakeKeys": [],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver1, "inputsDigestSha256": "a" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_unstamped_fallback_live):
        raw_sf = await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_sf], "verify_live": True})
        res_sf = json.loads(raw_sf[0].text)
        assert res_sf["status"] == "fresh"
        assert res_sf["objects"][0]["matchSource"] == "guid_ledger"
        assert res_sf["objects"][0]["stampedUserString"] is False
        assert "Forced" in res_sf["objects"][0]["stampError"]


@pytest.mark.asyncio
async def test_sidecar_safe_readonly_absent_clean_and_active_wal_sqlite(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "ro_data"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))

    # 1. Absent DB: readonly gh2_provenance creates neither directory nor DB nor sidecars
    raw_absent = await server.call_tool("gh2_provenance", {"action": "history"})
    res_absent = json.loads(raw_absent[0].text)
    assert res_absent["ledgerInitialized"] is False
    assert res_absent["executions"] == []
    assert not data_dir.exists()

    # 2. Clean DB (writer closed & checkpointed so zero -wal/-shm sidecars exist)
    exec_clean = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    g_clean = str(uuid.uuid4())
    r_clean = _make_receipt(execution_id=exec_clean, doc_id=doc_id, version_id=str(uuid.uuid4()), rhino_obj_guid=g_clean)
    assert ledger.record_execution_receipt(r_clean)["ledgerStatus"] == "recorded"

    # Force WAL checkpoint & truncate so no -wal/-shm files remain
    db_path = ledger.provenance_db_path()
    chk = sqlite3.connect(str(db_path))
    chk.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    chk.close()
    assert not Path(f"{db_path}-wal").exists()
    assert not Path(f"{db_path}-shm").exists()

    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    raw_clean = await server.call_tool("gh2_provenance", {"action": "history", "doc_identity": doc_id})
    res_clean = json.loads(raw_clean[0].text)
    assert res_clean["count"] == 1
    assert res_clean["executions"][0]["executionId"] == exec_clean
    assert not Path(f"{db_path}-wal").exists()
    assert not Path(f"{db_path}-shm").exists()

    # 3. Active WAL (open writer holds uncheckpointed frames in -wal): mode=ro sees committed WAL frame!
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    exec_wal = str(uuid.uuid4())
    wal_writer = sqlite3.connect(str(db_path), isolation_level=None)
    try:
        wal_writer.execute("PRAGMA journal_mode = WAL;")
        wal_writer.execute("BEGIN IMMEDIATE;")
        wal_writer.execute(
            """
            INSERT INTO executions (
                execution_id, operation_id, doc_id, version_id, version_basis, extraction_source,
                source_file_path, source_file_sha256, epoch, solve_generation, solve_id, solve_state,
                rhino_doc_serial, rhino_undo_serial, bake_key, update_mode, stamp_provenance,
                inputs_digest_sha256, inputs_json, rhino_refs_json, deleted_rhino_guids_json,
                warnings_json, stamp_warnings_json, baked_count, replaced_count, removed_count,
                skipped_count, created_utc
            ) VALUES (?, 'op-wal', ?, ?, 'canonical_live_graph', 'live_rhino9',
                NULL, NULL, 5, 6, NULL, 'settled', 7, 102, 'k2', 'append', 1,
                ?, '[]', '[]', '[]', '[]', '[]', 1, 0, 0, 0, '2026-12-09T12:10:00Z')
            """,
            (exec_wal, doc_id, str(uuid.uuid4()), "d" * 64),
        )
        wal_writer.execute("COMMIT;")
        assert Path(f"{db_path}-wal").exists()

        monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
        raw_wal = await server.call_tool("gh2_provenance", {"action": "history", "doc_identity": doc_id})
        res_wal = json.loads(raw_wal[0].text)
        seen_ids = {ex["executionId"] for ex in res_wal["executions"]}
        assert {exec_clean, exec_wal} <= seen_ids
    finally:
        wal_writer.close()


@pytest.mark.asyncio
async def test_sqlite_busy_preserves_pending_and_recover_receipt_commits(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    # Create DB first so another connection can hold a write lock (BEGIN IMMEDIATE)
    init_exec = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    ledger.record_execution_receipt(
        _make_receipt(execution_id=init_exec, doc_id=doc_id, version_id=str(uuid.uuid4()), rhino_obj_guid=str(uuid.uuid4()))
    )

    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    exec_busy = str(uuid.uuid4())
    obj_id = str(uuid.uuid4())
    receipt_busy = _make_receipt(
        execution_id=exec_busy,
        doc_id=doc_id,
        version_id=str(uuid.uuid4()),
        rhino_obj_guid=str(uuid.uuid4()),
        source_obj_id=obj_id,
    )
    ack_calls: list[str] = []

    async def _inline_bake(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {
                "success": True,
                "data": {
                    "changed": True,
                    "executionId": exec_busy,
                    "receiptComplete": True,
                    "executionReceipt": receipt_busy,
                    "bakedCount": 1,
                },
            }
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt":
            ack_calls.append(payload["execution_id"])
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected call {endpoint} {payload}")

    db_path = ledger.provenance_db_path()
    locker = sqlite3.connect(str(db_path), isolation_level=None)
    orig_record = ledger.record_execution_receipt
    try:
        locker.execute("BEGIN IMMEDIATE;")
        monkeypatch.setattr(
            ledger,
            "record_execution_receipt",
            lambda r, **kw: orig_record(r, busy_timeout_ms=10),
        )
        with patch("rook.server.call_rhino", side_effect=_inline_bake):
            raw_busy = await server.call_tool(
                "gh2_bake",
                {"doc_identity": doc_id, "expected_epoch": 4, "object_ids": [obj_id], "execution_id": exec_busy},
            )
            res_busy = json.loads(raw_busy[0].text)
            assert res_busy["ledgerStatus"] == "retryable_busy"
            pending_file = ledger.pending_receipt_file_path(exec_busy)
            assert pending_file.is_file()
            assert ack_calls == []  # Never ack on retryable_busy
    finally:
        locker.execute("ROLLBACK;")
        locker.close()
        monkeypatch.setattr(ledger, "record_execution_receipt", orig_record)

    # Readonly blocks recover_receipt both direct and via rook_tools_call
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    direct_blk = json.loads(
        (await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_busy}))[0].text.removeprefix("Error: ")
    )
    gw_blk = json.loads(
        (await server.call_tool("rook_tools_call", {"name": "gh2_graphroots_push", "arguments": {"action": "recover_receipt"}}))[0].text.removeprefix("Error: ")
    )
    assert direct_blk["code"] == "tool_profile_blocked"
    assert gw_blk["code"] == "tool_profile_blocked"

    # Full profile recover_receipt commits pending receipt idempotently and removes pending file
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    rec_raw = await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_busy})
    rec_data = json.loads(rec_raw[0].text)
    assert rec_data["recoveredCount"] == 1
    assert not ledger.pending_receipt_file_path(exec_busy).exists()
    ex_stored, arts_stored, _ = ledger.lookup_execution(exec_busy)
    assert ex_stored is not None
    assert len(arts_stored) == 1


@pytest.mark.asyncio
async def test_honest_offline_file_matches_and_unloaded_rhino_refs(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    ghz_file = tmp_path / "model.ghz"
    ghz_bytes = b"GH2-BINARY-ARCHIVE-V1"
    ghz_file.write_bytes(ghz_bytes)
    ghz_sha = hashlib.sha256(ghz_bytes).hexdigest()

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())

    # 1. file_bytes with rhino_refs non-empty and unchanged .ghz -> fileMatches=True, unknown_source_unloaded + live_inputs_unverified
    exec_file = str(uuid.uuid4())
    g_file = str(uuid.uuid4())
    ledger.record_execution_receipt(
        _make_receipt(
            execution_id=exec_file,
            doc_id=doc_id,
            version_id=ver_id,
            rhino_obj_guid=g_file,
            version_basis="file_bytes",
            source_file_path=str(ghz_file),
            source_file_sha256=ghz_sha,
            rhino_refs=[{"paramId": str(uuid.uuid4()), "nodeId": str(uuid.uuid4()), "rhinoObjectGuid": str(uuid.uuid4()), "existsInActiveDoc": True}],
        )
    )
    res_unchanged = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_file], "verify_live": False}))[0].text)
    assert res_unchanged["status"] == "unknown_source_unloaded"
    assert res_unchanged["objects"][0]["fileMatches"] is True
    assert "live_inputs_unverified" in res_unchanged["reasons"]

    # 2. Mutated .ghz -> fileMatches=False -> stale
    ghz_file.write_bytes(b"GH2-MODIFIED")
    res_modified = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_file], "verify_live": False}))[0].text)
    assert res_modified["status"] == "stale"
    assert res_modified["objects"][0]["fileMatches"] is False
    assert "source_file_modified_or_missing" in res_modified["reasons"]

    # 3. canonical_live_graph -> fileMatches=None + unknown_source_unloaded
    exec_live = str(uuid.uuid4())
    g_live = str(uuid.uuid4())
    ledger.record_execution_receipt(
        _make_receipt(
            execution_id=exec_live,
            doc_id=doc_id,
            version_id=ver_id,
            rhino_obj_guid=g_live,
            version_basis="canonical_live_graph",
        )
    )
    res_canon = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_live], "verify_live": False}))[0].text)
    assert res_canon["status"] == "unknown_source_unloaded"
    assert res_canon["objects"][0]["fileMatches"] is None
    assert "live_inputs_unverified" in res_canon["reasons"]


@pytest.mark.asyncio
async def test_bom_and_bomfree_pending_receipts_and_spoofed_receipt_overflow(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    for has_bom in (False, True):
        exec_id = str(uuid.uuid4())
        g_id = str(uuid.uuid4())
        receipt = _make_receipt(execution_id=exec_id, doc_id=doc_id, version_id=str(uuid.uuid4()), rhino_obj_guid=g_id)
        pfile = ledger.pending_receipt_file_path(exec_id)
        pfile.parent.mkdir(parents=True, exist_ok=True)
        payload = json.dumps(receipt).encode("utf-8")
        pfile.write_bytes((b"\xef\xbb\xbf" if has_bom else b"") + payload)

        res = json.loads((await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_id}))[0].text)
        assert res["recoveredCount"] == 1
        assert not pfile.exists()
        ex, arts, _ = ledger.lookup_execution(exec_id)
        assert ex is not None and len(arts) == 1 and arts[0]["rhinoObjectGuid"] == g_id

    # Overflow BOM read via paged get_execution_receipt AND spoofed overflowFilePath rejection
    exec_ov = str(uuid.uuid4())
    g_ov = str(uuid.uuid4())
    r_ov = _make_receipt(execution_id=exec_ov, doc_id=doc_id, version_id=str(uuid.uuid4()), rhino_obj_guid=g_ov)
    ov_path = ledger.pending_receipt_file_path(exec_ov)
    ov_path.parent.mkdir(parents=True, exist_ok=True)
    ov_path.write_bytes(b"\xef\xbb\xbf" + json.dumps(r_ov).encode("utf-8"))

    async def _bom_ov_call(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {"success": True, "data": {"changed": True, "executionId": exec_ov, "receiptComplete": False, "executionReceipt": None}}
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "fetch_execution_receipt":
            return {"success": True, "data": {"executionId": exec_ov, "overflowFilePath": str(ov_path), "hasMore": False}}
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt":
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_bom_ov_call):
        res_ov = json.loads((await server.call_tool("gh2_bake", {"doc_identity": doc_id, "expected_epoch": 4, "execution_id": exec_ov}))[0].text)
        assert res_ov["receiptPersisted"] is True
        assert res_ov["receiptComplete"] is False

    secret_file = tmp_path / "secret.json"
    secret_file.write_text('{"doNotDelete": true}', encoding="utf-8")
    exec_sp = str(uuid.uuid4())

    async def _spoof_receipt_ov(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {"success": True, "data": {"changed": True, "executionId": exec_sp, "receiptComplete": False, "executionReceipt": None}}
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "fetch_execution_receipt":
            return {"success": True, "data": {"executionId": exec_sp, "overflowFilePath": str(secret_file), "hasMore": False}}
        raise AssertionError(f"Unexpected {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_spoof_receipt_ov):
        raw_sp = await server.call_tool("gh2_bake", {"doc_identity": doc_id, "expected_epoch": 4, "execution_id": exec_sp})
        err_sp = json.loads(raw_sp[0].text.removeprefix("Error: "))
        assert err_sp["error"] == "invalid_overflow_path"
        assert secret_file.is_file()


@pytest.mark.asyncio
async def test_out_of_order_receipt_recovery_and_truncated_bake_status(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    g1 = str(uuid.uuid4())
    g2 = str(uuid.uuid4())
    exec1 = "00000000-0000-4000-8000-000000000001"
    exec2 = "00000000-0000-4000-8000-000000000002"

    r1 = _make_receipt(
        execution_id=exec1,
        doc_id=doc_id,
        version_id=ver_id,
        rhino_obj_guid=g1,
        bake_key="k-ooo",
        update_mode="replace",
        created_utc="2026-12-09T12:00:00Z",
    )
    r2 = _make_receipt(
        execution_id=exec2,
        doc_id=doc_id,
        version_id=ver_id,
        rhino_obj_guid=g2,
        bake_key="k-ooo",
        update_mode="replace",
        deleted_guids=[g1],
        created_utc="2026-12-09T12:05:00Z",
    )

    # Record/recover NEWER replace exec2 BEFORE older exec1
    ledger.pending_receipt_file_path(exec2).parent.mkdir(parents=True, exist_ok=True)
    ledger.pending_receipt_file_path(exec2).write_text(json.dumps(r2), encoding="utf-8")
    ledger.pending_receipt_file_path(exec1).write_text(json.dumps(r1), encoding="utf-8")

    await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec2})
    await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec1})

    art1, _, _ = ledger.lookup_artifact(rhino_object_guid=g1)
    art2, _, _ = ledger.lookup_artifact(rhino_object_guid=g2)
    assert art1 is not None and art1["deletedByExecutionId"] == exec2
    assert art2 is not None and art2["deletedByExecutionId"] is None

    # Truncated inline receipt + complete paged fetch preserves receiptComplete=False and receiptPersisted=True
    exec_tr = str(uuid.uuid4())
    g_tr = str(uuid.uuid4())
    r_tr = _make_receipt(execution_id=exec_tr, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_tr)
    header = {k: v for k, v in r_tr.items() if k not in ("inputs", "rhinoRefs", "deletedRhinoGuids", "bakedArtifacts")}

    async def _trunc_bake(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {
                "success": True,
                "data": {
                    "changed": True,
                    "executionId": exec_tr,
                    "receiptComplete": False,
                    "executionReceipt": r_tr,
                    "bakedCount": 1,
                },
            }
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "fetch_execution_receipt":
            return {"success": True, "data": {"executionId": exec_tr, "section": "executionHeader", "items": [header], "hasMore": False}}
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt":
            return {"success": True, "data": {"acknowledged": True}}
        raise AssertionError(f"Unexpected {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_trunc_bake):
        res_tr = json.loads((await server.call_tool("gh2_bake", {"doc_identity": doc_id, "expected_epoch": 4, "execution_id": exec_tr}))[0].text)
        assert res_tr["receiptPersisted"] is True
        assert res_tr["receiptComplete"] is False


@pytest.mark.asyncio
async def test_provenance_by_exec_id_sends_all_guids_and_doc_identities_and_serial_mismatch(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    g1, g2, g3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    exec_multi = str(uuid.uuid4())
    r_multi = _make_receipt(execution_id=exec_multi, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g1, rhino_doc_serial=7) if "rhino_doc_serial" in _make_receipt.__code__.co_varnames else _make_receipt(execution_id=exec_multi, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g1)
    for idx, g_extra in enumerate((g2, g3), start=1):
        art_copy = dict(r_multi["bakedArtifacts"][0])
        art_copy["artifactId"] = models.compute_artifact_id(exec_multi, g_extra)
        art_copy["rhinoObjectGuid"] = g_extra
        art_copy["leafIndex"] = idx
        r_multi["bakedArtifacts"].append(art_copy)
    r_multi["bakedCount"] = 3
    ledger.record_execution_receipt(r_multi)

    # Also mark g1 deleted_by a newer replace exec2
    exec2 = str(uuid.uuid4())
    g4 = str(uuid.uuid4())
    r_rep = _make_receipt(
        execution_id=exec2,
        doc_id=doc_id,
        version_id=ver_id,
        rhino_obj_guid=g4,
        deleted_guids=[g1],
        created_utc="2026-12-09T12:10:00Z",
    )
    ledger.record_execution_receipt(r_rep)

    # 1. Offline: deleted_by g1 -> unknown_source_unloaded (NOT stale) + preserved supersededInLedger
    res_off = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g1], "verify_live": False}))[0].text)
    assert res_off["status"] == "unknown_source_unloaded"
    assert res_off["objects"][0]["supersededInLedger"] is True
    assert res_off["objects"][0]["supersededByExecutionId"] == exec2

    # 2. Live query by execution_id (omitting rhino_object_ids) sends ALL 3 GUIDs and doc_identities
    seen_verify_payloads: list[dict] = []

    async def _verify_multi(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        assert endpoint == "/gh2/provenance-check"
        seen_verify_payloads.append(payload)
        return {
            "success": True,
            "data": {
                "rhinoDocSerial": 99,  # Different active .3dm doc!
                "objects": [{"rhinoObjectGuid": g, "exists": g == g2, "parsedStamp": None} for g in payload.get("rhino_object_ids") or []],
                "documents": [{"docIdentity": doc_id, "loaded": False}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_verify_multi):
        res_live = json.loads((await server.call_tool("gh2_provenance", {"execution_id": exec_multi, "verify_live": True}))[0].text)

    assert len(seen_verify_payloads) == 1
    assert set(seen_verify_payloads[0]["rhino_object_ids"]) == {g1, g2, g3}
    assert doc_id in (seen_verify_payloads[0].get("doc_identities") or [])
    by_g = {o["rhinoObjectGuid"]: o for o in res_live["objects"]}
    assert set(by_g.keys()) == {g1, g2, g3}
    # Different active RhinoDoc -> missing objects stay unknown_source_unloaded (different_active_rhino_doc), NOT object_deleted_in_rhino
    assert by_g[g3]["status"] == "unknown_source_unloaded"
    assert "different_active_rhino_doc" in by_g[g3]["reasons"]
    assert "object_deleted_in_rhino" not in by_g[g3]["reasons"]


@pytest.mark.asyncio
async def test_ack_before_delete_torn_jsonl_offline_recovery_and_dropped_response_flags(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "data"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())

    # 1. Dropped 504 response when ACK fails (acknowledged=False) MUST keep pending file on disk and report receiptComplete=False, receiptPersisted=True
    exec_drop = str(uuid.uuid4())
    g_drop = str(uuid.uuid4())
    r_drop = _make_receipt(execution_id=exec_drop, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_drop)
    p_drop = ledger.pending_receipt_file_path(exec_drop)
    p_drop.parent.mkdir(parents=True, exist_ok=True)
    p_drop.write_text(json.dumps(r_drop), encoding="utf-8")

    async def _drop_no_ack(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if endpoint == "/gh2/bake":
            return {"success": False, "data": {"error": "ui_dispatch_in_progress", "changed": True}}
        if endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt":
            return {"success": True, "data": {"acknowledged": False}}
        raise AssertionError(f"Unexpected {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_drop_no_ack):
        res_drop = json.loads((await server.call_tool("gh2_bake", {"doc_identity": doc_id, "expected_epoch": 4, "execution_id": exec_drop}))[0].text)
        assert res_drop["recoveredFromPendingReceipt"] is True
        assert res_drop["receiptComplete"] is False
        assert res_drop["receiptPersisted"] is True
        assert p_drop.is_file()  # Pending MUST survive failed ACK!

    # 2. Live recover_receipt with ACK failure also keeps pending file on disk
    async def _recover_no_ack(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        assert endpoint == "/gh2/provenance-check" and payload.get("action") == "ack_execution_receipt"
        return {"success": True, "data": {"acknowledged": False}}

    with patch("rook.server.call_rhino", side_effect=_recover_no_ack):
        await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_drop, "recover_live": True})
        assert p_drop.is_file()

    # 3. Offline recover_receipt repairs torn committed-executions.jsonl tail before unlinking pending & .intent
    ledger_jsonl = data_dir / "committed-executions.jsonl"
    ledger_jsonl.write_bytes(b'{"executionId":"torn-tail')  # No trailing newline!
    intent_path = ledger.pending_receipts_dir() / f"{exec_drop}.intent"
    intent_path.write_text('{"executionId": "x"}', encoding="utf-8")

    rec_off = json.loads((await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_drop, "recover_live": False}))[0].text)
    assert rec_off["recoveredCount"] == 1
    assert not p_drop.exists()
    assert not intent_path.exists()
    valid_lines = []
    for raw_l in ledger_jsonl.read_text(encoding="utf-8").splitlines():
        try:
            valid_lines.append(json.loads(raw_l))
        except ValueError:
            pass
    assert len(valid_lines) == 1 and valid_lines[0]["executionId"] == exec_drop


@pytest.mark.asyncio
async def test_empty_replace_preserves_unrelated_param_and_commutative_deleter_history(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    param_a = "aaaaaaaa-1111-1111-1111-111111111111"
    param_b = "bbbbbbbb-2222-2222-2222-222222222222"
    g_b = str(uuid.uuid4())
    g_a = str(uuid.uuid4())

    # Parameter B baked with shared bake_key="shared-k"
    exec_b = "00000000-0000-4000-8000-000000000010"
    r_b = _make_receipt(execution_id=exec_b, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_b, source_param_id=param_b, bake_key="shared-k", update_mode="replace", created_utc="2026-12-09T12:00:00Z")

    # Empty Replace on A with same bake_key="shared-k" (0 baked artifacts, only deletes g_a)
    exec_empty_a = "00000000-0000-4000-8000-000000000020"
    r_empty_a = _make_receipt(execution_id=exec_empty_a, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_a, source_param_id=param_a, bake_key="shared-k", update_mode="replace", deleted_guids=[g_a], created_utc="2026-12-09T12:05:00Z")
    r_empty_a["bakedArtifacts"] = []
    r_empty_a["bakedCount"] = 0

    ledger.record_execution_receipt(r_b)
    ledger.record_execution_receipt(r_empty_a)
    art_b, _, _ = ledger.lookup_artifact(rhino_object_guid=g_b)
    assert art_b is not None and art_b["supersededByExecutionId"] is None  # Untouched B NOT superseded!

    # Replace-Undo-Replace chronological deleter attribution across out-of-order ingestion
    data_o1 = tmp_path / "ord1"
    data_o2 = tmp_path / "ord2"
    g_orig = str(uuid.uuid4())
    g_r2 = str(uuid.uuid4())
    g_r3 = str(uuid.uuid4())
    e1 = "00000000-0000-4000-8000-000000000101"
    e2 = "00000000-0000-4000-8000-000000000102"
    e3 = "00000000-0000-4000-8000-000000000103"
    rec1 = _make_receipt(execution_id=e1, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_orig, source_param_id=param_a, bake_key="k-u", update_mode="replace", created_utc="2026-12-09T12:00:00Z")
    rec2 = _make_receipt(execution_id=e2, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_r2, source_param_id=param_a, bake_key="k-u", update_mode="replace", deleted_guids=[g_orig], created_utc="2026-12-09T12:05:00Z")
    rec3 = _make_receipt(execution_id=e3, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_r3, source_param_id=param_a, bake_key="k-u", update_mode="replace", deleted_guids=[g_orig], created_utc="2026-12-09T12:10:00Z")

    for item in (rec1, rec2, rec3):
        ledger.record_execution_receipt(item, storage_root=data_o1)
    for item in (rec3, rec2, rec1):
        ledger.record_execution_receipt(item, storage_root=data_o2)

    a1, _, _ = ledger.lookup_artifact(rhino_object_guid=g_orig, storage_root=data_o1)
    a2, _, _ = ledger.lookup_artifact(rhino_object_guid=g_orig, storage_root=data_o2)
    assert a1 is not None and a2 is not None
    assert a1["deletedByExecutionId"] == e2
    assert a2["deletedByExecutionId"] == e2


@pytest.mark.asyncio
async def test_live_verification_merges_bakekeys_batch_documents_serial_and_host_gen(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    src_param = str(uuid.uuid4())
    g_old = str(uuid.uuid4())
    g_new = str(uuid.uuid4())
    exec_old = str(uuid.uuid4())
    exec_new = str(uuid.uuid4())

    r_old = _make_receipt(execution_id=exec_old, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_old, source_param_id=src_param, bake_key="bk-live", update_mode="replace", created_utc="2026-12-09T12:00:00Z")
    r_old["hostGenerationId"] = "gen-r9-p32"
    r_new = _make_receipt(execution_id=exec_new, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_new, source_param_id=src_param, bake_key="bk-live", update_mode="replace", created_utc="2026-12-09T12:05:00Z")
    r_new["hostGenerationId"] = "gen-r9-p32"
    ledger.record_execution_receipt(r_old)
    ledger.record_execution_receipt(r_new)

    # 1. Present superseded g_old with active newer bakeKeys owner g_new MUST be stale (superseded_by_rebake)
    async def _verify_bakekeys(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "hostGenerationId": "gen-r9-p32",
                "rhinoDocSerial": 7,
                "objects": [{"rhinoObjectGuid": g_old, "exists": True, "liveOutputGeometrySha256": "c" * 64}],
                "bakeKeys": [{"docId": doc_id, "sourceParamId": src_param, "bakeKey": "bk-live", "aliveOwners": [{"rhinoObjectGuid": g_new}]}],
                "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver_id, "inputsDigestSha256": "a" * 64}],
            },
        }

    with patch("rook.server.call_rhino", side_effect=_verify_bakekeys):
        res_bk = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_old], "verify_live": True}))[0].text)
        assert res_bk["status"] == "stale"
        assert "superseded_by_rebake" in res_bk["reasons"]

    # 2. Missing object with matching rhinoDocSerial=7 BUT mismatched hostGenerationId -> unknown_source_unloaded (NOT object_deleted_in_rhino)
    async def _verify_other_host(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "hostGenerationId": "gen-other-session",
                "rhinoDocSerial": 7,
                "objects": [{"rhinoObjectGuid": g_new, "exists": False}],
                "documents": [],
            },
        }

    inst_other = _inst9()
    inst_other["capabilities"]["hostGenerationId"] = "gen-other-session"
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst_other])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst_other])
    with patch("rook.server.call_rhino", side_effect=_verify_other_host):
        res_hg = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": [g_new], "verify_live": True}))[0].text)
        assert res_hg["status"] == "unknown_source_unloaded"
        assert "different_active_rhino_doc" in res_hg["reasons"]
        assert "object_deleted_in_rhino" not in res_hg["reasons"]

    # Restore inst9 and test >250 batch document merge + mid-batch serial change rejection
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])
    many_guids = [str(uuid.uuid4()) for _ in range(251)]
    copy_guid = many_guids[-1]
    copy_aid = models.compute_artifact_id(exec_new, g_new)

    async def _verify_two_batches(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        ids = payload.get("rhino_object_ids") or []
        if copy_guid in ids:
            return {
                "success": True,
                "data": {
                    "hostGenerationId": "gen-r9-p32",
                    "rhinoDocSerial": 7,
                    "objects": [{"rhinoObjectGuid": copy_guid, "exists": True, "liveOutputGeometrySha256": "c" * 64, "parsedStamp": {"v": 1, "doc": doc_id, "ver": ver_id, "exec": exec_new, "aid": copy_aid}}],
                    "documents": [{"docIdentity": doc_id, "isLoaded": True, "versionId": ver_id, "inputsDigestSha256": "a" * 64}],
                },
            }
        return {"success": True, "data": {"hostGenerationId": "gen-r9-p32", "rhinoDocSerial": 7, "objects": [], "documents": []}}

    with patch("rook.server.call_rhino", side_effect=_verify_two_batches):
        res_batch = json.loads((await server.call_tool("gh2_provenance", {"rhino_object_ids": many_guids, "verify_live": True}))[0].text)
        copy_eval = next(o for o in res_batch["objects"] if o["rhinoObjectGuid"] == copy_guid)
        assert copy_eval["matchSource"] == "userstring_copy"
        assert copy_eval["status"] == "fresh"

    async def _verify_serial_shift(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        ids = payload.get("rhino_object_ids") or []
        return {"success": True, "data": {"hostGenerationId": "gen-r9-p32", "rhinoDocSerial": 8 if copy_guid in ids else 7, "objects": []}}

    with patch("rook.server.call_rhino", side_effect=_verify_serial_shift):
        raw_shift = await server.call_tool("gh2_provenance", {"rhino_object_ids": many_guids, "verify_live": True})
        err_shift = json.loads(raw_shift[0].text.removeprefix("Error: "))
        assert err_shift["error"] == "rhino_doc_changed_during_verification"


@pytest.mark.asyncio
async def test_targeted_live_recovery_ack_failure_and_abc_replace_and_cross_host_scoping(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    inst = _inst9()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst])

    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    param_a = str(uuid.uuid4())

    # 1. Targeted live recovery (no pending file at scan time) when Rhino ACK returns False MUST keep overflow pending file & report error
    exec_live_only = str(uuid.uuid4())
    g_lo = str(uuid.uuid4())
    r_lo = _make_receipt(execution_id=exec_live_only, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_lo)
    ov_path = ledger.pending_receipt_file_path(exec_live_only)

    async def _live_rec_no_ack(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        assert endpoint == "/gh2/provenance-check"
        act = payload.get("action")
        if act == "fetch_execution_receipt":
            ov_path.parent.mkdir(parents=True, exist_ok=True)
            ov_path.write_text(json.dumps(r_lo), encoding="utf-8")
            return {"success": True, "data": {"executionId": exec_live_only, "overflowFilePath": str(ov_path), "hasMore": False}}
        if act == "ack_execution_receipt":
            return {"success": True, "data": {"acknowledged": False}}
        raise AssertionError(f"Unexpected {endpoint} {payload}")

    with patch("rook.server.call_rhino", side_effect=_live_rec_no_ack):
        raw_tgt = (await server.call_tool("gh2_graphroots_push", {"action": "recover_receipt", "execution_id": exec_live_only, "recover_live": True}))[0].text
        assert raw_tgt.startswith("Error: ")
        res_tgt = json.loads(raw_tgt.removeprefix("Error: "))
        assert res_tgt["recoveredCount"] == 0
        assert len(res_tgt["errors"]) == 1
        assert res_tgt["errors"][0]["error"] == "ack_execution_receipt_failed"
        assert ov_path.is_file()

    # 2. A creates g, B empty-replaces deleting g, C populated-replaces same param -> both A/B/C and C/B/A give deleted_by=B and superseded_by=B
    g_a, g_c = str(uuid.uuid4()), str(uuid.uuid4())
    e_a = "00000000-0000-4000-8000-000000000201"
    e_b = "00000000-0000-4000-8000-000000000202"
    e_c = "00000000-0000-4000-8000-000000000203"
    r_a = _make_receipt(execution_id=e_a, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_a, source_param_id=param_a, bake_key="k-abc", update_mode="replace", created_utc="2026-12-09T12:00:00Z")
    r_b = _make_receipt(execution_id=e_b, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=str(uuid.uuid4()), source_param_id=param_a, bake_key="k-abc", update_mode="replace", deleted_guids=[g_a], created_utc="2026-12-09T12:05:00Z")
    r_b["bakedArtifacts"] = []
    r_b["bakedCount"] = 0
    r_c = _make_receipt(execution_id=e_c, doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_c, source_param_id=param_a, bake_key="k-abc", update_mode="replace", created_utc="2026-12-09T12:10:00Z")

    for label, seq in (("fwd", (r_a, r_b, r_c)), ("rev", (r_c, r_b, r_a))):
        sroot = tmp_path / f"abc_{label}"
        for item in seq:
            ledger.record_execution_receipt(item, storage_root=sroot)
        art_a, _, _ = ledger.lookup_artifact(rhino_object_guid=g_a, storage_root=sroot)
        assert art_a is not None
        assert art_a["deletedByExecutionId"] == e_b, label
        assert art_a["supersededByExecutionId"] == e_b, label

    # 3. Two distinct hostGenerationId sessions sharing rhinoDocSerial=7, doc_id, source_param_id, and bake_key must NOT cross-supersede
    h_root = tmp_path / "cross_host"
    g_h1, g_h2 = str(uuid.uuid4()), str(uuid.uuid4())
    rec_h1 = _make_receipt(execution_id=str(uuid.uuid4()), doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_h1, source_param_id=param_a, bake_key="k-host", update_mode="replace", created_utc="2026-12-09T12:00:00Z")
    rec_h1["hostGenerationId"] = "host-gen-alpha"
    rec_h2 = _make_receipt(execution_id=str(uuid.uuid4()), doc_id=doc_id, version_id=ver_id, rhino_obj_guid=g_h2, source_param_id=param_a, bake_key="k-host", update_mode="replace", created_utc="2026-12-09T12:05:00Z")
    rec_h2["hostGenerationId"] = "host-gen-beta"
    ledger.record_execution_receipt(rec_h1, storage_root=h_root)
    ledger.record_execution_receipt(rec_h2, storage_root=h_root)
    art_h1, _, _ = ledger.lookup_artifact(rhino_object_guid=g_h1, storage_root=h_root)
    assert art_h1 is not None and art_h1["supersededByExecutionId"] is None
