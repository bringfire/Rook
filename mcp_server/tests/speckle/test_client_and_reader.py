"""Tests for isolated API vs presigned artifact HTTP clients and per-version reader dispatch."""

from __future__ import annotations

import hashlib
from pathlib import Path

import httpx
import pytest

from rook.speckle.client import SpeckleClient, SpeckleClientError
from rook.speckle.principals import PrincipalStorage, get_revocation
from rook.speckle.reader import classify_version_format, ensure_bundle_cached


def test_classify_version_format() -> None:
    assert (
        classify_version_format({"schemaVersion": 3, "referencedObject": "bundle.p1.m1.v1"})
        == "parquet_v4"
    )
    assert (
        classify_version_format({"schemaVersion": None, "referencedObject": "abc123root"})
        == "graphql_legacy"
    )
    assert classify_version_format({"schemaVersion": 3, "referencedObject": "legacyroot"}) == "unsupported"
    assert classify_version_format({"schemaVersion": None, "referencedObject": ""}) == "unsupported"


@pytest.mark.asyncio
async def test_client_header_isolation_and_presigned_url_refresh(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )
    shard_bytes = b"PAR1-fake-parquet-payload"
    shard_sha = hashlib.sha256(shard_bytes).hexdigest()

    api_seen_headers: list[dict[str, str]] = []
    artifact_seen_headers: list[dict[str, str]] = []
    list_calls = 0

    def api_handler(request: httpx.Request) -> httpx.Response:
        nonlocal list_calls
        api_seen_headers.append(dict(request.headers))
        if request.url.path.endswith("/artifacts"):
            list_calls += 1
            sig = "fresh" if list_calls > 1 else "expired"
            return httpx.Response(
                200,
                json={
                    "items": [
                        {
                            "id": "art-1",
                            "name": "objects.parquet",
                            "format": "parquet",
                            "sha256": shard_sha,
                            "downloadUrl": f"https://s3.example-bucket.test/objects.parquet?sig={sig}",
                        }
                    ]
                },
            )
        return httpx.Response(404)

    def artifact_handler(request: httpx.Request) -> httpx.Response:
        artifact_seen_headers.append(dict(request.headers))
        if "sig=expired" in str(request.url):
            return httpx.Response(403)
        return httpx.Response(200, content=shard_bytes)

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
            version_meta={"schemaVersion": 3, "referencedObject": "bundle.proj-1.mod-1.ver-1"},
        )
    finally:
        await client.aclose()

    assert list_calls == 2
    assert len(manifest["shards"]) == 1
    assert any(h.get("authorization") == "Bearer super-secret-bearer" for h in api_seen_headers)
    # CRITICAL: artifact_client must NEVER send Authorization header
    for headers in artifact_seen_headers:
        assert "authorization" not in {k.lower() for k in headers}
    # CRITICAL: manifest on disk must never store presigned URLs
    manifest_text = (
        storage.bundle_cache_dir("proj-1", "mod-1", "ver-1") / "manifest.json"
    ).read_text(encoding="utf-8")
    assert "sig=" not in manifest_text
    assert "super-secret-bearer" not in manifest_text


@pytest.mark.asyncio
async def test_api_redirect_refused_and_403_records_revocation_tombstone(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
        data_root=tmp_path,
    )

    def redirect_handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(302, headers={"Location": "https://evil.example/steal"})

    client_redir = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(redirect_handler),
    )
    try:
        with pytest.raises(SpeckleClientError) as exc1:
            await client_redir.list_projects()
        assert exc1.value.code == "invalid_origin"
    finally:
        await client_redir.aclose()

    # 403 on project artifacts must record cross-process revocation tombstone (no GraphQL fallback!)
    def forbidden_handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(403)

    client_403 = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        storage=storage,
        api_transport=httpx.MockTransport(forbidden_handler),
    )
    try:
        with pytest.raises(SpeckleClientError) as exc2:
            await ensure_bundle_cached(
                client_403,
                storage,
                project_id="proj-secret",
                model_id="mod-1",
                version_id="ver-1",
                version_meta={"schemaVersion": 3, "referencedObject": "bundle.proj-secret.mod-1.ver-1"},
            )
        assert exc2.value.code == "unauthorized"
    finally:
        await client_403.aclose()

    tomb = get_revocation(storage, project_id="proj-secret")
    assert tomb is not None
    assert tomb["statusCode"] == 403
