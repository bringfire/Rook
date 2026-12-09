"""Structured-filter query engine over hardened DuckDB Parquet bundles and legacy GraphQL."""

from __future__ import annotations

import json
import threading
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping, Sequence

from .client import SpeckleClientError
from .paths import assert_contained_regular_file

SUPPORTED_DATASETS = frozenset({"objects", "properties", "relations", "nodes"})
SUPPORTED_OPERATORS = frozenset(
    {"eq", "neq", "in", "contains", "lt", "lte", "gt", "gte", "between", "bbox_intersects"}
)
DEFAULT_QUERY_LIMIT = 100
MAX_QUERY_LIMIT = 500
DEFAULT_MAX_RESPONSE_BYTES = 262_144
DEFAULT_DUCKDB_TIMEOUT_SECONDS = 10.0

_PROPERTIES_COLUMNS = frozenset(
    {
        "bundleRowId",
        "applicationId",
        "path",
        "valueString",
        "valueDouble",
        "valueBoolean",
        "valueText",
        "unit",
        "internalDefinitionName",
    }
)
_RELATIONS_COLUMNS = frozenset({"rel", "relName", "srcNs", "dstNs", "src", "dst", "ord"})
_NODES_COLUMNS = frozenset(
    {"id", "kind", "name", "def_ref", "transform", "units", "subtype", "elevation"}
)


def _import_duckdb() -> Any | None:
    """Import duckdb lazily if available; returns None under zero-new-dep Path B."""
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
            val = (
                item.get("value")
                if "value" in item
                else {"min": item.get("min"), "max": item.get("max")}
            )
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
            parsed.append(
                StructuredFilter(
                    field=None,
                    op=op,
                    value={"min": [float(x) for x in min_pt], "max": [float(x) for x in max_pt]},
                )
            )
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

    1. Validate every shard path is a contained regular file inside `cache_root` (exact version dir).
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


def _compile_scalar_predicate(expr_sql: str, op: str, value: Any) -> tuple[str, list[Any]]:
    if op == "eq":
        return f"{expr_sql} = ?", [value]
    if op == "neq":
        return f"{expr_sql} <> ?", [value]
    if op == "lt":
        return f"{expr_sql} < ?", [value]
    if op == "lte":
        return f"{expr_sql} <= ?", [value]
    if op == "gt":
        return f"{expr_sql} > ?", [value]
    if op == "gte":
        return f"{expr_sql} >= ?", [value]
    if op == "contains":
        return f"CONTAINS(CAST({expr_sql} AS VARCHAR), ?)", [str(value)]
    if op == "between":
        return f"{expr_sql} BETWEEN ? AND ?", [value[0], value[1]]
    if op == "in":
        placeholders = ", ".join("?" for _ in value)
        return f"{expr_sql} IN ({placeholders})", list(value)
    raise SpeckleClientError("invalid_query", f"Unsupported operator {op!r}")


def _fetch_bounded_rows(
    cursor: Any,
    *,
    limit: int,
    max_bytes: int,
) -> tuple[list[dict[str, Any]], bool, str | None]:
    """Stream rows via `fetchmany`, strictly enforcing `limit` and `max_bytes` on every row."""
    col_names = [d[0] for d in cursor.description]
    kept: list[dict[str, Any]] = []
    used = 2  # []
    truncated = False
    truncated_reason: str | None = None

    while True:
        batch = cursor.fetchmany(50)
        if not batch:
            break
        for raw_row in batch:
            if len(kept) >= limit:
                truncated = True
                truncated_reason = "row_limit"
                return kept, truncated, truncated_reason
            row = dict(zip(col_names, raw_row))
            encoded_len = (
                len(json.dumps(row, default=str, ensure_ascii=False).encode("utf-8")) + 1
            )
            if used + encoded_len > max_bytes:
                truncated = True
                truncated_reason = (
                    "row_exceeds_max_response_bytes" if not kept else "byte_limit"
                )
                return kept, truncated, truncated_reason
            kept.append(row)
            used += encoded_len

    return kept, truncated, truncated_reason


def _truncate_rows_to_bytes(
    rows: list[dict[str, Any]],
    *,
    limit: int,
    max_bytes: int,
) -> tuple[list[dict[str, Any]], bool, str | None]:
    kept: list[dict[str, Any]] = []
    used = 2
    for row in rows:
        if len(kept) >= limit:
            return kept, True, "row_limit"
        encoded_len = len(json.dumps(row, default=str, ensure_ascii=False).encode("utf-8")) + 1
        if used + encoded_len > max_bytes:
            reason = "row_exceeds_max_response_bytes" if not kept else "byte_limit"
            return kept, True, reason
        kept.append(row)
        used += encoded_len
    return kept, False, None


def _table_map(manifest: Mapping[str, Any]) -> dict[str, str]:
    out: dict[str, str] = {}
    for shard in manifest.get("shards") or []:
        if isinstance(shard, Mapping) and shard.get("table") and shard.get("path"):
            out[str(shard["table"])] = str(shard["path"])
    return out


def _execute_with_deadline(
    conn: Any,
    sql: str,
    params: Sequence[Any],
    *,
    timeout_seconds: float,
) -> Any:
    timer = threading.Timer(timeout_seconds, conn.interrupt)
    timer.daemon = True
    timer.start()
    try:
        return conn.execute(sql, list(params))
    except Exception as exc:
        if "interrupt" in str(exc).lower():
            raise SpeckleClientError(
                "query_timeout",
                f"DuckDB query exceeded {timeout_seconds:.1f}s deadline",
                retryable=True,
            ) from exc
        raise
    finally:
        timer.cancel()


def query_parquet_bundle(
    manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    dataset: str = "objects",
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
) -> dict[str, Any]:
    """Query a cached `speckle-bundle-spec` 1.5.0 bundle via locked DuckDB."""
    if dataset not in SUPPORTED_DATASETS:
        raise SpeckleClientError(
            "invalid_query",
            f"Unsupported dataset {dataset!r}; allowed: {sorted(SUPPORTED_DATASETS)}",
        )
    clamped_limit = max(1, min(int(limit), MAX_QUERY_LIMIT))
    parsed_filters = parse_structured_filters(filters)

    if any(f.op == "bbox_intersects" for f in parsed_filters):
        raise SpeckleClientError(
            "unsupported_query",
            "bbox_intersects requires decoded SGEO geometry bounds (not yet decoded in Phase 1)",
        )

    tmap = _table_map(manifest)
    required_for_dataset = {
        "objects": ["objects", "paths", "eav"],
        "properties": ["objects", "paths", "eav"],
        "relations": ["relations", "rel_types"],
        "nodes": ["nodes"],
    }[dataset]
    missing = [t for t in required_for_dataset if t not in tmap]
    if missing:
        raise SpeckleClientError(
            "incomplete_bundle",
            f"Bundle manifest missing tables {missing} for dataset {dataset!r}",
        )

    optional_type_tables = [t for t in ("object_type", "type_eav") if t in tmap]
    shard_paths = [Path(tmap[t]) for t in (*required_for_dataset, *optional_type_tables)]

    conn, canonical_shards, effective_limits = open_locked_duckdb(
        shard_paths, cache_root=bundle_dir
    )
    shard_by_table = dict(zip((*required_for_dataset, *optional_type_tables), canonical_shards))

    try:
        if dataset in {"objects", "properties"}:
            has_types = "object_type" in shard_by_table and "type_eav" in shard_by_table
            eav_cte = (
                "SELECT object_index, path_index, value_string, value_double, "
                "value_boolean, unit, internal_definition_name FROM read_parquet(?) "
                "UNION ALL "
                "SELECT ot.object_index, te.path_index, te.value_string, te.value_double, "
                "te.value_boolean, te.unit, te.internal_definition_name "
                "FROM read_parquet(?) ot JOIN read_parquet(?) te ON te.type_index = ot.type_index"
                if has_types
                else "SELECT object_index, path_index, value_string, value_double, "
                "value_boolean, unit, internal_definition_name FROM read_parquet(?)"
            )
            eav_params = (
                [shard_by_table["eav"], shard_by_table["object_type"], shard_by_table["type_eav"]]
                if has_types
                else [shard_by_table["eav"]]
            )

            if dataset == "properties":
                if columns:
                    unknown = [c for c in columns if c not in _PROPERTIES_COLUMNS]
                    if unknown:
                        raise SpeckleClientError("invalid_query", f"Unknown columns: {unknown}")
                    sel_cols = list(columns)
                else:
                    sel_cols = [
                        "bundleRowId",
                        "applicationId",
                        "path",
                        "valueString",
                        "valueDouble",
                        "valueBoolean",
                        "unit",
                    ]
                col_exprs = {
                    "bundleRowId": "o.object_index",
                    "applicationId": "o.application_id",
                    "path": "p.path",
                    "valueString": "e.value_string",
                    "valueDouble": "e.value_double",
                    "valueBoolean": "e.value_boolean",
                    "valueText": "COALESCE(e.value_string, CAST(e.value_double AS VARCHAR), CAST(e.value_boolean AS VARCHAR))",
                    "unit": "e.unit",
                    "internalDefinitionName": "e.internal_definition_name",
                }
                where_parts: list[str] = []
                where_params: list[Any] = []
                for f in parsed_filters:
                    assert f.field is not None
                    if f.field not in col_exprs:
                        raise SpeckleClientError(
                            "invalid_query",
                            f"Field {f.field!r} is not in allowlisted properties columns",
                        )
                    pred_sql, pvals = _compile_scalar_predicate(col_exprs[f.field], f.op, f.value)
                    where_parts.append(pred_sql)
                    where_params.extend(pvals)

                select_sql = ", ".join(f"{col_exprs[c]} AS {_quote_ident(c)}" for c in sel_cols)
                where_sql = (" WHERE " + " AND ".join(where_parts)) if where_parts else ""
                sql = (
                    "WITH objs AS (SELECT object_index, application_id FROM read_parquet(?)), "
                    "paths AS (SELECT path_index, path FROM read_parquet(?)), "
                    f"all_eav AS ({eav_cte}) "
                    f"SELECT {select_sql} FROM all_eav e "
                    "JOIN objs o ON o.object_index = e.object_index "
                    "JOIN paths p ON p.path_index = e.path_index"
                    f"{where_sql} ORDER BY o.object_index, p.path LIMIT ?"
                )
                params = [shard_by_table["objects"], shard_by_table["paths"], *eav_params, *where_params, clamped_limit + 1]
                cur = _execute_with_deadline(conn, sql, params, timeout_seconds=timeout_seconds)
                rows, truncated, truncated_reason = _fetch_bounded_rows(
                    cur, limit=clamped_limit, max_bytes=max_response_bytes
                )
                return {
                    "readerFormat": "parquet_v4",
                    "dataset": "properties",
                    "supportedFilters": sorted(SUPPORTED_OPERATORS - {"bbox_intersects"}),
                    "supportedRelations": ["typed_relations"],
                    "effectiveLimits": effective_limits,
                    "rows": rows,
                    "count": len(rows),
                    "truncated": truncated,
                    "truncatedReason": truncated_reason,
                }

            # dataset == "objects": query eav.objects and match filters on identity or EAV paths
            where_parts = []
            where_params = []
            for f in parsed_filters:
                assert f.field is not None
                if f.field == "bundleRowId":
                    pred_sql, pvals = _compile_scalar_predicate("o.object_index", f.op, f.value)
                    where_parts.append(pred_sql)
                    where_params.extend(pvals)
                elif f.field == "applicationId":
                    pred_sql, pvals = _compile_scalar_predicate("o.application_id", f.op, f.value)
                    where_parts.append(pred_sql)
                    where_params.extend(pvals)
                else:
                    val_expr = (
                        "e.value_double"
                        if isinstance(f.value, (int, float)) and not isinstance(f.value, bool)
                        else (
                            "e.value_boolean"
                            if isinstance(f.value, bool)
                            else "COALESCE(e.value_string, CAST(e.value_double AS VARCHAR), CAST(e.value_boolean AS VARCHAR))"
                        )
                    )
                    pred_sql, pvals = _compile_scalar_predicate(val_expr, f.op, f.value)
                    where_parts.append(
                        "EXISTS (SELECT 1 FROM all_eav e JOIN paths p ON p.path_index = e.path_index "
                        f"WHERE e.object_index = o.object_index AND p.path = ? AND {pred_sql})"
                    )
                    where_params.append(f.field)
                    where_params.extend(pvals)

            where_sql = (" WHERE " + " AND ".join(where_parts)) if where_parts else ""
            obj_sql = (
                "WITH objs AS (SELECT object_index, application_id FROM read_parquet(?)), "
                "paths AS (SELECT path_index, path FROM read_parquet(?)), "
                f"all_eav AS ({eav_cte}) "
                "SELECT o.object_index AS bundleRowId, o.application_id AS applicationId "
                f"FROM objs o{where_sql} ORDER BY o.object_index LIMIT ?"
            )
            obj_params = [shard_by_table["objects"], shard_by_table["paths"], *eav_params, *where_params, clamped_limit + 1]
            cur = _execute_with_deadline(conn, obj_sql, obj_params, timeout_seconds=timeout_seconds)
            obj_rows, obj_truncated, obj_trunc_reason = _fetch_bounded_rows(
                cur, limit=clamped_limit, max_bytes=max_response_bytes
            )

            if obj_rows:
                matched_ids = [int(r["bundleRowId"]) for r in obj_rows]
                placeholders = ", ".join("?" for _ in matched_ids)
                prop_sql = (
                    "WITH paths AS (SELECT path_index, path FROM read_parquet(?)), "
                    f"all_eav AS ({eav_cte}) "
                    "SELECT e.object_index, p.path, e.value_string, e.value_double, e.value_boolean, e.unit "
                    "FROM all_eav e JOIN paths p ON p.path_index = e.path_index "
                    f"WHERE e.object_index IN ({placeholders})"
                )
                prop_params = [shard_by_table["paths"], *eav_params, *matched_ids]
                pcur = _execute_with_deadline(conn, prop_sql, prop_params, timeout_seconds=timeout_seconds)
                props_by_obj: dict[int, dict[str, Any]] = {oid: {} for oid in matched_ids}
                while True:
                    batch = pcur.fetchmany(200)
                    if not batch:
                        break
                    for oid, ppath, v_str, v_dbl, v_bool, v_unit in batch:
                        val = v_str if v_str is not None else (v_dbl if v_dbl is not None else v_bool)
                        props_by_obj[int(oid)][str(ppath)] = val
                        if v_unit is not None and str(ppath) == "units":
                            props_by_obj[int(oid)]["units"] = v_unit

                enriched: list[dict[str, Any]] = []
                for r in obj_rows:
                    oid = int(r["bundleRowId"])
                    merged = {**props_by_obj.get(oid, {}), **r}
                    if columns:
                        merged = {c: merged.get(c) for c in columns}
                    enriched.append(merged)
                obj_rows, byte_trunc, byte_reason = _truncate_rows_to_bytes(
                    enriched, limit=clamped_limit, max_bytes=max_response_bytes
                )
                if byte_trunc:
                    obj_truncated = True
                    obj_trunc_reason = byte_reason

            return {
                "readerFormat": "parquet_v4",
                "dataset": "objects",
                "supportedFilters": sorted(SUPPORTED_OPERATORS - {"bbox_intersects"}),
                "supportedRelations": ["typed_relations"],
                "effectiveLimits": effective_limits,
                "rows": obj_rows,
                "count": len(obj_rows),
                "truncated": obj_truncated,
                "truncatedReason": obj_trunc_reason,
            }

        if dataset == "relations":
            if columns:
                unknown = [c for c in columns if c not in _RELATIONS_COLUMNS]
                if unknown:
                    raise SpeckleClientError("invalid_query", f"Unknown columns: {unknown}")
                sel_cols = list(columns)
            else:
                sel_cols = ["rel", "relName", "srcNs", "dstNs", "src", "dst", "ord"]
            col_exprs = {
                "rel": "r.rel",
                "relName": "rt.name",
                "srcNs": "rt.src_ns",
                "dstNs": "rt.dst_ns",
                "src": "r.src",
                "dst": "r.dst",
                "ord": "r.ord",
            }
            where_parts = []
            where_params = []
            for f in parsed_filters:
                assert f.field is not None
                if f.field not in col_exprs:
                    raise SpeckleClientError(
                        "invalid_query", f"Field {f.field!r} not in allowlisted relations columns"
                    )
                pred_sql, pvals = _compile_scalar_predicate(col_exprs[f.field], f.op, f.value)
                where_parts.append(pred_sql)
                where_params.extend(pvals)

            select_sql = ", ".join(f"{col_exprs[c]} AS {_quote_ident(c)}" for c in sel_cols)
            where_sql = (" WHERE " + " AND ".join(where_parts)) if where_parts else ""
            sql = (
                "WITH rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                "rtypes AS (SELECT rel, name, src_ns, dst_ns FROM read_parquet(?)) "
                f"SELECT {select_sql} FROM rels r LEFT JOIN rtypes rt ON rt.rel = r.rel"
                f"{where_sql} LIMIT ?"
            )
            params = [shard_by_table["relations"], shard_by_table["rel_types"], *where_params, clamped_limit + 1]
            cur = _execute_with_deadline(conn, sql, params, timeout_seconds=timeout_seconds)
            rows, truncated, truncated_reason = _fetch_bounded_rows(
                cur, limit=clamped_limit, max_bytes=max_response_bytes
            )
            return {
                "readerFormat": "parquet_v4",
                "dataset": "relations",
                "supportedFilters": sorted(SUPPORTED_OPERATORS - {"bbox_intersects"}),
                "supportedRelations": ["typed_relations"],
                "effectiveLimits": effective_limits,
                "rows": rows,
                "count": len(rows),
                "truncated": truncated,
                "truncatedReason": truncated_reason,
            }

        # dataset == "nodes"
        if columns:
            unknown = [c for c in columns if c not in _NODES_COLUMNS]
            if unknown:
                raise SpeckleClientError("invalid_query", f"Unknown columns: {unknown}")
            sel_cols = list(columns)
        else:
            sel_cols = ["id", "kind", "name", "def_ref", "transform", "units", "subtype", "elevation"]
        where_parts = []
        where_params = []
        for f in parsed_filters:
            assert f.field is not None
            if f.field not in _NODES_COLUMNS:
                raise SpeckleClientError(
                    "invalid_query", f"Field {f.field!r} not in allowlisted nodes columns"
                )
            pred_sql, pvals = _compile_scalar_predicate(_quote_ident(f.field), f.op, f.value)
            where_parts.append(pred_sql)
            where_params.extend(pvals)
        select_sql = ", ".join(_quote_ident(c) for c in sel_cols)
        where_sql = (" WHERE " + " AND ".join(where_parts)) if where_parts else ""
        sql = f"SELECT {select_sql} FROM read_parquet(?){where_sql} ORDER BY id LIMIT ?"
        params = [shard_by_table["nodes"], *where_params, clamped_limit + 1]
        cur = _execute_with_deadline(conn, sql, params, timeout_seconds=timeout_seconds)
        rows, truncated, truncated_reason = _fetch_bounded_rows(
            cur, limit=clamped_limit, max_bytes=max_response_bytes
        )
        return {
            "readerFormat": "parquet_v4",
            "dataset": "nodes",
            "supportedFilters": sorted(SUPPORTED_OPERATORS - {"bbox_intersects"}),
            "supportedRelations": ["typed_relations"],
            "effectiveLimits": effective_limits,
            "rows": rows,
            "count": len(rows),
            "truncated": truncated,
            "truncatedReason": truncated_reason,
        }
    finally:
        conn.close()


def flatten_legacy_object_tree(root_object: Mapping[str, Any]) -> list[dict[str, Any]]:
    """Flatten a GraphQL legacy object + paginated children response into queryable element dicts."""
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
    dataset: str = "objects",
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
) -> dict[str, Any]:
    """Run structured filters over a legacy GraphQL object tree."""
    if dataset != "objects":
        raise SpeckleClientError(
            "unsupported_format",
            f"Legacy GraphQL reader supports only dataset='objects', not {dataset!r}",
        )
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

    source_truncated = bool(root_object.get("childrenTruncated", False))
    rows, byte_or_row_truncated, trunc_reason = _truncate_rows_to_bytes(
        matched, limit=clamped_limit, max_bytes=max_response_bytes
    )
    truncated = source_truncated or byte_or_row_truncated
    if source_truncated and not trunc_reason:
        trunc_reason = "source_children_truncated"

    return {
        "readerFormat": "graphql_legacy",
        "dataset": "objects",
        "supportedFilters": sorted(SUPPORTED_OPERATORS),
        "supportedRelations": ["children"],
        "rows": rows,
        "count": len(rows),
        "truncated": truncated,
        "truncatedReason": trunc_reason,
    }
