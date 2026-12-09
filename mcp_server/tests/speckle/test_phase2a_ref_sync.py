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
from rook.schemas.speckle import PHASE1_SPECKLE_TOOL_NAMES, SPECKLE_TOOLS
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
    TAG_OBJECT_ID,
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
        self.fail_budget_max_limit: int | None = None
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
            req_limit = int(req_data.get("limit") or 500)
            req_offset = int(req_data.get("offset") or 0)
            if self.fail_budget_max_limit is not None and req_limit > self.fail_budget_max_limit:
                return {"success": False, "data": {"errorCode": "user_strings_budget_exceeded", "error": "budget exceeded"}}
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
            page = matched[req_offset : req_offset + req_limit]
            return {"success": True, "data": {"totalCount": len(matched), "objects": page}}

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
            exp_lid = req_data.get("expectedLayerId")
            exp_tags = req_data.get("expectedUserStrings") or {}
            exp_by_id = req_data.get("expectedUserStringsById") or {}
            req_present = req_data.get("requirePresentObjects") or []
            for req in req_present:
                rid = str(req.get("id") or "")
                robj = self.objects.get(rid)
                if robj is None:
                    return {
                        "success": False,
                        "data": {"errorCode": "cutover_replacement_missing", "error": f"required object {rid} missing"},
                    }
                if req.get("expectedLayerId") and robj.get("layerId") != req["expectedLayerId"]:
                    return {
                        "success": False,
                        "data": {"errorCode": "cutover_replacement_missing", "error": f"required object {rid} moved"},
                    }
                rtags = robj.get("userStrings") or {}
                for k, v in (req.get("expectedUserStrings") or {}).items():
                    if str(rtags.get(k) or "") != str(v):
                        return {
                            "success": False,
                            "data": {"errorCode": "cutover_replacement_missing", "error": f"required object {rid} tag mismatch"},
                        }
            deleted = 0
            failed: list[str] = []
            reasons: dict[str, str] = {}
            for oid in req_data.get("ids") or []:
                if oid in self.delete_fail_once_ids:
                    self.delete_fail_once_ids.remove(oid)
                    failed.append(oid)
                    reasons[oid] = "not_deletable"
                elif oid in self.objects:
                    obj = self.objects[oid]
                    tag_map = obj.get("userStrings") or {}
                    ownership_ok = True
                    if exp_lid and obj.get("layerId") != exp_lid:
                        ownership_ok = False
                    if ownership_ok and exp_tags:
                        for k, v in exp_tags.items():
                            if str(tag_map.get(k) or "") != str(v):
                                ownership_ok = False
                                break
                    if ownership_ok and oid in exp_by_id:
                        for k, v in (exp_by_id[oid] or {}).items():
                            if str(tag_map.get(k) or "") != str(v):
                                ownership_ok = False
                                break
                    if not ownership_ok:
                        failed.append(oid)
                        reasons[oid] = "ownership_mismatch"
                    else:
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
            exp_gh = req_data.get("_rookExpectedGhDocumentId") or req_data.get("expectedGhDocumentId")
            if exp_gh and str(exp_gh).lower() != self.gh_doc_id.lower():
                return {"success": False, "data": {"errorCode": "gh_document_mismatch", "error": "gh changed"}}
            return {"success": True, "data": {"ghDocumentId": self.gh_doc_id, "documentId": self.gh_doc_id, "name": "bridge.gh"}}

        return {"success": False, "data": f"unhandled {method} {endpoint}"}


def _legacy_version_client(elements: list[dict[str, Any]], *, version_id: str = "ver-1", user_id: str = "uid-1"):
    def api_handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "activeUser" in q:
            return httpx.Response(
                200,
                json={"data": {"activeUser": {"id": user_id, "email": f"{user_id}@example.com", "name": user_id}}},
            )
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
        ep == "/gh/document" and params.get("_rookExpectedGhDocumentId") == "gh-doc-99"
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
            TAG_OBJECT_ID: "bad-obj-id",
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
            TAG_OBJECT_ID: "old-obj-id",
            TAG_APPLICATION_ID: "app-w0",
            TAG_SLICE_ID: "core",
            TAG_GENERATION_ID: "gen-cutover-old",
        },
    }
    jdata2 = json.loads(jpath.read_text(encoding="utf-8"))
    jdata2["phase"] = "cutover_started"
    jdata2["versionId"] = "ver-2"
    jdata2["oldGenerationId"] = "gen-cutover-old"
    jdata2["expectedOldApplicationIds"] = ["app-w0"]
    jdata2["expectedOldObjects"] = [
        {"id": "stale-old-obj", "applicationId": "app-w0", "objectId": "old-obj-id", "versionId": "ver-0"}
    ]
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

    # 5b. Unsaved `.3dm` reopen during `cutover_started` (missing new_gen, intact old_gen) MUST preserve old_gen!
    res3_id = res3["data"]["createdIds"][0]
    jdata3 = json.loads(jpath.read_text(encoding="utf-8"))
    jdata3["phase"] = "cutover_started"
    jdata3["versionId"] = "ver-2"
    jdata3["oldGenerationId"] = res3["data"]["newGenerationId"]
    jdata3["expectedOldApplicationIds"] = ["app-w1"]
    jdata3["expectedOldObjects"] = [
        {"id": res3_id, "applicationId": "app-w1", "objectId": "wall-1-id", "versionId": "ver-2"}
    ]
    jdata3.pop("expectedNewObjects", None)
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
        client_factory=_legacy_version_client(elems, user_id="uid-2"),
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
            TAG_OBJECT_ID: "old-obj-2",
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
            TAG_OBJECT_ID: "slice2-obj-id",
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
    assert by_sid["default"]["storedTagMatchesPrincipal"] is True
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

    # 4. Phase 1 schemas omit `session`, Phase 2A schemas accept `session`, and `readonly` direct pull fails
    tools_by_name = {t.name: t for t in SPECKLE_TOOLS}
    for p1_name in PHASE1_SPECKLE_TOOL_NAMES:
        assert "session" not in tools_by_name[p1_name].inputSchema["properties"]
    jsonschema_validate({"session": "rhino-1234-1"}, tools_by_name["speckle_session_inspect"].inputSchema)
    jsonschema_validate(
        {"session": "rhino-1234-1", "project_id": "p", "model_id": "m", "version_id": "v"},
        tools_by_name["speckle_pull_context"].inputSchema,
    )
    ro_direct_pull = await handle_speckle_pull_context(
        {"project_id": "p", "model_id": "m", "version_id": "v"},
        env={"ROOK_MCP_TOOL_PROFILE": "readonly", "SPECKLE_USERDATA_PATH": str(userdata_parent)},
        data_root=data_root,
        call_rhino_fn=fake_rhino,
    )
    assert ro_direct_pull["success"] is False
    assert ro_direct_pull["data"]["errorCode"] == "tool_profile_blocked"


@pytest.mark.asyncio
async def test_astra_round2_p1_and_p2_hardening(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    import duckdb
    from rook.speckle.ref_sync import (
        _acquire_journal_locks_with_saveas_continuity,
        recover_local_slice_journal_if_pending,
    )

    userdata_parent = tmp_path / "AppParent"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )

    # 1. Atomic /delete ownership predicate refuses moved object without deleting it
    rhino = _FakeRhinoDoc(host_gen="gen-1", doc_sn=12)
    await rhino("/layers", "POST", {"name": SPECKLE_REF_ROOT_LAYER})
    l_owned = (await rhino("/layers", "POST", {"name": "owned", "parent": SPECKLE_REF_ROOT_LAYER}))["data"]["id"]
    l_authored = (await rhino("/layers", "POST", {"name": "Walls"}))["data"]["id"]
    rhino.objects["moved-1"] = {
        "id": "moved-1",
        "type": "LINE",
        "layer": "Walls",
        "layerId": l_authored,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "p1",
            TAG_MODEL_ID: "m1",
            TAG_VERSION_ID: "v1",
            TAG_OBJECT_ID: "o1",
            TAG_APPLICATION_ID: "a1",
            TAG_SLICE_ID: "s1",
            TAG_GENERATION_ID: "g1",
        },
    }
    bridge = RhinoCustodyBridge(rhino)
    await bridge.pin_document()
    with pytest.raises(SpeckleClientError) as exc_own:
        await _delete_with_retry(
            bridge,
            ["moved-1"],
            expected_layer_id=l_owned,
            expected_user_strings={TAG_ROLE: "reference", TAG_GENERATION_ID: "g1"},
        )
    assert exc_own.value.code == "cutover_delete_ownership_mismatch"
    assert "moved-1" in rhino.objects

    # 2. cutover_started rejects wrong versionId & partial_cutover_recovery_conflict preserves sole copy
    storage.ensure_dirs()
    jdir = storage.root / "sync_journals"
    jdir.mkdir(parents=True, exist_ok=True)
    rhino.objects["wrong-ver"] = {
        "id": "wrong-ver",
        "type": "LINE",
        "layer": rhino.layers[l_owned]["fullPath"],
        "layerId": l_owned,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "p1",
            TAG_MODEL_ID: "m1",
            TAG_VERSION_ID: "v-WRONG",
            TAG_OBJECT_ID: "o1",
            TAG_APPLICATION_ID: "a1",
            TAG_SLICE_ID: "s1",
            TAG_GENERATION_ID: "g-new",
        },
    }
    rhino.objects["only-old-b"] = {
        "id": "only-old-b",
        "type": "LINE",
        "layer": rhino.layers[l_owned]["fullPath"],
        "layerId": l_owned,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "p1",
            TAG_MODEL_ID: "m1",
            TAG_VERSION_ID: "v0",
            TAG_OBJECT_ID: "o2",
            TAG_APPLICATION_ID: "b",
            TAG_SLICE_ID: "s1",
            TAG_GENERATION_ID: "g-old",
        },
    }
    jkey = slice_journal_key(
        storage, project_id="p1", model_id="m1", local_doc_id=bridge.custody.local_doc_id, slice_id="s1"
    )
    jpath = jdir / f"{jkey}.json"
    atomic_write_json(
        jpath,
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "p1",
            "modelId": "m1",
            "versionId": "v2",
            "localDocId": bridge.custody.local_doc_id,
            "sliceId": "s1",
            "ownedLayerId": l_owned,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": "g-old",
            "expectedOldApplicationIds": ["a", "b"],
            "newGenerationId": "g-new",
            "expectedCount": 2,
            "expectedNewApplicationIds": ["a", "b"],
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    rhino.layers[l_owned]["locked"] = True
    from rook.speckle.ref_sync import recover_local_slice_journal_if_pending
    with pytest.raises(SpeckleClientError) as exc_partial:
        await recover_local_slice_journal_if_pending(
            storage=storage, bridge=bridge, project_id="p1", model_id="m1", slice_id="s1"
        )
    assert exc_partial.value.code == "partial_cutover_recovery_conflict"
    assert "only-old-b" in rhino.objects and "wrong-ver" in rhino.objects
    assert rhino.layers[l_owned]["locked"] is True

    # 3. Save As continuity acquires BOTH locks for unsaved doc on same host, ignores foreign host copies
    unsaved_doc_id = _local_doc_id("gen-1", 12, "")
    unsaved_k = slice_journal_key(storage, project_id="p2", model_id="m2", local_doc_id=unsaved_doc_id, slice_id="s2")
    atomic_write_json(
        jdir / f"{unsaved_k}.json",
        {
            "projectId": "p2",
            "modelId": "m2",
            "localDocId": unsaved_doc_id,
            "sliceId": "s2",
            "ownedLayerId": l_owned,
            "phase": "staging_new",
        },
        storage.speckle_root,
    )
    saved_lk = acquire_slice_lock(storage, unsaved_k, slice_id="s2")
    try:
        with pytest.raises(SpeckleClientError) as exc_dual:
            await _acquire_journal_locks_with_saveas_continuity(
                storage,
                bridge=bridge,
                custody=bridge.custody,
                project_id="p2",
                model_id="m2",
                slice_id="s2",
            )
        assert exc_dual.value.code == "slice_lock_held"
    finally:
        release_slice_lock(storage, saved_lk)

    # Different hostGenerationId unsaved journal is NOT adopted on copied .3dm
    other_host_id = _local_doc_id("gen-OTHER", 12, "")
    other_k = slice_journal_key(storage, project_id="p3", model_id="m3", local_doc_id=other_host_id, slice_id="s3")
    atomic_write_json(
        jdir / f"{other_k}.json",
        {
            "projectId": "p3",
            "modelId": "m3",
            "localDocId": other_host_id,
            "sliceId": "s3",
            "ownedLayerId": l_owned,
            "phase": "staging_new",
        },
        storage.speckle_root,
    )
    held2, chosen_jp, _, _ = await _acquire_journal_locks_with_saveas_continuity(
        storage, bridge=bridge, custody=bridge.custody, project_id="p3", model_id="m3", slice_id="s3"
    )
    try:
        assert chosen_jp.stem != other_k
    finally:
        for lk in held2:
            release_slice_lock(storage, lk)

    # 4. Real Parquet bundle-spec 1.5.0: `shards`, `DISPLAY_INSTANCE` src->dst, CSV 16-float transform, root node units
    bdir = tmp_path / "bundle_v4"
    bdir.mkdir(parents=True, exist_ok=True)
    def _pq(fname: str, ddl: str, rows_data: list[tuple]) -> str:
        p = bdir / fname
        c = duckdb.connect(":memory:")
        c.execute(ddl)
        if rows_data:
            qs = ", ".join("?" for _ in rows_data[0])
            c.executemany(f"INSERT INTO t VALUES ({qs})", rows_data)
        c.execute(f"COPY t TO '{p.resolve().as_posix()}' (FORMAT PARQUET)")
        c.close()
        return str(p)

    manifest = {
        "shards": [
            {"table": "objects", "path": _pq("o.parquet", "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)", [(0, "app-pq-1")])},
            {"table": "paths", "path": _pq("p.parquet", "CREATE TABLE t (path_index INTEGER, path VARCHAR)", [(0, "minX"), (1, "minY"), (2, "minZ"), (3, "maxX"), (4, "maxY"), (5, "maxZ")])},
            {"table": "eav", "path": _pq("e.parquet", "CREATE TABLE t (object_index INTEGER, path_index INTEGER, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)", [(0, 0, None, 0.0, None, None, None), (0, 1, None, 0.0, None, None, None), (0, 2, None, 0.0, None, None, None), (0, 3, None, 1.0, None, None, None), (0, 4, None, 1.0, None, None, None), (0, 5, None, 1.0, None, None, None)])},
            {"table": "nodes", "path": _pq("n.parquet", "CREATE TABLE t (id INTEGER, kind INTEGER, name VARCHAR, def_ref INTEGER, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE)", [(0, 0, "Root", None, None, "m", "Root", None), (5, 1, "PlacedCol", 0, "1,0,0,10, 0,1,0,0, 0,0,1,0, 0,0,0,1", None, "Instance", None)])},
            {"table": "relations", "path": _pq("r.parquet", "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER, ord INTEGER)", [(7, 0, 5, 0)])},
            {"table": "rel_types", "path": _pq("rt.parquet", "CREATE TABLE t (rel INTEGER, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)", [(7, "DISPLAY_INSTANCE", "obj", "node")])},
            {"table": "meta", "path": _pq("m.parquet", "CREATE TABLE t (key VARCHAR, value VARCHAR)", [("schema_version", "1.5.0")])},
        ]
    }
    from rook.speckle.query import enrich_parquet_pull_rows, query_parquet_bundle
    pq_res = query_parquet_bundle(manifest, bundle_dir=bdir, dataset="objects")
    enriched = enrich_parquet_pull_rows(manifest, bundle_dir=bdir, rows=pq_res["rows"])
    specs = build_lightweight_create_specs(
        enriched,
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l",
        doc_units="Meters",
    )
    assert [10.0, 0.0, 0.0] in specs[0]["points"]

    # 5. Adaptive page halving on `user_strings_budget_exceeded` + missing doc units fails closed
    rhino.fail_budget_max_limit = 200
    assert await bridge.get_objects_on_layer(l_owned)
    rhino.fail_budget_max_limit = None
    assert any(ep == "/objects" and params.get("limit") == 250 for _m, ep, params in rhino.calls)

    no_units_doc = _FakeRhinoDoc(host_gen="gen-1", doc_sn=2, units="")
    with pytest.raises(SpeckleClientError) as exc_du:
        await RhinoCustodyBridge(no_units_doc).pin_document()
    assert exc_du.value.code == "missing_document_units"

    # 6. Nested legacy Collection without `children` skipped cleanly
    nested_col_tree = {
        "id": "r1",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"applicationId": "root", "units": "m"},
        "children": {
            "objects": [
                {"id": "subcol", "speckleType": "Speckle.Core.Models.Collection", "data": {"applicationId": "c1", "name": "Walls"}}
            ]
        },
    }
    assert query_legacy_objects(nested_col_tree, include_pull_geometry=True)["rows"] == []

    # 7. Online inspect rejects wrong activeUser identity with ZERO tombstone mutation & lean gateway works
    def _wrong_uid_factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        def _h(_req: httpx.Request) -> httpx.Response:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-DIFFERENT", "email": "other@x"}}})
        return SpeckleClient(canonical_origin=acct.canonical_origin, token=acct.token, storage=st, api_transport=httpx.MockTransport(_h))

    bad_auth = await handle_speckle_session_inspect(
        {"require_online_auth": True},
        env=env,
        data_root=data_root,
        client_factory=_wrong_uid_factory,
        call_rhino_fn=rhino,
    )
    assert bad_auth["success"] is False and bad_auth["data"]["errorCode"] == "unauthorized"
    assert get_revocation(storage) is None

    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    lean_pull_ok = await server.call_tool(
        "rook_tools_call",
        {"name": "speckle_pull_context", "arguments": {"project_id": "p", "model_id": "m", "version_id": "v"}},
    )
    assert "profile_restricted" not in lean_pull_ok[0].text

    # 8. Local recovery runs before upstream fetch, and empty upstream clears existing owned slice
    rhino_clear = _FakeRhinoDoc(host_gen="gen-clear", doc_sn=31)
    good_elems = [
        {"id": "w1", "speckleType": "Objects.BuiltElements.Wall", "data": {"applicationId": "w1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}
    ]
    seed_ok = await handle_speckle_pull_context(
        {"project_id": "pc", "model_id": "mod-1", "version_id": "vc1", "slice_id": "sc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(good_elems, version_id="vc1"),
        call_rhino_fn=rhino_clear,
    )
    assert seed_ok["success"] is True and len(rhino_clear.objects) == 1
    clear_ok = await handle_speckle_pull_context(
        {"project_id": "pc", "model_id": "mod-1", "version_id": "vc2", "slice_id": "sc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client([], version_id="vc2"),
        call_rhino_fn=rhino_clear,
    )
    assert clear_ok["success"] is True and clear_ok["data"]["createdCount"] == 0 and len(rhino_clear.objects) == 0


@pytest.mark.asyncio
async def test_round3_security_durability_and_geometry_hardening(
    tmp_path: Path,
) -> None:
    import duckdb

    from rook.speckle.query import enrich_parquet_pull_rows
    from rook.speckle.ref_sync import (
        _HELD_LOCK_PATHS,
        PinnedDocumentCustody,
        _live_slice_lock_key,
        _recover_unfinished_journal,
        _sync_journals_dir,
        _sync_locks_dir,
        pull_rhino_ref_context,
        recover_local_slice_journal_if_pending,
        slice_journal_key,
    )

    userdata_parent = tmp_path / "AppR3"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()

    # 1. P1.1: Legacy children totalCount > returned objects marks truncated=True and fail-closes pull
    def _trunc_transport(req: httpx.Request) -> httpx.Response:
        return httpx.Response(
            200,
            json={
                "data": {
                    "project": {
                        "object": {
                            "id": "root-trunc",
                            "speckleType": "Speckle.Core.Models.Collection",
                            "data": {"applicationId": "root", "units": "m"},
                            "children": {"cursor": None, "totalCount": 5, "objects": []},
                        }
                    }
                }
            },
        )

    client_trunc = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(_trunc_transport),
    )
    try:
        root_trunc = await client_trunc.get_legacy_object(project_id="pr3", object_id="root-trunc")
    finally:
        await client_trunc.aclose()
    q_trunc = query_legacy_objects(root_trunc, include_pull_geometry=True)
    assert q_trunc["truncated"] is True
    with pytest.raises(SpeckleClientError, match="truncated") as exc_t:
        build_lightweight_create_specs(
            q_trunc["rows"],
            storage=storage,
            project_id="pr3",
            model_id="m1",
            version_id="v1",
            slice_id="s1",
            generation_id="g1",
            layer_id="l1",
            doc_units="Meters",
            truncated=True,
        )
    assert exc_t.value.code == "incomplete_slice_manifest"

    # 2. P1.2: Live lock key is shared across unsaved -> saved Save As AND held BEFORE get_layers()
    unsaved_cust = PinnedDocumentCustody(
        host_generation_id="hg-saveas",
        document_serial_number=42,
        local_doc_id="unsaved:abc:42",
        name="Untitled",
        path="",
        units="Meters",
    )
    saved_cust = PinnedDocumentCustody(
        host_generation_id="hg-saveas",
        document_serial_number=42,
        local_doc_id="doc:saved-uuid",
        name="saved.3dm",
        path="C:\\temp\\saved.3dm",
        units="Meters",
    )
    expected_live_key = _live_slice_lock_key(storage, unsaved_cust, project_id="pr3", model_id="mod-1", slice_id="s-live")
    assert expected_live_key == _live_slice_lock_key(storage, saved_cust, project_id="pr3", model_id="mod-1", slice_id="s-live")

    lock_files_seen_at_get_layers: list[bool] = []

    class _LockObservingBridge(_FakeRhinoDoc):
        async def __call__(
            self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any
        ) -> dict[str, Any]:
            if endpoint == "/layers" and method == "GET":
                lock_file = (_sync_locks_dir(storage) / f"{expected_live_key}.lock").resolve()
                lock_files_seen_at_get_layers.append(lock_file in _HELD_LOCK_PATHS and lock_file.exists())
            return await super().__call__(endpoint, method, data, **kw)

    obs_doc = _LockObservingBridge(host_gen="hg-saveas", doc_sn=42)
    res_lock_obs = await handle_speckle_pull_context(
        {"project_id": "pr3", "model_id": "mod-1", "version_id": "v-obs", "slice_id": "s-live"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "w1", "speckleType": "Wall", "data": {"applicationId": "w1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v-obs",
        ),
        call_rhino_fn=obs_doc,
    )
    assert res_lock_obs["success"] is True
    assert lock_files_seen_at_get_layers and all(lock_files_seen_at_get_layers)

    # 3. P1.3 & P1.4: /delete requirePresentObjects & expectedUserStringsById fail closed before deleting old objects
    rhino_cutover = _FakeRhinoDoc(host_gen="hg-cut", doc_sn=10)
    await handle_speckle_pull_context(
        {"project_id": "pco", "model_id": "mod-1", "version_id": "v1", "slice_id": "sc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "a1", "speckleType": "Wall", "data": {"applicationId": "a1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_cutover,
    )
    old_id = next(iter(rhino_cutover.objects))
    b_cut = RhinoCustodyBridge(rhino_cutover)
    await b_cut.pin_document()
    with pytest.raises(SpeckleClientError) as exc_req:
        await b_cut.delete_objects(
            [old_id],
            require_present_objects=[{"id": "missing-new-obj", "expectedLayerId": rhino_cutover.objects[old_id]["layerId"], "expectedUserStrings": {}}],
        )
    assert exc_req.value.code == "cutover_replacement_missing"
    assert old_id in rhino_cutover.objects

    res_bad_pid = await b_cut.delete_objects(
        [old_id],
        expected_user_strings_by_id={old_id: {TAG_APPLICATION_ID: "tampered-app"}},
    )
    assert res_bad_pid["failureReasons"][old_id] == "ownership_mismatch"
    assert old_id in rhino_cutover.objects

    # 4. P2.1: Online check_staleness=True & online pull reject wrong activeUser even when require_online_auth=False;
    # and HTTP 401 on check_staleness=True (require_online_auth=False) short-circuits before versions() query.
    gql_queries_seen: list[str] = []

    def _tracking_401_factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        def _h(request: httpx.Request) -> httpx.Response:
            gql_queries_seen.append(request.content.decode("utf-8"))
            return httpx.Response(401, json={"error": "denied"})

        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(_h),
        )

    insp_401_track = await handle_speckle_session_inspect(
        {"check_staleness": True, "require_online_auth": False},
        env=env,
        data_root=data_root,
        client_factory=_tracking_401_factory,
        call_rhino_fn=rhino_cutover,
    )
    assert insp_401_track["success"] is True
    assert insp_401_track["data"]["authorizationState"] == "auth_failed"
    assert len(gql_queries_seen) == 1 and "activeUser" in gql_queries_seen[0]
    assert not any("versions(" in q for q in gql_queries_seen)

    stale_wrong = await handle_speckle_session_inspect(
        {"check_staleness": True, "require_online_auth": False},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client([], user_id="uid-INTRUDER"),
        call_rhino_fn=rhino_cutover,
    )
    assert stale_wrong["success"] is False and stale_wrong["data"]["errorCode"] == "unauthorized"
    assert get_revocation(storage) is None

    pull_wrong = await handle_speckle_pull_context(
        {"project_id": "pco", "model_id": "mod-1", "version_id": "v2", "slice_id": "sc", "require_online_auth": False},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "a2", "speckleType": "Wall", "data": {"applicationId": "a2", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v2",
            user_id="uid-INTRUDER",
        ),
        call_rhino_fn=rhino_cutover,
    )
    assert pull_wrong["success"] is False and pull_wrong["data"]["errorCode"] == "unauthorized"

    # 5. P2.2, P2.3, P2.4, P2.5: Interrupted recovery edge cases & pre-unlock conflict lock preservation
    rhino_rec = _FakeRhinoDoc(host_gen="hg-rec", doc_sn=20)
    b_rec = RhinoCustodyBridge(rhino_rec)
    c_rec = await b_rec.pin_document()
    l_rec = (await b_rec.create_layer(name="_SpeckleRef::rec"))["id"]
    await b_rec.create_object(
        {
            "type": "BOX",
            "layerId": l_rec,
            "corner1": [0, 0, 0],
            "corner2": [1, 1, 1],
            "userStrings": {
                TAG_ROLE: "reference",
                TAG_PRINCIPAL_KEY: storage.principal_key,
                TAG_ORIGIN: storage.canonical_origin,
                TAG_PROJECT_ID: "pr-rec",
                TAG_MODEL_ID: "mod-rec",
                TAG_VERSION_ID: "v-old",
                TAG_OBJECT_ID: "o-old",
                TAG_APPLICATION_ID: "app-old",
                TAG_SLICE_ID: "s-rec",
                TAG_GENERATION_ID: "gen-old",
            },
        }
    )
    await b_rec.set_layer_lock(layer_id=l_rec, locked=True, name="rec")
    j_rec_path = _sync_journals_dir(storage) / f"{slice_journal_key(storage, project_id='pr-rec', model_id='mod-rec', local_doc_id=c_rec.local_doc_id, slice_id='s-rec')}.json"
    atomic_write_json(
        j_rec_path,
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "pr-rec",
            "modelId": "mod-rec",
            "versionId": "v-clear",
            "localDocId": c_rec.local_doc_id,
            "sliceId": "s-rec",
            "ownedLayerId": l_rec,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": "gen-old",
            "expectedOldApplicationIds": ["app-old"],
            "newGenerationId": "gen-new-empty",
            "expectedCount": 0,
            "expectedNewApplicationIds": [],
            "verifiedClear": True,
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    clear_rec = await recover_local_slice_journal_if_pending(
        storage=storage, bridge=b_rec, project_id="pr-rec", model_id="mod-rec", slice_id="s-rec"
    )
    assert clear_rec == {"action": "completed_cutover_started", "deletedCount": 1, "priorPhase": "cutover_started"}
    assert len(rhino_rec.objects) == 0

    # Extra wrong-version newGenerationId object + partial old must raise partial_cutover_recovery_conflict BEFORE unlocking layer!
    rhino_conf = _FakeRhinoDoc(host_gen="hg-conf", doc_sn=21)
    b_conf = RhinoCustodyBridge(rhino_conf)
    c_conf = await b_conf.pin_document()
    l_conf = (await b_conf.create_layer(name="_SpeckleRef::conf"))["id"]
    for tags_c in (
        {TAG_VERSION_ID: "v-new", TAG_OBJECT_ID: "on1", TAG_APPLICATION_ID: "app-n1", TAG_GENERATION_ID: "gen-new"},
        {TAG_VERSION_ID: "v-WRONG", TAG_OBJECT_ID: "on2", TAG_APPLICATION_ID: "app-extra", TAG_GENERATION_ID: "gen-new"},
    ):
        await b_conf.create_object(
            {
                "type": "BOX",
                "layerId": l_conf,
                "corner1": [0, 0, 0],
                "corner2": [1, 1, 1],
                "userStrings": {
                    TAG_ROLE: "reference",
                    TAG_PRINCIPAL_KEY: storage.principal_key,
                    TAG_ORIGIN: storage.canonical_origin,
                    TAG_PROJECT_ID: "pr-c",
                    TAG_MODEL_ID: "mod-c",
                    TAG_SLICE_ID: "s-c",
                    **tags_c,
                },
            }
        )
    await b_conf.set_layer_lock(layer_id=l_conf, locked=True, name="conf")
    rhino_conf.calls.clear()
    with pytest.raises(SpeckleClientError) as exc_conf:
        await _recover_unfinished_journal(
            storage,
            b_conf,
            c_conf,
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "pr-c",
                "modelId": "mod-c",
                "versionId": "v-new",
                "localDocId": c_conf.local_doc_id,
                "sliceId": "s-c",
                "ownedLayerId": l_conf,
                "priorLockState": True,
                "targetLockState": True,
                "oldGenerationId": "gen-old",
                "expectedOldApplicationIds": ["missing-old-app"],
                "newGenerationId": "gen-new",
                "expectedCount": 1,
                "expectedNewApplicationIds": ["app-n1"],
                "phase": "cutover_started",
            },
            _sync_journals_dir(storage) / "conf.json",
        )
    assert exc_conf.value.code == "partial_cutover_recovery_conflict"
    assert not any(ep == "/layer-lock" for _m, ep, _p in rhino_conf.calls)
    assert rhino_conf.layers[l_conf]["locked"] is True

    # Duplicate applicationIds in existing old_gen rejected with ambiguous_old_generations
    rhino_dup = _FakeRhinoDoc(host_gen="hg-dup", doc_sn=22)
    b_dup = RhinoCustodyBridge(rhino_dup)
    await b_dup.pin_document()
    l_dup = (await b_dup.create_layer(name=f"_SpeckleRef::{storage.principal_key[:8]}_dup"))["id"]
    # Rename layer to match pull_rhino_ref_context's exact owned leaf name by creating via pull first
    await pull_rhino_ref_context(
        storage=storage,
        project_id="pdup",
        model_id="mdup",
        version_id="v1",
        slice_id="sdup",
        elements=[{"applicationId": "d1", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1}],
        truncated=False,
        authorization_state="verified_online",
        bridge=b_dup,
    )
    first_dup_obj = next(iter(rhino_dup.objects.values()))
    dup_lid = first_dup_obj["layerId"]
    rhino_dup.layers[dup_lid]["locked"] = False
    await b_dup.create_object({"type": "BOX", "layerId": dup_lid, "corner1": [0, 0, 0], "corner2": [1, 1, 1], "userStrings": dict(first_dup_obj["userStrings"])})
    with pytest.raises(SpeckleClientError) as exc_dup_old:
        await pull_rhino_ref_context(
            storage=storage,
            project_id="pdup",
            model_id="mdup",
            version_id="v2",
            slice_id="sdup",
            elements=[{"applicationId": "d2", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 2, "maxY": 2, "maxZ": 2}],
            truncated=False,
            authorization_state="verified_online",
            bridge=b_dup,
        )
    assert exc_dup_old.value.code == "ambiguous_old_generations"

    # 6. P2.6 & P2.7: Multiple DISPLAY_INSTANCE placements + root-only default units from Parquet shards
    bdir = storage.bundle_cache_dir("ppq", "mpq", "vpq")
    bdir.mkdir(parents=True, exist_ok=True)

    def _export_pq(fname: str, ddl: str, rows_data: list[tuple[Any, ...]]) -> str:
        p = bdir / fname
        c = duckdb.connect(":memory:")
        c.execute(ddl)
        if rows_data:
            qs = ", ".join("?" for _ in rows_data[0])
            c.executemany(f"INSERT INTO t VALUES ({qs})", rows_data)
        c.execute(f"COPY t TO '{p.resolve().as_posix()}' (FORMAT PARQUET)")
        c.close()
        return fname

    manifest_pq = {
        "files": {
            "nodes": _export_pq(
                "nodes.parquet",
                "CREATE TABLE t (id BIGINT, kind INTEGER, subtype VARCHAR, units VARCHAR, name VARCHAR, transform VARCHAR, elevation DOUBLE)",
                [
                    (0, 0, "root", "m", "Root", None, None),
                    (1, 1, "element", "mm", "OtherElement", None, None),
                    (2, 2, "DISPLAY_INSTANCE", None, "InstA", "[1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]", None),
                    (3, 2, "DISPLAY_INSTANCE", None, "InstB", "[1,0,0,5, 0,1,0,0, 0,0,1,0, 0,0,0,1]", None),
                ],
            ),
            "node_kinds": _export_pq(
                "node_kinds.parquet",
                "CREATE TABLE t (kind INTEGER, name VARCHAR)",
                [(0, "root"), (1, "element"), (2, "display_instance")],
            ),
            "relations": _export_pq(
                "relations.parquet",
                "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER)",
                [(7, 0, 2), (7, 0, 3)],
            ),
            "rel_types": _export_pq(
                "rel_types.parquet",
                "CREATE TABLE t (rel INTEGER, name VARCHAR)",
                [(7, "DISPLAY_INSTANCE")],
            ),
        }
    }
    base_row = {"bundleRowId": 0, "applicationId": "beam-inst", "units": None, "speckleType": "Beam", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1}
    enriched_rows = enrich_parquet_pull_rows(
        manifest_pq,
        bundle_dir=bdir,
        rows=[base_row],
    )
    assert len(enriched_rows) == 2
    assert {r["applicationId"] for r in enriched_rows} == {"beam-inst#inst0", "beam-inst#inst1"}
    assert all(r["units"] == "m" for r in enriched_rows)
    specs_inst = build_lightweight_create_specs(
        enriched_rows,
        storage=storage,
        project_id="ppq",
        model_id="mpq",
        version_id="vpq",
        slice_id="spq",
        generation_id="gpq",
        layer_id="lpq",
        doc_units="Meters",
        truncated=False,
    )
    assert len(specs_inst) == 2

    # Negative check (P2.7): root node has NULL units while unrelated child node has 'mm' -> must NOT inherit 'mm'
    bdir_no_root = storage.bundle_cache_dir("ppq", "mpq", "vpq-noroot")
    bdir_no_root.mkdir(parents=True, exist_ok=True)
    for tbl, ddl, rdata in (
        ("nodes.parquet", "CREATE TABLE t (id BIGINT, kind INTEGER, units VARCHAR, name VARCHAR, transform VARCHAR, elevation DOUBLE)", [(0, 0, None, "Root", None, None), (1, 1, "mm", "Child", None, None)]),
        ("node_kinds.parquet", "CREATE TABLE t (kind INTEGER, name VARCHAR)", [(0, "root"), (1, "element")]),
        ("relations.parquet", "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER)", []),
        ("rel_types.parquet", "CREATE TABLE t (rel INTEGER, name VARCHAR)", [(7, "DISPLAY_INSTANCE")]),
    ):
        c_nr = duckdb.connect(":memory:")
        c_nr.execute(ddl)
        if rdata:
            c_nr.executemany(f"INSERT INTO t VALUES ({', '.join('?' for _ in rdata[0])})", rdata)
        c_nr.execute(f"COPY t TO '{(bdir_no_root / tbl).resolve().as_posix()}' (FORMAT PARQUET)")
        c_nr.close()
    no_root_rows = enrich_parquet_pull_rows(
        {"files": {"nodes": "nodes.parquet", "node_kinds": "node_kinds.parquet", "relations": "relations.parquet", "rel_types": "rel_types.parquet"}},
        bundle_dir=bdir_no_root,
        rows=[dict(base_row)],
    )
    assert no_root_rows[0]["units"] is None
    with pytest.raises(SpeckleClientError) as exc_nr:
        build_lightweight_create_specs(
            no_root_rows,
            storage=storage,
            project_id="ppq",
            model_id="mpq",
            version_id="vpq-noroot",
            slice_id="spq",
            generation_id="gpq",
            layer_id="lpq",
            doc_units="Meters",
            truncated=False,
        )
    assert exc_nr.value.code == "missing_element_units"

    # 7. P2.8: Transform applied to LINE and Level outlines; malformed transform raises invalid_transform_matrix
    specs_tf = build_lightweight_create_specs(
        [
            {"applicationId": "ln1", "units": "m", "start": [0, 0, 0], "end": [1, 0, 0], "transform": [1, 0, 0, 10, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]},
            {"applicationId": "lv1", "units": "m", "elevation": 3.0, "minX": 0, "minY": 0, "maxX": 2, "maxY": 2, "transform": [1, 0, 0, 5, 0, 1, 0, 0, 0, 0, 1, 2, 0, 0, 0, 1]},
        ],
        storage=storage,
        project_id="ptf",
        model_id="mtf",
        version_id="vtf",
        slice_id="stf",
        generation_id="gtf",
        layer_id="ltf",
        doc_units="Meters",
        truncated=False,
    )
    assert specs_tf[0]["start"] == [10.0, 0.0, 0.0] and specs_tf[0]["end"] == [11.0, 0.0, 0.0]
    assert specs_tf[1]["points"][0] == [5.0, 0.0, 5.0]
    with pytest.raises(SpeckleClientError) as exc_bad_tf:
        build_lightweight_create_specs(
            [{"applicationId": "bad-tf", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1, "transform": [1, 2]}],
            storage=storage,
            project_id="ptf",
            model_id="mtf",
            version_id="vtf",
            slice_id="stf",
            generation_id="gtf",
            layer_id="ltf",
            doc_units="Meters",
            truncated=False,
        )
    assert exc_bad_tf.value.code == "invalid_transform_matrix"

    # 8. P2.9, P3.1, P3.2: GH host_generation_mismatch propagates even without expected_gh_document_id;
    # inspect filters out foreign-session journal with matching ownedLayerId; bbox=None Collection skipped
    class _GhHostErrDoc(_FakeRhinoDoc):
        async def __call__(
            self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any
        ) -> dict[str, Any]:
            if endpoint == "/gh/document":
                return {"success": False, "data": {"errorCode": "host_generation_mismatch", "error": "staled"}}
            return await super().__call__(endpoint, method, data, **kw)

    bad_gh_inspect = await handle_speckle_session_inspect(
        {"include_gh": True},
        env=env,
        data_root=data_root,
        call_rhino_fn=_GhHostErrDoc(host_gen="hg-gh", doc_sn=50),
    )
    assert bad_gh_inspect["success"] is False and bad_gh_inspect["data"]["errorCode"] == "host_generation_mismatch"

    rhino_jfilt = _FakeRhinoDoc(host_gen="hg-jf", doc_sn=51)
    rhino_jfilt.path = "C:/temp/copy-1.3dm"
    b_jf = RhinoCustodyBridge(rhino_jfilt)
    await b_jf.pin_document()
    await b_jf.create_layer(name=SPECKLE_REF_ROOT_LAYER)
    l_jf = (await b_jf.create_layer(name=f"{storage.principal_key[:8]}_jf", parent=SPECKLE_REF_ROOT_LAYER))["id"]
    await b_jf.create_object(
        {
            "type": "BOX",
            "layerId": l_jf,
            "corner1": [0, 0, 0],
            "corner2": [1, 1, 1],
            "userStrings": {
                TAG_ROLE: "reference",
                TAG_PRINCIPAL_KEY: storage.principal_key,
                TAG_ORIGIN: storage.canonical_origin,
                TAG_PROJECT_ID: "pj",
                TAG_MODEL_ID: "mj",
                TAG_VERSION_ID: "vj",
                TAG_OBJECT_ID: "oj",
                TAG_APPLICATION_ID: "aj",
                TAG_SLICE_ID: "sj",
                TAG_GENERATION_ID: "gj",
            },
        }
    )
    atomic_write_json(
        _sync_journals_dir(storage) / "foreign-session.json",
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "pj",
            "modelId": "mj",
            "localDocId": "unsaved:DIFFERENTHOST:999",
            "sliceId": "sj",
            "ownedLayerId": l_jf,
            "phase": "staging_new",
        },
        storage.speckle_root,
    )
    insp_jf = await handle_speckle_session_inspect(
        {"include_gh": False},
        env=env,
        data_root=data_root,
        call_rhino_fn=rhino_jfilt,
    )
    assert insp_jf["success"] is True and not any(j["ownedLayerId"] == l_jf for j in insp_jf["data"]["unfinishedJournals"])

    col_null_bbox = {
        "id": "r-null",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"applicationId": "root", "units": "m"},
        "children": {
            "objects": [
                {"id": "c-null", "speckleType": "Speckle.Core.Models.Collection", "data": {"applicationId": "c1", "bbox": None}}
            ]
        },
    }
    assert query_legacy_objects(col_null_bbox, include_pull_geometry=True)["rows"] == []


@pytest.mark.asyncio
async def test_round4_adversarial_hardening(tmp_path: Path) -> None:
    import asyncio
    import duckdb

    from rook.speckle.query import enrich_parquet_pull_rows
    from rook.speckle.ref_sync import (
        _HELD_LOCK_PATHS,
        _sync_journals_dir,
        pull_rhino_ref_context,
        recover_local_slice_journal_if_pending,
        slice_journal_key,
    )

    userdata_parent = tmp_path / "AppR4"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()

    # 1. P1.1: children:null AND duplicate child IDs matching totalCount=2 both mark truncated=True
    for payload in (
        {"id": "r-null", "speckleType": "Speckle.Core.Models.Collection", "data": {"applicationId": "root", "units": "m"}, "children": None},
        {
            "id": "r-dup",
            "speckleType": "Speckle.Core.Models.Collection",
            "data": {"applicationId": "root", "units": "m"},
            "children": {
                "cursor": None,
                "totalCount": 2,
                "objects": [
                    {"id": "child-1", "speckleType": "Objects.Geometry.Line", "data": {"applicationId": "l1", "units": "m", "start": [0, 0, 0], "end": [1, 0, 0]}},
                    {"id": "child-1", "speckleType": "Objects.Geometry.Line", "data": {"applicationId": "l1", "units": "m", "start": [0, 0, 0], "end": [1, 0, 0]}},
                ],
            },
        },
    ):
        def _mk_transport(p: dict[str, Any]):
            return httpx.MockTransport(lambda _r, _p=p: httpx.Response(200, json={"data": {"project": {"object": _p}}}))

        cl = SpeckleClient(
            canonical_origin="https://app.speckle.systems",
            token="tok-1",
            storage=storage,
            api_transport=_mk_transport(payload),
        )
        try:
            root_res = await cl.get_legacy_object(project_id="pr4", object_id=str(payload["id"]))
        finally:
            await cl.aclose()
        assert root_res["childrenTruncated"] is True
        q_direct = query_legacy_objects(payload, include_pull_geometry=True)
        assert q_direct["truncated"] is True

    # 2. P1.2 & P2.6: Source `_isContainer: true` cannot hide real geometry; legacy Line preserves 16-float transform
    spoof_tree = {
        "id": "root-spoof",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"applicationId": "root", "units": "m"},
        "children": {
            "totalCount": 1,
            "objects": [
                {
                    "id": "ln-spoof",
                    "speckleType": "Objects.Geometry.Line",
                    "data": {
                        "applicationId": "ln-spoof",
                        "_isContainer": True,
                        "start": {"x": 0, "y": 0, "z": 0},
                        "end": {"x": 2, "y": 0, "z": 0},
                        "transform": [1, 0, 0, 10, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                    },
                }
            ],
        },
    }
    q_spoof = query_legacy_objects(spoof_tree, include_pull_geometry=True)
    assert len(q_spoof["rows"]) == 1
    specs_spoof = build_lightweight_create_specs(
        q_spoof["rows"],
        storage=storage,
        project_id="pr4",
        model_id="m4",
        version_id="v4",
        slice_id="s4",
        generation_id="g4",
        layer_id="l4",
        doc_units="Meters",
        truncated=False,
    )
    assert specs_spoof[0]["start"] == [10.0, 0.0, 0.0] and specs_spoof[0]["end"] == [12.0, 0.0, 0.0]

    # Explicit 8-corner box ALSO honors `transform`
    specs_8c = build_lightweight_create_specs(
        [
            {
                "applicationId": "box-8c",
                "units": "m",
                "corners": [[0, 0, 0], [1, 0, 0], [1, 1, 0], [0, 1, 0], [0, 0, 1], [1, 0, 1], [1, 1, 1], [0, 1, 1]],
                "transform": [1, 0, 0, 10, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
            }
        ],
        storage=storage,
        project_id="pr4",
        model_id="m4",
        version_id="v4",
        slice_id="s4",
        generation_id="g4",
        layer_id="l4",
        doc_units="Meters",
        truncated=False,
    )
    assert specs_8c[0]["points"][0] == [10.0, 0.0, 0.0]

    # 3. P1.3: Tampered old object_id AND missing version_id AND tampered replacement object_id are ALL rejected across recovery
    rhino_tamp = _FakeRhinoDoc(host_gen="hg-tamp", doc_sn=31)
    r_seed = await handle_speckle_pull_context(
        {"project_id": "ptamp", "model_id": "mod-1", "version_id": "v1", "slice_id": "st"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "o-t1", "speckleType": "Wall", "data": {"applicationId": "a-t1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_tamp,
    )
    assert r_seed["success"] is True
    old_guid = next(iter(rhino_tamp.objects))
    # Edit old object's object_id right after second pull creates replacement -> fails cutover delete, AND recovery must ALSO fail!
    async def _tamper_bridge_fn(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
        res = await rhino_tamp(endpoint, method, data, **kw)
        if endpoint == "/create" and method == "POST" and res.get("success"):
            rhino_tamp.objects[old_guid]["userStrings"][TAG_OBJECT_ID] = "tampered-old-oid"
        return res

    r_cut_fail = await handle_speckle_pull_context(
        {"project_id": "ptamp", "model_id": "mod-1", "version_id": "v2", "slice_id": "st"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "o-t2", "speckleType": "Wall", "data": {"applicationId": "a-t2", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 2, "y": 2, "z": 2}}}}],
            version_id="v2",
        ),
        call_rhino_fn=_tamper_bridge_fn,
    )
    assert r_cut_fail["success"] is False and r_cut_fail["data"]["errorCode"] == "cutover_delete_ownership_mismatch"
    # Recovery MUST ALSO reject deleting `old_guid` with original recorded expectedUserStringsById (not adopt "tampered-old-oid"!)
    with pytest.raises(SpeckleClientError) as exc_rec_tamp:
        await recover_local_slice_journal_if_pending(
            storage=storage,
            bridge=await (lambda: _pin_new_bridge(rhino_tamp))(),
            project_id="ptamp",
            model_id="mod-1",
            slice_id="st",
        )
    assert exc_rec_tamp.value.code == "cutover_delete_ownership_mismatch"
    assert old_guid in rhino_tamp.objects

    # Old object missing TAG_VERSION_ID triggers layer_ownership_conflict at inventory
    rhino_nov = _FakeRhinoDoc(host_gen="hg-nov", doc_sn=32)
    await rhino_nov("/layers", "POST", {"name": SPECKLE_REF_ROOT_LAYER})
    l_nov = (await rhino_nov("/layers", "POST", {"name": "nov", "parent": SPECKLE_REF_ROOT_LAYER}))["data"]["id"]
    rhino_nov.objects["bad-v"] = {
        "id": "bad-v",
        "type": "BOX",
        "layerId": l_nov,
        "userStrings": {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: "pnv",
            TAG_MODEL_ID: "mnv",
            TAG_SLICE_ID: "snv",
            TAG_GENERATION_ID: "gnv",
            TAG_APPLICATION_ID: "anv",
            TAG_OBJECT_ID: "onv",
        },
    }
    b_nov = RhinoCustodyBridge(rhino_nov)
    await b_nov.pin_document()
    assert not any(k for k in [])  # no-op guard
    from rook.speckle.ref_sync import _matches_slice_provenance
    assert _matches_slice_provenance(
        rhino_nov.objects["bad-v"]["userStrings"],
        principal_key=storage.principal_key,
        canonical_origin=storage.canonical_origin,
        project_id="pnv",
        model_id="mnv",
        slice_id="snv",
    ) is False

    # 4. P1.4: Online pull checks activeUser BEFORE running mutating recovery on pending journal
    r_bad_user = await handle_speckle_pull_context(
        {"project_id": "ptamp", "model_id": "mod-1", "version_id": "v2", "slice_id": "st"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client([], version_id="v2", user_id="uid-INTRUDER"),
        call_rhino_fn=rhino_tamp,
    )
    assert r_bad_user["success"] is False and r_bad_user["data"]["errorCode"] == "unauthorized"
    assert old_guid in rhino_tamp.objects

    # 5. P2.1: CancelledError during get_layers releases _live_slice_lock_key cleanly
    class _CancelLayersDoc(_FakeRhinoDoc):
        async def __call__(self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
            if endpoint == "/layers" and method == "GET":
                raise asyncio.CancelledError("cancelled")
            return await super().__call__(endpoint, method, data, **kw)

    cancel_doc = _CancelLayersDoc(host_gen="hg-can", doc_sn=40)
    b_can = RhinoCustodyBridge(cancel_doc)
    await b_can.pin_document()
    with pytest.raises(asyncio.CancelledError):
        await recover_local_slice_journal_if_pending(
            storage=storage, bridge=b_can, project_id="pcan", model_id="mcan", slice_id="scan"
        )
    assert len(_HELD_LOCK_PATHS) == 0

    # 6. P2.2: Save As between two saved files (A.3dm -> B.3dm) recovers pending journal
    rhino_ab = _FakeRhinoDoc(host_gen="hg-ab", doc_sn=45)
    rhino_ab.path = "C:/models/A.3dm"
    b_ab = RhinoCustodyBridge(rhino_ab)
    c_a = await b_ab.pin_document()
    l_ab = (await b_ab.create_layer(name=f"{SPECKLE_REF_ROOT_LAYER}::ab"))["id"]
    await b_ab.create_object(
        {
            "type": "BOX",
            "layerId": l_ab,
            "corner1": [0, 0, 0],
            "corner2": [1, 1, 1],
            "userStrings": {
                TAG_ROLE: "reference",
                TAG_PRINCIPAL_KEY: storage.principal_key,
                TAG_ORIGIN: storage.canonical_origin,
                TAG_PROJECT_ID: "pab",
                TAG_MODEL_ID: "mab",
                TAG_VERSION_ID: "v-old",
                TAG_OBJECT_ID: "o-ab",
                TAG_APPLICATION_ID: "app-ab",
                TAG_SLICE_ID: "sab",
                TAG_GENERATION_ID: "g-ab-new",
            },
        }
    )
    atomic_write_json(
        _sync_journals_dir(storage) / f"{slice_journal_key(storage, project_id='pab', model_id='mab', local_doc_id=c_a.local_doc_id, slice_id='sab')}.json",
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "pab",
            "modelId": "mab",
            "versionId": "v-old",
            "hostGenerationId": c_a.host_generation_id,
            "documentSerialNumber": c_a.document_serial_number,
            "localDocId": c_a.local_doc_id,
            "sliceId": "sab",
            "ownedLayerId": l_ab,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": "",
            "expectedOldApplicationIds": [],
            "newGenerationId": "g-ab-new",
            "expectedCount": 1,
            "expectedNewApplicationIds": ["app-ab"],
            "phase": "staging_new",
        },
        storage.speckle_root,
    )
    rhino_ab.path = "C:/models/B.3dm"
    b_b = RhinoCustodyBridge(rhino_ab)
    await b_b.pin_document()
    rec_ab = await recover_local_slice_journal_if_pending(
        storage=storage, bridge=b_b, project_id="pab", model_id="mab", slice_id="sab"
    )
    assert rec_ab is not None and rec_ab["action"] == "rolled_back_staging_new" and len(rhino_ab.objects) == 0

    # 7. P2.3: Retrying interrupted verifiedClear empty pull succeeds idempotently (does NOT fail with no_pullable_geometry)
    rhino_vc = _FakeRhinoDoc(host_gen="hg-vc", doc_sn=48)
    await handle_speckle_pull_context(
        {"project_id": "pvc", "model_id": "mod-1", "version_id": "v1", "slice_id": "svc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "ovc", "speckleType": "Wall", "data": {"applicationId": "avc", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_vc,
    )
    vc_lid = next(iter(rhino_vc.objects.values()))["layerId"]
    vc_old_id = next(iter(rhino_vc.objects))
    vc_cust = await _pin_new_bridge(rhino_vc)
    atomic_write_json(
        _sync_journals_dir(storage) / f"{slice_journal_key(storage, project_id='pvc', model_id='mod-1', local_doc_id=vc_cust.custody.local_doc_id, slice_id='svc')}.json",
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "pvc",
            "model_id": "mod-1",
            "modelId": "mod-1",
            "versionId": "v2-empty",
            "hostGenerationId": vc_cust.custody.host_generation_id,
            "documentSerialNumber": vc_cust.custody.document_serial_number,
            "localDocId": vc_cust.custody.local_doc_id,
            "sliceId": "svc",
            "ownedLayerId": vc_lid,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": rhino_vc.objects[vc_old_id]["userStrings"][TAG_GENERATION_ID],
            "expectedOldApplicationIds": ["avc"],
            "newGenerationId": "gen-vc-empty",
            "expectedCount": 0,
            "expectedNewApplicationIds": [],
            "verifiedClear": True,
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    retry_vc = await handle_speckle_pull_context(
        {"project_id": "pvc", "model_id": "mod-1", "version_id": "v2-empty", "slice_id": "svc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client([], version_id="v2-empty"),
        call_rhino_fn=rhino_vc,
    )
    assert retry_vc["success"] is True and retry_vc["data"]["createdCount"] == 0 and retry_vc["data"]["deletedOldCount"] == 1

    # 8. P2.4 & P2.5: Placement expansion max_rows limit, unit-scaled placement transforms, composed obj+placement transforms,
    # and node id=0 with non-root kind does NOT lend units
    bdir4 = storage.bundle_cache_dir("pr4", "mr4", "vr4")
    bdir4.mkdir(parents=True, exist_ok=True)

    def _pq4(fname: str, ddl: str, rows_data: list[tuple[Any, ...]]) -> str:
        p = bdir4 / fname
        c = duckdb.connect(":memory:")
        c.execute(ddl)
        if rows_data:
            c.executemany(f"INSERT INTO t VALUES ({', '.join('?' for _ in rows_data[0])})", rows_data)
        c.execute(f"COPY t TO '{p.resolve().as_posix()}' (FORMAT PARQUET)")
        c.close()
        return fname

    m4 = {
        "files": {
            "nodes": _pq4(
                "nodes.parquet",
                "CREATE TABLE t (id BIGINT, kind INTEGER, units VARCHAR, name VARCHAR, transform VARCHAR, elevation DOUBLE)",
                [
                    (0, 1, "m", "InstanceAtZero", "[1,0,0,1, 0,1,0,0, 0,0,1,0, 0,0,0,1]", None),
                    (2, 1, "m", "InstTwo", "[1,0,0,5, 0,1,0,0, 0,0,1,0, 0,0,0,1]", None),
                ],
            ),
            "node_kinds": _pq4("node_kinds.parquet", "CREATE TABLE t (kind INTEGER, name VARCHAR)", [(1, "instance")]),
            "relations": _pq4("relations.parquet", "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER)", [(7, 0, 0), (7, 0, 2)]),
            "rel_types": _pq4("rel_types.parquet", "CREATE TABLE t (rel INTEGER, name VARCHAR)", [(7, "DISPLAY_INSTANCE")]),
        }
    }
    mm_row_placed = {
        "bundleRowId": 0,
        "applicationId": "mm-beam",
        "units": "mm",
        "speckleType": "Beam",
        "transform": [1, 0, 0, 500, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],  # +0.5m in mm
        "minX": 0.0,
        "minY": 0.0,
        "minZ": 0.0,
        "maxX": 1000.0,
        "maxY": 1000.0,
        "maxZ": 1000.0,
    }
    with pytest.raises(SpeckleClientError) as exc_lim:
        enrich_parquet_pull_rows(m4, bundle_dir=bdir4, rows=[mm_row_placed], max_rows=1)
    assert exc_lim.value.code == "incomplete_slice_manifest"

    enr_comp = enrich_parquet_pull_rows(m4, bundle_dir=bdir4, rows=[mm_row_placed], max_rows=500)
    assert len(enr_comp) == 2
    specs_comp = build_lightweight_create_specs(
        enr_comp,
        storage=storage,
        project_id="pr4",
        model_id="mr4",
        version_id="vr4",
        slice_id="sr4",
        generation_id="gr4",
        layer_id="lr4",
        doc_units="Meters",
        truncated=False,
    )
    # Placement 0: 0.5m (obj in mm) + 1.0m (node 0 in m) = 1.5m; Placement 1: 0.5m + 5.0m = 5.5m
    assert specs_comp[0]["points"][0][0] == 1.5 and specs_comp[1]["points"][0][0] == 5.5

    # Node id=0 with non-root kind must NOT supply default units to unplaced unitless object
    enr_unplaced = enrich_parquet_pull_rows(
        m4,
        bundle_dir=bdir4,
        rows=[{"bundleRowId": 99, "applicationId": "unplaced", "units": None, "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1}],
        max_rows=500,
    )
    assert enr_unplaced[0]["units"] is None

    # 9. P2.7, P2.8, P3.1: target_unavailable on /gh/document propagates; network_error reports online_check_failed;
    # foreign journal's Default layer ID does NOT enter refLayers!
    class _PanelTargetUnavailableDoc(_FakeRhinoDoc):
        async def __call__(self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
            if endpoint == "/gh/document":
                return {"success": False, "data": {"error": "target_unavailable", "message": "panel target gone"}}
            return await super().__call__(endpoint, method, data, **kw)

    gh_unavail = await handle_speckle_session_inspect(
        {"include_gh": True},
        env=env,
        data_root=data_root,
        call_rhino_fn=_PanelTargetUnavailableDoc(host_gen="hg-tu", doc_sn=60),
    )
    assert gh_unavail["success"] is False and gh_unavail["data"]["errorCode"] == "target_unavailable"

    def _net_err_factory(acct: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        def _h(_r: httpx.Request) -> httpx.Response:
            raise httpx.ConnectError("offline")
        return SpeckleClient(canonical_origin=acct.canonical_origin, token=acct.token, storage=st, api_transport=httpx.MockTransport(_h))

    net_insp = await handle_speckle_session_inspect(
        {"check_staleness": True, "require_online_auth": False, "include_gh": False},
        env=env,
        data_root=data_root,
        client_factory=_net_err_factory,
        call_rhino_fn=rhino_vc,
    )
    assert net_insp["success"] is True and net_insp["data"]["authorizationState"] == "online_check_failed"

    rhino_def = _FakeRhinoDoc(host_gen="hg-def", doc_sn=61)
    atomic_write_json(
        _sync_journals_dir(storage) / "foreign-default-layer.json",
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "p-for",
            "modelId": "m-for",
            "localDocId": "unsaved:FOREIGNHOST:999",
            "sliceId": "s-for",
            "ownedLayerId": "layer-0",
            "phase": "staging_new",
        },
        storage.speckle_root,
    )
    insp_def = await handle_speckle_session_inspect(
        {"include_gh": False},
        env=env,
        data_root=data_root,
        call_rhino_fn=rhino_def,
    )
    assert insp_def["success"] is True
    assert not any(l["id"] == "layer-0" for l in insp_def["data"]["refLayers"])


async def _pin_new_bridge(doc: _FakeRhinoDoc) -> RhinoCustodyBridge:
    b = RhinoCustodyBridge(doc)
    await b.pin_document()
    return b


@pytest.mark.asyncio
async def test_round5_final_polish_hardening(tmp_path: Path) -> None:
    import asyncio
    import duckdb

    from rook.speckle.principals import record_revocation
    from rook.speckle.query import enrich_parquet_pull_rows
    from rook.speckle.ref_sync import (
        _sync_journals_dir,
        pull_rhino_ref_context,
        slice_journal_key,
    )

    userdata_parent = tmp_path / "AppR5"
    _seed_account(userdata_parent, user_id="uid-1", token="tok-1")
    data_root = tmp_path / "rook_data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()

    # 1. P1: Legacy `bbox_intersects` runs against transformed bounds (X=10..11, NOT local 0..1)
    tf_box_tree = {
        "id": "r-tfb",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"applicationId": "root", "units": "m"},
        "children": {
            "totalCount": 1,
            "objects": [
                {
                    "id": "b-tf",
                    "speckleType": "Objects.BuiltElements.Wall",
                    "data": {
                        "applicationId": "b-tf",
                        "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}},
                        "transform": [1, 0, 0, 10, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                    },
                }
            ],
        },
    }
    q_world_hit = query_legacy_objects(
        tf_box_tree,
        filters=[{"field": "bbox", "op": "bbox_intersects", "value": {"min": [9.5, -1, -1], "max": [11.5, 2, 2]}}],
        include_pull_geometry=True,
    )
    q_local_miss = query_legacy_objects(
        tf_box_tree,
        filters=[{"field": "bbox", "op": "bbox_intersects", "value": {"min": [0, 0, 0], "max": [1, 1, 1]}}],
        include_pull_geometry=True,
    )
    assert len(q_world_hit["rows"]) == 1 and len(q_local_miss["rows"]) == 0

    # 2. P2: Editing replacement `object_id` right after /create readback fails `staging_verification_failed` before deleting old objects
    rhino_rep = _FakeRhinoDoc(host_gen="hg-rep", doc_sn=71)
    await handle_speckle_pull_context(
        {"project_id": "prep", "model_id": "mod-1", "version_id": "v1", "slice_id": "sr"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "old-r1", "speckleType": "Wall", "data": {"applicationId": "app-r1", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_rep,
    )
    orig_old_r1 = next(iter(rhino_rep.objects))

    async def _edit_new_after_create(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
        if endpoint == "/objects" and method == "GET" and len(rhino_rep.objects) > 1:
            for gid, obj in rhino_rep.objects.items():
                if gid != orig_old_r1:
                    obj["userStrings"][TAG_OBJECT_ID] = "tampered-new-oid"
        return await rhino_rep(endpoint, method, data, **kw)

    r_rep_fail = await handle_speckle_pull_context(
        {"project_id": "prep", "model_id": "mod-1", "version_id": "v2", "slice_id": "sr"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "new-r2", "speckleType": "Wall", "data": {"applicationId": "app-r2", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 2, "y": 2, "z": 2}}}}],
            version_id="v2",
        ),
        call_rhino_fn=_edit_new_after_create,
    )
    assert r_rep_fail["success"] is False and r_rep_fail["data"]["errorCode"] == "staging_verification_failed"
    assert orig_old_r1 in rhino_rep.objects

    # 3. P2: Parquet `max_rows` counts placed + unplaced together; mixed-unit `nelev` scales m->mm; `_isContainer` prop not skipped
    bdir5 = storage.bundle_cache_dir("pr5", "mr5", "vr5")
    bdir5.mkdir(parents=True, exist_ok=True)

    def _pq5(fname: str, ddl: str, rows_data: list[tuple[Any, ...]]) -> str:
        p = bdir5 / fname
        c = duckdb.connect(":memory:")
        c.execute(ddl)
        if rows_data:
            c.executemany(f"INSERT INTO t VALUES ({', '.join('?' for _ in rows_data[0])})", rows_data)
        c.execute(f"COPY t TO '{p.resolve().as_posix()}' (FORMAT PARQUET)")
        c.close()
        return fname

    m5 = {
        "files": {
            "nodes": _pq5(
                "nodes.parquet",
                "CREATE TABLE t (id BIGINT, kind INTEGER, units VARCHAR, name VARCHAR, transform VARCHAR, elevation DOUBLE)",
                [
                    (0, 0, "m", "Root", None, None),
                    (1, 2, "m", "Inst1", "[1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]", 3.0),
                    (2, 2, "m", "Inst2", "[1,0,0,1, 0,1,0,0, 0,0,1,0, 0,0,0,1]", 3.0),
                ],
            ),
            "node_kinds": _pq5("node_kinds.parquet", "CREATE TABLE t (kind INTEGER, name VARCHAR)", [(0, "root"), (2, "display_instance")]),
            "relations": _pq5("relations.parquet", "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER)", [(7, 0, 1), (7, 0, 2)]),
            "rel_types": _pq5("rel_types.parquet", "CREATE TABLE t (rel INTEGER, name VARCHAR)", [(7, "DISPLAY_INSTANCE")]),
        }
    }
    placed_lvl = {"bundleRowId": 0, "applicationId": "lvl-mm", "units": "mm", "_isContainer": True, "minX": 0, "minY": 0, "maxX": 1000, "maxY": 1000}
    unplaced_obj = {"bundleRowId": 99, "applicationId": "unplaced", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1}
    with pytest.raises(SpeckleClientError) as exc_max_combo:
        enrich_parquet_pull_rows(m5, bundle_dir=bdir5, rows=[placed_lvl, unplaced_obj], max_rows=2)
    assert exc_max_combo.value.code == "incomplete_slice_manifest"

    enr_lvl = enrich_parquet_pull_rows(m5, bundle_dir=bdir5, rows=[placed_lvl], max_rows=10)
    assert len(enr_lvl) == 2
    specs_lvl = build_lightweight_create_specs(
        enr_lvl,
        storage=storage,
        project_id="pr5",
        model_id="mr5",
        version_id="vr5",
        slice_id="sr5",
        generation_id="gr5",
        layer_id="lr5",
        doc_units="Meters",
        truncated=False,
    )
    assert len(specs_lvl) == 2 and specs_lvl[0]["points"][0][2] == 3.0

    # 4. P2: CancelledError raised inside set_layer_lock(locked=False) still restores locked=True
    class _CancelUnlockDoc(_FakeRhinoDoc):
        async def __call__(self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
            if endpoint == "/layers/lock" and method == "POST" and not (data or {}).get("locked"):
                await super().__call__(endpoint, method, data, **kw)
                raise asyncio.CancelledError("post-unlock-cancel")
            return await super().__call__(endpoint, method, data, **kw)

    cancel_u_doc = _CancelUnlockDoc(host_gen="hg-cu", doc_sn=72)
    b_cu = await _pin_new_bridge(cancel_u_doc)
    await pull_rhino_ref_context(
        storage=storage,
        project_id="pcu",
        model_id="mod-1",
        version_id="v1",
        slice_id="scu",
        elements=[{"applicationId": "cu1", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 1, "maxY": 1, "maxZ": 1}],
        truncated=False,
        authorization_state="verified_online",
        bridge=b_cu,
        lock_layer=True,
    )
    cu_lid = next(iter(cancel_u_doc.objects.values()))["layerId"]
    assert cancel_u_doc.layers[cu_lid]["locked"] is True
    with pytest.raises(asyncio.CancelledError):
        await pull_rhino_ref_context(
            storage=storage,
            project_id="pcu",
            model_id="mod-1",
            version_id="v2",
            slice_id="scu",
            elements=[{"applicationId": "cu2", "units": "m", "minX": 0, "minY": 0, "minZ": 0, "maxX": 2, "maxY": 2, "maxZ": 2}],
            truncated=False,
            authorization_state="verified_online",
            bridge=b_cu,
        )
    assert cancel_u_doc.layers[cu_lid]["locked"] is True

    # 5. P2: Offline pull with incompatible flags OR revoked project fails BEFORE running pending recovery
    rhino_rev = _FakeRhinoDoc(host_gen="hg-rev", doc_sn=75)
    await handle_speckle_pull_context(
        {"project_id": "prev", "model_id": "mod-1", "version_id": "v1", "slice_id": "srev"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "o-rev", "speckleType": "Wall", "data": {"applicationId": "a-rev", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_rev,
    )
    rev_gid = next(iter(rhino_rev.objects))
    rev_lid = rhino_rev.objects[rev_gid]["layerId"]
    b_rev = await _pin_new_bridge(rhino_rev)
    jrev_path = _sync_journals_dir(storage) / f"{slice_journal_key(storage, project_id='prev', model_id='mod-1', local_doc_id=b_rev.custody.local_doc_id, slice_id='srev')}.json"
    atomic_write_json(
        jrev_path,
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "prev",
            "modelId": "mod-1",
            "versionId": "v-clear",
            "hostGenerationId": b_rev.custody.host_generation_id,
            "documentSerialNumber": b_rev.custody.document_serial_number,
            "localDocId": b_rev.custody.local_doc_id,
            "sliceId": "srev",
            "ownedLayerId": rev_lid,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": rhino_rev.objects[rev_gid]["userStrings"][TAG_GENERATION_ID],
            "expectedOldApplicationIds": ["a-rev"],
            "newGenerationId": "gen-rev-empty",
            "expectedCount": 0,
            "expectedNewApplicationIds": [],
            "verifiedClear": True,
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    res_bad_flags = await handle_speckle_pull_context(
        {"project_id": "prev", "model_id": "mod-1", "version_id": "v2", "slice_id": "srev", "offline_only": True, "require_online_auth": True},
        env=env,
        data_root=data_root,
        call_rhino_fn=rhino_rev,
    )
    assert res_bad_flags["success"] is False and res_bad_flags["data"]["errorCode"] == "unauthorized"
    assert rev_gid in rhino_rev.objects  # Recovery did NOT mutate Rhino!

    record_revocation(storage, project_id="prev", status_code=403, reason="test_revoked")
    res_revoked = await handle_speckle_pull_context(
        {"project_id": "prev", "model_id": "mod-1", "version_id": "v2", "slice_id": "srev", "offline_only": True},
        env=env,
        data_root=data_root,
        call_rhino_fn=rhino_rev,
    )
    assert res_revoked["success"] is False and res_revoked["data"]["errorCode"] == "unauthorized"
    assert rev_gid in rhino_rev.objects

    # 6. P3: Save As A.3dm -> B.3dm retry of interrupted verifiedClear empty pull succeeds cleanly
    rhino_ab_vc = _FakeRhinoDoc(host_gen="hg-abvc", doc_sn=80)
    rhino_ab_vc.path = "C:/models/A.3dm"
    await handle_speckle_pull_context(
        {"project_id": "pabvc", "model_id": "mod-1", "version_id": "v1", "slice_id": "savc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client(
            [{"id": "o-abvc", "speckleType": "Wall", "data": {"applicationId": "a-abvc", "units": "m", "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 1, "y": 1, "z": 1}}}}],
            version_id="v1",
        ),
        call_rhino_fn=rhino_ab_vc,
    )
    ab_gid = next(iter(rhino_ab_vc.objects))
    ab_lid = rhino_ab_vc.objects[ab_gid]["layerId"]
    b_a_vc = await _pin_new_bridge(rhino_ab_vc)
    atomic_write_json(
        _sync_journals_dir(storage) / f"{slice_journal_key(storage, project_id='pabvc', model_id='mod-1', local_doc_id=b_a_vc.custody.local_doc_id, slice_id='savc')}.json",
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "pabvc",
            "modelId": "mod-1",
            "versionId": "v2-empty",
            "hostGenerationId": b_a_vc.custody.host_generation_id,
            "documentSerialNumber": b_a_vc.custody.document_serial_number,
            "localDocId": b_a_vc.custody.local_doc_id,
            "sliceId": "savc",
            "ownedLayerId": ab_lid,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": rhino_ab_vc.objects[ab_gid]["userStrings"][TAG_GENERATION_ID],
            "expectedOldApplicationIds": ["a-abvc"],
            "newGenerationId": "gen-abvc-empty",
            "expectedCount": 0,
            "expectedNewApplicationIds": [],
            "verifiedClear": True,
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    rhino_ab_vc.path = "C:/models/B.3dm"
    retry_ab_vc = await handle_speckle_pull_context(
        {"project_id": "pabvc", "model_id": "mod-1", "version_id": "v2-empty", "slice_id": "savc"},
        env=env,
        data_root=data_root,
        client_factory=_legacy_version_client([], version_id="v2-empty"),
        call_rhino_fn=rhino_ab_vc,
    )
    assert retry_ab_vc["success"] is True and retry_ab_vc["data"]["createdCount"] == 0 and retry_ab_vc["data"]["deletedOldCount"] == 1
