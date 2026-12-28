"""Durable 2-tier `before_snapshot` loader for Rook 2.0 Pillar 1.

Tier 1 (primary): cached Speckle Parquet v4 bundle queried via `rook.speckle.query`
(`open_locked_duckdb`, `query_parquet_bundle`, `enrich_parquet_diff_bounds`), matching EAV
keys by exact name or suffix (`path == key or path.endswith("." + key)`).
Tier 2 (fallback): project-local `.rook/last_reconcile_snapshot.json` written atomically.
"""

from __future__ import annotations

import json
import math
import os
import tempfile
from pathlib import Path
from typing import Any, Mapping, Sequence

from rook.speckle.query import (
    DEFAULT_DUCKDB_TIMEOUT_SECONDS,
    enrich_parquet_diff_bounds,
    open_locked_duckdb,
    query_parquet_bundle,
)

from .constants import (
    DOMAIN_SEMANTIC_KEYS,
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    normalize_uuid_str,
    parse_derived_from,
)
from .models import CanonicalSnapshotRecord, ShapeMetrics

_EAV_SUFFIX_KEYS = (
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_IDENTITY_SOURCE,
    KEY_IDENTITY_EPOCH,
    *DOMAIN_SEMANTIC_KEYS,
    "area",
    "volume",
    "edgeLength",
)


def extract_suffixed_properties(
    row: Mapping[str, Any],
    keys: Sequence[str] = _EAV_SUFFIX_KEYS,
) -> dict[str, Any]:
    """Extract properties from flat or prefixed Parquet EAV columns cleanly."""
    out: dict[str, Any] = {}
    for target in keys:
        if target in row and row[target] is not None:
            out[target] = row[target]
            continue
        suffix = f".{target}"
        # Deterministic preference order: properties.<key>, then properties.User Strings.<key>, then sorted match
        preferred = (f"properties.{target}", f"properties.User Strings.{target}")
        matched = False
        for pref in preferred:
            if pref in row and row[pref] is not None:
                out[target] = row[pref]
                matched = True
                break
        if matched:
            continue
        for k in sorted(row.keys()):
            if isinstance(k, str) and k.endswith(suffix) and row[k] is not None:
                out[target] = row[k]
                break
    return out


def _as_float(val: Any) -> float | None:
    if isinstance(val, bool) or val is None:
        return None
    try:
        f = float(val)
    except (TypeError, ValueError):
        return None
    if not math.isfinite(f):
        return None
    return f


def _as_bool(val: Any) -> bool | None:
    return val if isinstance(val, bool) else None


def _parse_obb_extents(val: Any) -> tuple[float, float, float] | None:
    if isinstance(val, (str, bytes, Mapping)) or not isinstance(val, Sequence) or len(val) != 3:
        return None
    parsed = [_as_float(x) for x in val]
    if any(x is None or x < 0.0 for x in parsed):
        return None
    return (float(parsed[0]), float(parsed[1]), float(parsed[2]))  # type: ignore[arg-type]


def _extract_obb_and_topology_fields(source: Mapping[str, Any]) -> dict[str, Any]:
    """Decode optional Wave 4 OBB, topology, and block fields defensively."""
    raw_block = source.get("blockName")
    block_name = raw_block if isinstance(raw_block, str) else ""
    obb_idef_truncated = _as_bool(source.get("obbIdefTruncated")) is True
    topo_idef_truncated = _as_bool(source.get("topoIdefTruncated")) is True
    return {
        "block_name": block_name,
        "obb_extents": _parse_obb_extents(source.get("obbExtents")),
        "obb_pitch_deg": _as_float(source.get("obbPitchDeg")),
        "obb_normal_pitch_deg": _as_float(source.get("obbNormalPitchDeg")),
        "obb_yaw_deg": _as_float(source.get("obbYawDeg")),
        "obb_volume": _as_float(source.get("obbVolume")),
        "is_solid": None if topo_idef_truncated else _as_bool(source.get("isSolid")),
        "is_closed": None if topo_idef_truncated else _as_bool(source.get("isClosed")),
        "planar_face_ratio": None if topo_idef_truncated else _as_float(source.get("planarFaceRatio")),
        "curved_face_ratio": None if topo_idef_truncated else _as_float(source.get("curvedFaceRatio")),
        "obb_idef_truncated": obb_idef_truncated,
        "topo_idef_truncated": topo_idef_truncated,
    }


def _extract_eav_props_via_locked_duckdb(
    manifest: Mapping[str, Any],
    bundle_dir: Path,
    *,
    bundle_row_ids: Sequence[int],
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
) -> dict[int, dict[str, Any]]:
    """Read suffixed EAV strings/doubles cleanly using hardened `open_locked_duckdb`."""
    if not bundle_row_ids:
        return {}
    shards = manifest.get("shards") or []
    paths_by_table: dict[str, Path] = {}
    for entry in shards:
        if not isinstance(entry, Mapping):
            continue
        table = str(entry.get("table") or "").strip().lower()
        rel = str(entry.get("path") or "").strip()
        if not table or not rel:
            continue
        candidate = Path(rel)
        if not candidate.is_absolute():
            candidate = bundle_dir / rel
        if candidate.is_file():
            paths_by_table[table] = candidate

    if "paths" not in paths_by_table or "eav" not in paths_by_table:
        return {}

    paths_shard = paths_by_table["paths"]
    eav_shard = paths_by_table["eav"]
    conn, canonical_shards, _settings = open_locked_duckdb(
        [paths_shard, eav_shard], cache_root=bundle_dir
    )
    try:
        paths_param, eav_param = canonical_shards[0], canonical_shards[1]
        placeholders = ", ".join("?" for _ in bundle_row_ids)
        sql = (
            "SELECT e.object_index, p.path, e.value_string, e.value_double "
            "FROM read_parquet(?) AS e "
            "JOIN read_parquet(?) AS p ON p.path_index = e.path_index "
            f"WHERE e.object_index IN ({placeholders})"
        )
        params: list[Any] = [eav_param, paths_param, *(int(i) for i in bundle_row_ids)]
        rows = conn.execute(sql, params).fetchall()
    finally:
        conn.close()

    by_obj: dict[int, dict[str, Any]] = {}
    for obj_idx, path, val_str, val_dbl in rows:
        if obj_idx is None or not isinstance(path, str):
            continue
        bucket = by_obj.setdefault(int(obj_idx), {})
        if val_str is not None:
            bucket[path] = str(val_str)
        elif val_dbl is not None:
            bucket[path] = float(val_dbl)
    return by_obj


def load_before_snapshot_from_parquet(
    manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    fallback_units: str = "m",
    limit: int = 5000,
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
) -> list[CanonicalSnapshotRecord]:
    """Load `before_snapshot` from a cached Speckle Parquet v4 bundle."""
    res = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="objects",
        limit=limit,
        max_limit=max(limit, 5000),
        max_response_bytes=16 * 1024 * 1024,
        timeout_seconds=timeout_seconds,
    )
    if res.get("truncated"):
        raise ValueError(
            "Speckle Parquet baseline query was truncated; increase limit/max_response_bytes."
        )
    rows = list(res.get("rows") or [])
    if not rows:
        return []

    rows = enrich_parquet_diff_bounds(
        manifest,
        bundle_dir=bundle_dir,
        rows=rows,
        fallback_units=fallback_units,
        timeout_seconds=timeout_seconds,
    )
    row_ids = [int(r["bundleRowId"]) for r in rows if isinstance(r.get("bundleRowId"), int)]
    extra_eav_by_row = _extract_eav_props_via_locked_duckdb(
        manifest,
        bundle_dir,
        bundle_row_ids=row_ids,
        timeout_seconds=timeout_seconds,
    )

    records: list[CanonicalSnapshotRecord] = []
    for row in rows:
        app_id = normalize_uuid_str(str(row.get("applicationId") or "")) or str(
            row.get("applicationId") or ""
        ).strip().lower()
        bundle_row_id = row.get("bundleRowId")
        merged_row: dict[str, Any] = {}
        if isinstance(bundle_row_id, int) and bundle_row_id in extra_eav_by_row:
            merged_row.update(extra_eav_by_row[bundle_row_id])
        merged_row.update(row)
        props = extract_suffixed_properties(merged_row)

        canonical_id = normalize_uuid_str(str(props.get(KEY_CANONICAL_ID) or "")) or app_id
        if not canonical_id:
            continue

        bmin = (_as_float(row.get("minX")), _as_float(row.get("minY")), _as_float(row.get("minZ")))
        bmax = (_as_float(row.get("maxX")), _as_float(row.get("maxY")), _as_float(row.get("maxZ")))
        shape: ShapeMetrics | None = None
        if all(x is not None for x in bmin) and all(x is not None for x in bmax):
            shape = ShapeMetrics(
                bbox_min=(float(bmin[0]), float(bmin[1]), float(bmin[2])),  # type: ignore[arg-type]
                bbox_max=(float(bmax[0]), float(bmax[1]), float(bmax[2])),  # type: ignore[arg-type]
                area=_as_float(props.get("area")),
                volume=_as_float(props.get("volume")),
                edge_length=_as_float(props.get("edgeLength")),
            )

        epoch_val: int | None = None
        raw_epoch = props.get(KEY_IDENTITY_EPOCH)
        if raw_epoch is not None and str(raw_epoch).strip().isdigit():
            epoch_val = int(str(raw_epoch).strip())

        layer_path = str(row.get("layer") or row.get("layerPath") or row.get("container") or "")
        geom_type = str(row.get("speckleType") or row.get("objectType") or "Unknown")

        user_strings = {
            k: str(v)
            for k, v in props.items()
            if isinstance(v, (str, int, float)) and k not in ("area", "volume", "edgeLength")
        }

        topo_fields = _extract_obb_and_topology_fields(row)
        records.append(
            CanonicalSnapshotRecord(
                canonical_id=canonical_id,
                rhino_object_guid=normalize_uuid_str(str(row.get("rhinoObjectGuid") or "")) or app_id,
                geometry_type=geom_type,
                layer_path=layer_path,
                shape=shape,
                subsystem=str(props.get("subsystem") or ""),
                role=str(props.get("role") or ""),
                category=str(props.get("category") or ""),
                material_intent=str(props.get("material_intent") or ""),
                clearance_rule=str(props.get("clearance_rule") or ""),
                design_option=str(props.get("design_option") or ""),
                field_note=str(props[KEY_FIELD_NOTE]) if KEY_FIELD_NOTE in props else None,
                identity_source=str(props[KEY_IDENTITY_SOURCE]) if KEY_IDENTITY_SOURCE in props else None,
                identity_epoch=epoch_val,
                derived_from=parse_derived_from(props.get(KEY_DERIVED_FROM)),
                user_strings=user_strings,
                **topo_fields,
            )
        )
    return records


def save_local_snapshot(
    path: Path,
    records: Sequence[CanonicalSnapshotRecord],
    *,
    epoch: int = 1,
    document_serial: int | None = None,
    host_generation_id: str | None = None,
    last_lineage_seq: int | None = None,
    snapshot_origin: str | None = None,
) -> None:
    """Atomically write `.rook/last_reconcile_snapshot.json` via temp file + `os.replace`."""
    path.parent.mkdir(parents=True, exist_ok=True)
    serialized: list[dict[str, Any]] = []
    for rec in records:
        item: dict[str, Any] = {
            "canonicalId": rec.canonical_id,
            "rhinoObjectGuid": rec.rhino_object_guid,
            "geometryType": rec.geometry_type,
            "layerPath": rec.layer_path,
            "subsystem": rec.subsystem,
            "role": rec.role,
            "category": rec.category,
            "materialIntent": rec.material_intent,
            "clearanceRule": rec.clearance_rule,
            "designOption": rec.design_option,
            "fieldNote": rec.field_note,
            "identitySource": rec.identity_source,
            "identityEpoch": rec.identity_epoch,
            "derivedFrom": list(rec.derived_from),
            "geometryHash": rec.geometry_hash,
            "bakeObjectGuid": rec.bake_object_guid,
            "userStrings": dict(rec.user_strings),
        }
        if rec.shape is not None and rec.shape.is_valid:
            item["bboxMin"] = list(rec.shape.bbox_min)
            item["bboxMax"] = list(rec.shape.bbox_max)
            item["area"] = rec.shape.area
            item["volume"] = rec.shape.volume
            item["edgeLength"] = rec.shape.edge_length
            if rec.bbox_method:
                item["bboxMethod"] = rec.bbox_method
        if rec.block_name:
            item["blockName"] = rec.block_name
        obb_ext = _parse_obb_extents(rec.obb_extents)
        if obb_ext is not None:
            item["obbExtents"] = list(obb_ext)
        for json_key, val in (
            ("obbPitchDeg", rec.obb_pitch_deg),
            ("obbNormalPitchDeg", rec.obb_normal_pitch_deg),
            ("obbYawDeg", rec.obb_yaw_deg),
            ("obbVolume", rec.obb_volume),
        ):
            fval = _as_float(val)
            if fval is not None:
                item[json_key] = fval
        if not rec.topo_idef_truncated:
            for json_key, val in (
                ("planarFaceRatio", rec.planar_face_ratio),
                ("curvedFaceRatio", rec.curved_face_ratio),
            ):
                fval = _as_float(val)
                if fval is not None:
                    item[json_key] = fval
            if isinstance(rec.is_solid, bool):
                item["isSolid"] = rec.is_solid
            if isinstance(rec.is_closed, bool):
                item["isClosed"] = rec.is_closed
        if rec.obb_idef_truncated is True:
            item["obbIdefTruncated"] = True
        if rec.topo_idef_truncated is True:
            item["topoIdefTruncated"] = True
        serialized.append(item)

    payload: dict[str, Any] = {
        "schemaVersion": 1,
        "epoch": epoch,
        "documentSerialNumber": document_serial,
        "records": serialized,
    }
    if host_generation_id:
        payload["hostGenerationId"] = host_generation_id
    if last_lineage_seq is not None:
        payload["lastLineageSeq"] = int(last_lineage_seq)
    if isinstance(snapshot_origin, str) and snapshot_origin.strip():
        payload["snapshotOrigin"] = snapshot_origin.strip()

    fd, tmp_name = tempfile.mkstemp(prefix=".snapshot-", suffix=".tmp", dir=str(path.parent))
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, indent=2)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(tmp_name, path)
    except Exception:
        try:
            os.unlink(tmp_name)
        except OSError:
            pass
        raise


def load_local_snapshot(path: Path) -> tuple[list[CanonicalSnapshotRecord], dict[str, Any]]:
    """Load `before_snapshot` records and metadata from `.rook/last_reconcile_snapshot.json`."""
    if not path.is_file():
        return [], {}
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, Mapping):
        return [], {}
    raw_recs = data.get("records")
    if isinstance(raw_recs, (str, bytes, Mapping)) or not isinstance(raw_recs, Sequence):
        raw_recs = []
    records: list[CanonicalSnapshotRecord] = []
    for item in raw_recs:
        if not isinstance(item, Mapping):
            continue
        shape: ShapeMetrics | None = None
        bmin = item.get("bboxMin")
        bmax = item.get("bboxMax")
        if (
            isinstance(bmin, Sequence)
            and not isinstance(bmin, (str, bytes))
            and isinstance(bmax, Sequence)
            and not isinstance(bmax, (str, bytes))
            and len(bmin) == 3
            and len(bmax) == 3
        ):
            mins = [_as_float(x) for x in bmin]
            maxs = [_as_float(x) for x in bmax]
            if all(x is not None for x in mins) and all(x is not None for x in maxs):
                shape = ShapeMetrics(
                    bbox_min=(float(mins[0]), float(mins[1]), float(mins[2])),  # type: ignore[arg-type]
                    bbox_max=(float(maxs[0]), float(maxs[1]), float(maxs[2])),  # type: ignore[arg-type]
                    area=_as_float(item.get("area")),
                    volume=_as_float(item.get("volume")),
                    edge_length=_as_float(item.get("edgeLength")),
                )
        canonical_id = normalize_uuid_str(str(item.get("canonicalId") or "")) or str(
            item.get("canonicalId") or ""
        ).lower()
        if not canonical_id:
            continue
        topo_fields = _extract_obb_and_topology_fields(item)
        records.append(
            CanonicalSnapshotRecord(
                canonical_id=canonical_id,
                rhino_object_guid=normalize_uuid_str(str(item.get("rhinoObjectGuid") or "")),
                geometry_type=str(item.get("geometryType") or "Unknown"),
                layer_path=str(item.get("layerPath") or ""),
                shape=shape,
                subsystem=str(item.get("subsystem") or ""),
                role=str(item.get("role") or ""),
                category=str(item.get("category") or ""),
                material_intent=str(item.get("materialIntent") or ""),
                clearance_rule=str(item.get("clearanceRule") or ""),
                design_option=str(item.get("designOption") or ""),
                field_note=item.get("fieldNote"),
                identity_source=item.get("identitySource"),
                identity_epoch=item.get("identityEpoch"),
                derived_from=tuple(str(x) for x in (item.get("derivedFrom") or ())),
                geometry_hash=item.get("geometryHash"),
                bake_object_guid=normalize_uuid_str(item.get("bakeObjectGuid")),
                user_strings=dict(item.get("userStrings") or {}),
                bbox_method=str(item.get("bboxMethod") or ""),
                **topo_fields,
            )
        )
    meta: dict[str, Any] = {
        "epoch": int(data.get("epoch", 1)),
        "documentSerialNumber": data.get("documentSerialNumber"),
    }
    raw_seq = data.get("lastLineageSeq")
    if raw_seq is not None and not isinstance(raw_seq, bool):
        try:
            meta["lastLineageSeq"] = max(0, int(raw_seq))
        except (TypeError, ValueError):
            pass
    raw_gen = data.get("hostGenerationId")
    if isinstance(raw_gen, str) and raw_gen:
        meta["hostGenerationId"] = raw_gen
    raw_origin = data.get("snapshotOrigin")
    if isinstance(raw_origin, str) and raw_origin.strip():
        meta["snapshotOrigin"] = raw_origin.strip()
    return records, meta


def load_before_snapshot(
    *,
    parquet_manifest: Mapping[str, Any] | None = None,
    bundle_dir: Path | None = None,
    local_snapshot_path: Path | None = None,
    fallback_units: str = "m",
) -> tuple[list[CanonicalSnapshotRecord], str]:
    """Resolve `before_snapshot` via Tier 1 Parquet bundle, falling back to `.rook/last_reconcile_snapshot.json`."""
    if parquet_manifest is not None and bundle_dir is not None:
        try:
            records = load_before_snapshot_from_parquet(
                parquet_manifest,
                bundle_dir=bundle_dir,
                fallback_units=fallback_units,
            )
            if records:
                return records, "speckle_parquet"
        except Exception:
            pass

    if local_snapshot_path is not None and local_snapshot_path.is_file():
        records, _ = load_local_snapshot(local_snapshot_path)
        if records:
            return records, "local_snapshot"

    return [], "none"
