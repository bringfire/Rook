"""Structured-filter query engine over hardened DuckDB Parquet bundles and legacy GraphQL."""

from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Mapping, Sequence

from .client import SpeckleClientError
from .paths import assert_contained_regular_file

SUPPORTED_DATASETS = frozenset({"objects", "properties", "relations", "geometry_bounds"})
SUPPORTED_OPERATORS = frozenset(
    {"eq", "neq", "in", "contains", "lt", "lte", "gt", "gte", "between", "bbox_intersects"}
)
DEFAULT_QUERY_LIMIT = 100
MAX_QUERY_LIMIT = 500
DEFAULT_MAX_RESPONSE_BYTES = 262_144


def _import_duckdb() -> Any | None:
    """Import duckdb if available; returns None under zero-new-dep Path B."""
    try:
        import duckdb  # type: ignore[import-not-found]
    except ImportError:
        return None
    return duckdb


@dataclass(frozen=True, slots=True)
class StructuredFilter:
    field: str | None
    op: str
    value: Any


def parse_structured_filters(raw_filters: Sequence[Mapping[str, Any]] | None) -> list[StructuredFilter]:
    """Validate structured filter predicates against allowlisted operators."""
    if not raw_filters:
        return []
    parsed: list[StructuredFilter] = []
    for item in raw_filters:
        if not isinstance(item, Mapping):
            raise SpeckleClientError("invalid_query", "Each filter must be an object")
        op = str(item.get("op") or "eq").strip().lower()
        if op not in SUPPORTED_OPERATORS:
            raise SpeckleClientError(
                "invalid_query",
                f"Unsupported filter operator {op!r}; allowed: {sorted(SUPPORTED_OPERATORS)}",
            )
        if op == "bbox_intersects":
            val = item.get("value") if "value" in item else {
                "min": item.get("min"),
                "max": item.get("max"),
            }
            if not isinstance(val, Mapping) or "min" not in val or "max" not in val:
                raise SpeckleClientError(
                    "invalid_query", "bbox_intersects filter requires `min` and `max` [x,y,z]"
                )
            min_pt, max_pt = val["min"], val["max"]
            if (
                not isinstance(min_pt, Sequence)
                or not isinstance(max_pt, Sequence)
                or len(min_pt) != 3
                or len(max_pt) != 3
            ):
                raise SpeckleClientError(
                    "invalid_query", "bbox_intersects `min` and `max` must be 3-element numeric lists"
                )
            parsed.append(StructuredFilter(field=None, op=op, value={
                "min": [float(x) for x in min_pt],
                "max": [float(x) for x in max_pt],
            }))
            continue

        field = item.get("field")
        if not isinstance(field, str) or not field.strip():
            raise SpeckleClientError("invalid_query", f"Filter operator {op!r} requires `field`")
        if op == "between":
            val = item.get("value")
            if not isinstance(val, Sequence) or isinstance(val, (str, bytes)) or len(val) != 2:
                raise SpeckleClientError("invalid_query", "`between` requires a 2-element list")
            parsed.append(StructuredFilter(field=field.strip(), op=op, value=[val[0], val[1]]))
        elif op == "in":
            val = item.get("value")
            if not isinstance(val, Sequence) or isinstance(val, (str, bytes)) or not val:
                raise SpeckleClientError("invalid_query", "`in` requires a non-empty list")
            parsed.append(StructuredFilter(field=field.strip(), op=op, value=list(val)))
        else:
            parsed.append(StructuredFilter(field=field.strip(), op=op, value=item.get("value")))
    return parsed


def open_locked_duckdb(
    allowed_shard_paths: Sequence[Path],
    *,
    cache_root: Path,
    memory_limit: str = "512MB",
    max_temp_size: str = "512MB",
    threads: int = 2,
) -> tuple[Any, list[str], dict[str, str]]:
    """Open an in-memory DuckDB connection hardened in the exact required lock order.

    Order:
    1. Validate every shard path is a contained regular file inside `cache_root`.
    2. Open ephemeral `:memory:` connection.
    3. Set resource limits (`memory_limit`, `max_temp_directory_size`, `threads`) and exact `allowed_paths`.
    4. Disable `enable_external_access = false`.
    5. Set `lock_configuration = true` LAST.
    """
    duckdb = _import_duckdb()
    if duckdb is None:
        raise SpeckleClientError("unsupported_format", "parquet_reader_not_installed")
    if not allowed_shard_paths:
        raise SpeckleClientError("incomplete_bundle", "No Parquet shard paths supplied")

    canonical_shards = [
        str(assert_contained_regular_file(Path(p), cache_root))
        for p in allowed_shard_paths
    ]

    conn = duckdb.connect(":memory:")
    try:
        conn.execute(f"SET memory_limit = '{memory_limit}'")
        conn.execute(f"SET max_temp_directory_size = '{max_temp_size}'")
        conn.execute(f"SET threads = {int(threads)}")
        conn.execute("SET allowed_paths = ?", [canonical_shards])
        conn.execute("SET enable_external_access = false")
        conn.execute("SET lock_configuration = true")

        settings = dict(
            conn.execute(
                "SELECT name, value FROM duckdb_settings() "
                "WHERE name IN ('memory_limit', 'max_temp_directory_size', 'threads', "
                "'enable_external_access', 'lock_configuration')"
            ).fetchall()
        )
    except Exception:
        conn.close()
        raise

    return conn, canonical_shards, settings


def _quote_ident(name: str) -> str:
    return '"' + name.replace('"', '""') + '"'


def _resolve_bbox_columns(columns: set[str]) -> tuple[str, str, str, str, str, str] | None:
    candidates = [
        ("minX", "minY", "minZ", "maxX", "maxY", "maxZ"),
        ("min_x", "min_y", "min_z", "max_x", "max_y", "max_z"),
    ]
    for tup in candidates:
        if all(col in columns for col in tup):
            return tup
    return None


def _truncate_rows_to_bytes(
    rows: list[dict[str, Any]],
    *,
    limit: int,
    max_bytes: int,
) -> tuple[list[dict[str, Any]], bool]:
    truncated = len(rows) > limit
    capped = rows[:limit]
    kept: list[dict[str, Any]] = []
    used = 2  # []
    for row in capped:
        encoded_len = len(json.dumps(row, default=str, ensure_ascii=False).encode("utf-8")) + 1
        if kept and used + encoded_len > max_bytes:
            truncated = True
            break
        kept.append(row)
        used += encoded_len
    return kept, truncated


def query_parquet_bundle(
    manifest: Mapping[str, Any],
    *,
    cache_root: Path,
    dataset: str = "objects",
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
) -> dict[str, Any]:
    """Query a cached `parquet_v4` bundle using structured filters over locked DuckDB."""
    if dataset not in SUPPORTED_DATASETS:
        raise SpeckleClientError(
            "invalid_query",
            f"Unsupported dataset {dataset!r}; allowed: {sorted(SUPPORTED_DATASETS)}",
        )
    clamped_limit = max(1, min(int(limit), MAX_QUERY_LIMIT))
    parsed_filters = parse_structured_filters(filters)

    shards = manifest.get("shards") or []
    matching_paths = [
        Path(str(s["path"])) for s in shards if s.get("dataset") == dataset and s.get("path")
    ]
    if not matching_paths and dataset == "geometry_bounds":
        matching_paths = [
            Path(str(s["path"])) for s in shards if s.get("dataset") == "objects" and s.get("path")
        ]
    if not matching_paths:
        return {
            "readerFormat": "parquet_v4",
            "dataset": dataset,
            "supportedFilters": sorted(SUPPORTED_OPERATORS),
            "supportedRelations": [
                str(s.get("name")) for s in shards if s.get("dataset") == "relations"
            ],
            "availableColumns": [],
            "rows": [],
            "count": 0,
            "truncated": False,
        }

    conn, canonical_shards, effective_limits = open_locked_duckdb(
        matching_paths, cache_root=cache_root
    )
    try:
        desc = conn.execute(
            "DESCRIBE SELECT * FROM read_parquet(?)", [canonical_shards]
        ).fetchall()
        available_cols = [str(row[0]) for row in desc]
        col_set = set(available_cols)

        if columns:
            selected_cols = [c for c in columns if c in col_set]
            missing_cols = [c for c in columns if c not in col_set]
            if missing_cols:
                raise SpeckleClientError(
                    "invalid_query", f"Unknown requested columns: {missing_cols}"
                )
        else:
            selected_cols = available_cols

        where_clauses: list[str] = []
        params: list[Any] = [canonical_shards]

        for filt in parsed_filters:
            if filt.op == "bbox_intersects":
                bbox_cols = _resolve_bbox_columns(col_set)
                if bbox_cols is None:
                    raise SpeckleClientError(
                        "invalid_query",
                        f"Dataset {dataset!r} has no bounding-box columns for bbox_intersects",
                    )
                min_x, min_y, min_z, max_x, max_y, max_z = bbox_cols
                bmin = filt.value["min"]
                bmax = filt.value["max"]
                where_clauses.append(
                    f"({_quote_ident(max_x)} >= ? AND {_quote_ident(min_x)} <= ? "
                    f"AND {_quote_ident(max_y)} >= ? AND {_quote_ident(min_y)} <= ? "
                    f"AND {_quote_ident(max_z)} >= ? AND {_quote_ident(min_z)} <= ?)"
                )
                params.extend([bmin[0], bmax[0], bmin[1], bmax[1], bmin[2], bmax[2]])
                continue

            assert filt.field is not None
            if filt.field not in col_set:
                raise SpeckleClientError(
                    "invalid_query",
                    f"Field {filt.field!r} is not in allowlisted columns for {dataset!r}",
                )
            col_sql = _quote_ident(filt.field)
            if filt.op == "eq":
                where_clauses.append(f"{col_sql} = ?")
                params.append(filt.value)
            elif filt.op == "neq":
                where_clauses.append(f"{col_sql} <> ?")
                params.append(filt.value)
            elif filt.op == "lt":
                where_clauses.append(f"{col_sql} < ?")
                params.append(filt.value)
            elif filt.op == "lte":
                where_clauses.append(f"{col_sql} <= ?")
                params.append(filt.value)
            elif filt.op == "gt":
                where_clauses.append(f"{col_sql} > ?")
                params.append(filt.value)
            elif filt.op == "gte":
                where_clauses.append(f"{col_sql} >= ?")
                params.append(filt.value)
            elif filt.op == "contains":
                where_clauses.append(f"CONTAINS(CAST({col_sql} AS VARCHAR), ?)")
                params.append(str(filt.value))
            elif filt.op == "between":
                where_clauses.append(f"{col_sql} BETWEEN ? AND ?")
                params.extend([filt.value[0], filt.value[1]])
            elif filt.op == "in":
                placeholders = ", ".join("?" for _ in filt.value)
                where_clauses.append(f"{col_sql} IN ({placeholders})")
                params.extend(filt.value)

        select_sql = ", ".join(_quote_ident(c) for c in selected_cols)
        where_sql = (" WHERE " + " AND ".join(where_clauses)) if where_clauses else ""
        sql = f"SELECT {select_sql} FROM read_parquet(?){where_sql} LIMIT ?"
        params.append(clamped_limit + 1)

        cursor = conn.execute(sql, params)
        col_names = [d[0] for d in cursor.description]
        raw_rows = [dict(zip(col_names, row)) for row in cursor.fetchall()]
    finally:
        conn.close()

    rows, truncated = _truncate_rows_to_bytes(
        raw_rows, limit=clamped_limit, max_bytes=max_response_bytes
    )
    return {
        "readerFormat": "parquet_v4",
        "dataset": dataset,
        "supportedFilters": sorted(SUPPORTED_OPERATORS),
        "supportedRelations": ["typed_relations"]
        if any(s.get("dataset") == "relations" for s in shards)
        else [],
        "availableColumns": available_cols,
        "effectiveLimits": effective_limits,
        "rows": rows,
        "count": len(rows),
        "truncated": truncated,
    }


def flatten_legacy_object_tree(root_object: Mapping[str, Any]) -> list[dict[str, Any]]:
    """Flatten a GraphQL legacy object + children response into queryable element dicts."""
    rows: list[dict[str, Any]] = []
    queue: list[Mapping[str, Any]] = [root_object]
    seen_ids: set[str] = set()

    while queue:
        node = queue.pop(0)
        obj_id = str(node.get("id") or "")
        if obj_id and obj_id in seen_ids:
            continue
        if obj_id:
            seen_ids.add(obj_id)

        data = node.get("data") if isinstance(node.get("data"), Mapping) else {}
        row: dict[str, Any] = {
            "legacyObjectId": obj_id or str(data.get("id") or ""),
            "speckleType": node.get("speckleType") or data.get("speckle_type") or "",
            "applicationId": data.get("applicationId") or node.get("applicationId"),
        }
        for key, value in data.items():
            if key not in row and not isinstance(value, (list, dict)):
                row[key] = value
        bbox = data.get("bbox")
        if isinstance(bbox, Mapping):
            min_pt = bbox.get("min") if isinstance(bbox.get("min"), Mapping) else {}
            max_pt = bbox.get("max") if isinstance(bbox.get("max"), Mapping) else {}
            if {"x", "y", "z"} <= set(min_pt) and {"x", "y", "z"} <= set(max_pt):
                row["minX"] = float(min_pt["x"])
                row["minY"] = float(min_pt["y"])
                row["minZ"] = float(min_pt["z"])
                row["maxX"] = float(max_pt["x"])
                row["maxY"] = float(max_pt["y"])
                row["maxZ"] = float(max_pt["z"])
        rows.append(row)

        children = node.get("children")
        if isinstance(children, Mapping):
            for child in children.get("objects") or []:
                if isinstance(child, Mapping):
                    queue.append(child)
    return rows


def _matches_legacy_filter(row: Mapping[str, Any], filt: StructuredFilter) -> bool:
    if filt.op == "bbox_intersects":
        if not {"minX", "minY", "minZ", "maxX", "maxY", "maxZ"} <= set(row):
            return False
        bmin, bmax = filt.value["min"], filt.value["max"]
        return (
            float(row["maxX"]) >= bmin[0]
            and float(row["minX"]) <= bmax[0]
            and float(row["maxY"]) >= bmin[1]
            and float(row["minY"]) <= bmax[1]
            and float(row["maxZ"]) >= bmin[2]
            and float(row["minZ"]) <= bmax[2]
        )

    assert filt.field is not None
    val = row.get(filt.field)
    if filt.op == "eq":
        return val == filt.value
    if filt.op == "neq":
        return val != filt.value
    if filt.op == "in":
        return val in filt.value
    if filt.op == "contains":
        return val is not None and str(filt.value) in str(val)
    if val is None:
        return False
    if filt.op == "lt":
        return val < filt.value
    if filt.op == "lte":
        return val <= filt.value
    if filt.op == "gt":
        return val > filt.value
    if filt.op == "gte":
        return val >= filt.value
    if filt.op == "between":
        return filt.value[0] <= val <= filt.value[1]
    return False


def query_legacy_objects(
    root_object: Mapping[str, Any],
    *,
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
) -> dict[str, Any]:
    """Run structured filters over a legacy GraphQL object tree."""
    clamped_limit = max(1, min(int(limit), MAX_QUERY_LIMIT))
    parsed_filters = parse_structured_filters(filters)
    flattened = flatten_legacy_object_tree(root_object)
    matched: list[dict[str, Any]] = []
    for item in flattened:
        if all(_matches_legacy_filter(item, filt) for filt in parsed_filters):
            if columns:
                matched.append({c: item.get(c) for c in columns})
            else:
                matched.append(item)
        if len(matched) >= clamped_limit + 1:
            break

    rows, truncated = _truncate_rows_to_bytes(
        matched, limit=clamped_limit, max_bytes=max_response_bytes
    )
    return {
        "readerFormat": "graphql_legacy",
        "dataset": "objects",
        "supportedFilters": sorted(SUPPORTED_OPERATORS),
        "supportedRelations": ["children"],
        "rows": rows,
        "count": len(rows),
        "truncated": truncated,
    }
