"""Phase 2A tests: strict Rhino custody, readonly session inspect, atomic tags, and cutover recovery."""

from __future__ import annotations

import json
import os
import sqlite3
from pathlib import Path
from typing import Any

import httpx
import pytest
from jsonschema import validate as jsonschema_validate

from rook import server
from rook.schemas.speckle import SPECKLE_TOOLS
from rook.speckle.accounts import SpeckleAccount
from rook.speckle.client import SpeckleClient, SpeckleClientError
from rook.speckle.impl import handle_speckle_pull_context, handle_speckle_session_inspect
from rook.speckle.paths import atomic_write_json
from rook.speckle.principals import PrincipalStorage, get_revocation
from rook.speckle.query import query_legacy_objects
from rook.speckle.ref_sync import (
    SPECKLE_REF_ROOT_LAYER,
    TAG_APPLICATION_ID,
    TAG_GENERATION_ID,
    TAG_MODEL_ID,
    TAG_ORIGIN,
    TAG_PRINCIPAL_KEY,
    TAG_PROJECT_ID,
    TAG_ROLE,
    TAG_SLICE_ID,
    TAG_VERSION_ID,
    RhinoCustodyBridge,
    _delete_with_retry,
    _local_doc_id,
    acquire_slice_lock,
    build_lightweight_create_specs,
    release_slice_lock,
    slice_journal_key,
)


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


class _FakeRhinoDoc:
    """In-memory fake simulating RookNative's strict custody, layer locks, and atomic /create tags."""

    def __init__(self, *, host_gen: str = "gen-live-1", doc_sn: int = 42, units: str = "Meters") -> None:
        self.host_gen = host_gen
        self.doc_sn = doc_sn
        self.units = units
        self.path = "C:/models/tower.3dm"
        self.layers: dict[str, dict[str, Any]] = {
            "layer-0": {
                "id": "layer-0",
                "name": "Default",
                "fullPath": "Default",
                "locked": False,
                "visible": True,
                "objectCount": 0,
            }
        }
        self.objects: dict[str, dict[str, Any]] = {}
        self.calls: list[tuple[str, str, dict[str, Any]]] = []
        self._next_obj = 1
        self._next_layer = 1
        self.fail_gen_after_writes: int | None = None
        self.fail_doc_sn_after_writes: int | None = None
        self.fail_on_create_index: int | None = None
        self._create_counter = 0
        self.omit_host_gen_in_doc: bool = False
        self.delete_fail_once_ids: set[str] = set()
        self.gh_doc_id: str | None = "gh-doc-99"

    def _custody_error(self, data: dict[str, Any]) -> dict[str, Any] | None:
        exp_gen = data.get("expectedHostGenerationId")
        if exp_gen and exp_gen != self.host_gen:
            return {"success": False, "data": {"errorCode": "host_generation_mismatch", "error": "listener replaced"}}
        strict = bool(data.get("strictDocumentSerial", False)) or bool(exp_gen)
        if strict and data.get("documentSerialNumber") != self.doc_sn:
            return {"success": False, "data": {"errorCode": "stale_document_serial", "error": "doc changed"}}
        return None

    async def __call__(
        self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any
    ) -> dict[str, Any]:
        req_data = dict(data) if data is not None else {}
        self.calls.append((method, endpoint, req_data))

        if method in {"POST", "DELETE"}:
            write_calls = [c for c in self.calls if c[0] in {"POST", "DELETE"}]
            if self.fail_gen_after_writes is not None and len(write_calls) > self.fail_gen_after_writes:
                self.host_gen = "gen-replaced-listener"
            if self.fail_doc_sn_after_writes is not None and len(write_calls) > self.fail_doc_sn_after_writes:
                self.doc_sn = self.doc_sn + 1000

        custody_err = self._custody_error(req_data)
        if custody_err is not None:
            return custody_err

        if endpoint == "/document" and method == "GET":
            data_out: dict[str, Any] = {
                "documentSerialNumber": self.doc_sn,
                "name": "tower.3dm",
                "path": self.path,
                "units": self.units,
            }
            if not self.omit_host_gen_in_doc:
                data_out["hostGenerationId"] = self.host_gen
            return {"success": True, "data": data_out}

        if endpoint == "/capabilities" and method == "GET":
            return {"schemaVersion": 1, "hostGenerationId": self.host_gen}

        if endpoint == "/layers" and method == "GET":
            for l in self.layers.values():
                l["objectCount"] = sum(1 for o in self.objects.values() if o["layerId"] == l["id"])
            return {"success": True, "data": {"layers": list(self.layers.values())}}

        if endpoint == "/layers" and method == "POST":
            name = req_data["name"]
            parent = req_data.get("parent")
            full_path = f"{parent}::{name}" if parent else name
            lid = f"layer-{self._next_layer}"
            self._next_layer += 1
            layer = {"id": lid, "name": name, "fullPath": full_path, "locked": False, "visible": True, "objectCount": 0}
            self.layers[lid] = layer
            return {"success": True, "data": layer}

        if endpoint == "/layers/lock" and method == "POST":
            lid = req_data.get("layerId")
            layer = self.layers.get(lid) if lid else next(
                (l for l in self.layers.values() if l["name"] == req_data.get("name")), None
            )
            if layer is None:
                return {"success": False, "data": {"error": "layer missing"}}
            layer["locked"] = bool(req_data["locked"])
            return {"success": True, "data": {"id": layer["id"], "name": layer["name"], "locked": layer["locked"]}}

        if endpoint == "/objects" and method == "GET":
            lid = req_data.get("layerId")
            prefix = str(req_data.get("userStringPrefix") or "")
            matched = []
            for o in self.objects.values():
                if lid and o["layerId"] != lid:
                    continue
                if req_data.get("includeUserStrings") and prefix:
                    filtered_tags = {
                        k: v for k, v in (o.get("userStrings") or {}).items() if str(k).startswith(prefix)
                    }
                    matched.append({**o, "userStrings": filtered_tags})
                else:
                    matched.append(o)
            return {"success": True, "data": {"totalCount": len(matched), "objects": matched}}

        if endpoint == "/create" and method == "POST":
            lid = req_data["layerId"]
            layer = self.layers[lid]
            if layer["locked"]:
                return {"success": False, "data": {"error": "layer locked"}}
            self._create_counter += 1
            if self.fail_on_create_index is not None and self._create_counter == self.fail_on_create_index:
                return {"success": False, "data": {"errorCode": "create_failed", "error": "injected create failure"}}
            oid = f"obj-{self._next_obj}"
            self._next_obj += 1
            obj = {
                "id": oid,
                "type": req_data["type"],
                "layer": layer["fullPath"],
                "layerId": lid,
                "name": req_data.get("name"),
                "userStrings": dict(req_data.get("userStrings") or {}),
                "spec": req_data,
            }
            self.objects[oid] = obj
            return {"success": True, "data": obj}

        if endpoint == "/delete" and method == "POST":
            deleted = 0
            failed: list[str] = []
            reasons: dict[str, str] = {}
            for oid in req_data.get("ids") or []:
                if oid in self.delete_fail_once_ids:
                    self.delete_fail_once_ids.remove(oid)
                    failed.append(oid)
                    reasons[oid] = "not_deletable"
                elif oid in self.objects:
                    del self.objects[oid]
                    deleted += 1
                else:
                    failed.append(oid)
                    reasons[oid] = "not_found"
            payload: dict[str, Any] = {"deletedCount": deleted, "failedIds": failed}
            if reasons:
                payload["failureReasons"] = reasons
            return {"success": deleted > 0, "data": payload}

        if endpoint == "/gh/document" and method == "GET":
            if self.gh_doc_id is None:
                return {"success": False, "data": "no gh doc"}
            exp_gh = req_data.get("expectedGhDocumentId")
            if exp_gh and exp_gh != self.gh_doc_id:
                return {"success": False, "data": {"errorCode": "gh_document_mismatch", "error": "gh changed"}}
            return {"success": True, "data": {"documentId": self.gh_doc_id, "name": "bridge.gh"}}

        return {"success": False, "data": f"unhandled {method} {endpoint}"}


def _legacy_version_client(elements: list[dict[str, Any]], *, version_id: str = "ver-1"):
    def api_handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "version(" in q:
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "version": {
                                "id": version_id,
                                "referencedObject": f"root-{version_id}",
                                "model": {"id": "mod-1", "name": "arch"},
                            }
                        }
                    }
                },
            )
        if "versions(" in q:
            return httpx.Response(
                200,
                json={"data": {"project": {"model": {"id": "mod-1", "versions": {"cursor": None, "items": [{"id": version_id}]}}}}},
            )
        if "object(" in q:
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "object": {
                                "id": f"root-{version_id}",
                                "speckleType": "Speckle.Core.Models.Collection",
                                "data": {"applicationId": "root-app", "name": "Root"},
                                "children": {"cursor": None, "totalCount": len(elements), "objects": elements},
                            }
                        }
                    }
                },
            )
        return httpx.Response(404)

    def factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(api_handler),
        )

    return factory


@pytest.mark.asyncio
async def test_session_inspect_strictly_readonly_even_with_unfinished_journals_and_readonly_pull_denied(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    fake_rhino = _FakeRhinoDoc()

    # Seed an unfinished `cutover_started` journal
    jkey = slice_journal_key(
        storage,
        project_id="proj-1",
        model_id="mod-1",
        local_doc_id="path:abc",
        slice_id="core",
    )
    storage.ensure_dirs()
    jpath = storage.root / "sync_journals" / f"{jkey}.json"
    jpath.parent.mkdir(parents=True, exist_ok=True)
    atomic_write_json(
        jpath,
        {
            "sliceId": "core",
            "projectId": "proj-1",
            "modelId": "mod-1",
            "localDocId": _local_doc_id("gen-live-1", 42, ""),
            "ownedLayerId": "layer-missing",
            "phase": "cutover_started",
            "oldGenerationId": "gen-old",
            "newGenerationId": "gen-new",
        },
        storage.speckle_root,
    )
    # Force unsaved local_doc_id match on inspect
    fake_rhino.path = ""

    inspect_res = await handle_speckle_session_inspect(
        {"expected_gh_document_id": "gh-doc-99"},
        env=env,
        data_root=data_root,
        call_rhino_fn=fake_rhino,
    )
    assert inspect_res["success"] is True
    assert inspect_res["data"]["readOnly"] is True
    assert inspect_res["data"]["pendingRecovery"] is True
    assert len(inspect_res["data"]["unfinishedJournals"]) == 1
    assert any(
        ep == "/gh/document" and params.get("expectedGhDocumentId") == "gh-doc-99"
        for _m, ep, params in fake_rhino.calls
    )
    # Zero writes/mutations allowed from speckle_session_inspect
    assert [c for c in fake_rhino.calls if c[0] in {"POST", "DELETE"}] == []
    # Initial GET /document followed exclusively by strict custody pinned calls
    for _method, endpoint, params in fake_rhino.calls[1:]:
        assert params["strictDocumentSerial"] is True
        assert params["documentSerialNumber"] == 42
        assert params["expectedHostGenerationId"] == "gen-live-1"

    # Under readonly profile, both direct and rook_tools_call deny speckle_pull_context with 0 host calls
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    pull_block = await server.call_tool(
        "speckle_pull_context",
        {"project_id": "p1", "model_id": "m1", "version_id": "v1"},
    )
    assert "tool_profile_blocked" in pull_block[0].text
    gw_block = await server.call_tool(
        "rook_tools_call",
        {"name": "speckle_pull_context", "arguments": {"project_id": "p1", "model_id": "m1", "version_id": "v1"}},
    )
    assert "tool_profile_blocked" in gw_block[0].text


def test_unit_scaling_wireframes_levels_lines_and_manifest_validation(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=tmp_path
    )
    # 1000 mm in millimeter element -> 1.0 Meter when target Rhino doc is Meters
    rows = [
        {"applicationId": "col-1", "units": "mm", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1000, "maxY": 2000, "maxZ": 3000},
        {"applicationId": "lvl-1", "units": "m", "elevation": 4.5, "minX": 0, "minY": 0, "maxX": 10, "maxY": 10},
        {"applicationId": "grid-A", "units": "ft", "start": [0, 0, 0], "end": [10, 0, 0]},
    ]
    specs = build_lightweight_create_specs(
        rows,
        storage=storage,
        project_id="p1",
        model_id="m1",
        version_id="v1",
        slice_id="s1",
        generation_id="gen-1",
        layer_id="layer-1",
        doc_units="Meters",
    )
    assert len(specs) == 3
    assert specs[0]["type"] == "POLYLINE"
    assert len(specs[0]["points"]) == 17
    assert specs[0]["points"][0] == specs[0]["points"][-1]
    assert [0.0, 0.0, 0.0] in specs[0]["points"]
    assert [1.0, 2.0, 3.0] in specs[0]["points"]
    assert specs[0]["userStrings"][TAG_PRINCIPAL_KEY] == storage.principal_key
    assert specs[1]["points"][0] == [0.0, 0.0, 4.5]
    assert specs[2]["type"] == "LINE"
    assert specs[2]["end"] == [3.048, 0.0, 0.0]

    # Refuses truncated or duplicate applicationId
    with pytest.raises(SpeckleClientError) as exc_trunc:
        build_lightweight_create_specs(
            rows, storage=storage, project_id="p1", model_id="m1", version_id="v1",
            slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters", truncated=True,
        )
    assert exc_trunc.value.code == "incomplete_slice_manifest"

    with pytest.raises(SpeckleClientError) as exc_dup:
        build_lightweight_create_specs(
            [rows[0], rows[0]], storage=storage, project_id="p1", model_id="m1", version_id="v1",
            slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters",
        )
    assert exc_dup.value.code == "ambiguous_slice_manifest"


@pytest.mark.asyncio
async def test_two_generation_sync_crash_recovery_custody_and_lock_contention(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    fake_rhino = _FakeRhinoDoc(host_gen="gen-1", doc_sn=77, units="Meters")

    elems_v1 = [
        {
            "id": "wall-1-id",
            "speckleType": "Objects.BuiltElements.Wall",
            "data": {
                "applicationId": "app-w1",
                "units": "m",
                "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 5, "y": 1, "z": 3}},
            },
        }
    ]
    factory_v1 = _legacy_version_client(elems_v1, version_id="ver-1")

    # 1. Phase 2B mode='gh_node' refused cleanly in Phase 2A
    refused = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "mode": "gh_node"},
        env=env,
        data_root=data_root,
        call_rhino_fn=fake_rhino,
    )
    assert refused["success"] is False and refused["data"]["errorCode"] == "unsupported_mode"

    # 2. First pull creates owned layer, atomic userStrings, locks layer
    res1 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v1,
        call_rhino_fn=fake_rhino,
    )
    assert res1["success"] is True
    assert res1["data"]["createdCount"] == 1
    assert res1["data"]["layerLocked"] is True
    owned_lid = res1["data"]["ownedLayerId"]
    assert fake_rhino.layers[owned_lid]["locked"] is True
    gen1_id = res1["data"]["newGenerationId"]

    # 3. Simulate interrupted `staging_new` with partial gen-bad object on owned layer -> next pull rolls back gen-bad!
    fake_rhino.objects["orphan-bad-new"] = {
        "id": "orphan-bad-new",
        "type": "POLYLINE",
        "layer": fake_rhino.layers[owned_lid]["fullPath"],
        "layerId": owned_lid,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: res1["data"]["principalKey"],
            TAG_ORIGIN: res1["data"]["canonicalOrigin"],
            TAG_PROJECT_ID: "proj-1",
            TAG_MODEL_ID: "mod-1",
            TAG_VERSION_ID: "ver-interrupted",
            TAG_APPLICATION_ID: "app-w1",
            TAG_SLICE_ID: "core",
            TAG_GENERATION_ID: "gen-interrupted",
        },
    }
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    jkey = slice_journal_key(
        storage,
        project_id="proj-1",
        model_id="mod-1",
        local_doc_id=res1["data"]["custody"]["localDocId"],
        slice_id="core",
    )
    jpath = storage.root / "sync_journals" / f"{jkey}.json"
    jdata = json.loads(jpath.read_text(encoding="utf-8"))
    jdata["phase"] = "staging_new"
    jdata["oldGenerationId"] = gen1_id
    jdata["newGenerationId"] = "gen-interrupted"
    jdata["priorLockState"] = True
    atomic_write_json(jpath, jdata, storage.speckle_root)

    # Also test delete partial failure retry on cutover of gen1_id!
    old_id = res1["data"]["createdIds"][0]
    fake_rhino.delete_fail_once_ids.add(old_id)

    factory_v2 = _legacy_version_client(elems_v1, version_id="ver-2")
    res2 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v2,
        call_rhino_fn=fake_rhino,
    )
    assert res2["success"] is True
    assert res2["data"]["recoveredPriorJournal"]["action"] == "rolled_back_staging_new"
    assert "orphan-bad-new" not in fake_rhino.objects
    assert old_id not in fake_rhino.objects
    assert len(fake_rhino.objects) == 1  # Root omitted or 1 wall? Root had applicationId="root-app" without bbox -> 1 wall!

    # 4. Cross-process slice lock contention returns retryable slice_lock_held
    held_lock = acquire_slice_lock(storage, jkey, slice_id="core")
    try:
        contended = await handle_speckle_pull_context(
            {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
            env=env,
            data_root=data_root,
            client_factory=factory_v2,
            call_rhino_fn=fake_rhino,
        )
        assert contended["success"] is False
        assert contended["data"]["errorCode"] == "slice_lock_held"
    finally:
        release_slice_lock(storage, held_lock)

    # 5. Simulate interrupted `cutover_started` -> next pull completes forward cutover & keeps new_gen!
    surviving_id = res2["data"]["createdIds"][0]
    gen2_id = res2["data"]["newGenerationId"]
    fake_rhino.objects["stale-old-obj"] = {
        "id": "stale-old-obj",
        "type": "POLYLINE",
        "layer": fake_rhino.layers[owned_lid]["fullPath"],
        "layerId": owned_lid,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "proj-1",
            TAG_MODEL_ID: "mod-1",
            TAG_VERSION_ID: "ver-0",
            TAG_APPLICATION_ID: "app-w0",
            TAG_SLICE_ID: "core",
            TAG_GENERATION_ID: "gen-cutover-old",
        },
    }
    jdata2 = json.loads(jpath.read_text(encoding="utf-8"))
    jdata2["phase"] = "cutover_started"
    jdata2["oldGenerationId"] = "gen-cutover-old"
    jdata2["newGenerationId"] = gen2_id
    jdata2["priorLockState"] = True
    jdata2["expectedNewApplicationIds"] = ["app-w1"]
    jdata2["expectedCount"] = 1
    atomic_write_json(jpath, jdata2, storage.speckle_root)
    # Also verify _delete_with_retry treats `"not_found"` as idempotent absence
    bridge_direct = RhinoCustodyBridge(fake_rhino)
    await bridge_direct.pin_document()
    await _delete_with_retry(bridge_direct, ["already-gone-id"])

    res3 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v2,
        call_rhino_fn=fake_rhino,
    )
    assert res3["success"] is True
    assert res3["data"]["recoveredPriorJournal"]["action"] == "completed_cutover_started"
    assert "stale-old-obj" not in fake_rhino.objects
    assert surviving_id not in fake_rhino.objects
    assert len(fake_rhino.objects) == 1

    # 5b. Unsaved `.3dm` reopen during `cutover_started` (missing new_gen) MUST preserve old_gen!
    res3_id = res3["data"]["createdIds"][0]
    jdata3 = json.loads(jpath.read_text(encoding="utf-8"))
    jdata3["phase"] = "cutover_started"
    jdata3["oldGenerationId"] = res3["data"]["newGenerationId"]
    jdata3["newGenerationId"] = "gen-never-saved"
    jdata3["priorLockState"] = True
    jdata3["expectedNewApplicationIds"] = ["app-w1"]
    jdata3["expectedCount"] = 1
    atomic_write_json(jpath, jdata3, storage.speckle_root)

    res3b = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v2,
        call_rhino_fn=fake_rhino,
    )
    assert res3b["success"] is True
    assert res3b["data"]["recoveredPriorJournal"]["action"] == "preserved_old_gen_missing_new"
    assert res3_id not in fake_rhino.objects
    assert len(fake_rhino.objects) == 1

    # 6. Document change mid-sync aborts fail-closed with stale_document_serial and restores layer lock!
    fake_rhino.fail_doc_sn_after_writes = sum(1 for c in fake_rhino.calls if c[0] in {"POST", "DELETE"}) + 1
    doc_mismatch = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v2,
        call_rhino_fn=fake_rhino,
    )
    assert doc_mismatch["success"] is False
    assert doc_mismatch["data"]["errorCode"] == "stale_document_serial"
    fake_rhino.fail_doc_sn_after_writes = None
    fake_rhino.doc_sn = 77

    # 7. Listener replacement mid-sync aborts fail-closed with host_generation_mismatch
    fake_rhino.fail_gen_after_writes = sum(1 for c in fake_rhino.calls if c[0] in {"POST", "DELETE"}) + 1
    mismatch = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=factory_v2,
        call_rhino_fn=fake_rhino,
    )
    assert mismatch["success"] is False
    assert mismatch["data"]["errorCode"] == "host_generation_mismatch"


@pytest.mark.asyncio
async def test_astra_round1_p1_custody_collision_os_lock_and_ambiguous_gen(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    elems = [
        {
            "id": "wall-1",
            "speckleType": "Objects.BuiltElements.Wall",
            "data": {"applicationId": "app-1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 2, "y": 1, "z": 3}}},
        }
    ]

    # 1. Pre-Phase-2A baseline listener without hostGenerationId in /document is rejected despite /capabilities
    legacy_rhino = _FakeRhinoDoc(host_gen="gen-old", doc_sn=11)
    legacy_rhino.omit_host_gen_in_doc = True
    res_old = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(elems),
        call_rhino_fn=legacy_rhino,
    )
    assert res_old["success"] is False
    assert res_old["data"]["errorCode"] == "unsupported_native_listener"

    # 2. Early pin before Speckle fetch: switching doc mid-fetch aborts against Doc A, never writes Doc B
    switch_rhino = _FakeRhinoDoc(host_gen="gen-1", doc_sn=100)

    def _switching_client_factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        inner = _legacy_version_client(elems)(acct, st)
        orig_get_version = inner.get_version

        async def _get_version_and_switch(**kw: Any) -> dict[str, Any]:
            switch_rhino.doc_sn = 200  # User switches to Doc B while Speckle data downloads
            return await orig_get_version(**kw)

        inner.get_version = _get_version_and_switch  # type: ignore[method-assign]
        return inner

    res_switch = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1"},
        env=env,
        data_root=data_root,
        client_factory=_switching_client_factory,
        call_rhino_fn=switch_rhino,
    )
    assert res_switch["success"] is False
    assert res_switch["data"]["errorCode"] == "stale_document_serial"
    assert len(switch_rhino.objects) == 0

    # 3. Cross-principal / foreign-layer hash separation + foreign object conflict refusal
    fake_rhino = _FakeRhinoDoc(host_gen="gen-1", doc_sn=55)
    p1 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(elems),
        call_rhino_fn=fake_rhino,
    )
    assert p1["success"] is True
    lid1 = p1["data"]["ownedLayerId"]

    # Second principal pulls same model/slice -> gets a DISTINCT layer, does not touch uid-1 objects!
    userdata_p2 = tmp_path / "AppParent2"
    _seed_account(userdata_p2, user_id="uid-2", token="tok-2")
    p2 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "slice_id": "core"},
        env={"SPECKLE_USERDATA_PATH": str(userdata_p2)},
        data_root=data_root,
        client_factory=_legacy_version_client(elems),
        call_rhino_fn=fake_rhino,
    )
    assert p2["success"] is True
    assert p2["data"]["ownedLayerId"] != lid1
    assert len(fake_rhino.objects) == 2

    # Foreign untagged object placed on uid-1 owned layer triggers layer_ownership_conflict before unlock
    fake_rhino.objects["foreign-1"] = {
        "id": "foreign-1",
        "type": "LINE",
        "layer": fake_rhino.layers[lid1]["fullPath"],
        "layerId": lid1,
        "userStrings": {},
    }
    conflict = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(elems),
        call_rhino_fn=fake_rhino,
    )
    assert conflict["success"] is False
    assert conflict["data"]["errorCode"] == "layer_ownership_conflict"
    assert fake_rhino.layers[lid1]["locked"] is True

    # Replace foreign object with a second distinct generation of same slice -> ambiguous_old_generations
    del fake_rhino.objects["foreign-1"]
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    fake_rhino.objects["extra-gen"] = {
        "id": "extra-gen",
        "type": "POLYLINE",
        "layer": fake_rhino.layers[lid1]["fullPath"],
        "layerId": lid1,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "proj-1",
            TAG_MODEL_ID: "mod-1",
            TAG_VERSION_ID: "ver-older",
            TAG_APPLICATION_ID: "app-old",
            TAG_SLICE_ID: "core",
            TAG_GENERATION_ID: "gen-second-old",
        },
    }
    ambig = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1", "slice_id": "core"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(elems),
        call_rhino_fn=fake_rhino,
    )
    assert ambig["success"] is False
    assert ambig["data"]["errorCode"] == "ambiguous_old_generations"

    # 4. OS SliceLock simulated process crash (closing fd cleanly releases OS lock without unlink)
    crash_lock = acquire_slice_lock(storage, "crash-key", slice_id="core")
    if crash_lock.fd is not None:
        os.close(crash_lock.fd)
        crash_lock.fd = None
        # Clear in-process tracking as a fresh process wouldn't share _HELD_LOCK_PATHS
        from rook.speckle.ref_sync import _HELD_LOCK_PATHS
        _HELD_LOCK_PATHS.discard(crash_lock.path)
    reacquired = acquire_slice_lock(storage, "crash-key", slice_id="core")
    release_slice_lock(storage, reacquired)


@pytest.mark.asyncio
async def test_astra_round1_p2_geometry_inspect_lock_restore_and_profiles(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=tmp_path / "rook"
    )
    # 1. Yards scaling, bundleRowId=0, flattened legacy line, and oriented Objects.Geometry.Box
    legacy_tree = {
        "id": "root-1",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"applicationId": "root-app", "units": "yd"},
        "children": {
            "objects": [
                {
                    "id": "line-1",
                    "speckleType": "Objects.Geometry.Line",
                    "data": {
                        "applicationId": "app-line",
                        "start": {"x": 0, "y": 0, "z": 0},
                        "end": {"x": 10, "y": 0, "z": 0},
                    },
                },
                {
                    "id": "obox-1",
                    "speckleType": "Objects.BuiltElements.Column",
                    "data": {
                        "applicationId": "app-obox",
                        "units": "m",
                        "bbox": {
                            "basePlane": {
                                "origin": {"x": 0, "y": 0, "z": 0},
                                "xdir": {"x": 1, "y": 1, "z": 0},
                                "ydir": {"x": -1, "y": 1, "z": 0},
                                "normal": {"x": 0, "y": 0, "z": 1},
                            },
                            "xSize": {"start": 0, "end": 2},
                            "ySize": {"start": 0, "end": 2},
                            "zSize": {"start": 0, "end": 4},
                        },
                    },
                },
            ]
        },
    }
    queried = query_legacy_objects(legacy_tree, include_pull_geometry=True)
    specs = build_lightweight_create_specs(
        queried["rows"],
        storage=storage,
        project_id="p1",
        model_id="m1",
        version_id="v1",
        slice_id="s1",
        generation_id="g1",
        layer_id="l1",
        doc_units="Meters",
    )
    assert len(specs) == 2
    assert specs[0]["type"] == "LINE" and specs[0]["end"] == [9.144, 0.0, 0.0]
    assert specs[1]["type"] == "POLYLINE" and len(specs[1]["points"]) == 17
    assert specs[1]["points"][0] == specs[1]["points"][-1]

    # Unknown / missing units & bundleRowId=0 & mixed unsupported element fail closed
    zero_row = [{"bundleRowId": 0, "applicationId": "row-0", "units": "m", "start": [0, 0, 0], "end": [1, 0, 0]}]
    z_specs = build_lightweight_create_specs(
        zero_row, storage=storage, project_id="p1", model_id="m1", version_id="v1",
        slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters",
    )
    assert z_specs[0]["userStrings"]["rook.speckle.object_id"] == "0"

    with pytest.raises(SpeckleClientError) as exc_unk_u:
        build_lightweight_create_specs(
            [{"applicationId": "a1", "units": "furlongs", "start": [0, 0, 0], "end": [1, 0, 0]}],
            storage=storage, project_id="p1", model_id="m1", version_id="v1",
            slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters",
        )
    assert exc_unk_u.value.code == "unsupported_units"

    with pytest.raises(SpeckleClientError) as exc_miss_u:
        build_lightweight_create_specs(
            [{"applicationId": "a1", "start": [0, 0, 0], "end": [1, 0, 0]}],
            storage=storage, project_id="p1", model_id="m1", version_id="v1",
            slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters",
        )
    assert exc_miss_u.value.code == "missing_element_units"

    with pytest.raises(SpeckleClientError) as exc_mixed:
        build_lightweight_create_specs(
            [
                zero_row[0],
                {"applicationId": "unsupported-mesh", "speckleType": "Objects.Geometry.Mesh", "units": "m"},
            ],
            storage=storage, project_id="p1", model_id="m1", version_id="v1",
            slice_id="s1", generation_id="g1", layer_id="l1", doc_units="Meters",
        )
    assert exc_mixed.value.code == "unsupported_slice_geometry"

    # 2. Invalid manifest leaves zero created layers & mid-sync error restores prior layer lock
    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    data_root = tmp_path / "rook"
    fake_rhino = _FakeRhinoDoc(host_gen="gen-1", doc_sn=91)
    bad_elems = [{"id": "bad", "speckleType": "Objects.Geometry.Mesh", "data": {"applicationId": "bad", "units": "m"}}]
    bad_res = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(bad_elems),
        call_rhino_fn=fake_rhino,
    )
    assert bad_res["success"] is False
    assert len(fake_rhino.layers) == 1  # No _SpeckleRef layers created before validation!

    # Seed valid pull (locked=True), then fail mid-create on second pull -> layer lock MUST be restored!
    good_elems = [
        {"id": "w1", "speckleType": "Objects.BuiltElements.Wall", "data": {"applicationId": "w1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}
    ]
    ok1 = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-1"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(good_elems, version_id="ver-1"),
        call_rhino_fn=fake_rhino,
    )
    assert ok1["success"] is True
    lid_ok = ok1["data"]["ownedLayerId"]
    assert fake_rhino.layers[lid_ok]["locked"] is True

    fake_rhino.fail_on_create_index = fake_rhino._create_counter + 1
    fail_mid = await handle_speckle_pull_context(
        {"project_id": "proj-1", "model_id": "mod-1", "version_id": "ver-2"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(good_elems, version_id="ver-2"),
        call_rhino_fn=fake_rhino,
    )
    assert fail_mid["success"] is False
    assert fake_rhino.layers[lid_ok]["locked"] is True
    fake_rhino.fail_on_create_index = None

    # 3. Inspect per-slice staleness (2 slices of same model at different versions) & zero 401 tombstone mutation
    fake_rhino.objects["slice2-obj"] = {
        "id": "slice2-obj",
        "type": "LINE",
        "layer": fake_rhino.layers[lid_ok]["fullPath"],
        "layerId": lid_ok,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "proj-1",
            TAG_MODEL_ID: "mod-1",
            TAG_VERSION_ID: "ver-head",
            TAG_APPLICATION_ID: "app-head",
            TAG_SLICE_ID: "slice-2",
            TAG_GENERATION_ID: "gen-s2",
        },
    }
    insp_stale = await handle_speckle_session_inspect(
        {"check_staleness": True},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(good_elems, version_id="ver-head"),
        call_rhino_fn=fake_rhino,
    )
    assert insp_stale["success"] is True
    by_sid = {s["sliceId"]: s for s in insp_stale["data"]["slices"]}
    assert by_sid["default"]["stale"] is True
    assert by_sid["slice-2"]["stale"] is False
    assert insp_stale["data"]["authorizationState"] == "verified_online"

    def _unauth_factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(lambda _r: httpx.Response(401, json={"error": "denied"})),
        )

    insp_401 = await handle_speckle_session_inspect(
        {"check_staleness": True},
        env=env,
        data_root=data_root,
        client_factory=_unauth_factory,
        call_rhino_fn=fake_rhino,
    )
    assert insp_401["success"] is True
    assert insp_401["data"]["authorizationState"] == "auth_failed"
    assert get_revocation(storage) is None

    # 4. Published MCP schemas accept `session` and `lean` refuses pull execution
    tools_by_name = {t.name: t for t in SPECKLE_TOOLS}
    jsonschema_validate({"session": "rhino-1234-1"}, tools_by_name["speckle_session_inspect"].inputSchema)
    jsonschema_validate(
        {"session": "rhino-1234-1", "project_id": "p", "model_id": "m", "version_id": "v"},
        tools_by_name["speckle_pull_context"].inputSchema,
    )
    lean_pull = await handle_speckle_pull_context(
        {"project_id": "p", "model_id": "m", "version_id": "v"},
        env={"ROOK_MCP_TOOL_PROFILE": "lean", "SPECKLE_USERDATA_PATH": str(userdata_parent)},
        data_root=data_root,
        call_rhino_fn=fake_rhino,
    )
    assert lean_pull["success"] is False
    assert lean_pull["data"]["errorCode"] == "profile_restricted"
