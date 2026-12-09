"""Phase 2A tests: strict Rhino custody, readonly session inspect, atomic tags, and cutover recovery."""

from __future__ import annotations

import json
import sqlite3
from pathlib import Path
from typing import Any

import httpx
import pytest

from rook import server
from rook.speckle.accounts import SpeckleAccount
from rook.speckle.client import SpeckleClient, SpeckleClientError
from rook.speckle.impl import handle_speckle_pull_context, handle_speckle_session_inspect
from rook.speckle.paths import atomic_write_json
from rook.speckle.principals import PrincipalStorage
from rook.speckle.ref_sync import (
    SPECKLE_REF_ROOT_LAYER,
    TAG_APPLICATION_ID,
    TAG_GENERATION_ID,
    TAG_MODEL_ID,
    TAG_PRINCIPAL_KEY,
    TAG_PROJECT_ID,
    TAG_ROLE,
    TAG_SLICE_ID,
    TAG_VERSION_ID,
    RhinoCustodyBridge,
    _delete_with_retry,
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
            return {
                "success": True,
                "data": {
                    "documentSerialNumber": self.doc_sn,
                    "hostGenerationId": self.host_gen,
                    "name": "tower.3dm",
                    "path": self.path,
                    "units": self.units,
                },
            }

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
            matched = [o for o in self.objects.values() if not lid or o["layerId"] == lid]
            return {"success": True, "data": {"totalCount": len(matched), "objects": matched}}

        if endpoint == "/create" and method == "POST":
            lid = req_data["layerId"]
            layer = self.layers[lid]
            if layer["locked"]:
                return {"success": False, "data": {"error": "layer locked"}}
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

        if endpoint == "/grasshopper/document" and method == "GET":
            if self.gh_doc_id is None:
                return {"success": False, "data": "no gh doc"}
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
            "localDocId": "unsaved:42",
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
    assert len(specs[0]["points"]) == 16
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
        "userStrings": {TAG_ROLE: "reference", TAG_SLICE_ID: "core", TAG_GENERATION_ID: "gen-interrupted"},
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
        "userStrings": {TAG_ROLE: "reference", TAG_SLICE_ID: "core", TAG_GENERATION_ID: "gen-cutover-old"},
    }
    jdata2 = json.loads(jpath.read_text(encoding="utf-8"))
    jdata2["phase"] = "cutover_started"
    jdata2["oldGenerationId"] = "gen-cutover-old"
    jdata2["newGenerationId"] = gen2_id
    jdata2["priorLockState"] = True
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

    # 6. Document change mid-sync aborts fail-closed with stale_document_serial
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
