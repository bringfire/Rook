"""Tests for GraphQL schema compliance, real bundle downloads, log redaction, and cache integrity."""

from __future__ import annotations

import hashlib
import json
import logging
from pathlib import Path

import duckdb
import httpx
import pytest

from rook.speckle.client import SpeckleClient, SpeckleClientError
from rook.speckle.principals import PrincipalStorage, get_revocation
from rook.speckle.reader import (
    classify_bundle_file,
    classify_version_format,
    ensure_bundle_cached,
    load_cached_bundle_manifest,
)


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


def _minimal_bundle_files() -> dict[str, bytes]:
    return {
        "v1.eav.objects.parquet": _parquet_bytes(
            "CREATE TABLE t (object_index INTEGER, application_id VARCHAR); INSERT INTO t VALUES (0, 'app-1')"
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
        "v1.envelope.meta.parquet": _parquet_bytes(
            "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR); "
            "INSERT INTO t VALUES ('1.5.0', 'test')"
        ),
    }


def test_classify_version_format_and_bundle_files() -> None:
    assert (
        classify_version_format(
            {"referencedObject": "bundle.p1.m1.v1"},
            project_id="p1",
            model_id="m1",
            version_id="v1",
        )
        == "parquet_v4"
    )
    assert (
        classify_version_format(
            {"referencedObject": "bundle.other.m1.v1"},
            project_id="p1",
            model_id="m1",
            version_id="v1",
        )
        == "unsupported"
    )
    assert classify_version_format({"referencedObject": "bundle.onlytwo"}) == "unsupported"
    assert classify_version_format({"referencedObject": "abc123root"}) == "graphql_legacy"
    assert classify_version_format({"referencedObject": ""}) == "unsupported"

    assert classify_bundle_file("v1.eav.objects.parquet") == "objects"
    assert classify_bundle_file("v1.envelope.nodes.parquet") == "nodes"
    assert classify_bundle_file("v1.viewer.mesh.parquet") is None
    assert classify_bundle_file("v1.geometries.0.parquet", include_geometry=False) is None
    assert classify_bundle_file("v1.geometries.0.parquet", include_geometry=True) == "geometries"


@pytest.mark.asyncio
async def test_graphql_schema_documents_and_coded_auth_recovery(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )
    seen_queries: list[tuple[str, dict]] = []
    deny_project = True

    def api_handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        v = body["variables"]
        seen_queries.append((q, v))
        assert "schemaVersion" not in q
        if "projects(" in q:
            assert "UserProjectsFilter" in q
            assert "query:" not in q
            return httpx.Response(200, json={"data": {"activeUser": {"projects": {"items": [{"id": "p1", "name": "Tower"}]}}}})
        if "models(" in q:
            if deny_project:
                return httpx.Response(
                    200,
                    json={
                        "errors": [
                            {"message": "Denied", "extensions": {"code": "FORBIDDEN"}}
                        ]
                    },
                )
            return httpx.Response(200, json={"data": {"project": {"id": "p1", "models": {"items": []}}}})
        return httpx.Response(404)

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(api_handler),
    )
    try:
        projs = await client.list_projects(query="Tower")
        assert len(projs) == 1
        assert seen_queries[-1][1]["filter"] == {"search": "Tower"}

        with pytest.raises(SpeckleClientError) as exc:
            await client.list_models(project_id="p1")
        assert exc.value.code == "unauthorized"
        assert get_revocation(storage, project_id="p1") is not None

        # Once access is restored on server, online call succeeds and clears tombstone
        deny_project = False
        mods = await client.list_models(project_id="p1")
        assert mods == []
        assert get_revocation(storage, project_id="p1") is None
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_bundle_download_redacts_logs_refreshes_by_name_and_verifies_cache(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.INFO)
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )
    bundle_files = _minimal_bundle_files()
    api_paths: list[str] = []
    artifact_headers: list[dict[str, str]] = []
    list_calls = 0

    def api_handler(request: httpx.Request) -> httpx.Response:
        nonlocal list_calls
        api_paths.append(request.url.path)
        if request.url.path == "/api/v2/projects/proj-1/models/mod-1/versions/ver-1/artifacts":
            list_calls += 1
            names = list(bundle_files.keys())
            if list_calls > 1:
                names = list(reversed(names))  # Reorder on refresh to prove name-keyed lookup!
            sig = "freshSig999" if list_calls > 1 else "expiredSig111"
            return httpx.Response(
                200,
                json={
                    "files": [
                        {
                            "name": n,
                            "url": f"https://s3.example-bucket.test/{n}?X-Amz-Signature={sig}",
                        }
                        for n in names
                    ]
                },
            )
        return httpx.Response(404)

    def artifact_handler(request: httpx.Request) -> httpx.Response:
        artifact_headers.append(dict(request.headers))
        if "X-Amz-Signature=expiredSig111" in str(request.url):
            return httpx.Response(403)
        fname = request.url.path.lstrip("/")
        return httpx.Response(200, content=bundle_files[fname])

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="super-secret-bearer",
        storage=storage,
        api_transport=httpx.MockTransport(api_handler),
        artifact_transport=httpx.MockTransport(artifact_handler),
    )
    try:
        manifest = await ensure_bundle_cached(
            client,
            storage,
            project_id="proj-1",
            model_id="mod-1",
            version_id="ver-1",
            version_meta={"referencedObject": "bundle.proj-1.mod-1.ver-1"},
        )
    finally:
        await client.aclose()

    assert list_calls == 2
    assert "/api/v2/projects/proj-1/models/mod-1/versions/ver-1/artifacts" in api_paths
    assert len(manifest["shards"]) == len(bundle_files)

    # Zero presigned signature leakage in INFO logs & zero bearer on artifact requests
    assert "expiredSig111" not in caplog.text
    assert "freshSig999" not in caplog.text
    for h in artifact_headers:
        assert "authorization" not in {k.lower() for k in h}

    # Corrupted cached shard must fail SHA-256 verification
    shard0 = Path(manifest["shards"][0]["path"])
    shard0.write_bytes(b"tampered")
    with pytest.raises(SpeckleClientError) as exc_corrupt:
        load_cached_bundle_manifest(
            storage, project_id="proj-1", model_id="mod-1", version_id="ver-1"
        )
    assert exc_corrupt.value.code == "incomplete_bundle"


@pytest.mark.asyncio
async def test_streaming_download_aborts_when_exceeding_byte_limit(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )
    bundle_dir = storage.bundle_cache_dir("p1", "m1", "v1")

    def oversized_handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(200, content=b"A" * 2048)

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        max_artifact_bytes=1024,
        artifact_transport=httpx.MockTransport(oversized_handler),
    )
    try:
        with pytest.raises(SpeckleClientError) as exc:
            await client.download_artifact(
                presigned_url="https://cdn.example.test/big.parquet?sig=secretSig",
                dest_path=bundle_dir / "big.parquet",
                cache_root=bundle_dir,
            )
        assert exc.value.code == "download_limit_exceeded"
        assert "secretSig" not in exc.value.message
        assert not (bundle_dir / "big.parquet").exists()
    finally:
        await client.aclose()
