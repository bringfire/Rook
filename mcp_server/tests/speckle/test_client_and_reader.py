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
        "v1.envelope.node_kinds.parquet": _parquet_bytes(
            "CREATE TABLE t (kind INTEGER, name VARCHAR); "
            "INSERT INTO t VALUES (1, 'Model')"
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
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-1", "projects": {"items": [{"id": "p1", "name": "Tower"}]}}}})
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


@pytest.mark.asyncio
async def test_token_wide_auth_sanitization_httpcore_logs_and_recovery(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.DEBUG)
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )
    bundle_files = _minimal_bundle_files()
    model_pages = 0

    def api_handler(request: httpx.Request) -> httpx.Response:
        nonlocal model_pages
        if request.url.path == "/api/v2/projects/p404/models/m1/versions/v1/artifacts":
            return httpx.Response(404)
        if request.url.path == "/api/v2/projects/p1/models/m1/versions/v1/artifacts":
            return httpx.Response(
                200,
                json={"files": [{"name": n, "url": f"https://cdn.example.test/{n}?X-Amz-Signature=s1"} for n in bundle_files]},
            )
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        v = body["variables"]
        if "models(" in q:
            if v.get("projectId") == "p_unauth":
                return httpx.Response(
                    200,
                    json={"errors": [{"message": "Secret internal bearer_xyz_leak detail", "extensions": {"code": "UNAUTHORIZED_ACCESS_ERROR"}}]},
                )
            model_pages += 1
            if model_pages == 1:
                return httpx.Response(
                    200,
                    json={
                        "data": {
                            "project": {
                                "id": "p1",
                                "models": {
                                    "cursor": "cur-2",
                                    "items": [{"id": "m0", "name": "sub/rook/match"}],
                                },
                            }
                        }
                    },
                )
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "id": "p1",
                            "models": {
                                "cursor": None,
                                "items": [{"id": "m1", "name": "rook/exact"}],
                            },
                        }
                    }
                },
            )
        return httpx.Response(404)

    class _ChunkedNoLenStream(httpx.AsyncByteStream):
        async def __aiter__(self):
            yield b"X" * 600
            yield b"Y" * 600

    def artifact_handler(request: httpx.Request) -> httpx.Response:
        fname = request.url.path.lstrip("/")
        if fname == "streamed.parquet":
            return httpx.Response(200, stream=_ChunkedNoLenStream())
        return httpx.Response(200, content=bundle_files[fname])

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-secret-bearer",
        storage=storage,
        max_artifact_bytes=1000,
        api_transport=httpx.MockTransport(api_handler),
        artifact_transport=httpx.MockTransport(artifact_handler),
    )
    try:
        # 1. httpcore debug logs redact relative Location query + authorization header tuples
        httpcore_logger = logging.getLogger("httpcore.http11")
        httpcore_logger.debug(
            "receive_response_headers.complete return_value=(%d, %r, %r)",
            302,
            b"Found",
            [(b"location", b"/redirect.parquet?X-Amz-Signature=relSig777"), (b"authorization", b"Bearer secretTok999")],
        )
        assert "relSig777" not in caplog.text
        assert "secretTok999" not in caplog.text

        # 2. Paginated list_models(prefix) traverses past substring page 1 to prefix match on page 2
        mods = await client.list_models(project_id="p1", prefix="rook/")
        assert [m["id"] for m in mods] == ["m1"]
        assert model_pages == 2

        # 3. Artifact 404 classifies as bundle_not_found rather than unauthorized
        with pytest.raises(SpeckleClientError) as exc_404:
            await client.list_version_artifacts(project_id="p404", model_id="m1", version_id="v1")
        assert exc_404.value.code == "bundle_not_found"

        # 4. Chunked download without Content-Length aborts cleanly mid-stream
        bdir = storage.bundle_cache_dir("p_stream", "m1", "v1")
        with pytest.raises(SpeckleClientError) as exc_stream:
            await client.download_artifact(
                presigned_url="https://cdn.example.test/streamed.parquet?sig=hiddenSig",
                dest_path=bdir / "streamed.parquet",
                cache_root=bdir,
            )
        assert exc_stream.value.code == "download_limit_exceeded"
        assert "hiddenSig" not in exc_stream.value.message

        # 5. Cache shard corruption triggers automatic redownload via ensure_bundle_cached
        manifest = await ensure_bundle_cached(
            client,
            storage,
            project_id="p1",
            model_id="m1",
            version_id="v1",
            version_meta={"referencedObject": "bundle.p1.m1.v1"},
        )
        assert manifest["bundleSchemaVersion"] == "1.5.0"
        Path(manifest["shards"][0]["path"]).write_bytes(b"corrupt")
        redownloaded = await ensure_bundle_cached(
            client,
            storage,
            project_id="p1",
            model_id="m1",
            version_id="v1",
            version_meta={"referencedObject": "bundle.p1.m1.v1"},
        )
        assert redownloaded["shards"][0]["bytes"] > 10

        # 6. Token-wide UNAUTHORIZED_ACCESS_ERROR writes principal tombstone blocking OTHER projects & omits raw msg
        with pytest.raises(SpeckleClientError) as exc_unauth:
            await client.list_models(project_id="p_unauth")
        assert exc_unauth.value.status_code == 401
        assert "bearer_xyz_leak" not in exc_unauth.value.message
        tomb = get_revocation(storage, project_id="p1")
        assert tomb is not None
        assert "bearer_xyz_leak" not in json.dumps(tomb)
        with pytest.raises(SpeckleClientError) as exc_blocked:
            load_cached_bundle_manifest(storage, project_id="p1", model_id="m1", version_id="v1")
        assert exc_blocked.value.code == "unauthorized"
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_unsupported_meta_schema_version_rejected(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-v2",
        data_root=tmp_path,
    )
    bundle_files = _minimal_bundle_files()
    bundle_files["v1.envelope.meta.parquet"] = _parquet_bytes(
        "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR); "
        "INSERT INTO t VALUES ('2.0.0', 'future')"
    )

    def api_handler(request: httpx.Request) -> httpx.Response:
        if request.url.path.endswith("/artifacts"):
            return httpx.Response(
                200,
                json={"files": [{"name": n, "url": f"https://cdn.example.test/{n}"} for n in bundle_files]},
            )
        return httpx.Response(404)

    def artifact_handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, content=bundle_files[request.url.path.lstrip("/")])

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(api_handler),
        artifact_transport=httpx.MockTransport(artifact_handler),
    )
    try:
        with pytest.raises(SpeckleClientError) as exc:
            await ensure_bundle_cached(
                client,
                storage,
                project_id="p1",
                model_id="m1",
                version_id="v1",
                version_meta={"referencedObject": "bundle.p1.m1.v1"},
            )
        assert exc.value.code == "unsupported_format"
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_identity_checked_before_clearing_tombstone_httpcore_trace_and_bad_meta_semver(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    import httpcore._trace

    caplog.set_level(logging.DEBUG)
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-bound",
        data_root=tmp_path,
    )
    active_uid = "uid-wrong"

    def api_handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content.decode("utf-8"))
        q = body["query"]
        if "projects(" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": active_uid, "projects": {"items": []}}}})
        if "activeUser" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": active_uid, "email": "x@y", "name": "X"}}})
        return httpx.Response(404)

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(api_handler),
    )
    try:
        from rook.speckle.principals import record_revocation

        record_revocation(storage, project_id=None, reason="principal_identity_mismatch", status_code=401)
        # Wrong OR blank token user in list_projects() / get_active_user() MUST fail 401 & write principal tombstone!
        with pytest.raises(SpeckleClientError) as exc_wrong:
            await client.list_projects()
        assert exc_wrong.value.status_code == 401
        assert get_revocation(storage) is not None

        for blank_uid in ("", "   "):
            active_uid = blank_uid
            with pytest.raises(SpeckleClientError) as exc_blank_proj:
                await client.list_projects()
            assert exc_blank_proj.value.status_code == 401
            assert get_revocation(storage) is not None

            with pytest.raises(SpeckleClientError) as exc_blank_user:
                await client.get_active_user()
            assert exc_blank_user.value.status_code == 401
            assert get_revocation(storage) is not None

        # Only matching activeUser.id clears the principal tombstone
        active_uid = "uid-bound"
        await client.list_projects()
        assert get_revocation(storage) is None

        # Deferred `%s` header logging must format cleanly (no TypeError) AND redact secret value
        httpcore_logger = logging.getLogger("httpcore.http11")
        httpcore_logger.debug("Cookie: %s", "sid=deferredCookie999")
        httpcore_logger.debug("Set-Cookie: %s", "session=deferredSetCookie888; HttpOnly")
        assert "deferredCookie999" not in caplog.text
        assert "deferredSetCookie888" not in caplog.text
        assert "Cookie: <redacted>" in caplog.text
        assert "Set-Cookie: <redacted>" in caplog.text

        # Real httpcore Trace preformats headers into record.msg at DEBUG
        trace = httpcore._trace.Trace("http11", logging.getLogger("httpcore.http11"))
        with pytest.MonkeyPatch.context() as mp:
            mp.setattr(trace, "should_trace", True)
            trace.return_value = (
                200,
                b"OK",
                [(b"set-cookie", b"session=secretCookie456; HttpOnly"), (b"location", b"/dl.parquet?X-Amz-Signature=relSig888")],
            )
            trace.__exit__(None, None, None)
        assert "secretCookie456" not in caplog.text
        assert "relSig888" not in caplog.text

        # Non-numeric meta.schema_version strings ('1.', '1.invalid') must fail with unsupported_format
        from rook.speckle.reader import _verify_bundle_meta_schema_version

        for bad_ver in ("1.", "1.invalid"):
            bdir = storage.bundle_cache_dir("p-bad", "m1", bad_ver)
            bdir.mkdir(parents=True, exist_ok=True)
            meta_p = bdir / "v1.envelope.meta.parquet"
            meta_p.write_bytes(
                _parquet_bytes(
                    f"CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR); INSERT INTO t VALUES ('{bad_ver}', 't')"
                )
            )
            with pytest.raises(SpeckleClientError) as exc_ver:
                _verify_bundle_meta_schema_version(meta_p, bdir)
            assert exc_ver.value.code == "unsupported_format"
    finally:
        await client.aclose()
