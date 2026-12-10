"""Per-version Speckle payload classification and bundle artifact caching."""

from __future__ import annotations

import hashlib
import os
import re
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Literal, Mapping

from .client import SpeckleClient, SpeckleClientError, is_bare_file_name
from .paths import (
    SpecklePathError,
    assert_contained_path,
    assert_contained_regular_file,
    atomic_write_json,
    ensure_contained_dir,
    read_json_file,
)
from .principals import PrincipalStorage, get_revocation

VersionFormat = Literal["parquet_v4", "graphql_legacy", "unsupported"]

BUNDLE_REFERENCE_PREFIX = "bundle."

# Authoritative suffix mapping from speckle-bundle-spec 1.5.0 `bundle_files`
_EXACT_BUNDLE_SUFFIXES: tuple[tuple[str, str], ...] = (
    (".eav.objects.parquet", "objects"),
    (".eav.paths.parquet", "paths"),
    (".eav.eav.parquet", "eav"),
    (".eav.types.parquet", "types"),
    (".eav.type_eav.parquet", "type_eav"),
    (".eav.object_type.parquet", "object_type"),
    (".eav.structural_results.parquet", "structural_results"),
    (".eav.property_set_definitions.parquet", "property_set_definitions"),
    (".eav.model.parquet", "model"),
    (".eav.revit_warnings.parquet", "revit_warnings"),
    (".eav.revit_external_links.parquet", "revit_external_links"),
    (".eav.revit_views.parquet", "revit_views"),
    (".envelope.nodes.parquet", "nodes"),
    (".envelope.relations.parquet", "relations"),
    (".envelope.rel_types.parquet", "rel_types"),
    (".envelope.node_kinds.parquet", "node_kinds"),
    (".envelope.meta.parquet", "meta"),
    (".envelope.scene_views.parquet", "scene_views"),
    (".envelope.camera_views.parquet", "camera_views"),
)

REQUIRED_CORE_BUNDLE_TABLES = frozenset(
    {"objects", "paths", "eav", "nodes", "relations", "rel_types", "node_kinds", "meta"}
)
MULTI_SHARD_BUNDLE_TABLES = frozenset({"geometries"})


_BUNDLE_SCHEMA_VERSION_RE = re.compile(r"^1\.\d+(?:\.\d+)?$")
_GEOMETRIES_SHARD_RE = re.compile(r"\.geometries(?:\.\d+)?\.parquet$", re.IGNORECASE)


def _verify_bundle_meta_schema_version(meta_path: Path, bundle_dir: Path) -> str | None:
    """Inspect `.envelope.meta.parquet` via locked DuckDB and enforce supported major version `1.x`."""
    from .query import _import_duckdb, open_locked_duckdb

    if _import_duckdb() is None:
        return None
    conn, canonical_shards, _ = open_locked_duckdb([meta_path], cache_root=bundle_dir)
    try:
        try:
            row = conn.execute("SELECT schema_version FROM read_parquet(?) LIMIT 1", [canonical_shards[0]]).fetchone()
        except Exception as exc:
            raise SpeckleClientError(
                "incomplete_bundle",
                f"Bundle meta shard unreadable ({type(exc).__name__})",
            ) from exc
    finally:
        conn.close()

    if not row or not isinstance(row[0], str) or not row[0].strip():
        raise SpeckleClientError("incomplete_bundle", "Bundle meta shard missing schema_version")
    ver = row[0].strip()
    if not _BUNDLE_SCHEMA_VERSION_RE.fullmatch(ver):
        raise SpeckleClientError(
            "unsupported_format",
            f"Unsupported bundle schema_version {ver!r}; expected numeric 1.x",
        )
    return ver


def parse_bundle_reference(value: str | None) -> tuple[str, str, str] | None:
    """Parse `bundle.<projectId>.<modelId>.<versionId>` strictly."""
    if not isinstance(value, str) or not value.startswith(BUNDLE_REFERENCE_PREFIX):
        return None
    parts = value[len(BUNDLE_REFERENCE_PREFIX) :].split(".")
    if len(parts) != 3 or any(not p or any(c.isspace() for c in p) for p in parts):
        return None
    return parts[0], parts[1], parts[2]


def classify_version_format(
    version_meta: Mapping[str, Any],
    *,
    project_id: str | None = None,
    model_id: str | None = None,
    version_id: str | None = None,
) -> VersionFormat:
    """Determine version reader format strictly from authenticated version metadata."""
    ref = str(version_meta.get("referencedObject") or "").strip()
    if not ref:
        return "unsupported"
    if ref.startswith(BUNDLE_REFERENCE_PREFIX):
        parsed = parse_bundle_reference(ref)
        if parsed is None:
            return "unsupported"
        b_proj, b_mod, b_ver = parsed
        if project_id and b_proj != project_id:
            return "unsupported"
        if model_id and b_mod != model_id:
            return "unsupported"
        if version_id and b_ver != version_id:
            return "unsupported"
        return "parquet_v4"
    return "graphql_legacy"


def classify_bundle_file(name: str, *, include_geometry: bool = False) -> str | None:
    """Map a real Speckle bundle filename to its bundle-spec logical table name."""
    if not is_bare_file_name(name):
        return None
    low = name.lower()
    if ".viewer." in low:
        return None
    for suffix, table_name in _EXACT_BUNDLE_SUFFIXES:
        if low.endswith(suffix):
            return table_name
    if _GEOMETRIES_SHARD_RE.search(name):
        return "geometries" if include_geometry else None
    return None


def _sha256_file(path: Path) -> str:
    hasher = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(65536)
            if not chunk:
                break
            hasher.update(chunk)
    return hasher.hexdigest()


def load_cached_bundle_manifest(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    version_id: str,
) -> dict[str, Any] | None:
    """Load and verify a cached bundle manifest strictly inside its exact version directory."""
    if get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )
    bundle_dir = assert_contained_path(
        storage.bundle_cache_dir(project_id, model_id, version_id), storage.speckle_root
    )
    manifest_path = bundle_dir / "manifest.json"
    if not manifest_path.exists():
        return None
    try:
        assert_contained_regular_file(manifest_path, storage.speckle_root)
        manifest = read_json_file(manifest_path, bundle_dir)
    except (SpecklePathError, OSError, ValueError) as exc:
        raise SpeckleClientError("incomplete_bundle", f"Cached bundle manifest unreadable: {exc}") from exc

    if (
        manifest.get("principalKey") != storage.principal_key
        or manifest.get("canonicalOrigin") != storage.canonical_origin
        or manifest.get("projectId") != project_id
        or manifest.get("modelId") != model_id
        or manifest.get("versionId") != version_id
    ):
        raise SpeckleClientError(
            "incomplete_bundle",
            "Cached bundle manifest identity does not match requested version scope",
        )

    shards = manifest.get("shards")
    if not isinstance(shards, list) or not shards:
        return None

    seen_tables: set[str] = set()
    meta_canon_path: Path | None = None
    for shard in shards:
        if not isinstance(shard, Mapping) or not shard.get("path"):
            raise SpeckleClientError("incomplete_bundle", "Cached bundle manifest has malformed shard")
        shard_path = Path(str(shard["path"]))
        try:
            assert_contained_regular_file(shard_path, storage.speckle_root)
            canon = assert_contained_regular_file(shard_path, bundle_dir)
        except SpecklePathError as exc:
            raise SpeckleClientError(
                "incomplete_bundle", f"Cached shard escaped version directory: {exc}"
            ) from exc

        expected_bytes = shard.get("bytes")
        expected_sha = shard.get("sha256")
        if not isinstance(expected_bytes, int) or expected_bytes <= 0 or not isinstance(expected_sha, str) or not expected_sha:
            raise SpeckleClientError("incomplete_bundle", "Cached shard missing integrity metadata")
        if os.lstat(canon).st_size != expected_bytes:
            raise SpeckleClientError("incomplete_bundle", f"Cached shard size mismatch: {canon.name}")
        if _sha256_file(canon).lower() != expected_sha.lower():
            raise SpeckleClientError("incomplete_bundle", f"Cached shard SHA-256 mismatch: {canon.name}")

        table = str(shard.get("table") or "")
        if table:
            if table not in MULTI_SHARD_BUNDLE_TABLES and table in seen_tables:
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Cached bundle manifest contains duplicate shards for singleton table {table!r}",
                )
            seen_tables.add(table)
            if table == "meta":
                meta_canon_path = canon

    missing_core = REQUIRED_CORE_BUNDLE_TABLES - seen_tables
    if missing_core:
        raise SpeckleClientError(
            "incomplete_bundle",
            f"Cached bundle missing required core tables: {sorted(missing_core)}",
        )
    if meta_canon_path is not None:
        _verify_bundle_meta_schema_version(meta_canon_path, bundle_dir)
    return manifest


async def ensure_bundle_cached(
    client: SpeckleClient,
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    version_id: str,
    version_meta: Mapping[str, Any] | None = None,
    include_geometry: bool = False,
    force_refresh: bool = False,
) -> dict[str, Any]:
    """Ensure a `parquet_v4` version's Parquet shards are cached under its exact version dir."""
    if get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )

    meta = dict(version_meta) if version_meta is not None else await client.get_version(
        project_id=project_id, version_id=version_id
    )
    fmt = classify_version_format(
        meta, project_id=project_id, model_id=model_id, version_id=version_id
    )
    if fmt != "parquet_v4":
        raise SpeckleClientError(
            "unsupported_format",
            f"Version {version_id!r} is format {fmt!r}, not a valid bundle for ({project_id}, {model_id}, {version_id})",
        )

    cached_manifest: dict[str, Any] | None = None
    if not force_refresh:
        try:
            cached = load_cached_bundle_manifest(
                storage, project_id=project_id, model_id=model_id, version_id=version_id
            )
            if cached is not None:
                has_geom = any(
                    isinstance(s, Mapping) and s.get("table") == "geometries"
                    for s in (cached.get("shards") or [])
                )
                if not include_geometry or has_geom:
                    return cached
                cached_manifest = cached
        except SpeckleClientError as exc:
            if exc.code != "incomplete_bundle":
                raise

    storage.ensure_dirs()
    bundle_dir = ensure_contained_dir(
        storage.bundle_cache_dir(project_id, model_id, version_id), storage.speckle_root
    )

    files = await client.list_version_artifacts(
        project_id=project_id, model_id=model_id, version_id=version_id
    )
    wanted: list[tuple[str, str, dict[str, Any]]] = []
    seen_remote_tables: set[str] = set()
    for entry in files:
        name = str(entry.get("name") or "")
        table = classify_bundle_file(name, include_geometry=include_geometry)
        if table is not None:
            if table not in MULTI_SHARD_BUNDLE_TABLES and table in seen_remote_tables:
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Remote bundle {version_id!r} contains duplicate artifacts for singleton table {table!r}",
                )
            seen_remote_tables.add(table)
            wanted.append((name, table, entry))

    available_tables = {t for _, t, _ in wanted}
    missing_core = REQUIRED_CORE_BUNDLE_TABLES - available_tables
    if missing_core:
        raise SpeckleClientError(
            "incomplete_bundle",
            f"Remote bundle {version_id!r} missing required core tables: {sorted(missing_core)}",
        )

    existing_shards_by_name: dict[str, dict[str, Any]] = {}
    if cached_manifest is not None:
        for shard in cached_manifest.get("shards") or []:
            if isinstance(shard, Mapping) and shard.get("name"):
                existing_shards_by_name[str(shard["name"])] = dict(shard)

    shards: list[dict[str, Any]] = []
    refreshed_by_name: dict[str, dict[str, Any]] | None = None

    for name, table, entry in wanted:
        reusable = existing_shards_by_name.get(name)
        if reusable is not None and reusable.get("table") == table and table != "geometries":
            shards.append(reusable)
            continue
        already_using_refreshed = refreshed_by_name is not None
        if refreshed_by_name is not None:
            active_entry = refreshed_by_name.get(name)
            if not active_entry:
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Refreshed artifact listing omitted {name!r}",
                )
        else:
            active_entry = entry
        url = str(active_entry.get("url") or "").strip()
        if not url:
            raise SpeckleClientError("incomplete_bundle", f"Artifact {name!r} missing presigned URL")
        dest = bundle_dir / name
        try:
            dl = await client.download_artifact(
                presigned_url=url,
                dest_path=dest,
                cache_root=bundle_dir,
            )
        except SpeckleClientError as exc:
            if exc.code == "expired_presigned_url" and not already_using_refreshed:
                fresh_files = await client.list_version_artifacts(
                    project_id=project_id, model_id=model_id, version_id=version_id
                )
                refreshed_by_name = {
                    str(it.get("name")): it for it in fresh_files if it.get("name")
                }
                refreshed_entry = refreshed_by_name.get(name)
                if not refreshed_entry or not refreshed_entry.get("url"):
                    raise SpeckleClientError(
                        "incomplete_bundle",
                        f"Refreshed artifact listing omitted {name!r}",
                    ) from exc
                dl = await client.download_artifact(
                    presigned_url=str(refreshed_entry["url"]).strip(),
                    dest_path=dest,
                    cache_root=bundle_dir,
                )
            else:
                raise

        shards.append(
            {
                "name": name,
                "table": table,
                "path": dl["path"],
                "bytes": dl["bytes"],
                "sha256": dl["sha256"],
            }
        )

    meta_shard = next((s for s in shards if s.get("table") == "meta"), None)
    bundle_schema_version = (
        _verify_bundle_meta_schema_version(Path(str(meta_shard["path"])), bundle_dir)
        if meta_shard is not None
        else None
    )

    manifest = {
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "projectId": project_id,
        "modelId": model_id,
        "versionId": version_id,
        "referencedObject": meta.get("referencedObject"),
        "bundleSchemaVersion": bundle_schema_version,
        "includesGeometry": bool(
            include_geometry and any(s.get("table") == "geometries" for s in shards)
        ),
        "cachedAtUtc": datetime.now(timezone.utc).isoformat(),
        "shards": shards,
    }
    atomic_write_json(bundle_dir / "manifest.json", manifest, storage.speckle_root)
    return manifest
