"""Structured-filter query engine over hardened DuckDB Parquet bundles and legacy GraphQL."""

from __future__ import annotations

import json
import math
import threading
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Mapping, Sequence

from .client import SpeckleClientError
from .paths import assert_contained_regular_file
from .sgeo import decode_sgeo_to_lightweight, is_sgeo_blob, merge_lightweight_geometries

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


def _eav_value_expr_for_filter(filt: StructuredFilter) -> str:
    """Choose the EAV column expression from all operand values (not outer list type)."""
    samples = list(filt.value) if filt.op in ("in", "between") else [filt.value]
    if samples and all(isinstance(v, bool) for v in samples):
        return "e.value_boolean"
    if samples and all(
        isinstance(v, (int, float)) and not isinstance(v, bool) for v in samples
    ):
        return "e.value_double"
    return "COALESCE(e.value_string, CAST(e.value_double AS VARCHAR), CAST(e.value_boolean AS VARCHAR))"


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


def _rendered_mcp_row_bytes(row: Mapping[str, Any], *, indent_spaces: int = 4) -> int:
    """Measure exact ASCII-escaped indented JSON byte length matching server.py `_format_tool_result`."""
    dumped = json.dumps(row, indent=2, default=str, ensure_ascii=True)
    line_count = dumped.count("\n") + 1
    return len(dumped.encode("ascii")) + (indent_spaces * line_count) + 2


def _check_deadline(deadline: float, timeout_seconds: float) -> None:
    if time.monotonic() >= deadline:
        raise SpeckleClientError(
            "query_timeout",
            f"DuckDB query exceeded {timeout_seconds:.1f}s deadline",
            retryable=True,
        )


def _fetchmany_with_deadline(
    cursor: Any,
    size: int,
    *,
    deadline: float | None,
    timeout_seconds: float,
) -> list[Any]:
    if deadline is not None:
        _check_deadline(deadline, timeout_seconds)
    try:
        batch = cursor.fetchmany(size)
    except Exception as exc:
        if "interrupt" in str(exc).lower() or (
            deadline is not None and time.monotonic() >= deadline
        ):
            raise SpeckleClientError(
                "query_timeout",
                f"DuckDB query exceeded {timeout_seconds:.1f}s deadline",
                retryable=True,
            ) from exc
        raise SpeckleClientError(
            "invalid_query",
            f"DuckDB fetch failed ({type(exc).__name__})",
        ) from exc
    if deadline is not None:
        _check_deadline(deadline, timeout_seconds)
    return batch


def _fetch_bounded_rows(
    cursor: Any,
    *,
    limit: int,
    max_bytes: int,
    envelope_overhead_bytes: int = 0,
    deadline: float | None = None,
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
    project_row: Callable[[dict[str, Any]], dict[str, Any]] | None = None,
) -> tuple[list[dict[str, Any]], bool, str | None]:
    """Stream rows via `fetchmany`, enforcing `limit`, exact rendered `max_bytes`, and deadline."""
    col_names = [d[0] for d in cursor.description]
    kept: list[dict[str, Any]] = []
    used = envelope_overhead_bytes + (4 if envelope_overhead_bytes > 0 else 20)
    truncated = False
    truncated_reason: str | None = None

    while True:
        batch = _fetchmany_with_deadline(
            cursor, 50, deadline=deadline, timeout_seconds=timeout_seconds
        )
        if not batch:
            break
        for raw_row in batch:
            if deadline is not None:
                _check_deadline(deadline, timeout_seconds)
            if len(kept) >= limit:
                truncated = True
                truncated_reason = "row_limit"
                return kept, truncated, truncated_reason
            row = dict(zip(col_names, raw_row))
            if project_row is not None:
                row = project_row(row)
            encoded_len = _rendered_mcp_row_bytes(row)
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
    envelope_overhead_bytes: int = 0,
) -> tuple[list[dict[str, Any]], bool, str | None]:
    kept: list[dict[str, Any]] = []
    used = envelope_overhead_bytes + (4 if envelope_overhead_bytes > 0 else 20)
    for row in rows:
        if len(kept) >= limit:
            return kept, True, "row_limit"
        encoded_len = _rendered_mcp_row_bytes(row)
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


def _execute_sql(
    conn: Any,
    sql: str,
    params: Sequence[Any],
    *,
    deadline: float,
    timeout_seconds: float,
) -> Any:
    _check_deadline(deadline, timeout_seconds)
    try:
        cur = conn.execute(sql, list(params))
    except Exception as exc:
        if "interrupt" in str(exc).lower() or time.monotonic() >= deadline:
            raise SpeckleClientError(
                "query_timeout",
                f"DuckDB query exceeded {timeout_seconds:.1f}s deadline",
                retryable=True,
            ) from exc
        raise SpeckleClientError(
            "invalid_query",
            f"DuckDB query failed ({type(exc).__name__})",
        ) from exc
    _check_deadline(deadline, timeout_seconds)
    return cur


def query_parquet_bundle(
    manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    dataset: str = "objects",
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
    envelope_overhead_bytes: int = 0,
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

    deadline = time.monotonic() + max(0.05, float(timeout_seconds))
    deadline_timer = threading.Timer(max(0.05, float(timeout_seconds)), conn.interrupt)
    deadline_timer.daemon = True
    deadline_timer.start()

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
                cur = _execute_sql(conn, sql, params, deadline=deadline, timeout_seconds=timeout_seconds)
                rows, truncated, truncated_reason = _fetch_bounded_rows(
                    cur,
                    limit=clamped_limit,
                    max_bytes=max_response_bytes,
                    envelope_overhead_bytes=envelope_overhead_bytes,
                    deadline=deadline,
                    timeout_seconds=timeout_seconds,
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
                    val_expr = _eav_value_expr_for_filter(f)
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
            cur = _execute_sql(conn, obj_sql, obj_params, deadline=deadline, timeout_seconds=timeout_seconds)

            col_projection = list(columns) if columns else None
            extra_prop_cols = (
                [c for c in col_projection if c not in {"bundleRowId", "applicationId"}]
                if col_projection is not None
                else None
            )

            # Identity-only projection needs zero EAV property enrichment
            if extra_prop_cols is not None and not extra_prop_cols:
                obj_rows, obj_truncated, obj_trunc_reason = _fetch_bounded_rows(
                    cur,
                    limit=clamped_limit,
                    max_bytes=max_response_bytes,
                    envelope_overhead_bytes=envelope_overhead_bytes,
                    deadline=deadline,
                    timeout_seconds=timeout_seconds,
                    project_row=lambda r: {c: r.get(c) for c in col_projection},
                )
            else:
                # Fetch bounded identity candidates, then stream sorted EAV enrichment under the single budget/deadline
                cand_rows: list[dict[str, Any]] = []
                obj_truncated = False
                obj_trunc_reason: str | None = None
                while True:
                    batch = _fetchmany_with_deadline(
                        cur, 50, deadline=deadline, timeout_seconds=timeout_seconds
                    )
                    if not batch:
                        break
                    for raw_row in batch:
                        if len(cand_rows) >= clamped_limit:
                            obj_truncated = True
                            obj_trunc_reason = "row_limit"
                            break
                        cand_rows.append({"bundleRowId": raw_row[0], "applicationId": raw_row[1]})
                    if obj_truncated:
                        break

                if not cand_rows:
                    obj_rows = []
                else:
                    matched_ids = [int(r["bundleRowId"]) for r in cand_rows]
                    placeholders = ", ".join("?" for _ in matched_ids)
                    path_filter_sql = ""
                    extra_params: list[Any] = []
                    if extra_prop_cols:
                        path_placeholders = ", ".join("?" for _ in extra_prop_cols)
                        path_filter_sql = f" AND p.path IN ({path_placeholders})"
                        extra_params.extend(extra_prop_cols)

                    prop_sql = (
                        "WITH paths AS (SELECT path_index, path FROM read_parquet(?)), "
                        f"all_eav AS ({eav_cte}) "
                        "SELECT e.object_index, p.path, e.value_string, e.value_double, e.value_boolean, e.unit "
                        "FROM all_eav e JOIN paths p ON p.path_index = e.path_index "
                        f"WHERE e.object_index IN ({placeholders}){path_filter_sql} "
                        "ORDER BY e.object_index, p.path"
                    )
                    prop_params = [shard_by_table["paths"], *eav_params, *matched_ids, *extra_params]
                    pcur = _execute_sql(conn, prop_sql, prop_params, deadline=deadline, timeout_seconds=timeout_seconds)

                    obj_rows = []
                    used_bytes = envelope_overhead_bytes + (4 if envelope_overhead_bytes > 0 else 20)
                    pos = 0
                    cur_props: dict[str, Any] = {}
                    prop_count_for_cur = 0
                    budget_exhausted = False

                    def _emit_object(cand: dict[str, Any], props: dict[str, Any]) -> bool:
                        nonlocal used_bytes, obj_truncated, obj_trunc_reason
                        merged = {**props, **cand}
                        if col_projection is not None:
                            merged = {c: merged.get(c) for c in col_projection}
                        item_bytes = _rendered_mcp_row_bytes(merged)
                        if used_bytes + item_bytes > max_response_bytes:
                            obj_truncated = True
                            obj_trunc_reason = (
                                "row_exceeds_max_response_bytes" if not obj_rows else "byte_limit"
                            )
                            return False
                        obj_rows.append(merged)
                        used_bytes += item_bytes
                        return True

                    while not budget_exhausted:
                        pbatch = _fetchmany_with_deadline(
                            pcur, 100, deadline=deadline, timeout_seconds=timeout_seconds
                        )
                        if not pbatch:
                            break
                        for raw_oid, ppath, v_str, v_dbl, v_bool, v_unit in pbatch:
                            _check_deadline(deadline, timeout_seconds)
                            oid = int(raw_oid)
                            while pos < len(cand_rows) and int(cand_rows[pos]["bundleRowId"]) < oid:
                                if not _emit_object(cand_rows[pos], cur_props):
                                    budget_exhausted = True
                                    break
                                cur_props = {}
                                prop_count_for_cur = 0
                                pos += 1
                            if budget_exhausted or pos >= len(cand_rows):
                                budget_exhausted = True
                                break
                            if int(cand_rows[pos]["bundleRowId"]) != oid:
                                continue
                            val = v_str if v_str is not None else (v_dbl if v_dbl is not None else v_bool)
                            cur_props[str(ppath)] = val
                            if v_unit is not None and str(ppath) == "units":
                                cur_props["units"] = v_unit
                            prop_count_for_cur += 1
                            if prop_count_for_cur % 25 == 0:
                                preview = {**cur_props, **cand_rows[pos]}
                                if col_projection is not None:
                                    preview = {c: preview.get(c) for c in col_projection}
                                if used_bytes + _rendered_mcp_row_bytes(preview) > max_response_bytes:
                                    obj_truncated = True
                                    obj_trunc_reason = (
                                        "row_exceeds_max_response_bytes" if not obj_rows else "byte_limit"
                                    )
                                    budget_exhausted = True
                                    break

                    while not budget_exhausted and pos < len(cand_rows):
                        _check_deadline(deadline, timeout_seconds)
                        if not _emit_object(cand_rows[pos], cur_props):
                            break
                        cur_props = {}
                        pos += 1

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
            cur = _execute_sql(conn, sql, params, deadline=deadline, timeout_seconds=timeout_seconds)
            rows, truncated, truncated_reason = _fetch_bounded_rows(
                cur,
                limit=clamped_limit,
                max_bytes=max_response_bytes,
                envelope_overhead_bytes=envelope_overhead_bytes,
                deadline=deadline,
                timeout_seconds=timeout_seconds,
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
        cur = _execute_sql(conn, sql, params, deadline=deadline, timeout_seconds=timeout_seconds)
        rows, truncated, truncated_reason = _fetch_bounded_rows(
            cur,
            limit=clamped_limit,
            max_bytes=max_response_bytes,
            envelope_overhead_bytes=envelope_overhead_bytes,
            deadline=deadline,
            timeout_seconds=timeout_seconds,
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
        deadline_timer.cancel()
        conn.close()


_STRUCTURAL_LEGACY_KEYS = frozenset(
    {"id", "speckleType", "speckle_type", "applicationId", "bbox", "displayValue", "children", "__closure", "transform"}
)


def _flatten_legacy_props(
    mapping: Mapping[str, Any],
    *,
    prefix: str = "",
    out: dict[str, Any],
    depth: int = 0,
    max_depth: int = 5,
) -> None:
    if depth >= max_depth:
        return
    for key, value in mapping.items():
        if depth == 0 and key in _STRUCTURAL_LEGACY_KEYS:
            continue
        full_key = f"{prefix}.{key}" if prefix else str(key)
        if isinstance(value, Mapping):
            _flatten_legacy_props(
                value, prefix=full_key, out=out, depth=depth + 1, max_depth=max_depth
            )
        elif not isinstance(value, list):
            if full_key not in out:
                out[full_key] = value


def _vec3(mapping: Any) -> tuple[float, float, float] | None:
    if not isinstance(mapping, Mapping):
        return None
    if not {"x", "y", "z"} <= set(mapping):
        return None
    try:
        return float(mapping["x"]), float(mapping["y"]), float(mapping["z"])
    except (TypeError, ValueError):
        return None


def _norm_vec3(v: tuple[float, float, float]) -> tuple[float, float, float] | None:
    length = math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])
    if length <= 1e-12:
        return None
    return v[0] / length, v[1] / length, v[2] / length


def _interval(mapping: Any) -> tuple[float, float] | None:
    if not isinstance(mapping, Mapping):
        return None
    if "start" not in mapping or "end" not in mapping:
        return None
    try:
        s, e = float(mapping["start"]), float(mapping["end"])
    except (TypeError, ValueError):
        return None
    return (s, e) if s <= e else (e, s)


def _decode_legacy_bbox(bbox: Mapping[str, Any]) -> dict[str, float] | None:
    min_pt = _vec3(bbox.get("min"))
    max_pt = _vec3(bbox.get("max"))
    if min_pt is not None and max_pt is not None:
        return {
            "minX": min(min_pt[0], max_pt[0]),
            "minY": min(min_pt[1], max_pt[1]),
            "minZ": min(min_pt[2], max_pt[2]),
            "maxX": max(min_pt[0], max_pt[0]),
            "maxY": max(min_pt[1], max_pt[1]),
            "maxZ": max(min_pt[2], max_pt[2]),
        }

    # Decode Speckle `Objects.Geometry.Box` (`basePlane` + `xSize`/`ySize`/`zSize` intervals)
    plane = bbox.get("basePlane")
    xs = _interval(bbox.get("xSize"))
    ys = _interval(bbox.get("ySize"))
    zs = _interval(bbox.get("zSize"))
    if isinstance(plane, Mapping) and xs is not None and ys is not None and zs is not None:
        origin = _vec3(plane.get("origin"))
        xdir = _vec3(plane.get("xdir"))
        ydir = _vec3(plane.get("ydir"))
        normal = _vec3(plane.get("normal"))
        if origin is not None and xdir is not None and ydir is not None and normal is not None:
            ux = _norm_vec3(xdir)
            uy = _norm_vec3(ydir)
            uz = _norm_vec3(normal)
            if ux is not None and uy is not None and uz is not None:
                # Bottom face z0: (00),(10),(11),(01); Top face z1: (00),(10),(11),(01)
                corner_offsets = [
                    (xs[0], ys[0], zs[0]),
                    (xs[1], ys[0], zs[0]),
                    (xs[1], ys[1], zs[0]),
                    (xs[0], ys[1], zs[0]),
                    (xs[0], ys[0], zs[1]),
                    (xs[1], ys[0], zs[1]),
                    (xs[1], ys[1], zs[1]),
                    (xs[0], ys[1], zs[1]),
                ]
                corners = [
                    (
                        origin[0] + dx * ux[0] + dy * uy[0] + dz * uz[0],
                        origin[1] + dx * ux[1] + dy * uy[1] + dz * uz[1],
                        origin[2] + dx * ux[2] + dy * uy[2] + dz * uz[2],
                    )
                    for dx, dy, dz in corner_offsets
                ]
                return {
                    "minX": min(c[0] for c in corners),
                    "minY": min(c[1] for c in corners),
                    "minZ": min(c[2] for c in corners),
                    "maxX": max(c[0] for c in corners),
                    "maxY": max(c[1] for c in corners),
                    "maxZ": max(c[2] for c in corners),
                    "_orientedCorners": [[c[0], c[1], c[2]] for c in corners],
                }
    return None


def _extract_legacy_curve_points(data: Mapping[str, Any]) -> list[list[float]] | None:
    for key in ("points", "vertices", "controlPoints"):
        seq = data.get(key)
        if not isinstance(seq, Sequence) or isinstance(seq, (str, bytes)):
            continue
        pts: list[list[float]] = []
        valid = True
        for item in seq:
            v = _vec3(item)
            if v is not None:
                pts.append([v[0], v[1], v[2]])
            elif isinstance(item, Sequence) and not isinstance(item, (str, bytes)) and len(item) >= 3:
                try:
                    pts.append([float(item[0]), float(item[1]), float(item[2])])
                except (TypeError, ValueError):
                    valid = False
                    break
            else:
                valid = False
                break
        if valid and len(pts) >= 2:
            return pts
    raw_val = data.get("value")
    if isinstance(raw_val, Sequence) and not isinstance(raw_val, (str, bytes)) and len(raw_val) >= 6 and len(raw_val) % 3 == 0:
        if all(isinstance(n, (int, float)) and not isinstance(n, bool) for n in raw_val):
            return [[float(raw_val[i]), float(raw_val[i + 1]), float(raw_val[i + 2])] for i in range(0, len(raw_val), 3)]
    return None


def _is_structural_container_type(speckle_type: str) -> bool:
    st = speckle_type.strip().lower()
    if not st:
        return False
    return (
        st == "collection"
        or st.endswith(".collection")
        or st == "commit"
        or st.endswith(".commit")
        or st.endswith(".datanode")
        or "speckle.core.models.collection" in st
    )


def flatten_legacy_object_tree(root_object: Mapping[str, Any]) -> list[dict[str, Any]]:
    """Flatten a GraphQL legacy object + paginated children response into queryable element dicts."""
    rows: list[dict[str, Any]] = []
    queue: list[tuple[Mapping[str, Any], str | None]] = [(root_object, None)]
    seen_ids: set[str] = set()

    while queue:
        node, inherited_units = queue.pop(0)
        obj_id = str(node.get("id") or "")
        if obj_id and obj_id in seen_ids:
            continue
        if obj_id:
            seen_ids.add(obj_id)

        data = node.get("data") if isinstance(node.get("data"), Mapping) else {}
        speckle_type = str(node.get("speckleType") or data.get("speckle_type") or "")
        node_units = data.get("units") or inherited_units
        row: dict[str, Any] = {
            "legacyObjectId": obj_id or str(data.get("id") or ""),
            "speckleType": speckle_type,
            "applicationId": data.get("applicationId") or node.get("applicationId"),
        }
        _flatten_legacy_props(data, out=row)
        for sentinel in ("_isContainer", "_orientedCorners", "_pullCurvePoints", "_unsupportedBbox"):
            row.pop(sentinel, None)
        raw_tf = data.get("transform") if "transform" in data else node.get("transform")
        if raw_tf is not None:
            if isinstance(raw_tf, Mapping) and raw_tf.get("matrix") is not None:
                row["transform"] = raw_tf["matrix"]
                if raw_tf.get("units") is not None and not row.get("transformUnits"):
                    row["transformUnits"] = str(raw_tf["units"])
            else:
                row["transform"] = raw_tf
        if node_units is not None and not row.get("units"):
            row["units"] = str(node_units)
        curve_pts = _extract_legacy_curve_points(data)
        if curve_pts is not None:
            row["_pullCurvePoints"] = curve_pts
        children = node.get("children")
        has_geom = any(
            data.get(k) is not None
            for k in ("bbox", "start", "end", "baseLine", "line", "elevation")
        ) or curve_pts is not None
        if _is_structural_container_type(speckle_type) and not has_geom:
            row["_isContainer"] = True
        bbox = data.get("bbox")
        if bbox is not None:
            decoded = _decode_legacy_bbox(bbox) if isinstance(bbox, Mapping) else None
            if decoded is not None:
                if "_orientedCorners" in decoded:
                    row["_orientedCorners"] = decoded.pop("_orientedCorners")
                row.update(decoded)
            else:
                row["_unsupportedBbox"] = True
        rows.append(row)

        if isinstance(children, Mapping):
            for child in children.get("objects") or []:
                if isinstance(child, Mapping):
                    queue.append((child, str(node_units) if node_units else None))
    return rows


_UNIT_ALIASES_TO_METERS = {
    "m": 1.0,
    "meter": 1.0,
    "meters": 1.0,
    "metre": 1.0,
    "metres": 1.0,
    "cm": 0.01,
    "centimeter": 0.01,
    "centimeters": 0.01,
    "centimetre": 0.01,
    "centimetres": 0.01,
    "mm": 0.001,
    "millimeter": 0.001,
    "millimeters": 0.001,
    "millimetre": 0.001,
    "millimetres": 0.001,
    "km": 1000.0,
    "kilometer": 1000.0,
    "kilometers": 1000.0,
    "kilometre": 1000.0,
    "kilometres": 1000.0,
    "ft": 0.3048,
    "foot": 0.3048,
    "feet": 0.3048,
    "in": 0.0254,
    "inch": 0.0254,
    "inches": 0.0254,
    "yd": 0.9144,
    "yard": 0.9144,
    "yards": 0.9144,
    "mi": 1609.344,
    "mile": 1609.344,
    "miles": 1609.344,
}


def unit_to_meters(unit: str | None) -> float:
    """Resolve a required Rhino/Speckle unit name to meters; fail closed if unknown."""
    if not unit or not str(unit).strip():
        raise SpeckleClientError("missing_units", "Unit name is required for geometric scaling")
    key = str(unit).strip().lower()
    if key in _UNIT_ALIASES_TO_METERS:
        return _UNIT_ALIASES_TO_METERS[key]
    raise SpeckleClientError("unsupported_units", f"Unsupported length unit {unit!r}")


def parse_transform_matrix(elem: Mapping[str, Any], *, key: str = "transform") -> list[float] | None:
    raw_tf = elem.get(key)
    if raw_tf is None:
        return None
    if isinstance(raw_tf, bool):
        raise SpeckleClientError("invalid_transform_matrix", "Transform matrix cannot be boolean")
    if isinstance(raw_tf, str):
        stripped = raw_tf.strip()
        if not stripped:
            return None
        if stripped.startswith("["):
            try:
                raw_tf = json.loads(stripped)
            except Exception as exc:
                raise SpeckleClientError(
                    "invalid_transform_matrix",
                    f"Malformed JSON transform matrix: {exc}",
                ) from exc
        else:
            try:
                raw_tf = [float(p.strip()) for p in stripped.split(",") if p.strip()]
            except ValueError as exc:
                raise SpeckleClientError(
                    "invalid_transform_matrix",
                    f"Malformed CSV transform matrix: {exc}",
                ) from exc
    if (
        not isinstance(raw_tf, Sequence)
        or isinstance(raw_tf, (str, bytes, bytearray))
        or len(raw_tf) != 16
    ):
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Expected 4x4 transform matrix with exactly 16 numeric entries",
        )
    vals: list[float] = []
    for entry in raw_tf:
        if isinstance(entry, bool):
            raise SpeckleClientError("invalid_transform_matrix", "Transform matrix entries must be numeric")
        try:
            fval = float(entry)
        except (TypeError, ValueError) as exc:
            raise SpeckleClientError("invalid_transform_matrix", f"Invalid transform matrix entry: {exc}") from exc
        if not math.isfinite(fval):
            raise SpeckleClientError("invalid_transform_matrix", "Transform matrix contains non-finite value")
        vals.append(fval)
    return vals


def apply_matrix4(pt: tuple[float, float, float], mat: Sequence[Any]) -> tuple[float, float, float]:
    m = [float(x) for x in mat]
    x, y, z = pt
    w = m[12] * x + m[13] * y + m[14] * z + m[15]
    if abs(w) < 1e-12:
        w = 1.0
    return (
        (m[0] * x + m[1] * y + m[2] * z + m[3]) / w,
        (m[4] * x + m[5] * y + m[6] * z + m[7]) / w,
        (m[8] * x + m[9] * y + m[10] * z + m[11]) / w,
    )


def apply_matrix4_in_units(
    pt: tuple[float, float, float],
    mat: Sequence[float],
    *,
    tf_units: str | None,
    target_units: str,
) -> tuple[float, float, float]:
    scaled_mat = list(mat)
    if tf_units and str(tf_units).strip():
        tf_m = unit_to_meters(str(tf_units))
        dst_m = unit_to_meters(target_units)
        factor = tf_m / dst_m
        if abs(factor - 1.0) > 1e-12:
            scaled_mat[3] *= factor
            scaled_mat[7] *= factor
            scaled_mat[11] *= factor
            if scaled_mat[12]:
                scaled_mat[12] /= factor
            if scaled_mat[13]:
                scaled_mat[13] /= factor
            if scaled_mat[14]:
                scaled_mat[14] /= factor
    return apply_matrix4(pt, scaled_mat)


def _matches_legacy_filter(row: Mapping[str, Any], filt: StructuredFilter) -> bool:
    if filt.op == "bbox_intersects":
        corners: list[tuple[float, float, float]] | None = None
        if isinstance(row.get("corners"), Sequence) and len(row["corners"]) == 8:
            try:
                corners = [
                    (float(p[0]), float(p[1]), float(p[2]))
                    for p in row["corners"]
                    if isinstance(p, Sequence) and len(p) >= 3
                ]
                if len(corners) != 8:
                    corners = None
            except (TypeError, ValueError):
                corners = None
        if corners is None and {"minX", "minY", "minZ", "maxX", "maxY", "maxZ"} <= set(row):
            x0, y0, z0 = float(row["minX"]), float(row["minY"]), float(row["minZ"])
            x1, y1, z1 = float(row["maxX"]), float(row["maxY"]), float(row["maxZ"])
            corners = [
                (x0, y0, z0),
                (x1, y0, z0),
                (x1, y1, z0),
                (x0, y1, z0),
                (x0, y0, z1),
                (x1, y0, z1),
                (x1, y1, z1),
                (x0, y1, z1),
            ]
        if corners is None:
            return False
        obj_tf = parse_transform_matrix(row, key="transform")
        place_tf = parse_transform_matrix(row, key="placementTransform")
        if obj_tf is not None or place_tf is not None:
            elem_u = str(row.get("units") or "m")
            obj_u = str(row["transformUnits"]) if row.get("transformUnits") else None
            place_u = str(row["placementTransformUnits"]) if row.get("placementTransformUnits") else None
            transformed_corners: list[tuple[float, float, float]] = []
            for pt in corners:
                cur = pt
                if obj_tf is not None:
                    cur = apply_matrix4_in_units(cur, obj_tf, tf_units=obj_u, target_units=elem_u)
                if place_tf is not None:
                    cur = apply_matrix4_in_units(cur, place_tf, tf_units=place_u, target_units=elem_u)
                transformed_corners.append(cur)
            corners = transformed_corners
        r_min_x = min(c[0] for c in corners)
        r_min_y = min(c[1] for c in corners)
        r_min_z = min(c[2] for c in corners)
        r_max_x = max(c[0] for c in corners)
        r_max_y = max(c[1] for c in corners)
        r_max_z = max(c[2] for c in corners)
        bmin, bmax = filt.value["min"], filt.value["max"]
        return (
            r_max_x >= bmin[0]
            and r_min_x <= bmax[0]
            and r_max_y >= bmin[1]
            and r_min_y <= bmax[1]
            and r_max_z >= bmin[2]
            and r_min_z <= bmax[2]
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
    envelope_overhead_bytes: int = 0,
    include_pull_geometry: bool = False,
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
    has_bbox_filter = any(f.op == "bbox_intersects" for f in parsed_filters)
    if has_bbox_filter and any(item.get("_unsupportedBbox") for item in flattened):
        raise SpeckleClientError(
            "unsupported_query",
            "Legacy payload contains unsupported bbox structure for bbox_intersects",
        )
    _pull_meta_keys = {"_orientedCorners", "_pullCurvePoints", "_isContainer"}
    matched: list[dict[str, Any]] = []
    for item in flattened:
        if item.get("_isContainer") and include_pull_geometry:
            continue
        clean_item = {
            k: v
            for k, v in item.items()
            if k != "_unsupportedBbox" and (include_pull_geometry or k not in _pull_meta_keys)
        }
        if "_orientedCorners" in clean_item and include_pull_geometry:
            clean_item["corners"] = clean_item.pop("_orientedCorners")
        if "_pullCurvePoints" in clean_item and include_pull_geometry:
            clean_item["curvePoints"] = clean_item.pop("_pullCurvePoints")
        if all(_matches_legacy_filter(clean_item, filt) for filt in parsed_filters):
            if columns:
                matched.append({c: clean_item.get(c) for c in columns})
            else:
                matched.append(clean_item)

    source_truncated = bool(root_object.get("childrenTruncated", False))
    root_children = root_object.get("children")
    root_data = root_object.get("data") if isinstance(root_object.get("data"), Mapping) else {}
    root_st = str(root_object.get("speckleType") or root_data.get("speckle_type") or "")
    if _is_structural_container_type(root_st) and (
        not isinstance(root_children, Mapping) or not isinstance(root_children.get("objects"), list)
    ):
        source_truncated = True
    elif isinstance(root_children, Mapping) and root_children.get("totalCount") is not None:
        tc = int(root_children["totalCount"])
        objs = root_children.get("objects")
        if not isinstance(objs, list):
            source_truncated = True
        else:
            uniq_ids: set[str] = set()
            anon = 0
            for ch in objs:
                if not isinstance(ch, Mapping):
                    source_truncated = True
                    continue
                cid = str(ch.get("id") or "").strip()
                if cid:
                    uniq_ids.add(cid)
                else:
                    anon += 1
            if len(uniq_ids) + anon < tc:
                source_truncated = True
    rows, byte_or_row_truncated, trunc_reason = _truncate_rows_to_bytes(
        matched,
        limit=clamped_limit,
        max_bytes=max_response_bytes,
        envelope_overhead_bytes=envelope_overhead_bytes,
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


def enrich_parquet_pull_rows(
    bundle_manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    rows: list[dict[str, Any]],
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
    max_rows: int | None = MAX_QUERY_LIMIT,
) -> list[dict[str, Any]]:
    """Enrich Parquet v4 `objects` rows with `nodes` + `DISPLAY_INSTANCE` relations (transform, units, elevation)."""
    if not rows:
        return rows
    shards_map: dict[str, str] = {}
    geom_shard_rel_paths: list[str] = []
    for entry in bundle_manifest.get("shards") or []:
        if isinstance(entry, Mapping) and entry.get("table") and entry.get("path"):
            tbl = str(entry["table"])
            path_str = str(entry["path"])
            if tbl == "geometries":
                geom_shard_rel_paths.append(path_str)
            else:
                shards_map[tbl] = path_str
    if not shards_map and isinstance(bundle_manifest.get("files"), Mapping):
        for k, v in bundle_manifest["files"].items():
            tbl = str(k)
            if tbl == "geometries" or tbl.startswith("geometries."):
                geom_shard_rel_paths.append(str(v))
            else:
                shards_map[tbl] = str(v)
    if "nodes" not in shards_map or "relations" not in shards_map:
        return rows

    required_tables = ["nodes", "relations"]
    optional_tables = [t for t in ("rel_types", "node_kinds", "meta") if t in shards_map]
    core_tables = [*required_tables, *optional_tables]
    shard_paths = [
        assert_contained_regular_file(bundle_dir / str(shards_map[t]), bundle_dir)
        for t in core_tables
    ]
    geom_input_paths = [
        assert_contained_regular_file(bundle_dir / g_rel, bundle_dir)
        for g_rel in geom_shard_rel_paths
    ]
    conn, canonical_shards, _ = open_locked_duckdb(
        [*shard_paths, *geom_input_paths], cache_root=bundle_dir
    )
    shard_by_table = dict(zip(core_tables, canonical_shards[: len(core_tables)]))
    geom_shard_canonical = canonical_shards[len(core_tables) :]
    deadline = time.monotonic() + max(0.05, float(timeout_seconds))
    deadline_timer = threading.Timer(max(0.05, float(timeout_seconds)), conn.interrupt)
    deadline_timer.daemon = True
    deadline_timer.start()
    try:
        default_units: str | None = None
        try:
            cur_desc = _execute_sql(
                conn,
                "DESCRIBE SELECT * FROM read_parquet(?)",
                [shard_by_table["nodes"]],
                deadline=deadline,
                timeout_seconds=timeout_seconds,
            )
            node_cols = {str(r[0]).lower() for r in cur_desc.fetchall() if r}
            if "kind" in node_cols and "node_kinds" in shard_by_table:
                units_sql = (
                    "SELECT n.units FROM read_parquet(?) n "
                    "LEFT JOIN read_parquet(?) nk ON nk.kind = n.kind "
                    "WHERE LOWER(COALESCE(CAST(nk.name AS VARCHAR), '')) IN ('root', 'model', 'document') "
                    "AND n.units IS NOT NULL AND TRIM(CAST(n.units AS VARCHAR)) <> '' "
                    "ORDER BY n.id ASC LIMIT 1"
                )
                units_params: list[Any] = [shard_by_table["nodes"], shard_by_table["node_kinds"]]
            elif "subtype" in node_cols:
                units_sql = (
                    "SELECT units FROM read_parquet(?) "
                    "WHERE LOWER(COALESCE(CAST(subtype AS VARCHAR), '')) IN ('root', 'model', 'document') "
                    "AND units IS NOT NULL AND TRIM(CAST(units AS VARCHAR)) <> '' "
                    "ORDER BY id ASC LIMIT 1"
                )
                units_params = [shard_by_table["nodes"]]
            else:
                units_sql = (
                    "SELECT units FROM read_parquet(?) "
                    "WHERE id = 0 AND units IS NOT NULL AND TRIM(CAST(units AS VARCHAR)) <> '' "
                    "ORDER BY id ASC LIMIT 1"
                )
                units_params = [shard_by_table["nodes"]]
            cur_u = _execute_sql(
                conn,
                units_sql,
                units_params,
                deadline=deadline,
                timeout_seconds=timeout_seconds,
            )
            urow = cur_u.fetchone()
            if urow and urow[0]:
                default_units = str(urow[0])
        except Exception:
            default_units = None

        if max_rows is not None and len(rows) > int(max_rows):
            raise SpeckleClientError(
                "incomplete_slice_manifest",
                f"Parquet row count exceeded max_rows limit ({int(max_rows)}); narrow filters before pulling.",
            )
        row_ids = [int(r["bundleRowId"]) for r in rows if r.get("bundleRowId") is not None]
        if not row_ids:
            return rows
        placeholders = ", ".join("?" for _ in row_ids)
        limit_clause = " LIMIT ?" if max_rows is not None else ""
        if "rel_types" in shard_by_table:
            sql = (
                "WITH rels AS (SELECT rel, src, dst FROM read_parquet(?)), "
                "rtypes AS (SELECT rel, name FROM read_parquet(?)), "
                "nds AS (SELECT id, name, transform, units, elevation FROM read_parquet(?)) "
                "SELECT r.src AS object_index, n.name, n.transform, n.units, n.elevation "
                "FROM rels r JOIN rtypes rt ON rt.rel = r.rel "
                "JOIN nds n ON n.id = r.dst "
                f"WHERE rt.name = 'DISPLAY_INSTANCE' AND r.src IN ({placeholders}) "
                f"ORDER BY r.src, n.id{limit_clause}"
            )
            params: list[Any] = [
                shard_by_table["relations"],
                shard_by_table["rel_types"],
                shard_by_table["nodes"],
                *row_ids,
            ]
        else:
            sql = (
                "WITH rels AS (SELECT src, dst FROM read_parquet(?)), "
                "nds AS (SELECT id, name, transform, units, elevation FROM read_parquet(?)) "
                "SELECT r.src AS object_index, n.name, n.transform, n.units, n.elevation "
                f"FROM rels r JOIN nds n ON n.id = r.dst WHERE r.src IN ({placeholders}) "
                f"ORDER BY r.src, n.id{limit_clause}"
            )
            params = [shard_by_table["relations"], shard_by_table["nodes"], *row_ids]
        if max_rows is not None:
            params.append(int(max_rows) + 1)

        cur = _execute_sql(
            conn,
            sql,
            params,
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        )
        fetched_rels = cur.fetchall()
        if max_rows is not None and len(fetched_rels) > int(max_rows):
            raise SpeckleClientError(
                "incomplete_slice_manifest",
                f"Parquet placement expansion exceeded max_rows limit ({int(max_rows)}); narrow filters before pulling.",
            )
        by_oid: dict[int, list[tuple[Any, Any, Any, Any]]] = {}
        for oid, nname, ntransform, nunits, nelev in fetched_rels:
            by_oid.setdefault(int(oid), []).append((nname, ntransform, nunits, nelev))

        geom_by_oid: dict[int, dict[str, Any]] = {}
        if geom_shard_canonical and "rel_types" in shard_by_table:
            cur_gdesc = _execute_sql(
                conn,
                "DESCRIBE SELECT * FROM read_parquet(?)",
                [geom_shard_canonical[0]],
                deadline=deadline,
                timeout_seconds=timeout_seconds,
            )
            gcols = {str(r[0]).lower(): str(r[0]) for r in cur_gdesc.fetchall() if r}
            idx_col = gcols.get("geometryindex") or gcols.get("geometry_index")
            content_col = gcols.get("content")
            if idx_col and content_col:
                q_idx = _quote_ident(idx_col)
                q_content = _quote_ident(content_col)
                union_sql = " UNION ALL ".join(
                    f"SELECT {q_idx} AS geom_idx, {q_content} AS content FROM read_parquet(?)"
                    for _ in geom_shard_canonical
                )
                geom_fetch_cap = max(len(row_ids) * 16, 2000)
                geom_sql = (
                    f"WITH g_all AS ({union_sql}), "
                    "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                    "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                    "SELECT r.src AS object_index, rt.name AS rel_name, g_all.content "
                    "FROM rels r "
                    "JOIN rtypes rt ON rt.rel = r.rel "
                    "JOIN g_all ON g_all.geom_idx = r.dst "
                    f"WHERE rt.name IN ('DISPLAY', 'SOLID', 'CENTERLINE') AND r.src IN ({placeholders}) "
                    "ORDER BY r.src ASC, "
                    "CASE rt.name WHEN 'DISPLAY' THEN 0 WHEN 'CENTERLINE' THEN 1 ELSE 2 END ASC, "
                    "r.ord ASC LIMIT ?"
                )
                geom_params: list[Any] = [
                    *geom_shard_canonical,
                    shard_by_table["relations"],
                    shard_by_table["rel_types"],
                    *row_ids,
                    geom_fetch_cap + 1,
                ]
                cur_geom = _execute_sql(
                    conn,
                    geom_sql,
                    geom_params,
                    deadline=deadline,
                    timeout_seconds=timeout_seconds,
                )
                fetched_geoms = cur_geom.fetchall()
                if len(fetched_geoms) > geom_fetch_cap:
                    raise SpeckleClientError(
                        "incomplete_slice_manifest",
                        f"Parquet geometry expansion exceeded limit ({geom_fetch_cap}); narrow filters before pulling.",
                    )
                buckets_by_oid: dict[int, tuple[str, list[dict[str, Any]]]] = {}
                for oid, rel_name, raw_content in fetched_geoms:
                    if raw_content is None:
                        continue
                    oid_int = int(oid)
                    rel_str = str(rel_name)
                    existing_bucket = buckets_by_oid.get(oid_int)
                    # Keep highest-priority relation kind that yields valid SGEO (`DISPLAY` > `CENTERLINE` > `SOLID`).
                    if existing_bucket is not None and existing_bucket[0] != rel_str:
                        continue
                    raw_view = memoryview(raw_content)
                    if not is_sgeo_blob(raw_view):
                        continue
                    decoded = decode_sgeo_to_lightweight(raw_view, verify_crc=True)
                    if decoded is None:
                        continue
                    if existing_bucket is None:
                        buckets_by_oid[oid_int] = (rel_str, [decoded])
                    else:
                        existing_bucket[1].append(decoded)
                for oid_int, (_rel_str, decoded_list) in buckets_by_oid.items():
                    merged = merge_lightweight_geometries(decoded_list)
                    if merged is not None:
                        geom_by_oid[oid_int] = merged

        def _row_has_explicit_geom(target: Mapping[str, Any]) -> bool:
            if {"minX", "minY", "maxX", "maxY"} <= set(target):
                return True
            if any(
                target.get(k) is not None
                for k in ("bbox", "bbox.min.x", "start", "baseLine.start", "line.start", "curvePoints")
            ):
                return True
            return False

        def _attach_decoded_geom(target: dict[str, Any], oid_value: Any) -> None:
            if oid_value is None or _row_has_explicit_geom(target):
                return
            decoded_geom = geom_by_oid.get(int(oid_value))
            if not decoded_geom:
                return
            kind = decoded_geom.get("kind")
            if kind == "line":
                target["start"] = list(decoded_geom["start"])
                target["end"] = list(decoded_geom["end"])
            elif kind == "polyline":
                target["curvePoints"] = [list(pt) for pt in decoded_geom["curvePoints"]]
            elif kind == "bbox":
                target["minX"] = decoded_geom["minX"]
                target["minY"] = decoded_geom["minY"]
                target["minZ"] = decoded_geom["minZ"]
                target["maxX"] = decoded_geom["maxX"]
                target["maxY"] = decoded_geom["maxY"]
                target["maxZ"] = decoded_geom["maxZ"]
            if decoded_geom.get("units"):
                target["units"] = str(decoded_geom["units"])

        enriched: list[dict[str, Any]] = []
        for row in rows:
            bid = row.get("bundleRowId")
            placements = by_oid.get(int(bid)) if bid is not None else None
            if not placements:
                copy_row = dict(row)
                _attach_decoded_geom(copy_row, bid)
                if default_units and not copy_row.get("units"):
                    copy_row["units"] = default_units
                enriched.append(copy_row)
                if max_rows is not None and len(enriched) > int(max_rows):
                    raise SpeckleClientError(
                        "incomplete_slice_manifest",
                        f"Parquet placement expansion exceeded max_rows limit ({int(max_rows)}); narrow filters before pulling.",
                    )
                continue

            total_p = len(placements)
            for idx, (nname, ntransform, nunits, nelev) in enumerate(placements):
                copy_row = dict(row)
                _attach_decoded_geom(copy_row, bid)
                placement_units = (
                    str(nunits).strip() if nunits and str(nunits).strip() else default_units
                )
                if total_p > 1:
                    orig_app = str(copy_row.get("applicationId") or bid or "")
                    if orig_app:
                        copy_row["originalApplicationId"] = orig_app
                        copy_row["applicationId"] = f"{orig_app}#inst{idx}"
                if nname and (total_p > 1 or not copy_row.get("name")):
                    copy_row["name"] = nname
                if ntransform is not None and (not isinstance(ntransform, str) or ntransform.strip()):
                    if copy_row.get("transform") is not None:
                        copy_row["placementTransform"] = ntransform
                        if placement_units:
                            copy_row["placementTransformUnits"] = placement_units
                    else:
                        copy_row["transform"] = ntransform
                        if placement_units:
                            copy_row["transformUnits"] = placement_units
                if nunits and not copy_row.get("units"):
                    copy_row["units"] = str(nunits)
                if nelev is not None and copy_row.get("elevation") is None:
                    copy_row["elevation"] = float(nelev)
                    if placement_units:
                        copy_row["elevationUnits"] = placement_units
                if default_units and not copy_row.get("units"):
                    copy_row["units"] = default_units
                enriched.append(copy_row)
                if max_rows is not None and len(enriched) > int(max_rows):
                    raise SpeckleClientError(
                        "incomplete_slice_manifest",
                        f"Parquet placement expansion exceeded max_rows limit ({int(max_rows)}); narrow filters before pulling.",
                    )
        return enriched
    finally:
        deadline_timer.cancel()
        conn.close()
