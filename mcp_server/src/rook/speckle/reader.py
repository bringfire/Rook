"""Per-version Speckle payload classification and bundle artifact caching."""

from __future__ import annotations

from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Literal, Mapping

from .client import SpeckleClient, SpeckleClientError
from .paths import (
    SpecklePathError,
    assert_contained_regular_file,
    atomic_write_json,
    ensure_contained_dir,
    opaque_key,
    read_json_file,
)
from .principals import PrincipalStorage, get_revocation

VersionFormat = Literal["parquet_v4", "graphql_legacy", "unsupported"]


def classify_version_format(version_meta: Mapping[str, Any]) -> VersionFormat:
    """Determine version reader format strictly from authenticated version metadata."""
    ref = str(version_meta.get("referencedObject") or "").strip()
    schema_raw = version_meta.get("schemaVersion")
    try:
        schema_ver = int(schema_raw) if schema_raw is not None else None
    except (TypeError, ValueError):
        schema_ver = None

    if schema_ver is not None and schema_ver >= 3 and ref.startswith("bundle."):
        return "parquet_v4"
    if ref and not ref.startswith("bundle.") and (schema_ver is None or schema_ver < 3):
        return "graphql_legacy"
    return "unsupported"


def _logical_dataset_name(artifact_name: str) -> str:
    low = artifact_name.lower()
    if "relation" in low or "envelope" in low:
        return "relations"
    if "propert" in low or "eav" in low:
        return "properties"
    if "bound" in low or "bbox" in low:
        return "geometry_bounds"
    if "geometr" in low:
        return "geometries"
    if "object" in low:
        return "objects"
    return Path(artifact_name).stem.lower()


def _safe_shard_filename(artifact_name: str, artifact_id: str) -> str:
    base = Path(artifact_name).name or "shard.parquet"
    stem = "".join(ch if ch.isalnum() or ch in "._-" else "_" for ch in base)
    if not stem.lower().endswith(".parquet"):
        stem = f"{stem}.parquet"
    return f"{opaque_key(artifact_id or stem)[:12]}_{stem}"


def load_cached_bundle_manifest(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    version_id: str,
) -> dict[str, Any] | None:
    """Load an already-cached bundle manifest if valid and unrevoked."""
    if get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )
    bundle_dir = storage.bundle_cache_dir(project_id, model_id, version_id)
    manifest_path = bundle_dir / "manifest.json"
    if not manifest_path.exists():
        return None
    try:
        manifest = read_json_file(manifest_path, storage.cache_dir)
    except (SpecklePathError, OSError, ValueError) as exc:
        raise SpeckleClientError("incomplete_bundle", f"Cached bundle manifest unreadable: {exc}") from exc

    shards = manifest.get("shards")
    if not isinstance(shards, list) or not shards:
        return None
    for shard in shards:
        if not isinstance(shard, Mapping) or not shard.get("path"):
            return None
        try:
            assert_contained_regular_file(Path(str(shard["path"])), storage.cache_dir)
        except SpecklePathError:
            return None
    return manifest


async def ensure_bundle_cached(
    client: SpeckleClient,
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    version_id: str,
    version_meta: Mapping[str, Any] | None = None,
    force_refresh: bool = False,
) -> dict[str, Any]:
    """Ensure a `parquet_v4` version's Parquet shards are cached under the principal partition."""
    if get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )

    meta = dict(version_meta) if version_meta is not None else await client.get_version(
        project_id=project_id, version_id=version_id
    )
    fmt = classify_version_format(meta)
    if fmt != "parquet_v4":
        raise SpeckleClientError(
            "unsupported_format",
            f"Version {version_id!r} is format {fmt!r}, not a schemaVersion=3 Parquet bundle",
        )

    if not force_refresh:
        cached = load_cached_bundle_manifest(
            storage, project_id=project_id, model_id=model_id, version_id=version_id
        )
        if cached is not None:
            return cached

    storage.ensure_dirs()
    bundle_dir = ensure_contained_dir(
        storage.bundle_cache_dir(project_id, model_id, version_id), storage.cache_dir
    )

    artifacts = await client.list_version_artifacts(project_id=project_id, version_id=version_id)
    parquet_artifacts = [
        item
        for item in artifacts
        if str(item.get("name") or item.get("fileName") or "").lower().endswith(".parquet")
        or str(item.get("format") or "").lower() == "parquet"
    ]
    if not parquet_artifacts:
        raise SpeckleClientError(
            "incomplete_bundle",
            f"Version {version_id!r} returned zero Parquet bundle artifacts",
        )

    shards: list[dict[str, Any]] = []
    refetched_urls = False
    idx = 0
    while idx < len(parquet_artifacts):
        item = parquet_artifacts[idx]
        art_id = str(item.get("id") or item.get("name") or f"shard-{idx}")
        art_name = str(item.get("name") or item.get("fileName") or f"shard-{idx}.parquet")
        url = str(item.get("downloadUrl") or item.get("url") or "").strip()
        expected_sha = item.get("sha256")
        if not url:
            raise SpeckleClientError(
                "incomplete_bundle", f"Artifact {art_name!r} is missing a download URL"
            )
        dest = bundle_dir / _safe_shard_filename(art_name, art_id)
        try:
            dl = await client.download_artifact(
                presigned_url=url,
                dest_path=dest,
                cache_root=storage.cache_dir,
                expected_sha256=str(expected_sha) if expected_sha else None,
            )
        except SpeckleClientError as exc:
            if exc.code == "expired_presigned_url" and not refetched_urls:
                refetched_urls = True
                artifacts = await client.list_version_artifacts(
                    project_id=project_id, version_id=version_id
                )
                parquet_artifacts = [
                    it
                    for it in artifacts
                    if str(it.get("name") or it.get("fileName") or "").lower().endswith(".parquet")
                    or str(it.get("format") or "").lower() == "parquet"
                ]
                continue
            raise

        shards.append(
            {
                "id": art_id,
                "name": art_name,
                "dataset": _logical_dataset_name(art_name),
                "path": dl["path"],
                "bytes": dl["bytes"],
                "sha256": dl["sha256"],
            }
        )
        idx += 1

    manifest = {
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "projectId": project_id,
        "modelId": model_id,
        "versionId": version_id,
        "referencedObject": meta.get("referencedObject"),
        "schemaVersion": meta.get("schemaVersion"),
        "cachedAtUtc": datetime.now(timezone.utc).isoformat(),
        "shards": shards,
    }
    atomic_write_json(bundle_dir / "manifest.json", manifest, storage.cache_dir)
    return manifest
