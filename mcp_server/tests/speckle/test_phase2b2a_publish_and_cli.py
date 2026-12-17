"""Offline Tier 1 unit and integration tests for Speckle Phase 2B-2a staging, publish, CLI, and GH2 bridge."""

from __future__ import annotations

import hashlib
import json
import sqlite3
from pathlib import Path
from typing import Any
from unittest.mock import patch

import httpx
import pytest

from rook import server
from rook.gh2_graphroots import ledger as gh2_ledger
from rook.speckle import cli as speckle_cli
from rook.speckle import publish as speckle_publish
from rook.speckle.accounts import SpeckleAccount
from rook.speckle.client import SpeckleClient, SpeckleClientError, validate_presigned_url
from rook.speckle.impl import handle_speckle_lineage, handle_speckle_publish
from rook.speckle.paths import ExclusiveFileLock, LockContentionError, SpecklePathError, atomic_write_json, read_json_file
from rook.speckle.principals import PrincipalStorage, get_revocation
from rook.speckle.staging import (
    authorize_staging_project,
    create_staging_model,
    list_staging_registry,
    register_staging_model,
    require_registered_staging_model,
    unregister_staging_model,
    validate_authorized_prefix,
    validate_staging_model_name,
)


def _seed_accounts_db(userdata_parent: Path, *, user_id: str = "uid-1", token: str = "tok-1") -> None:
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


def _seed_gh2_db(
    gh2_root: Path,
    *,
    exec_id: str,
    doc_id: str,
    ver_id: str,
    artifacts: list[tuple[str, str]],
) -> None:
    db_path = gh2_ledger.provenance_db_path(gh2_root)
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(db_path)
    try:
        gh2_ledger.ensure_writable_schema(conn)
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
                ?, ?, ?, 'v2', 'test',
                1, 'replace', 1, 'digest-1',
                '[]', '[]', '[]', '[]',
                '[]', ?, 0, 0, 0,
                '2026-12-10T00:00:00Z'
            )
            """,
            (exec_id, doc_id, ver_id, len(artifacts)),
        )
        for idx, (aid, guid) in enumerate(artifacts):
            conn.execute(
                """
                INSERT INTO baked_artifacts (
                    artifact_id, execution_id, doc_id, version_id, rhino_doc_serial,
                    rhino_object_guid, source_object_id, source_param_id, stamped_userstring,
                    external_artifact_refs_json, created_utc
                )
                VALUES (?, ?, ?, ?, 1, ?, ?, 'param-1', 1, '[]', '2026-12-10T00:00:00Z')
                """,
                (aid, exec_id, doc_id, ver_id, guid, f"src-{idx}"),
            )
        conn.commit()
    finally:
        conn.close()


class _FakeCloudBackend:
    def __init__(self, *, user_id: str = "uid-1") -> None:
        self.user_id = user_id
        self.models: dict[str, dict[str, Any]] = {
            "mod-1": {"id": "mod-1", "name": "rook/phase2b2a-qual", "description": ""}
        }
        self.versions: dict[str, dict[str, Any]] = {
            "ver-head-0": {
                "id": "ver-head-0",
                "referencedObject": "obj-0",
                "message": "Initial head",
                "sourceApplication": "Rhino 8",
                "createdAt": "2026-12-10T00:00:00Z",
                "authorUser": {"id": user_id},
                "model": {"id": "mod-1", "name": "rook/phase2b2a-qual"},
            }
        }
        self.ingestions: dict[str, dict[str, Any]] = {}
        self.put_calls: list[dict[str, Any]] = []
        self.put_status_sequence: list[int] = [200]
        self.put_etag = '"etag-abc-123"'
        self.presigned_url = "https://uploads.speckle.systems/presigned/put-obj-1?X-Amz-Signature=deadbeef"
        self.start_ingestion_calls = 0
        self.update_message_calls = 0
        self.poll_statuses: list[dict[str, Any]] = [
            {"__typename": "ModelIngestionSuccessStatus", "status": "success", "versionId": "ver-new-1"}
        ]
        self.list_ingestions_truncated = False

    def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
        if "activeUser" in query:
            return 200, {"data": {"activeUser": {"id": self.user_id, "email": f"{self.user_id}@example.com", "name": "Tester"}}}
        if "acceptedIngestionFileTypes" in query:
            return 200, {
                "data": {
                    "project": {
                        "id": variables["projectId"],
                        "name": "TestProject",
                        "acceptedIngestionFileTypes": ["3dm", "ifc"],
                        "permissions": {
                            "canCreateModel": {"authorized": True, "code": "OK", "message": ""},
                            "canPublish": {"authorized": True, "code": "OK", "message": ""},
                        },
                    }
                }
            }
        if "modelByName" in query:
            name = variables["name"]
            found = next((m for m in self.models.values() if m["name"] == name), None)
            if found is None:
                # Mirror real Speckle server BranchNotFoundError envelope for missing modelByName
                return 200, {
                    "data": {"project": {"modelByName": None}},
                    "errors": [
                        {
                            "message": f"Branch '{name}' was not found",
                            "extensions": {"code": "BRANCH_NOT_FOUND"},
                        }
                    ],
                }
            return 200, {"data": {"project": {"modelByName": found}}}
        if "model(id: $modelId)" in query and "ingestionHistory" not in query and "versions(" not in query:
            mod = self.models.get(variables["modelId"])
            return 200, {"data": {"project": {"model": mod}}}
        if "modelMutations" in query and "create(" in query:
            inp = variables["input"]
            mid = f"mod-{len(self.models) + 1}"
            mod = {"id": mid, "name": inp["name"], "description": inp.get("description") or ""}
            self.models[mid] = mod
            return 200, {"data": {"modelMutations": {"create": mod}}}
        if "versions(limit:" in query:
            items = list(reversed(list(self.versions.values())))
            return 200, {
                "data": {
                    "project": {
                        "model": {
                            "id": variables["modelId"],
                            "name": self.models[variables["modelId"]]["name"],
                            "versions": {"cursor": None, "totalCount": len(items), "items": items},
                        }
                    }
                }
            }
        if "generateUploadUrl" in query:
            return 200, {
                "data": {
                    "fileUploadMutations": {
                        "generateUploadUrl": {
                            "url": self.presigned_url,
                            "fileId": "file-up-1",
                            "additionalRequestHeaders": [{"header": "x-amz-meta-test", "value": "1"}],
                        }
                    }
                }
            }
        if "startFileIngestion" in query:
            self.start_ingestion_calls += 1
            inp = variables["input"]
            ing_id = f"ing-{self.start_ingestion_calls}"
            ing = {
                "id": ing_id,
                "createdAt": "2026-12-10T01:00:00Z",
                "updatedAt": "2026-12-10T01:00:00Z",
                "cancellationRequested": False,
                "projectId": inp["projectId"],
                "modelId": inp["modelId"],
                "userId": self.user_id,
                "sourceData": {"fileName": "placeholder.3dm", "fileSizeBytes": 0},
                "statusData": {"__typename": "ModelIngestionQueuedStatus", "status": "queued", "progressMessage": "queued"},
            }
            if self.put_calls:
                ing["sourceData"] = {
                    "fileName": Path(self.put_calls[-1]["url"]).name,
                    "fileSizeBytes": len(self.put_calls[-1]["content"]),
                }
            self.ingestions[ing_id] = ing
            return 200, {"data": {"fileUploadMutations": {"startFileIngestion": ing}}}
        if "ingestion(id: $ingestionId)" in query:
            ing_id = variables["ingestionId"]
            ing = dict(self.ingestions[ing_id])
            st = self.poll_statuses.pop(0) if len(self.poll_statuses) > 1 else self.poll_statuses[0]
            ing["statusData"] = dict(st)
            if st.get("__typename") == "ModelIngestionSuccessStatus":
                vid = st["versionId"]
                if vid == "ver-new-1" and self.start_ingestion_calls > 1:
                    vid = f"ver-new-{self.start_ingestion_calls}"
                    ing["statusData"]["versionId"] = vid
                self.versions.setdefault(
                    vid,
                    {
                        "id": vid,
                        "referencedObject": "obj-new-1",
                        "message": None,
                        "sourceApplication": "Rhino 8",
                        "createdAt": "2026-12-10T01:00:05Z",
                        "authorUser": {"id": self.user_id},
                        "model": {"id": ing["modelId"], "name": self.models[ing["modelId"]]["name"]},
                    },
                )
            return 200, {"data": {"project": {"ingestion": ing}}}
        if "ingestionHistory(input: $input)" in query:
            items = list(self.ingestions.values())
            return 200, {
                "data": {
                    "project": {
                        "model": {
                            "id": variables["modelId"],
                            "ingestionHistory": {
                                "cursor": "next-page" if self.list_ingestions_truncated else None,
                                "totalCount": len(items),
                                "items": items,
                            },
                        }
                    }
                }
            }
        if "version(id: $versionId)" in query:
            ver = self.versions.get(variables["versionId"])
            return 200, {"data": {"project": {"version": ver}}}
        if "versionMutations" in query and "update(" in query:
            self.update_message_calls += 1
            inp = variables["input"]
            ver = self.versions[inp["versionId"]]
            ver["message"] = inp["message"]
            return 200, {"data": {"versionMutations": {"update": ver}}}
        raise AssertionError(f"Unhandled GraphQL query: {query}")

    def make_client(self, account: SpeckleAccount, storage: PrincipalStorage | None) -> SpeckleClient:
        def handler(request: httpx.Request) -> httpx.Response:
            if request.url.path == "/graphql":
                body = json.loads(request.content.decode("utf-8"))
                status, payload = self.handle_graphql(body["query"], body.get("variables") or {})
                return httpx.Response(status, json=payload)
            if request.method == "PUT" and str(request.url).startswith("https://uploads.speckle.systems/"):
                assert "authorization" not in {k.lower() for k in request.headers.keys()}
                raw_bytes = request.content
                self.put_calls.append({"url": str(request.url), "headers": dict(request.headers), "content": raw_bytes})
                status = self.put_status_sequence.pop(0) if len(self.put_status_sequence) > 1 else self.put_status_sequence[0]
                if status == 200:
                    return httpx.Response(200, headers={"ETag": self.put_etag})
                return httpx.Response(status, text="store error")
            return httpx.Response(404)

        transport = httpx.MockTransport(handler)
        return SpeckleClient(
            canonical_origin=account.canonical_origin,
            token=account.token,
            storage=storage,
            api_transport=transport,
            artifact_transport=transport,
        )


def test_exclusive_file_lock_and_staging_validators(tmp_path: Path) -> None:
    lock_path = tmp_path / "ops" / "op1.lock"
    with ExclusiveFileLock.acquire(lock_path, tmp_path, timeout_seconds=0.2):
        with pytest.raises(LockContentionError):
            ExclusiveFileLock.acquire(lock_path, tmp_path, timeout_seconds=0.05)
    with ExclusiveFileLock.acquire(lock_path, tmp_path, timeout_seconds=0.2):
        pass

    assert validate_staging_model_name("rook/phase2b2a-qual") == "rook/phase2b2a-qual"
    assert validate_staging_model_name("rook/team-a/v1.0") == "rook/team-a/v1.0"
    assert validate_authorized_prefix("rook") == "rook/"
    assert validate_authorized_prefix("rook/sub") == "rook/sub/"

    for bad_name in ("", "main", "other/model", "rook/", "rook/../esc", "rook/bad?", " rook/a"):
        with pytest.raises(SpecklePathError):
            validate_staging_model_name(bad_name)


@pytest.mark.asyncio
async def test_staging_registry_empty_no_mkdir_create_and_cli_commands(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_accounts_db(userdata_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(userdata_parent))
    monkeypatch.setenv("APPDATA", str(userdata_parent))
    monkeypatch.delenv("ROOK_SPECKLE_TOKEN", raising=False)
    monkeypatch.delenv("ROOK_SPECKLE_SERVER", raising=False)
    data_root = tmp_path / "rook_data"

    # Empty install list must NOT create speckle_root
    code, out = await speckle_cli.run_cli_async(["staging", "list"], data_root=data_root)
    assert code == 0 and out["success"] is True
    assert out["data"]["models"] == []
    assert not (data_root / "speckle").exists()

    cloud = _FakeCloudBackend(user_id="uid-1")
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    acc = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )
    client = cloud.make_client(acc, storage)
    try:
        # Must reject un-authorized creation and non-registered publish lookup
        with pytest.raises(SpeckleClientError, match="not registered"):
            require_registered_staging_model(storage, project_id="proj-1", model_id="mod-1")

        # Authorize prefix & test collision on existing remote model
        auth_res = await authorize_staging_project(storage, client, project_id="proj-1", prefix="rook/")
        assert auth_res["entry"]["allowedPrefix"] == "rook/"
        with pytest.raises(SpeckleClientError) as exc_col:
            await create_staging_model(
                storage, client, project_id="proj-1", name="rook/phase2b2a-qual", operation_id="op-prov-1"
            )
        assert exc_col.value.code == "model_name_collision"

        # Register existing model & create a new colliding-free model via provMarker
        reg_res = await register_staging_model(storage, client, project_id="proj-1", model_id="mod-1")
        assert reg_res["entry"]["name"] == "rook/phase2b2a-qual"
        created_res = await create_staging_model(
            storage, client, project_id="proj-1", name="rook/new-staging", operation_id="op-prov-2"
        )
        assert created_res["created"] is True
        new_mid = created_res["entry"]["modelId"]
        assert "rook-prov:" in cloud.models[new_mid]["description"]

        # Unregister leaves registry clean
        unreg = unregister_staging_model(storage, project_id="proj-1", model_id=new_mid)
        assert unreg["removed"] is True

        # Verify CLI requires --server for mutators
        with pytest.raises(SystemExit):
            await speckle_cli.run_cli_async(["staging", "create", "--project", "proj-1", "--name", "rook/x", "--operation-id", "op1"])
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_presigned_url_validation_etag_and_non_revoking_storage_403(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.delenv("ROOK_SPECKLE_ALLOW_INSECURE_HTTP", raising=False)
    monkeypatch.delenv("ROOK_MCP_TARGET_MODE", raising=False)
    monkeypatch.delenv("ROOK_SPECKLE_ALLOWED_STORAGE_HOSTS", raising=False)
    with pytest.raises(SpeckleClientError):
        validate_presigned_url("http://s3.example.com/bucket/key")
    with pytest.raises(SpeckleClientError):
        validate_presigned_url("http://127.0.0.1:9000/bucket/key")
    with pytest.raises(SpeckleClientError):
        validate_presigned_url("https://user:pass@s3.example.com/bucket/key")

    monkeypatch.setenv("ROOK_SPECKLE_ALLOW_INSECURE_HTTP", "1")
    assert validate_presigned_url("http://127.0.0.1:9000/bucket/key").startswith("http://127.0.0.1:9000")
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "panel_locked")
    with pytest.raises(SpeckleClientError):
        validate_presigned_url("http://127.0.0.1:9000/bucket/key")
    monkeypatch.delenv("ROOK_MCP_TARGET_MODE", raising=False)
    monkeypatch.delenv("ROOK_SPECKLE_ALLOW_INSECURE_HTTP", raising=False)

    monkeypatch.setenv("ROOK_SPECKLE_ALLOWED_STORAGE_HOSTS", "uploads.speckle.systems")
    with pytest.raises(SpeckleClientError):
        validate_presigned_url("https://evil-storage.example.com/bucket/key")
    assert validate_presigned_url("https://uploads.speckle.systems/bucket/key") == "https://uploads.speckle.systems/bucket/key"
    monkeypatch.delenv("ROOK_SPECKLE_ALLOWED_STORAGE_HOSTS", raising=False)

    cloud = _FakeCloudBackend(user_id="uid-1")
    cloud.put_status_sequence = [403]
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=tmp_path / "rook_data"
    )
    acc = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )
    storage.ensure_dirs()
    payload_file = storage.tmp_dir / "test.3dm"
    payload_file.write_bytes(b"3DMO-TEST-PAYLOAD")
    client = cloud.make_client(acc, storage)
    try:
        with pytest.raises(SpeckleClientError) as exc_info:
            await client.upload_file_to_presigned_url(
                presigned_url=cloud.presigned_url,
                file_path=payload_file,
                extra_headers=[{"header": "Authorization", "value": "Bearer bad"}],
            )
        assert exc_info.value.code == "invalid_input"

        with pytest.raises(SpeckleClientError) as exc_403:
            await client.upload_file_to_presigned_url(
                presigned_url=cloud.presigned_url,
                file_path=payload_file,
                extra_headers=[{"header": "x-amz-meta-test", "value": "1"}],
            )
        assert exc_403.value.code == "upload_presigned_unauthorized"
        # Object-store 403 MUST NOT write a Speckle API revocation tombstone
        assert get_revocation(storage, project_id=None) is None
        assert get_revocation(storage, project_id="proj-1") is None
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_publish_from_rhino_gh2_backlink_copy_exclusion_and_lineage(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_accounts_db(userdata_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(userdata_parent))
    monkeypatch.setenv("APPDATA", str(userdata_parent))
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.delenv("ROOK_SPECKLE_TOKEN", raising=False)

    data_root = tmp_path / "rook_data"
    gh2_root = tmp_path / "gh2_data"
    root_guid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"
    member_guid = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
    copied_guid = "cccccccc-cccc-cccc-cccc-cccccccccccc"
    aid_root = "11111111-1111-1111-1111-111111111111"
    aid_member = "22222222-2222-2222-2222-222222222222"
    _seed_gh2_db(
        gh2_root,
        exec_id="eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
        doc_id="dddddddd-dddd-dddd-dddd-dddddddddddd",
        ver_id="99999999-9999-9999-9999-999999999999",
        artifacts=[(aid_root, root_guid), (aid_member, member_guid)],
    )

    cloud = _FakeCloudBackend(user_id="uid-1")
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    acc = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )
    tmp_client = cloud.make_client(acc, storage)
    try:
        await register_staging_model(storage, tmp_client, project_id="proj-1", model_id="mod-1")
    finally:
        await tmp_client.aclose()

    def _stamp(aid: str) -> str:
        return json.dumps(
            {
                "v": 1,
                "doc": "dddddddd-dddd-dddd-dddd-dddddddddddd",
                "ver": "99999999-9999-9999-9999-999999999999",
                "exec": "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                "aid": aid,
            }
        )

    fake_bytes = b"3DMO-VALID-CONTENT"
    fake_sha = hashlib.sha256(fake_bytes).hexdigest()

    async def fake_rhino(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {
                "success": True,
                "data": {
                    "hostGenerationId": "gen-1",
                    "documentSerialNumber": 42,
                    "name": "Model.3dm",
                    "path": str(tmp_path / "Model.3dm"),
                    "units": "meters",
                },
            }
        if endpoint == "/speckle/prepare-publish":
            # Enforce real RookNative C++ contract: boolean selection vs ids[], selection=True -> excludeReferences=True
            has_ids = "ids" in data and data["ids"] is not None
            has_sel = "selection" in data and data["selection"] is not None
            if has_sel:
                assert isinstance(data["selection"], bool), "native prepare-publish requires boolean selection"
            sel_bool = bool(data.get("selection", False))
            assert has_ids != sel_bool, "native prepare-publish requires exactly one of selection=True or ids[]"
            if sel_bool:
                assert data["excludeReferences"] is True
            if data.get("dryRunDigestOnly"):
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-1",
                        "documentSerialNumber": 42,
                        "docUnits": "meters",
                        "selectionStateDigest": "digest-1",
                        "dryRunDigestOnly": True,
                    },
                }
            out_path = Path(data["stagingDir"]) / data["fileName"]
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_bytes(fake_bytes)
            return {
                "success": True,
                "data": {
                    "hostGenerationId": "gen-1",
                    "documentSerialNumber": 42,
                    "docUnits": "meters",
                    "selectionStateDigest": "digest-1",
                    "dryRunDigestOnly": False,
                    "filePath": str(out_path),
                    "fileName": data["fileName"],
                    "fileSizeBytes": len(fake_bytes),
                    "fileSha256": fake_sha,
                    "objectCount": 2,
                    "definitionMemberCount": 1,
                    "excludedObjects": [],
                    "objects": [
                        {
                            "id": root_guid,
                            "objectType": "Brep",
                            "layerPath": "Structure",
                            "provenanceV1Raw": _stamp(aid_root),
                            "speckleRole": None,
                            "speckleOrigin": None,
                            "speckleProjectId": None,
                            "speckleModelId": None,
                            "speckleVersionId": None,
                        },
                        {
                            # Copied object carrying aid_root string on a DIFFERENT rhino GUID
                            "id": copied_guid,
                            "objectType": "Brep",
                            "layerPath": "Structure",
                            "provenanceV1Raw": _stamp(aid_root),
                            "speckleRole": None,
                            "speckleOrigin": None,
                            "speckleProjectId": None,
                            "speckleModelId": None,
                            "speckleVersionId": None,
                        },
                    ],
                    "definitionMembers": [
                        {
                            "id": member_guid,
                            "referencingRootIds": [root_guid],
                            "objectType": "Curve",
                            "layerPath": "Blocks",
                            "provenanceV1Raw": _stamp(aid_member),
                            "speckleRole": "ref",
                            "speckleOrigin": "https://app.speckle.systems",
                            "speckleProjectId": "up-proj",
                            "speckleModelId": "up-mod",
                            "speckleVersionId": "up-ver",
                        }
                    ],
                },
            }
        raise AssertionError(f"Unexpected native endpoint {endpoint}")

    res = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-pub-1",
            "expected_head_version_id": "ver-head-0",
            "message": "Publish frame",
            "_original_session": "rhino-42",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res["success"] is True
    data = res["data"]
    assert data["status"] == "verified"
    assert data["versionId"] == "ver-new-1"
    assert data["payloadCorrespondenceState"] == "pending_bundle"
    assert data["backlinkCompleted"] is True
    assert data["gh2BacklinkCount"] == 2
    assert "rook-op:op-pub-1" in cloud.versions["ver-new-1"]["message"]
    # Temporary .3dm must have been swept after PUT
    assert list(storage.tmp_dir.glob("*.3dm")) == []

    # Check owned AIDs got linked, and copied GUID was tagged copied_from_artifact & NEVER backlinked for copied GUID
    art_r, _, _ = gh2_ledger.lookup_artifact(artifact_id=aid_root, storage_root=gh2_root)
    art_m, _, _ = gh2_ledger.lookup_artifact(artifact_id=aid_member, storage_root=gh2_root)
    assert len(art_r["externalArtifactRefs"]) == 1
    assert art_r["externalArtifactRefs"][0]["applicationId"] == root_guid
    assert len(art_m["externalArtifactRefs"]) == 1
    assert art_m["externalArtifactRefs"][0]["applicationId"] == member_guid
    copied_refs = data["graphRoots"]["copiedProvenanceReferences"]
    assert len(copied_refs) == 1
    assert copied_refs[0]["rhinoObjectGuid"] == copied_guid
    assert copied_refs[0]["ownershipState"] == "copied_from_artifact"

    # Lineage sidecar + online verify
    lin = await handle_speckle_lineage(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-pub-1"},
        data_root=data_root,
        client_factory=cloud.make_client,
    )
    assert lin["success"] is True
    assert lin["data"]["reconciliationState"] == "verified"
    assert lin["data"]["payloadCorrespondenceState"] == "pending_bundle"

    # Replay with different message -> operation_id_conflict
    res_conf = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-pub-1",
            "expected_head_version_id": "ver-head-0",
            "message": "DIFFERENT MESSAGE",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res_conf["success"] is False
    assert res_conf["data"]["errorCode"] == "operation_id_conflict"

    # Replay with different explicit session -> operation_id_conflict even when live Rhino open
    res_sess_conf = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-pub-1",
            "expected_head_version_id": "ver-head-0",
            "message": "Publish frame",
            "_original_session": "rhino-OTHER",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res_sess_conf["success"] is False
    assert res_sess_conf["data"]["errorCode"] == "operation_id_conflict"

    # Explicit-ID publish defaults excludeReferences=False and canonicalizes GUID casing
    res_ids = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-ids-default",
            "ids": [root_guid.upper()],
            "_routed_session": "rhino-42",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res_ids["success"] is True
    # Replaying with lowercase GUID matches exact intentFingerprint; different session fails
    res_ids_replay = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-ids-default",
            "ids": [root_guid.lower()],
            "_original_session": "rhino-42",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res_ids_replay["success"] is True
    res_ids_bad_sess = await handle_speckle_publish(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-ids-default",
            "ids": [root_guid.lower()],
            "_original_session": "rhino-999",
        },
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=fake_rhino,
        gh2_storage_root=gh2_root,
    )
    assert res_ids_bad_sess["success"] is False
    assert res_ids_bad_sess["data"]["errorCode"] == "operation_id_conflict"


@pytest.mark.asyncio
async def test_freshness_digest_drift_aborts_before_put_and_state_reconciles(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    userdata_parent = tmp_path / "AppParent"
    _seed_accounts_db(userdata_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(userdata_parent))
    monkeypatch.setenv("APPDATA", str(userdata_parent))
    monkeypatch.delenv("ROOK_SPECKLE_TOKEN", raising=False)

    data_root = tmp_path / "rook_data"
    cloud = _FakeCloudBackend(user_id="uid-1")
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    acc = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )
    tmp_client = cloud.make_client(acc, storage)
    try:
        await register_staging_model(storage, tmp_client, project_id="proj-1", model_id="mod-1")
    finally:
        await tmp_client.aclose()

    fake_bytes = b"3DMO-DRIFT"
    fake_sha = hashlib.sha256(fake_bytes).hexdigest()

    async def drift_rhino(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {
                "success": True,
                "data": {"hostGenerationId": "gen-1", "documentSerialNumber": 5, "name": "M.3dm", "path": "", "units": "meters"},
            }
        if endpoint == "/speckle/prepare-publish":
            if data.get("dryRunDigestOnly"):
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-1",
                        "documentSerialNumber": 5,
                        "docUnits": "meters",
                        "selectionStateDigest": "digest-MUTATED",
                        "dryRunDigestOnly": True,
                    },
                }
            out_path = Path(data["stagingDir"]) / data["fileName"]
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_bytes(fake_bytes)
            return {
                "success": True,
                "data": {
                    "hostGenerationId": "gen-1",
                    "documentSerialNumber": 5,
                    "docUnits": "meters",
                    "selectionStateDigest": "digest-INITIAL",
                    "dryRunDigestOnly": False,
                    "filePath": str(out_path),
                    "fileName": data["fileName"],
                    "fileSizeBytes": len(fake_bytes),
                    "fileSha256": fake_sha,
                    "objectCount": 1,
                    "definitionMemberCount": 0,
                    "excludedObjects": [],
                    "objects": [],
                    "definitionMembers": [],
                },
            }
        raise AssertionError(endpoint)

    drift_res = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-drift-1"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=drift_rhino,
    )
    assert drift_res["success"] is False
    assert drift_res["data"]["errorCode"] == "selection_changed_before_upload"
    assert cloud.put_calls == []
    assert list(storage.tmp_dir.glob("*.3dm")) == []

    # 2. Pre-ingestion crash ('preparing') + leftover temp file -> aborted_before_ingestion_submission
    leftover = storage.tmp_dir / "rook-op_pre.3dm.tmp.1234"
    leftover.parent.mkdir(parents=True, exist_ok=True)
    leftover.write_bytes(b"stale")
    atomic_write_json(
        storage.op_ledger_path("op-crash-prep"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-crash-prep",
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "uploadFileName": "rook-op_pre.3dm",
            "cleanupPending": True,
            "state": "preparing",
        },
        storage.speckle_root,
    )
    cli_client = cloud.make_client(acc, storage)
    try:
        r_prep = await speckle_publish.reconcile_cli_operation(
            storage=storage, client=cli_client, project_id="proj-1", model_id="mod-1", operation_id="op-crash-prep"
        )
        assert r_prep["success"] is False
        assert r_prep["data"]["errorCode"] == "aborted_before_ingestion_submission"
        assert not leftover.exists()

        # 3. ingestion_submitting with 0 matches (even with truncated=False) MUST stay pending_reconciliation
        atomic_write_json(
            storage.op_ledger_path("op-sub-0"),
            {
                "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
                "operationId": "op-sub-0",
                "principalKey": storage.principal_key,
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "proj-1",
                "modelId": "mod-1",
                "modelName": "rook/phase2b2a-qual",
                "uploadFileName": "rook-op_sub0.3dm",
                "fileSizeBytes": 42,
                "reservedBaseMessage": "Test",
                "reservedMessage": "Test\n\nrook-op:op-sub-0",
                "state": "ingestion_submitting",
            },
            storage.speckle_root,
        )
        r_sub0 = await speckle_publish.reconcile_cli_operation(
            storage=storage, client=cli_client, project_id="proj-1", model_id="mod-1", operation_id="op-sub-0"
        )
        assert r_sub0["success"] is True
        assert r_sub0["data"]["status"] == "pending_reconciliation"

        # 4. 1 match in ingestionHistory -> advances through ingestion_started -> committed (--no-backlink-gh2 skips SQLite)
        cloud.ingestions["ing-match"] = {
            "id": "ing-match",
            "projectId": "proj-1",
            "modelId": "mod-1",
            "userId": "uid-1",
            "sourceData": {"fileName": "rook-op_sub0.3dm", "fileSizeBytes": 42},
            "statusData": {"__typename": "ModelIngestionSuccessStatus", "status": "success", "versionId": "ver-sub0"},
        }
        cloud.poll_statuses = [{"__typename": "ModelIngestionSuccessStatus", "status": "success", "versionId": "ver-sub0"}]
        ledger_sub0 = read_json_file(storage.op_ledger_path("op-sub-0"), storage.speckle_root)
        ledger_sub0["gh2BacklinkTargets"] = [
            {"artifactId": "11111111-1111-1111-1111-111111111111", "rhinoObjectGuid": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
        ]
        atomic_write_json(storage.op_ledger_path("op-sub-0"), ledger_sub0, storage.speckle_root)

        r_sub1 = await speckle_publish.reconcile_cli_operation(
            storage=storage,
            client=cli_client,
            project_id="proj-1",
            model_id="mod-1",
            operation_id="op-sub-0",
            backlink_gh2=False,
        )
        assert r_sub1["success"] is True
        assert r_sub1["data"]["status"] == "verified"
        assert r_sub1["data"]["backlinkCompleted"] is False

        # 5. Collaborator custom message conflict in version_committed
        cloud.versions["ver-conflict"] = {
            "id": "ver-conflict",
            "referencedObject": "obj-c",
            "message": "Collaborator manual edit",
            "sourceApplication": "Rhino 8",
            "createdAt": "2026-12-10T01:00:00Z",
            "authorUser": {"id": "uid-other"},
            "model": {"id": "mod-1", "name": "rook/phase2b2a-qual"},
        }
        atomic_write_json(
            storage.op_ledger_path("op-msg-conf"),
            {
                "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
                "operationId": "op-msg-conf",
                "principalKey": storage.principal_key,
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "proj-1",
                "modelId": "mod-1",
                "modelName": "rook/phase2b2a-qual",
                "uploadFileName": "rook-op_conf.3dm",
                "versionId": "ver-conflict",
                "reservedBaseMessage": "My message",
                "reservedMessage": "My message\n\nrook-op:op-msg-conf",
                "state": "version_committed",
            },
            storage.speckle_root,
        )
        with pytest.raises(SpeckleClientError) as exc_mc:
            await speckle_publish.reconcile_cli_operation(
                storage=storage, client=cli_client, project_id="proj-1", model_id="mod-1", operation_id="op-msg-conf"
            )
        assert exc_mc.value.code == "version_message_conflict"
    finally:
        await cli_client.aclose()


@pytest.mark.asyncio
async def test_publish_unsupported_gh_mode_and_server_closed_rhino_routing(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    res_gh = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-gh-1", "source": "gh"}
    )
    assert res_gh["success"] is False
    assert res_gh["data"]["errorCode"] == "unsupported_mode"

    # End-to-end server.call_tool closed-Rhino replay with matching vs conflicting session
    from rook import runtime_paths
    from rook.speckle.paths import get_speckle_data_root

    userdata_parent = tmp_path / "AppParent"
    _seed_accounts_db(userdata_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(userdata_parent))
    monkeypatch.setenv("APPDATA", str(userdata_parent))
    monkeypatch.delenv("ROOK_SPECKLE_TOKEN", raising=False)

    # Verify ROOK_DATA_DIR requires ROOK_INSTALL_ROOT per runtime_paths contract
    data_root = tmp_path / "rook_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.delenv("ROOK_INSTALL_ROOT", raising=False)
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)
    assert get_speckle_data_root().resolve() != (data_root / "speckle").resolve()

    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)
    assert get_speckle_data_root().resolve() == (data_root / "speckle").resolve()
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    intent_fp = speckle_publish.compute_intent_fingerprint(
        principal_key=storage.principal_key,
        canonical_origin=storage.canonical_origin,
        project_id="proj-1",
        model_id="mod-1",
        source="rhino",
        ids=None,
        exclude_references=True,
        message=None,
        expected_head_version_id=None,
    )
    atomic_write_json(
        storage.op_ledger_path("op-srv-replay"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-srv-replay",
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "intentFingerprint": intent_fp,
            "custody": {
                "session": "rhino-1234",
                "hostGenerationId": "gen-1",
                "documentSerialNumber": 9,
            },
            "versionId": "ver-replay-1",
            "state": "committed",
            "backlinkCompleted": True,
            "gh2BacklinkTargets": [],
        },
        storage.speckle_root,
    )
    cloud = _FakeCloudBackend(user_id="uid-1")
    cloud.versions["ver-replay-1"] = {
        "id": "ver-replay-1",
        "referencedObject": "obj-replay-1",
        "message": "Replay\n\nrook-op:op-srv-replay",
        "sourceApplication": "Rhino 8",
        "createdAt": "2026-12-10T01:00:05Z",
        "authorUser": {"id": "uid-1"},
        "model": {"id": "mod-1", "name": "rook/phase2b2a-qual"},
    }
    monkeypatch.setattr("rook.targeting.discover_instances", lambda: [])
    monkeypatch.setattr("rook.speckle.impl._default_client_factory", cloud.make_client)

    raw_ok = await server.call_tool(
        "speckle_publish",
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-srv-replay",
            "session": "rhino-1234",
            "document_serial_number": 9,
            "expected_host_generation_id": "gen-1",
        },
    )
    ok_payload = json.loads(raw_ok[0].text)
    assert ok_payload["status"] == "verified"

    raw_bad = await server.call_tool(
        "speckle_publish",
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "operation_id": "op-srv-replay",
            "session": "rhino-9999",
        },
    )
    assert raw_bad[0].text.startswith("Error: ")
    assert "operation_id_conflict" in raw_bad[0].text

    # Late-promoted .3dm after first failed_terminal sweep is cleaned on subsequent terminal replay
    late_ledger = {
        "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
        "operationId": "op-late-promo",
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "projectId": "proj-1",
        "modelId": "mod-1",
        "modelName": "rook/phase2b2a-qual",
        "uploadFileName": "rook-op_late.3dm",
        "cleanupPending": True,
        "indeterminatePrepare": True,
        "state": "preparing",
    }
    atomic_write_json(storage.op_ledger_path("op-late-promo"), late_ledger, storage.speckle_root)
    acc = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )
    cli_client2 = cloud.make_client(acc, storage)
    try:
        r_term1 = await speckle_publish.reconcile_cli_operation(
            storage=storage, client=cli_client2, project_id="proj-1", model_id="mod-1", operation_id="op-late-promo"
        )
        assert r_term1["success"] is False
        assert r_term1["data"]["cleanupPending"] is True
        # Simulate Rhino finishing export late
        late_file = storage.tmp_dir / "rook-op_late.3dm"
        late_file.parent.mkdir(parents=True, exist_ok=True)
        late_file.write_bytes(b"late-export")
        r_term2 = await speckle_publish.reconcile_cli_operation(
            storage=storage, client=cli_client2, project_id="proj-1", model_id="mod-1", operation_id="op-late-promo"
        )
        assert r_term2["success"] is False
        assert r_term2["data"]["cleanupPending"] is False
        assert not late_file.exists()

        # Verify staged file tamper between prepare and PUT aborts with staged_file_tampered
        tampered_file = storage.tmp_dir / "tamper.3dm"
        tampered_file.write_bytes(b"ORIGINAL-3DM")
        orig_sha = hashlib.sha256(b"ORIGINAL-3DM").hexdigest()
        tampered_file.write_bytes(b"TAMPERED-3DM")
        with pytest.raises(SpeckleClientError) as exc_tamp:
            await cli_client2.upload_file_to_presigned_url(
                presigned_url=cloud.presigned_url,
                file_path=tampered_file,
                extra_headers=[{"header": "x-amz-meta-test", "value": "1"}],
                expected_size=len(b"ORIGINAL-3DM"),
                expected_sha256=orig_sha,
            )
        assert exc_tamp.value.code == "staged_file_tampered"
    finally:
        await cli_client2.aclose()


@pytest.mark.asyncio
async def test_round2_env_replay_cli_reconcile_command_and_cleanup_retry(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from rook import runtime_paths

    data_root = tmp_path / "rook_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    empty_ap = tmp_path / "EmptyApp"
    empty_ap.mkdir()
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(empty_ap))
    monkeypatch.setenv("APPDATA", str(empty_ap))
    monkeypatch.setenv("ROOK_SPECKLE_SERVER", "https://app.speckle.systems")
    monkeypatch.setenv("ROOK_SPECKLE_TOKEN", "tok-env-only")

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-env", data_root=data_root
    )
    storage.ensure_dirs()
    lingering = storage.tmp_dir / "rook-op_lingering.3dm"
    lingering.write_bytes(b"lingering")
    atomic_write_json(
        storage.op_ledger_path("op-r2-env"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-r2-env",
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "uploadFileName": "rook-op_lingering.3dm",
            "cleanupPending": True,
            "versionId": "ver-r2-1",
            "state": "committed",
            "backlinkCompleted": True,
            "gh2BacklinkTargets": [],
        },
        storage.speckle_root,
    )

    # 1. Env-token caller supplying explicit account_id / user_email must still detect recoverable ledger offline
    assert (
        speckle_publish.has_recoverable_operation(
            {"operation_id": "op-r2-env", "account_id": "uid-env", "user_email": "uid-env@example.com"},
            data_root=data_root,
        )
        is True
    )

    # 2. Invalid --server on CLI returns structured JSON error (exit 1) without traceback
    bad_code, bad_out = await speckle_cli.run_cli_async(
        ["reconcile", "--server", "http://evil.example.com", "--project", "proj-1", "--model", "mod-1", "--operation-id", "op-r2-env"],
        data_root=data_root,
    )
    assert bad_code == 1
    assert bad_out["success"] is False

    # 3. reconcileCommand rendered with --server parses cleanly and retries pending cleanup even in committed state
    pending_payload = speckle_publish._pending_response(
        {
            "operationId": "op-r2-env",
            "principalKey": storage.principal_key,
            "userId": "uid-env",
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
        },
        reason="ingestion_in_progress",
    )
    cmd_parts = pending_payload["data"]["reconcileCommand"].split()
    assert cmd_parts[:3] == ["rook-mcp", "speckle", "reconcile"]
    assert "--server" in cmd_parts
    assert "--account-id" in cmd_parts

    cloud = _FakeCloudBackend(user_id="uid-env")
    cloud.versions["ver-r2-1"] = {
        "id": "ver-r2-1",
        "referencedObject": "obj-r2-1",
        "message": "Cleanup\n\nrook-op:op-r2-env",
        "sourceApplication": "Rhino 8",
        "createdAt": "2026-12-10T01:00:05Z",
        "authorUser": {"id": "uid-env"},
        "model": {"id": "mod-1", "name": "rook/phase2b2a-qual"},
    }
    rec_code, rec_out = await speckle_cli.run_cli_async(
        cmd_parts[2:], data_root=data_root, client_factory=cloud.make_client
    )
    assert rec_code == 0 and rec_out["success"] is True
    assert rec_out["data"]["cleanupPending"] is False
    assert not lingering.exists()


@pytest.mark.asyncio
async def test_round3_ingestion_classification_deadlines_cli_lock_and_backlink(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import asyncio
    import os
    import time

    from rook import runtime_paths

    data_root = tmp_path / "rook_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    ap_parent = tmp_path / "AppDataR3"
    _seed_accounts_db(ap_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(ap_parent / "Speckle"))

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()
    cloud = _FakeCloudBackend(user_id="uid-1")
    client = cloud.make_client(
        SpeckleAccount(
            canonical_origin="https://app.speckle.systems",
            user_id="uid-1",
            email="uid-1@example.com",
            name="uid-1",
            is_default=True,
            source="Accounts.db",
            token="tok-1",
            principal_key=storage.principal_key,
        ),
        storage,
    )
    try:
        await authorize_staging_project(storage, client, project_id="proj-1", prefix="rook/")
        await register_staging_model(storage, client, project_id="proj-1", model_id="mod-1")

        # 1a. High #1: HTTP 200 missing startFileIngestion.id must stay ingestion_submitting -> pending_reconciliation
        acc_obj = SpeckleAccount(
            canonical_origin="https://app.speckle.systems",
            user_id="uid-1",
            email="uid-1@example.com",
            name="uid-1",
            is_default=True,
            source="Accounts.db",
            token="tok-1",
            principal_key=storage.principal_key,
        )

        class _OverrideCloud(_FakeCloudBackend):
            def __init__(self, mode: str) -> None:
                super().__init__(user_id="uid-1")
                self.mode = mode
                self.get_ingestion_calls = 0

            def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
                if self.mode == "missing_id" and "startFileIngestion" in query:
                    return 200, {"data": {"fileUploadMutations": {"startFileIngestion": {}}}}
                if self.mode == "bad_user_input" and "startFileIngestion" in query:
                    return 200, {
                        "errors": [{"message": "Invalid input", "extensions": {"code": "BAD_USER_INPUT"}}]
                    }
                if "ingestion(id: $ingestionId)" in query:
                    self.get_ingestion_calls += 1
                return super().handle_graphql(query, variables)

        def _fake_bridge_fn(mode_tag: str) -> Any:
            async def _bridge(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
                if endpoint == "/document":
                    return {
                        "success": True,
                        "data": {
                            "documentSerialNumber": 1,
                            "hostGenerationId": "gen-r3",
                            "units": "meters",
                            "name": "ModelR3.3dm",
                            "path": str(tmp_path / "ModelR3.3dm"),
                        },
                    }
                if endpoint == "/speckle/prepare-publish":
                    if not data.get("dryRunDigestOnly"):
                        target_file = Path(data["stagingDir"]) / data["fileName"]
                        target_file.parent.mkdir(parents=True, exist_ok=True)
                        target_file.write_bytes(b"FAKE-3DM-" + mode_tag.encode("ascii"))
                        sha = hashlib.sha256(target_file.read_bytes()).hexdigest()
                        return {
                            "success": True,
                            "data": {
                                "hostGenerationId": "gen-r3",
                                "documentSerialNumber": 1,
                                "filePath": str(target_file),
                                "fileSizeBytes": target_file.stat().st_size,
                                "fileSha256": sha,
                                "selectionStateDigest": f"digest-{mode_tag}",
                                "docUnits": "meters",
                                "objects": [{"id": "obj-1", "objectType": "Brep", "layerPath": "Default"}],
                                "definitionMembers": [],
                                "excludedObjects": [],
                            },
                        }
                    return {
                        "success": True,
                        "data": {
                            "hostGenerationId": "gen-r3",
                            "documentSerialNumber": 1,
                            "selectionStateDigest": f"digest-{mode_tag}",
                        },
                    }
                raise AssertionError(endpoint)

            return _bridge

        from rook.speckle.ref_sync import RhinoCustodyBridge

        c_missing = _OverrideCloud("missing_id")
        cl_missing = c_missing.make_client(acc_obj, storage)
        try:
            r_miss = await speckle_publish.publish_from_rhino(
                storage=storage,
                client=cl_missing,
                bridge=RhinoCustodyBridge(_fake_bridge_fn("miss")),
                arguments={
                    "project_id": "proj-1",
                    "model_id": "mod-1",
                    "operation_id": "op-r3-missing-id",
                    "ids": ["11111111-1111-1111-1111-111111111111"],
                },
            )
            assert r_miss["success"] is True
            assert r_miss["data"]["status"] == "pending_reconciliation"
            assert r_miss["data"]["state"] == "ingestion_submitting"
            assert "--account-id uid-1" in r_miss["data"]["reconcileCommand"]
            ledger_miss = read_json_file(storage.op_ledger_path("op-r3-missing-id"), storage.speckle_root)
            assert ledger_miss["state"] == "ingestion_submitting"
        finally:
            await cl_missing.aclose()

        # 1b. High #1: BAD_USER_INPUT GraphQL rejection -> invalid_input -> failed_terminal
        c_bad = _OverrideCloud("bad_user_input")
        cl_bad = c_bad.make_client(acc_obj, storage)
        try:
            r_bad = await speckle_publish.publish_from_rhino(
                storage=storage,
                client=cl_bad,
                bridge=RhinoCustodyBridge(_fake_bridge_fn("bad")),
                arguments={
                    "project_id": "proj-1",
                    "model_id": "mod-1",
                    "operation_id": "op-r3-bad-input",
                    "ids": ["11111111-1111-1111-1111-111111111111"],
                },
            )
            assert r_bad["success"] is False
            assert r_bad["data"]["errorCode"] == "invalid_input"
            assert r_bad["data"]["state"] == "failed_terminal"
        finally:
            await cl_bad.aclose()

        # 2a. High #2: Poller with tight poll_seconds must NOT issue extra GET after sleep expires
        c_poll = _OverrideCloud("ok")
        c_poll.ingestions["ing-tight"] = {
            "id": "ing-tight",
            "projectId": "proj-1",
            "modelId": "mod-1",
            "userId": "uid-1",
            "statusData": {"__typename": "ModelIngestionProcessingStatus", "status": "processing", "progressMessage": "running"},
        }
        c_poll.poll_statuses = [
            {"__typename": "ModelIngestionProcessingStatus", "status": "processing", "progressMessage": "running"}
        ]
        cl_poll = c_poll.make_client(acc_obj, storage)
        try:
            outcome, vid, detail = await speckle_publish._poll_ingestion_if_needed(
                storage=storage,
                client=cl_poll,
                ledger={"projectId": "proj-1", "modelId": "mod-1", "operationId": "op-tight"},
                ingestion_id="ing-tight",
                poll_seconds=0.04,
                deadline=time.monotonic() + 5.0,
            )
            assert outcome == "pending" and vid is None and detail == "deadline_exceeded"
            assert c_poll.get_ingestion_calls == 1
        finally:
            await cl_poll.aclose()

        # 2b. High #2: Timeout in version_committed returns pending_reconciliation (not uncaught exception)
        vc_fp = speckle_publish.compute_intent_fingerprint(
            principal_key=storage.principal_key,
            canonical_origin=storage.canonical_origin,
            project_id="proj-1",
            model_id="mod-1",
            source="rhino",
            ids=None,
            exclude_references=True,
            message=None,
            expected_head_version_id=None,
        )
        atomic_write_json(
            storage.op_ledger_path("op-r3-vc-timeout"),
            {
                "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
                "operationId": "op-r3-vc-timeout",
                "principalKey": storage.principal_key,
                "userId": "uid-1",
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "proj-1",
                "modelId": "mod-1",
                "modelName": "rook/phase2b2a-qual",
                "intentFingerprint": vc_fp,
                "uploadFileName": "rook-op_vc.3dm",
                "reservedBaseMessage": "Test",
                "reservedMessage": "Test\n\nrook-op:op-r3-vc-timeout",
                "state": "version_committed",
                "versionId": "ver-new-1",
                "cleanupPending": False,
                "gh2BacklinkTargets": [],
            },
            storage.speckle_root,
        )

        c_vc = _OverrideCloud("ok")
        slow_cl = c_vc.make_client(acc_obj, storage)

        async def _slow_get_version(*, project_id: str, version_id: str, timeout_seconds: float | None = None):
            await asyncio.sleep(0.25)
            return {}

        slow_cl.get_version = _slow_get_version  # type: ignore[method-assign]
        try:
            r_vc = await speckle_publish.publish_from_rhino(
                storage=storage,
                client=slow_cl,
                bridge=None,
                arguments={"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-r3-vc-timeout"},
                offline_replay_mode=True,
                deadline=time.monotonic() + 0.05,
            )
            assert r_vc["success"] is True
            assert r_vc["data"]["status"] == "pending_reconciliation"
            assert r_vc["data"]["reason"] == "deadline_exceeded"
            assert "--account-id uid-1" in r_vc["data"]["reconcileCommand"]
        finally:
            await slow_cl.aclose()

        # 3. Medium #2: CLI staging list / unregister with explicit --account-id resolves env-token online
        empty_ap = tmp_path / "EmptyAppR3"
        empty_ap.mkdir()
        monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(empty_ap))
        monkeypatch.setenv("APPDATA", str(empty_ap))
        monkeypatch.setenv("ROOK_SPECKLE_SERVER", "https://app.speckle.systems")
        monkeypatch.setenv("ROOK_SPECKLE_TOKEN", "tok-env-r3")
        env_storage = PrincipalStorage.for_principal(
            canonical_origin="https://app.speckle.systems", user_id="uid-env-r3", data_root=data_root
        )
        env_cloud = _FakeCloudBackend(user_id="uid-env-r3")
        env_acc = SpeckleAccount(
            canonical_origin="https://app.speckle.systems",
            user_id="uid-env-r3",
            email="uid-env-r3@example.com",
            name="uid-env-r3",
            is_default=True,
            source="env",
            token="tok-env-r3",
            principal_key=env_storage.principal_key,
        )
        env_cl = env_cloud.make_client(env_acc, env_storage)
        try:
            await authorize_staging_project(env_storage, env_cl, project_id="proj-1", prefix="rook/")
            await register_staging_model(env_storage, env_cl, project_id="proj-1", model_id="mod-1")
        finally:
            await env_cl.aclose()

        rc_list, out_list = await speckle_cli.run_cli_async(
            ["staging", "list", "--account-id", "uid-env-r3"],
            data_root=data_root,
            client_factory=env_cloud.make_client,
        )
        assert rc_list == 0 and out_list["success"] is True
        assert any(m["modelId"] == "mod-1" for m in out_list["data"]["models"])

        rc_unreg, out_unreg = await speckle_cli.run_cli_async(
            [
                "staging",
                "unregister",
                "--server",
                "https://app.speckle.systems",
                "--account-id",
                "uid-env-r3",
                "--project",
                "proj-1",
                "--model",
                "mod-1",
            ],
            data_root=data_root,
            client_factory=env_cloud.make_client,
        )
        assert rc_unreg == 0 and out_unreg["success"] is True

        rc_bad_sel, out_bad_sel = await speckle_cli.run_cli_async(
            ["staging", "list", "--account-id", "uid-wrong"],
            data_root=data_root,
            client_factory=env_cloud.make_client,
        )
        assert rc_bad_sel == 1 and out_bad_sel["data"]["errorCode"] == "account_not_found"

        # 4. Low #1: ExclusiveFileLock closes fd when post-open validation raises SpecklePathError
        from rook.speckle import paths as speckle_paths

        closed_fds: list[int] = []
        orig_close = os.close

        def _spy_close(fd: int) -> None:
            closed_fds.append(fd)
            orig_close(fd)

        with monkeypatch.context() as mp:
            mp.setattr(os, "close", _spy_close)
            mp.setattr(
                speckle_paths,
                "assert_contained_regular_file",
                lambda *_a, **_kw: (_ for _ in ()).throw(SpecklePathError("simulated post-open rejection")),
            )
            with pytest.raises(SpecklePathError):
                ExclusiveFileLock.acquire(storage.tmp_dir / "fd_leak_check.lock", storage.speckle_root)
        assert len(closed_fds) == 1

        # 5. Low #2: Publish with zero GH2 targets sets backlinkCompleted=True upon commit
        c_empty_gh2 = _OverrideCloud("ok")
        cl_empty = c_empty_gh2.make_client(acc_obj, storage)
        try:
            r_commit = await speckle_publish.publish_from_rhino(
                storage=storage,
                client=cl_empty,
                bridge=RhinoCustodyBridge(_fake_bridge_fn("ok")),
                arguments={
                    "project_id": "proj-1",
                    "model_id": "mod-1",
                    "operation_id": "op-r3-no-gh2",
                    "ids": ["11111111-1111-1111-1111-111111111111"],
                },
            )
            assert r_commit["success"] is True
            assert r_commit["data"]["status"] == "verified"
            assert r_commit["data"]["gh2BacklinkCount"] == 0
            assert r_commit["data"]["backlinkCompleted"] is True
        finally:
            await cl_empty.aclose()
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_round4_regression_coverage(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    import asyncio
    import time

    from rook import runtime_paths
    from rook.speckle.ref_sync import RhinoCustodyBridge

    data_root = tmp_path / "rook_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    ap_parent = tmp_path / "AppDataR4"
    _seed_accounts_db(ap_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(ap_parent / "Speckle"))

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()
    acc_obj = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )

    class _R4Cloud(_FakeCloudBackend):
        def __init__(self, mode: str) -> None:
            super().__init__(user_id="uid-1")
            self.mode = mode

        def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
            if "startFileIngestion" in query:
                if self.mode == "partial_id_with_not_found":
                    status, payload = super().handle_graphql(query, variables)
                    payload["errors"] = [{"message": "Nested field statusData not found"}]
                    return status, payload
                if self.mode == "obscured_not_found":
                    return 200, {"errors": [{"message": "Field not found"}]}
                if self.mode == "http400_validation":
                    return 400, {
                        "errors": [{"message": "Bad query", "extensions": {"code": "GRAPHQL_VALIDATION_FAILED"}}]
                    }
            return super().handle_graphql(query, variables)

    def _r4_bridge(tag: str, *, slow_prepare: bool = False) -> Any:
        async def _call(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "documentSerialNumber": 1,
                        "hostGenerationId": "gen-r4",
                        "units": "meters",
                        "name": "R4.3dm",
                        "path": str(tmp_path / "R4.3dm"),
                    },
                }
            if endpoint == "/speckle/prepare-publish":
                if slow_prepare and not data.get("dryRunDigestOnly"):
                    await asyncio.sleep(0.3)
                if not data.get("dryRunDigestOnly"):
                    target_file = Path(data["stagingDir"]) / data["fileName"]
                    target_file.parent.mkdir(parents=True, exist_ok=True)
                    target_file.write_bytes(b"R4-" + tag.encode("ascii"))
                    sha = hashlib.sha256(target_file.read_bytes()).hexdigest()
                    return {
                        "success": True,
                        "data": {
                            "hostGenerationId": "gen-r4",
                            "documentSerialNumber": 1,
                            "filePath": str(target_file),
                            "fileSizeBytes": target_file.stat().st_size,
                            "fileSha256": sha,
                            "selectionStateDigest": f"digest-{tag}",
                            "docUnits": "meters",
                            "objects": [{"id": "obj-1", "objectType": "Brep", "layerPath": "Default"}],
                            "definitionMembers": [],
                            "excludedObjects": [],
                        },
                    }
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-r4",
                        "documentSerialNumber": 1,
                        "selectionStateDigest": f"digest-{tag}",
                    },
                }
            raise AssertionError(endpoint)

        return _call

    setup_cloud = _R4Cloud("ok")
    setup_cl = setup_cloud.make_client(acc_obj, storage)
    try:
        await authorize_staging_project(storage, setup_cl, project_id="proj-1", prefix="rook/")
        await register_staging_model(storage, setup_cl, project_id="proj-1", model_id="mod-1")
    finally:
        await setup_cl.aclose()

    # 1. High #1a: Partial HTTP 200 with startFileIngestion.id + nested 'not found' error still commits
    c_partial = _R4Cloud("partial_id_with_not_found")
    cl_partial = c_partial.make_client(acc_obj, storage)
    try:
        r_part = await speckle_publish.publish_from_rhino(
            storage=storage,
            client=cl_partial,
            bridge=RhinoCustodyBridge(_r4_bridge("part")),
            arguments={
                "project_id": "proj-1",
                "model_id": "mod-1",
                "operation_id": "op-r4-partial-id",
                "ids": ["11111111-1111-1111-1111-111111111111"],
            },
        )
        assert r_part["success"] is True
        assert r_part["data"]["status"] == "verified"
        assert r_part["data"]["ingestionId"] == "ing-1"
    finally:
        await cl_partial.aclose()

    # 2. High #1b: HTTP 200 missing ID + 'not found' error stays ingestion_submitting
    c_obs = _R4Cloud("obscured_not_found")
    cl_obs = c_obs.make_client(acc_obj, storage)
    try:
        r_obs = await speckle_publish.publish_from_rhino(
            storage=storage,
            client=cl_obs,
            bridge=RhinoCustodyBridge(_r4_bridge("obs")),
            arguments={
                "project_id": "proj-1",
                "model_id": "mod-1",
                "operation_id": "op-r4-obs-nf",
                "ids": ["11111111-1111-1111-1111-111111111111"],
            },
        )
        assert r_obs["success"] is True
        assert r_obs["data"]["status"] == "pending_reconciliation"
        assert r_obs["data"]["state"] == "ingestion_submitting"
    finally:
        await cl_obs.aclose()

    # 3. Medium #1 + Low #1: Empty HTTP 200 returns pending_reconciliation; HTTP 400 validation -> invalid_input
    c_raw = _R4Cloud("ok")

    def _raw_handler(empty_ack: bool) -> Any:
        def _handle(request: httpx.Request) -> httpx.Response:
            if request.url.path == "/graphql":
                body = json.loads(request.content.decode("utf-8"))
                q = body["query"]
                if "startFileIngestion" in q and empty_ack:
                    return httpx.Response(200, content=b"")
                status, payload = c_raw.handle_graphql(q, body.get("variables") or {})
                return httpx.Response(status, json=payload)
            if request.method == "PUT":
                c_raw.put_calls.append({"url": str(request.url), "content": request.content})
                return httpx.Response(200, headers={"ETag": c_raw.put_etag})
            raise AssertionError(request.url)

        return _handle

    cl_empty_ack = SpeckleClient(
        canonical_origin=acc_obj.canonical_origin,
        token=acc_obj.token,
        storage=storage,
        api_transport=httpx.MockTransport(_raw_handler(True)),
        artifact_transport=httpx.MockTransport(_raw_handler(True)),
    )
    try:
        r_empty_ack = await speckle_publish.publish_from_rhino(
            storage=storage,
            client=cl_empty_ack,
            bridge=RhinoCustodyBridge(_r4_bridge("eack")),
            arguments={
                "project_id": "proj-1",
                "model_id": "mod-1",
                "operation_id": "op-r4-empty-ack",
                "ids": ["11111111-1111-1111-1111-111111111111"],
            },
        )
        assert r_empty_ack["success"] is True
        assert r_empty_ack["data"]["status"] == "pending_reconciliation"
        assert r_empty_ack["data"]["state"] == "ingestion_submitting"
    finally:
        await cl_empty_ack.aclose()

    c_400 = _R4Cloud("http400_validation")
    cl_400 = c_400.make_client(acc_obj, storage)
    try:
        r_400 = await speckle_publish.publish_from_rhino(
            storage=storage,
            client=cl_400,
            bridge=RhinoCustodyBridge(_r4_bridge("h400")),
            arguments={
                "project_id": "proj-1",
                "model_id": "mod-1",
                "operation_id": "op-r4-http400",
                "ids": ["11111111-1111-1111-1111-111111111111"],
            },
        )
        assert r_400["success"] is False
        assert r_400["data"]["errorCode"] == "invalid_input"
        assert r_400["data"]["state"] == "failed_terminal"
    finally:
        await cl_400.aclose()

    # 4. High #2: Busy Rhino prepare call is bounded by publish deadline and keeps cleanupPending=True
    c_ok = _R4Cloud("ok")
    cl_busy = c_ok.make_client(acc_obj, storage)
    try:
        with pytest.raises(SpeckleClientError) as exc_busy:
            await speckle_publish.publish_from_rhino(
                storage=storage,
                client=cl_busy,
                bridge=RhinoCustodyBridge(_r4_bridge("busy", slow_prepare=True)),
                arguments={
                    "project_id": "proj-1",
                    "model_id": "mod-1",
                    "operation_id": "op-r4-busy-rhino",
                    "ids": ["11111111-1111-1111-1111-111111111111"],
                },
                deadline=time.monotonic() + 0.08,
            )
        assert exc_busy.value.code == "operation_timeout"
        busy_ledger = read_json_file(storage.op_ledger_path("op-r4-busy-rhino"), storage.speckle_root)
        assert busy_ledger["indeterminatePrepare"] is True
        assert busy_ledger["cleanupPending"] is True
    finally:
        await cl_busy.aclose()

    # 5. Medium #2: Replay on already-cleaned preparing ledger preserves cleanupPending=False
    cleaned_fp = speckle_publish.compute_intent_fingerprint(
        principal_key=storage.principal_key,
        canonical_origin=storage.canonical_origin,
        project_id="proj-1",
        model_id="mod-1",
        source="rhino",
        ids=None,
        exclude_references=True,
        message=None,
        expected_head_version_id=None,
    )
    atomic_write_json(
        storage.op_ledger_path("op-r4-cleaned-prep"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-r4-cleaned-prep",
            "principalKey": storage.principal_key,
            "userId": "uid-1",
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "intentFingerprint": cleaned_fp,
            "uploadFileName": "rook-op_already_swept.3dm",
            "state": "preparing",
            "indeterminatePrepare": False,
            "cleanupPending": False,
            "gh2BacklinkTargets": [],
        },
        storage.speckle_root,
    )
    cl_clean = c_ok.make_client(acc_obj, storage)
    try:
        r_clean = await speckle_publish.reconcile_cli_operation(
            storage=storage,
            client=cl_clean,
            project_id="proj-1",
            model_id="mod-1",
            operation_id="op-r4-cleaned-prep",
        )
        assert r_clean["success"] is False
        assert r_clean["data"]["cleanupPending"] is False
    finally:
        await cl_clean.aclose()

    # 6. Medium #3 & Low #2: Competing desktop vs enterprise env-token with same email + ReadTimeout reason
    monkeypatch.setenv("ROOK_SPECKLE_SERVER", "https://enterprise.speckle.example.com")
    monkeypatch.setenv("ROOK_SPECKLE_TOKEN", "tok-ent")

    ent_storage = PrincipalStorage.for_principal(
        canonical_origin="https://enterprise.speckle.example.com", user_id="uid-ent", data_root=data_root
    )
    ent_cloud = _FakeCloudBackend(user_id="uid-ent")
    ent_acc = SpeckleAccount(
        canonical_origin="https://enterprise.speckle.example.com",
        user_id="uid-ent",
        email="uid-1@example.com",
        name="uid-ent",
        is_default=True,
        source="env",
        token="tok-ent",
        principal_key=ent_storage.principal_key,
    )

    def _ent_factory(account: SpeckleAccount, st: PrincipalStorage | None) -> SpeckleClient:
        def _h(request: httpx.Request) -> httpx.Response:
            if request.url.path == "/graphql":
                body = json.loads(request.content.decode("utf-8"))
                if "activeUser" in body["query"]:
                    return httpx.Response(
                        200,
                        json={
                            "data": {
                                "activeUser": {
                                    "id": "uid-ent",
                                    "email": "uid-1@example.com",
                                    "name": "Enterprise",
                                }
                            }
                        },
                    )
                status, payload = ent_cloud.handle_graphql(body["query"], body.get("variables") or {})
                return httpx.Response(status, json=payload)
            raise AssertionError(request.url)

        return SpeckleClient(
            canonical_origin=account.canonical_origin,
            token=account.token,
            storage=st,
            api_transport=httpx.MockTransport(_h),
            artifact_transport=httpx.MockTransport(_h),
        )

    ent_cl = _ent_factory(ent_acc, ent_storage)
    try:
        await authorize_staging_project(ent_storage, ent_cl, project_id="proj-ent", prefix="rook/")
        ent_cloud.models["mod-ent"] = {"id": "mod-ent", "name": "rook/ent-model", "description": ""}
        await register_staging_model(ent_storage, ent_cl, project_id="proj-ent", model_id="mod-ent")
    finally:
        await ent_cl.aclose()

    rc_ent, out_ent = await speckle_cli.run_cli_async(
        ["staging", "list", "--user-email", "uid-1@example.com"],
        data_root=data_root,
        client_factory=_ent_factory,
    )
    assert rc_ent == 0 and out_ent["success"] is True
    assert any(m["modelId"] == "mod-ent" for m in out_ent["data"]["models"])

    # Low #2: httpx.ReadTimeout in version_committed returns pending_reconciliation with reason='deadline_exceeded'
    atomic_write_json(
        storage.op_ledger_path("op-r4-readtimeout"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-r4-readtimeout",
            "principalKey": storage.principal_key,
            "userId": "uid-1",
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "intentFingerprint": cleaned_fp,
            "uploadFileName": "rook-op_rto.3dm",
            "reservedBaseMessage": "Test",
            "reservedMessage": "Test\n\nrook-op:op-r4-readtimeout",
            "state": "version_committed",
            "versionId": "ver-new-1",
            "cleanupPending": False,
            "gh2BacklinkTargets": [],
        },
        storage.speckle_root,
    )

    def _timeout_handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/graphql":
            body = json.loads(request.content.decode("utf-8"))
            if "version(id: $versionId)" in body["query"]:
                raise httpx.ReadTimeout("timed out", request=request)
            status, payload = c_ok.handle_graphql(body["query"], body.get("variables") or {})
            return httpx.Response(status, json=payload)
        raise AssertionError(request.url)

    cl_rto = SpeckleClient(
        canonical_origin=acc_obj.canonical_origin,
        token=acc_obj.token,
        storage=storage,
        api_transport=httpx.MockTransport(_timeout_handler),
        artifact_transport=httpx.MockTransport(_timeout_handler),
    )
    try:
        r_rto = await speckle_publish.publish_from_rhino(
            storage=storage,
            client=cl_rto,
            bridge=None,
            arguments={"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-r4-readtimeout"},
            offline_replay_mode=True,
        )
        assert r_rto["success"] is True
        assert r_rto["data"]["status"] == "pending_reconciliation"
        assert r_rto["data"]["reason"] == "deadline_exceeded"
    finally:
        await cl_rto.aclose()


@pytest.mark.asyncio
async def test_pr658_holistic_recovery_redaction_access_and_batching(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import sqlite3
    import subprocess
    import time
    import uuid
    from rook import runtime_paths
    from rook.gh2_graphroots import ledger as gh2_ledger
    from rook.speckle.paths import assert_contained_path

    data_root = tmp_path / "rook_data"
    gh2_root = tmp_path / "gh2_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    ap_parent = tmp_path / "AppDataHolistic"
    _seed_accounts_db(ap_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(ap_parent / "Speckle"))

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()
    acc_obj = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )

    def _rhino_fn(tag: str, *, mode: str = "ok", extra_objs: list[dict[str, Any]] | None = None, extra_members: list[dict[str, Any]] | None = None) -> Any:
        async def _call(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "documentSerialNumber": 1,
                        "hostGenerationId": "gen-h",
                        "units": "meters",
                        "name": "Holistic.3dm",
                        "path": str(tmp_path / "Holistic.3dm"),
                    },
                }
            if endpoint == "/speckle/prepare-publish":
                if mode == "empty":
                    return {
                        "success": False,
                        "data": {
                            "errorCode": "no_exportable_objects",
                            "error": "No exportable Rhino objects remain after filtering references",
                        },
                    }
                if not data.get("dryRunDigestOnly"):
                    target_file = Path(data["stagingDir"]) / data["fileName"]
                    target_file.parent.mkdir(parents=True, exist_ok=True)
                    target_file.write_bytes(b"H-" + tag.encode("ascii"))
                    sha = hashlib.sha256(target_file.read_bytes()).hexdigest()
                    return {
                        "success": True,
                        "data": {
                            "hostGenerationId": "gen-h",
                            "documentSerialNumber": 1,
                            "filePath": str(target_file),
                            "fileSizeBytes": target_file.stat().st_size,
                            "fileSha256": sha,
                            "selectionStateDigest": f"digest-{tag}",
                            "docUnits": "meters",
                            "objects": extra_objs if extra_objs is not None else [{"id": "obj-1", "objectType": "Brep", "layerPath": "Default"}],
                            "definitionMembers": extra_members or [],
                            "excludedObjects": [],
                        },
                    }
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-h",
                        "documentSerialNumber": 1,
                        "selectionStateDigest": f"digest-{tag}",
                    },
                }
            raise AssertionError(endpoint)

        return _call

    # Seed GH2 provenance database for Medium #3 + Low #1 + High #3 tests
    exec_id = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    multi_count = 10
    owned_aids = [str(uuid.uuid4()) for _ in range(multi_count)]
    owned_guids = [str(uuid.uuid4()) for _ in range(multi_count)]
    copied_guid = str(uuid.uuid4())
    unknown_root_aid = str(uuid.uuid4())
    unknown_root_guid = str(uuid.uuid4())
    unknown_member_aid = str(uuid.uuid4())
    unknown_member_guid = str(uuid.uuid4())
    _seed_gh2_db(
        gh2_root,
        exec_id=exec_id,
        doc_id=doc_id,
        ver_id=ver_id,
        artifacts=[(owned_aids[i], owned_guids[i]) for i in range(multi_count)],
    )

    class _HolisticCloud(_FakeCloudBackend):
        def __init__(self) -> None:
            super().__init__(user_id="uid-1")
            self.ing_auth_partial = False
            self.deny_all_ing_get = False
            self.partial_upload_err = False
            self.withdraw_project = False
            self.poll_503_once = False

        def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
            if "generateUploadUrl" in query and self.partial_upload_err:
                status, payload = super().handle_graphql(query, variables)
                payload["errors"] = [
                    {"message": "Partial upload warning", "extensions": {"code": "FORBIDDEN"}}
                ]
                return status, payload
            if "startFileIngestion" in query and self.ing_auth_partial:
                status, payload = super().handle_graphql(query, variables)
                payload["errors"] = [
                    {
                        "message": "Forbidden reading nested ingestion field",
                        "extensions": {"code": "FORBIDDEN"},
                    }
                ]
                return status, payload
            if "ingestion(id: $ingestionId)" in query:
                if self.deny_all_ing_get:
                    return 200, {
                        "data": {"project": {"ingestion": None}},
                        "errors": [{"message": "Forbidden", "extensions": {"code": "FORBIDDEN"}}],
                    }
                if self.poll_503_once:
                    self.poll_503_once = False
                    return 503, {
                        "errors": [
                            {"message": "Service unavailable", "extensions": {"code": "INTERNAL_SERVER_ERROR"}}
                        ]
                    }
            if self.withdraw_project and (
                "version(id: $versionId)" in query or "acceptedIngestionFileTypes" in query
            ):
                return 200, {
                    "data": {"project": None},
                    "errors": [{"message": "Access denied", "extensions": {"code": "FORBIDDEN"}}],
                }
            return super().handle_graphql(query, variables)

    cloud = _HolisticCloud()
    cl = cloud.make_client(acc_obj, storage)
    try:
        await authorize_staging_project(storage, cl, project_id="proj-1", prefix="rook/")
        await register_staging_model(storage, cl, project_id="proj-1", model_id="mod-1")
    finally:
        await cl.aclose()

    # High #2: partial GraphQL response from generateUploadUrl MUST NOT leak signed URL or headers to MCP error
    cloud.partial_upload_err = True
    res_leak = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-h2-leak"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("leak"),
    )
    assert res_leak["success"] is False
    assert res_leak["data"]["errorCode"] == "unauthorized"
    leak_blob = json.dumps(res_leak)
    assert "partialData" not in res_leak["data"]
    assert "presigned/put-obj-1" not in leak_blob
    assert "X-Amz-Signature" not in leak_blob
    assert "x-amz-meta-test" not in leak_blob
    cloud.partial_upload_err = False

    # High #1: startFileIngestion returns ingestion.id alongside nested GraphQL FORBIDDEN -> preserve ingestion_started (NOT failed_terminal)
    cloud.ing_auth_partial = True
    cloud.deny_all_ing_get = True
    res_h1 = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-h1-partial-auth"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("h1"),
    )
    assert res_h1["success"] is False
    assert res_h1["data"]["errorCode"] == "unauthorized"
    assert res_h1["data"]["operationId"] == "op-h1-partial-auth"
    assert "--operation-id op-h1-partial-auth" in res_h1["data"]["reconcileCommand"]
    h1_ledger = json.loads(storage.op_ledger_path("op-h1-partial-auth").read_text(encoding="utf-8"))
    assert h1_ledger["state"] == "ingestion_started"
    assert h1_ledger["ingestionId"] == "ing-1"
    assert cloud.start_ingestion_calls == 1

    # Replay while still denied must fail unauthorized WITHOUT starting a second ingestion
    res_h1_denied = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-h1-partial-auth"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("h1"),
    )
    assert res_h1_denied["success"] is False
    assert res_h1_denied["data"]["errorCode"] == "unauthorized"
    assert cloud.start_ingestion_calls == 1

    # Access returns -> replay completes without duplicate ingestion
    cloud.ing_auth_partial = False
    cloud.deny_all_ing_get = False
    res_h1_ok = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-h1-partial-auth"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("h1"),
    )
    assert res_h1_ok["success"] is True and res_h1_ok["data"]["status"] == "verified"
    assert cloud.start_ingestion_calls == 1

    # Medium #1: Pre-create native rejection clears indeterminatePrepare & cleanupPending and replays original error
    res_m1_a = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m1-empty"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("empty", mode="empty"),
    )
    assert res_m1_a["success"] is False
    assert res_m1_a["data"]["errorCode"] == "no_exportable_objects"
    m1_ledger = json.loads(storage.op_ledger_path("op-m1-empty").read_text(encoding="utf-8"))
    assert m1_ledger["state"] == "failed_terminal"
    assert m1_ledger["indeterminatePrepare"] is False
    assert m1_ledger["cleanupPending"] is False
    res_m1_b = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m1-empty"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("empty", mode="empty"),
    )
    assert res_m1_b["success"] is False
    assert res_m1_b["data"]["errorCode"] == "no_exportable_objects"
    assert res_m1_b["data"]["cleanupPending"] is False

    # Medium #2: HTTP 503 with GraphQL INTERNAL_SERVER_ERROR during polling yields pending_reconciliation
    cloud.poll_503_once = True
    res_m2 = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m2-503"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("m2"),
    )
    assert res_m2["success"] is True
    assert res_m2["data"]["status"] == "pending_reconciliation"
    assert res_m2["data"]["operationId"] == "op-m2-503"
    assert res_m2["data"]["reason"] == "network_error"
    res_m2_done = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m2-503"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("m2"),
    )
    assert res_m2_done["success"] is True and res_m2_done["data"]["status"] == "verified"

    # Medium #3 + Low #1 + High #3:
    # - Spy on open_readonly_connection: called ONCE for 10 owned + 3 non-owned stamped objects
    # - Verify unknown root & unknown member in existing DB -> unverified_unknown_artifact (NOT copied_from_artifact)
    # - Verify known aid with different GUID -> copied_from_artifact
    orig_open_ro = gh2_ledger.open_readonly_connection
    open_ro_calls = 0

    def _spy_open_ro(*args: Any, **kwargs: Any) -> Any:
        nonlocal open_ro_calls
        open_ro_calls += 1
        return orig_open_ro(*args, **kwargs)

    monkeypatch.setattr(gh2_ledger, "open_readonly_connection", _spy_open_ro)

    multi_objs = [
        {
            "id": owned_guids[i],
            "objectType": "Brep",
            "layerPath": "Default",
            "provenanceV1Raw": json.dumps(
                {"v": 1, "exec": exec_id, "aid": owned_aids[i], "doc": doc_id, "ver": ver_id}
            ),
        }
        for i in range(multi_count)
    ] + [
        {
            "id": copied_guid,
            "objectType": "Brep",
            "layerPath": "Default",
            "provenanceV1Raw": json.dumps(
                {"v": 1, "exec": exec_id, "aid": owned_aids[0], "doc": doc_id, "ver": ver_id}
            ),
        },
        {
            "id": unknown_root_guid,
            "objectType": "Curve",
            "layerPath": "Default",
            "provenanceV1Raw": json.dumps(
                {"v": 1, "exec": exec_id, "aid": unknown_root_aid, "doc": doc_id, "ver": ver_id}
            ),
        },
    ]
    multi_members = [
        {
            "id": unknown_member_guid,
            "objectType": "Brep",
            "layerPath": "Default",
            "referencingRootIds": [owned_guids[0]],
            "provenanceV1Raw": json.dumps(
                {"v": 1, "exec": exec_id, "aid": unknown_member_aid, "doc": doc_id, "ver": ver_id}
            ),
        }
    ]
    res_batch = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m3-batch"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("batch", extra_objs=multi_objs, extra_members=multi_members),
        gh2_storage_root=gh2_root,
    )
    assert res_batch["success"] is True and res_batch["data"]["gh2BacklinkCount"] == multi_count
    assert open_ro_calls == 1
    by_guid = {item["rhinoObjectGuid"]: item for item in res_batch["data"]["graphRoots"]["copiedProvenanceReferences"]}
    assert by_guid[copied_guid]["ownershipState"] == "copied_from_artifact"
    assert by_guid[unknown_root_guid]["ownershipState"] == "unverified_unknown_artifact"
    assert by_guid[unknown_root_guid]["inDefinition"] is False
    assert by_guid[unknown_member_guid]["ownershipState"] == "unverified_unknown_artifact"
    assert by_guid[unknown_member_guid]["inDefinition"] is True

    # Medium #3 lock contention test: busy SQLite under tight deadline degrades cleanly to ledger_read_error
    def _busy_open_ro(*args: Any, **kwargs: Any) -> Any:
        raise sqlite3.OperationalError("database is locked")

    monkeypatch.setattr(gh2_ledger, "open_readonly_connection", _busy_open_ro)
    _els, _up, busy_summary, busy_targets = speckle_publish._harvest_provenance_from_prepare(
        {"objects": multi_objs[:2], "definitionMembers": []},
        gh2_storage_root=gh2_root,
        deadline=time.monotonic() + 0.5,
    )
    assert busy_targets == []
    assert busy_summary is not None
    assert all(
        item["ownershipState"] == "ledger_read_error" and "locked" in item["warning"]
        for item in busy_summary["copiedProvenanceReferences"]
    )
    monkeypatch.setattr(gh2_ledger, "open_readonly_connection", orig_open_ro)

    # High #3: Withdraw project access AFTER commit (with pending GH2 backlink & NO local tombstone)
    batch_path = storage.op_ledger_path("op-m3-batch")
    batch_ledger = json.loads(batch_path.read_text(encoding="utf-8"))
    batch_ledger["backlinkCompleted"] = False
    atomic_write_json(batch_path, batch_ledger, storage.speckle_root)

    cloud.withdraw_project = True
    # Remove any prior revocation file to prove no local tombstone exists beforehand
    for p in storage.revoked_dir.glob("*.json"):
        p.unlink()
    assert get_revocation(storage, project_id="proj-1") is None

    res_h3_mcp = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m3-batch"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("batch"),
        gh2_storage_root=gh2_root,
    )
    assert res_h3_mcp["success"] is False and res_h3_mcp["data"]["errorCode"] == "unauthorized"
    assert json.loads(batch_path.read_text(encoding="utf-8"))["backlinkCompleted"] is False

    # Clear newly recorded tombstone and verify CLI reconcile ALSO enforces project/version access check
    for p in storage.revoked_dir.glob("*.json"):
        p.unlink()
    rc_h3, out_h3 = await speckle_cli.run_cli_async(
        [
            "reconcile",
            "--server",
            "https://app.speckle.systems",
            "--project",
            "proj-1",
            "--model",
            "mod-1",
            "--operation-id",
            "op-m3-batch",
            "--no-backlink-gh2",
        ],
        data_root=data_root,
        client_factory=cloud.make_client,
    )
    assert rc_h3 == 1 and out_h3["success"] is False and out_h3["data"]["errorCode"] == "unauthorized"

    # Medium #4: Verify native TrustedSpeckleRoot checks ancestors before canonicalizing AND Python rejects junction spelling
    cpp_text = (
        Path(__file__).resolve().parents[3]
        / "src"
        / "RookNative"
        / "Handlers"
        / "ImportExportHandler.cpp"
    ).read_text(encoding="utf-8")
    trusted_idx = cpp_text.index("std::wstring TrustedSpeckleRoot()")
    trusted_body = cpp_text[trusted_idx : trusted_idx + 900]
    assert trusted_body.index("CheckAllPathAncestorsNoReparse(speckleDir)") < trusted_body.index("weakly_canonical")

    junc_root = tmp_path / "junc_data"
    junc_target = tmp_path / "real_speckle_target"
    junc_root.mkdir()
    junc_target.mkdir()
    mk = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(junc_root / "speckle"), str(junc_target)],
        capture_output=True,
        text=True,
        check=False,
    )
    if mk.returncode == 0:
        from rook.speckle.paths import SpecklePathError

        with pytest.raises(SpecklePathError):
            assert_contained_path(junc_root / "speckle" / "principals", junc_root / "speckle")


@pytest.mark.asyncio
async def test_pr658_final_review_bubbled_null_redacted_recheck_marker_and_async_backlink(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import threading
    import time
    import uuid
    from rook import runtime_paths
    from rook.gh2_graphroots import ledger as gh2_ledger
    from rook.speckle.principals import record_revocation

    data_root = tmp_path / "rook_data"
    gh2_root = tmp_path / "gh2_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    ap_parent = tmp_path / "AppDataFinal"
    _seed_accounts_db(ap_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(ap_parent / "Speckle"))

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()
    acc_obj = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )

    exec_id = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    ver_id = str(uuid.uuid4())
    aid_1 = str(uuid.uuid4())
    guid_1 = str(uuid.uuid4())
    _seed_gh2_db(
        gh2_root,
        exec_id=exec_id,
        doc_id=doc_id,
        ver_id=ver_id,
        artifacts=[(aid_1, guid_1)],
    )

    def _rhino_fn(tag: str) -> Any:
        async def _call(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "documentSerialNumber": 1,
                        "hostGenerationId": "gen-f",
                        "units": "meters",
                        "name": "Final.3dm",
                        "path": str(tmp_path / "Final.3dm"),
                    },
                }
            if endpoint == "/speckle/prepare-publish":
                if not data.get("dryRunDigestOnly"):
                    target_file = Path(data["stagingDir"]) / data["fileName"]
                    target_file.parent.mkdir(parents=True, exist_ok=True)
                    target_file.write_bytes(b"F-" + tag.encode("ascii"))
                    sha = hashlib.sha256(target_file.read_bytes()).hexdigest()
                    return {
                        "success": True,
                        "data": {
                            "hostGenerationId": "gen-f",
                            "documentSerialNumber": 1,
                            "filePath": str(target_file),
                            "fileSizeBytes": target_file.stat().st_size,
                            "fileSha256": sha,
                            "selectionStateDigest": f"digest-{tag}",
                            "docUnits": "meters",
                            "objects": [
                                {
                                    "id": guid_1,
                                    "objectType": "Brep",
                                    "layerPath": "Default",
                                    "provenanceV1Raw": json.dumps(
                                        {"v": 1, "exec": exec_id, "aid": aid_1, "doc": doc_id, "ver": ver_id}
                                    ),
                                }
                            ],
                            "definitionMembers": [],
                            "excludedObjects": [],
                        },
                    }
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-f",
                        "documentSerialNumber": 1,
                        "selectionStateDigest": f"digest-{tag}",
                    },
                }
            raise AssertionError(endpoint)

        return _call

    class _FinalCloud(_FakeCloudBackend):
        def __init__(self) -> None:
            super().__init__(user_id="uid-1")
            self.start_queries: list[str] = []
            self.bubble_null_on_start = False
            self.recheck_503 = False
            self.last_upload_name: str | None = None

        def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
            if "generateUploadUrl" in query:
                self.last_upload_name = variables["input"]["fileName"]
            if "startFileIngestion" in query:
                self.start_queries.append(query)
                if self.bubble_null_on_start:
                    # Run backend side effects (creating ingestion), then simulate GraphQL non-null bubbling to null
                    super().handle_graphql(query, variables)
                    if self.last_upload_name and self.ingestions:
                        last_ing = next(reversed(self.ingestions.values()))
                        last_ing["sourceData"] = {
                            "fileName": self.last_upload_name,
                            "fileSizeBytes": len(self.put_calls[-1]["content"]) if self.put_calls else 0,
                        }
                    return 200, {
                        "data": {"fileUploadMutations": {"startFileIngestion": None}},
                        "errors": [
                            {
                                "message": "Forbidden reading child field",
                                "path": ["fileUploadMutations", "startFileIngestion", "statusData"],
                                "extensions": {"code": "FORBIDDEN"},
                            }
                        ],
                    }
            if self.recheck_503 and (
                "version(id: $versionId)" in query or "acceptedIngestionFileTypes" in query
            ):
                return 503, {
                    "errors": [
                        {"message": "Transient 503", "extensions": {"code": "INTERNAL_SERVER_ERROR"}}
                    ]
                }
            return super().handle_graphql(query, variables)

    cloud = _FinalCloud()
    cl = cloud.make_client(acc_obj, storage)
    try:
        await authorize_staging_project(storage, cl, project_id="proj-1", prefix="rook/")
        await register_staging_model(storage, cl, project_id="proj-1", model_id="mod-1")
    finally:
        await cl.aclose()

    # 1. High #1: startFileIngestion requests ONLY `id`, AND nested non-null bubbling preserves ingestion_submitting
    cloud.bubble_null_on_start = True
    res_bubble = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-final-bubble"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("bubble"),
        gh2_storage_root=gh2_root,
    )
    assert res_bubble["success"] is False
    assert res_bubble["data"]["errorCode"] == "unauthorized"
    assert res_bubble["data"]["operationId"] == "op-final-bubble"
    assert "--operation-id op-final-bubble" in res_bubble["data"]["reconcileCommand"]
    assert len(cloud.start_queries) == 1
    assert "sourceData" not in cloud.start_queries[0]
    assert "statusData" not in cloud.start_queries[0]
    bubble_ledger = json.loads(storage.op_ledger_path("op-final-bubble").read_text(encoding="utf-8"))
    assert bubble_ledger["state"] == "ingestion_submitting"

    cloud.bubble_null_on_start = False
    res_bubble_rec = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-final-bubble"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("bubble"),
        gh2_storage_root=gh2_root,
    )
    assert res_bubble_rec["success"] is True and res_bubble_rec["data"]["status"] == "verified"
    assert cloud.start_ingestion_calls == 1

    # 2. Medium #1: Transient recheck failure omits cached metadata on BOTH committed replay and revocation recheck
    cloud.recheck_503 = True
    res_committed_503 = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-final-bubble"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("bubble"),
        gh2_storage_root=gh2_root,
    )
    assert res_committed_503["success"] is True
    d_c503 = res_committed_503["data"]
    assert d_c503["status"] == "pending_reconciliation"
    assert d_c503["authorizationState"] == "unverified_retryable"
    assert d_c503["operationId"] == "op-final-bubble"
    for secret_key in ("modelName", "versionId", "ingestionId", "fileId"):
        assert secret_key not in d_c503

    atomic_write_json(
        storage.op_ledger_path("op-final-rev503"),
        {
            "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": "op-final-rev503",
            "principalKey": storage.principal_key,
            "userId": "uid-1",
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "modelName": "rook/phase2b2a-qual",
            "versionId": "ver-new-1",
            "ingestionId": "ing-1",
            "fileId": "file-up-1",
            "state": "failed_terminal",
            "errorCode": "unauthorized",
            "error": "Prior denial",
            "cleanupPending": False,
        },
        storage.speckle_root,
    )
    record_revocation(storage, project_id="proj-1", reason="forbidden", status_code=403)
    rc_rev, out_rev = await speckle_cli.run_cli_async(
        [
            "reconcile",
            "--server",
            "https://app.speckle.systems",
            "--project",
            "proj-1",
            "--model",
            "mod-1",
            "--operation-id",
            "op-final-rev503",
        ],
        data_root=data_root,
        client_factory=cloud.make_client,
    )
    assert rc_rev == 0 and out_rev["success"] is True
    assert out_rev["data"]["status"] == "pending_reconciliation"
    assert out_rev["data"]["authorizationState"] == "unverified_retryable"
    for secret_key in ("modelName", "versionId", "ingestionId", "fileId"):
        assert secret_key not in out_rev["data"]
    cloud.recheck_503 = False
    for p in storage.revoked_dir.glob("*.json"):
        p.unlink()

    # 3. Medium #2: Committed replay refuses verified & backlink if remote rook-op:<op_id> marker was removed
    b_path = storage.op_ledger_path("op-final-bubble")
    b_ledger = json.loads(b_path.read_text(encoding="utf-8"))
    b_ledger["backlinkCompleted"] = False
    atomic_write_json(b_path, b_ledger, storage.speckle_root)
    vid = b_ledger["versionId"]
    cloud.versions[vid]["message"] = "Edited by operator"

    res_marker_missing = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-final-bubble"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("bubble"),
        gh2_storage_root=gh2_root,
    )
    assert res_marker_missing["success"] is False
    assert res_marker_missing["data"]["errorCode"] == "marker_missing_on_recorded_version"
    assert cloud.versions[vid]["message"] == "Edited by operator"
    assert json.loads(b_path.read_text(encoding="utf-8"))["backlinkCompleted"] is False

    # 4. Medium #3: _try_backlink_gh2_async skips when expired, respects deadline_monotonic, runs off event loop
    observed_threads: list[int] = []
    loop_tid = threading.get_ident()
    orig_append = gh2_ledger.append_external_artifact_refs

    def _spy_append(*args: Any, **kwargs: Any) -> dict[str, Any]:
        observed_threads.append(threading.get_ident())
        return orig_append(*args, **kwargs)

    monkeypatch.setattr(speckle_publish, "append_external_artifact_refs", _spy_append)
    expired_ledger = {
        "operationId": "op-final-async-bl",
        "projectId": "proj-1",
        "modelId": "mod-1",
        "versionId": vid,
        "backlinkCompleted": False,
        "gh2BacklinkTargets": [{"artifactId": aid_1, "rhinoObjectGuid": guid_1}],
        "warnings": [],
    }
    res_exp = await speckle_publish._try_backlink_gh2_async(
        storage=storage,
        ledger=expired_ledger,
        gh2_storage_root=gh2_root,
        deadline=time.monotonic() - 0.5,
    )
    assert res_exp is not None and res_exp["status"] == "deferred_deadline_exceeded"
    assert expired_ledger["backlinkCompleted"] is False
    assert observed_threads == []

    # Direct deadline_monotonic check inside append_external_artifact_refs
    res_direct_exp = orig_append(
        {aid_1: [{"system": "speckle", "canonicalOrigin": storage.canonical_origin, "projectId": "proj-1", "modelId": "mod-1", "versionId": vid, "applicationId": guid_1}]},
        storage_root=gh2_root,
        deadline_monotonic=time.monotonic() - 0.1,
    )
    assert res_direct_exp["status"] == "deadline_exceeded"

    # Active deadline executes off event loop in worker thread
    res_async_ok = await speckle_publish._try_backlink_gh2_async(
        storage=storage,
        ledger=expired_ledger,
        gh2_storage_root=gh2_root,
        deadline=time.monotonic() + 10.0,
    )
    assert res_async_ok is not None and res_async_ok["status"] == "committed"
    assert expired_ledger["backlinkCompleted"] is True
    assert len(observed_threads) == 1 and observed_threads[0] != loop_tid


@pytest.mark.asyncio
async def test_pr658_http403_graphql_recovery_and_unverified_state_redaction(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from rook import runtime_paths

    data_root = tmp_path / "rook_data"
    monkeypatch.setenv("ROOK_DATA_DIR", str(data_root))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install_root"))
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)

    ap_parent = tmp_path / "AppDataMed"
    _seed_accounts_db(ap_parent, user_id="uid-1", token="tok-1")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(ap_parent / "Speckle"))

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    storage.ensure_dirs()
    acc_obj = SpeckleAccount(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        email="uid-1@example.com",
        name="uid-1",
        is_default=True,
        source="Accounts.db",
        token="tok-1",
        principal_key=storage.principal_key,
    )

    def _rhino_fn(tag: str) -> Any:
        async def _call(endpoint: str, method: str = "GET", data: Any = None, **_kw: Any) -> dict[str, Any]:
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "documentSerialNumber": 1,
                        "hostGenerationId": "gen-m",
                        "units": "meters",
                        "name": "Med.3dm",
                        "path": str(tmp_path / "Med.3dm"),
                    },
                }
            if endpoint == "/speckle/prepare-publish":
                if not data.get("dryRunDigestOnly"):
                    target_file = Path(data["stagingDir"]) / data["fileName"]
                    target_file.parent.mkdir(parents=True, exist_ok=True)
                    target_file.write_bytes(b"M-" + tag.encode("ascii"))
                    sha = hashlib.sha256(target_file.read_bytes()).hexdigest()
                    return {
                        "success": True,
                        "data": {
                            "hostGenerationId": "gen-m",
                            "documentSerialNumber": 1,
                            "filePath": str(target_file),
                            "fileSizeBytes": target_file.stat().st_size,
                            "fileSha256": sha,
                            "selectionStateDigest": f"digest-{tag}",
                            "docUnits": "meters",
                            "objects": [{"id": "obj-1", "objectType": "Brep", "layerPath": "Default"}],
                            "definitionMembers": [],
                            "excludedObjects": [],
                        },
                    }
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-m",
                        "documentSerialNumber": 1,
                        "selectionStateDigest": f"digest-{tag}",
                    },
                }
            raise AssertionError(endpoint)

        return _call

    class _Http403And503Cloud(_FakeCloudBackend):
        def __init__(self) -> None:
            super().__init__(user_id="uid-1")
            self.start_mode: str | None = None
            self.last_upload_name: str | None = None
            self.force_503 = False

        def handle_graphql(self, query: str, variables: dict[str, Any]) -> tuple[int, dict[str, Any]]:
            if "generateUploadUrl" in query:
                self.last_upload_name = variables["input"]["fileName"]
            if "startFileIngestion" in query and self.start_mode:
                super().handle_graphql(query, variables)
                last_ing = next(reversed(self.ingestions.values()))
                if self.last_upload_name:
                    last_ing["sourceData"] = {
                        "fileName": self.last_upload_name,
                        "fileSizeBytes": len(self.put_calls[-1]["content"]) if self.put_calls else 0,
                    }
                if self.start_mode == "http403_child_path":
                    return 403, {
                        "data": {"fileUploadMutations": {"startFileIngestion": None}},
                        "errors": [
                            {
                                "message": "Forbidden child",
                                "path": ["fileUploadMutations", "startFileIngestion", "id"],
                            }
                        ],
                    }
                if self.start_mode == "http403_partial_id":
                    return 403, {
                        "data": {"fileUploadMutations": {"startFileIngestion": {"id": last_ing["id"]}}},
                        "errors": [{"message": "Forbidden nested", "extensions": {"code": "FORBIDDEN"}}],
                    }
            if self.force_503 and ("ingestion(id: $ingestionId)" in query or "version(id: $versionId)" in query):
                return 503, {"errors": [{"message": "Down", "extensions": {"code": "INTERNAL_SERVER_ERROR"}}]}
            return super().handle_graphql(query, variables)

    cloud = _Http403And503Cloud()
    cl = cloud.make_client(acc_obj, storage)
    try:
        await authorize_staging_project(storage, cl, project_id="proj-1", prefix="rook/")
        await register_staging_model(storage, cl, project_id="proj-1", model_id="mod-1")
    finally:
        await cl.aclose()

    # 1a. Medium #1: HTTP 403 with bubbled null + child error path preserves ingestion_submitting and recovers
    cloud.start_mode = "http403_child_path"
    res_403_path = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m403-path"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("403p"),
    )
    assert res_403_path["success"] is False
    assert res_403_path["data"]["errorCode"] == "unauthorized"
    assert res_403_path["data"]["operationId"] == "op-m403-path"
    assert json.loads(storage.op_ledger_path("op-m403-path").read_text(encoding="utf-8"))["state"] == "ingestion_submitting"

    cloud.start_mode = None
    res_403_path_rec = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m403-path"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("403p"),
    )
    assert res_403_path_rec["success"] is True and res_403_path_rec["data"]["status"] == "verified"
    assert cloud.start_ingestion_calls == 1

    # 1b. Medium #1: HTTP 403 returning startFileIngestion.id preserves ingestion_started with ingestionId
    cloud.start_mode = "http403_partial_id"
    res_403_id = await handle_speckle_publish(
        {"project_id": "proj-1", "model_id": "mod-1", "operation_id": "op-m403-id"},
        data_root=data_root,
        client_factory=cloud.make_client,
        call_rhino_fn=_rhino_fn("403i"),
    )
    assert res_403_id["success"] is False and res_403_id["data"]["errorCode"] == "unauthorized"
    l403_id = json.loads(storage.op_ledger_path("op-m403-id").read_text(encoding="utf-8"))
    assert l403_id["state"] == "ingestion_started" and l403_id["ingestionId"] == "ing-2"

    # 2. Medium #2: NO local tombstone + HTTP 503 on ingestion_started / version_committed replay redacts cached metadata
    cloud.start_mode = None
    for p in storage.revoked_dir.glob("*.json"):
        p.unlink()
    assert get_revocation(storage, project_id="proj-1") is None

    med_fp = speckle_publish.compute_intent_fingerprint(
        principal_key=storage.principal_key,
        canonical_origin=storage.canonical_origin,
        project_id="proj-1",
        model_id="mod-1",
        source="rhino",
        ids=None,
        exclude_references=True,
        message=None,
        expected_head_version_id=None,
    )
    for st_name, op_name, extra_fields in [
        ("ingestion_started", "op-unver-ing-503", {"ingestionId": "ing-2", "fileId": "file-up-1"}),
        ("version_committed", "op-unver-vc-503", {"ingestionId": "ing-2", "fileId": "file-up-1", "versionId": "ver-new-1"}),
    ]:
        atomic_write_json(
            storage.op_ledger_path(op_name),
            {
                "schemaVersion": speckle_publish.PUBLISH_LEDGER_SCHEMA_VERSION,
                "operationId": op_name,
                "principalKey": storage.principal_key,
                "userId": "uid-1",
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "proj-1",
                "modelId": "mod-1",
                "modelName": "rook/phase2b2a-qual",
                "intentFingerprint": med_fp,
                "uploadFileName": f"rook-op_{op_name}.3dm",
                "reservedBaseMessage": "Med",
                "reservedMessage": f"Med\n\nrook-op:{op_name}",
                "cleanupPending": False,
                "state": st_name,
                **extra_fields,
            },
            storage.speckle_root,
        )

    cloud.force_503 = True
    for op_name in ("op-unver-ing-503", "op-unver-vc-503"):
        r_mcp = await handle_speckle_publish(
            {"project_id": "proj-1", "model_id": "mod-1", "operation_id": op_name},
            data_root=data_root,
            client_factory=cloud.make_client,
            call_rhino_fn=_rhino_fn("503"),
        )
        assert r_mcp["success"] is True
        assert r_mcp["data"]["status"] == "pending_reconciliation"
        assert r_mcp["data"]["authorizationState"] == "unverified_retryable"
        for secret_key in ("modelName", "fileId", "ingestionId", "versionId"):
            assert secret_key not in r_mcp["data"]

        rc_cli, out_cli = await speckle_cli.run_cli_async(
            [
                "reconcile",
                "--server",
                "https://app.speckle.systems",
                "--project",
                "proj-1",
                "--model",
                "mod-1",
                "--operation-id",
                op_name,
            ],
            data_root=data_root,
            client_factory=cloud.make_client,
        )
        assert rc_cli == 0 and out_cli["success"] is True
        assert out_cli["data"]["status"] == "pending_reconciliation"
        assert out_cli["data"]["authorizationState"] == "unverified_retryable"
        for secret_key in ("modelName", "fileId", "ingestionId", "versionId"):
            assert secret_key not in out_cli["data"]


def test_harvest_provenance_from_prepare_preserves_ownership_for_verified_preserved_artifacts(
    monkeypatch,
    tmp_path: Path,
) -> None:
    import uuid
    from rook.gh2_graphroots import models as gh2_models

    gh2_root = tmp_path / "gh2_data"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(gh2_root))

    e1 = str(uuid.uuid4())
    e2 = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    v1 = str(uuid.uuid4())
    v2 = str(uuid.uuid4())
    guid = str(uuid.uuid4())
    aid = gh2_models.compute_artifact_id(e1, guid)

    # E1 creates artifact; E2 preserves it unchanged (verified_by_execution_id = E2) while stamp keeps E1/v1
    gh2_ledger.record_execution_receipt(
        {
            "executionId": e1,
            "operationId": "op-1",
            "gh2DocIdentity": doc_id,
            "versionId": v1,
            "versionBasis": "canonical_live_graph",
            "extractionSource": "live_rhino9",
            "rhinoDocSerial": 1,
            "bakeKey": "k1",
            "updateMode": "replace",
            "stampProvenance": True,
            "bakedCount": 1,
            "targetParamIds": [param_id],
            "createdUtc": "2026-12-10T01:00:00Z",
            "bakedArtifacts": [
                {
                    "artifactId": aid,
                    "rhinoObjectGuid": guid,
                    "sourceObjectId": str(uuid.uuid4()),
                    "sourceParamId": param_id,
                    "bakeKey": "k1",
                    "stampedUserString": True,
                }
            ],
        },
        storage_root=gh2_root,
    )
    gh2_ledger.record_execution_receipt(
        {
            "executionId": e2,
            "operationId": "op-2",
            "gh2DocIdentity": doc_id,
            "versionId": v2,
            "versionBasis": "canonical_live_graph",
            "extractionSource": "live_rhino9",
            "rhinoDocSerial": 1,
            "bakeKey": "k1",
            "updateMode": "replace",
            "stampProvenance": True,
            "bakedCount": 0,
            "unchangedCount": 1,
            "targetParamIds": [param_id],
            "preservedArtifactIds": [aid],
            "createdUtc": "2026-12-10T02:00:00Z",
            "bakedArtifacts": [],
        },
        storage_root=gh2_root,
    )

    stamp_raw = json.dumps({"v": 1, "doc": doc_id, "ver": v1, "exec": e1, "aid": aid, "bk": "k1"})
    _els, _up, summary, owned_targets = speckle_publish._harvest_provenance_from_prepare(
        {
            "objects": [
                {
                    "id": guid,
                    "objectType": "Brep",
                    "layerPath": "Canopy",
                    "provenanceV1Raw": stamp_raw,
                }
            ],
            "definitionMembers": [],
        },
        gh2_storage_root=gh2_root,
    )
    assert len(owned_targets) == 1
    assert owned_targets[0]["artifactId"] == aid
    assert owned_targets[0]["executionId"] == e1
    assert owned_targets[0]["verifiedByExecutionId"] == e2
    assert summary is not None and summary["copiedProvenanceReferences"] == []


def test_harvest_provenance_keeps_gh2_ownership_on_rhino_guid_and_maps_speckle_app_id(
    monkeypatch,
    tmp_path: Path,
) -> None:
    import uuid
    from rook.gh2_graphroots import models as gh2_models

    gh2_root = tmp_path / "gh2_data_remap"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(gh2_root))

    e1 = str(uuid.uuid4())
    doc_id = str(uuid.uuid4())
    v1 = str(uuid.uuid4())
    param_id = str(uuid.uuid4())
    live_rhino_guid = str(uuid.uuid4())
    canonical_app_id = str(uuid.uuid4())
    aid = gh2_models.compute_artifact_id(e1, live_rhino_guid)

    gh2_ledger.record_execution_receipt(
        {
            "executionId": e1,
            "operationId": "op-remap",
            "gh2DocIdentity": doc_id,
            "versionId": v1,
            "versionBasis": "canonical_live_graph",
            "extractionSource": "live_rhino9",
            "rhinoDocSerial": 1,
            "bakeKey": "k1",
            "updateMode": "replace",
            "stampProvenance": True,
            "bakedCount": 1,
            "targetParamIds": [param_id],
            "createdUtc": "2026-12-10T01:00:00Z",
            "bakedArtifacts": [
                {
                    "artifactId": aid,
                    "rhinoObjectGuid": live_rhino_guid,
                    "sourceObjectId": str(uuid.uuid4()),
                    "sourceParamId": param_id,
                    "bakeKey": "k1",
                    "stampedUserString": True,
                }
            ],
        },
        storage_root=gh2_root,
    )

    stamp_raw = json.dumps({"v": 1, "doc": doc_id, "ver": v1, "exec": e1, "aid": aid, "bk": "k1"})
    els, _up, _summary, owned_targets = speckle_publish._harvest_provenance_from_prepare(
        {
            "objects": [
                {
                    "id": live_rhino_guid,
                    "speckleApplicationId": canonical_app_id,
                    "objectType": "Brep",
                    "layerPath": "Canopy",
                    "provenanceV1Raw": stamp_raw,
                }
            ],
            "definitionMembers": [],
        },
        gh2_storage_root=gh2_root,
    )
    assert els[0]["rhinoObjectGuid"] == live_rhino_guid
    assert els[0]["speckleApplicationId"] == canonical_app_id
    assert len(owned_targets) == 1
    assert owned_targets[0]["rhinoObjectGuid"] == live_rhino_guid
    assert owned_targets[0]["speckleApplicationId"] == canonical_app_id

    ext_refs = speckle_publish._build_external_refs_by_aid(
        storage=PrincipalStorage.for_principal(
            canonical_origin="https://app.speckle.systems",
            user_id="uid-1",
            data_root=tmp_path,
        ),
        project_id="p1",
        model_id="m1",
        version_id="ver-1",
        operation_id="op-1",
        targets=owned_targets,
    )
    assert ext_refs[aid][0]["applicationId"] == canonical_app_id

