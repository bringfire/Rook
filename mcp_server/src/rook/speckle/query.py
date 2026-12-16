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
from .sgeo import (
    MAX_FULL_MESH_FACES,
    MAX_FULL_MESH_VERTICES,
    SgeoDecodeError,
    decode_sgeo_to_full,
    decode_sgeo_to_lightweight,
    is_sgeo_blob,
    merge_lightweight_geometries,
)

SUPPORTED_DATASETS = frozenset({"objects", "properties", "relations", "nodes"})
SUPPORTED_OPERATORS = frozenset(
    {"eq", "neq", "in", "contains", "lt", "lte", "gt", "gte", "between", "bbox_intersects"}
)
DEFAULT_QUERY_LIMIT = 100
MAX_QUERY_LIMIT = 500
DEFAULT_MAX_RESPONSE_BYTES = 262_144
DEFAULT_DUCKDB_TIMEOUT_SECONDS = 10.0

MAX_3DM_BLOB_BYTES = 16 * 1024 * 1024
MAX_FULL_PULL_BYTES = 64 * 1024 * 1024
_MAX_CONTAINER_DEPTH = 16
_MAX_CONTAINER_NODES = 50_000
_VIRTUAL_LAYER_FIELDS = frozenset({"layer", "layerPath", "container"})
_NUMERIC_FILTER_OPS = frozenset({"lt", "lte", "gt", "gte", "between"})


@dataclass(frozen=True, slots=True)
class TrustedFullGeometry:
    """Trusted side-channel geometry bound to one 0-based enriched row index."""

    kind: str  # "opennurbs_3dm" | "mesh" | "lightweight"
    object_index: int
    dm_bytes: bytes | None = None
    mesh: dict[str, Any] | None = None
    lightweight: dict[str, Any] | None = None
    fallback_display_mesh: dict[str, Any] | None = None
    source_units: str | None = None
    eav_units: str | None = None
    fallback_units: str | None = None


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
            tbl = str(shard["table"])
            if tbl != "geometries" and tbl in out:
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Bundle manifest contains duplicate shards for singleton table {tbl!r}",
                )
            out[tbl] = str(shard["path"])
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


def _escape_layer_segment(seg: str) -> str:
    return seg.replace("\\", "\\\\").replace(":", "\\:")


def _build_container_hierarchy(
    conn: Any,
    shard_by_table: Mapping[str, str],
    *,
    has_layer_filter: bool,
    deadline: float,
    timeout_seconds: float,
) -> tuple[int | None, bool]:
    """Build `_rook_containers(node_id, layer, layer_path)` temp table; return `(rel_id, has_envelope)`."""
    cur_rel = _execute_sql(
        conn,
        "SELECT rel FROM read_parquet(?) WHERE name = 'IN_COLLECTION' ORDER BY rel ASC LIMIT 2",
        [shard_by_table["rel_types"]],
        deadline=deadline,
        timeout_seconds=timeout_seconds,
    )
    rel_rows = cur_rel.fetchall()
    if not rel_rows:
        if has_layer_filter:
            raise SpeckleClientError(
                "invalid_container_hierarchy",
                "Bundle rel_types missing IN_COLLECTION relation type",
            )
        return None, False
    if len(rel_rows) > 1:
        if has_layer_filter:
            raise SpeckleClientError(
                "invalid_container_hierarchy",
                "Bundle rel_types defines ambiguous duplicate IN_COLLECTION relation IDs",
            )
        return None, True
    in_collection_rel_id = int(rel_rows[0][0])

    cur_ndesc = _execute_sql(
        conn,
        "DESCRIBE SELECT * FROM read_parquet(?)",
        [shard_by_table["nodes"]],
        deadline=deadline,
        timeout_seconds=timeout_seconds,
    )
    node_cols = {str(r[0]).lower() for r in cur_ndesc.fetchall() if r}
    has_kind = "kind" in node_cols
    has_def_ref = "def_ref" in node_cols
    if "name" not in node_cols or "id" not in node_cols:
        raise SpeckleClientError(
            "invalid_container_hierarchy",
            "Bundle nodes shard missing required id/name columns",
        )
    if not has_kind or not has_def_ref:
        if has_layer_filter:
            raise SpeckleClientError(
                "invalid_container_hierarchy",
                "Bundle nodes shard missing required kind/def_ref columns for container hierarchy",
            )
        return None, True

    if "node_kinds" in shard_by_table:
        nodes_sql = (
            "SELECT n.id, n.name, n.def_ref "
            "FROM read_parquet(?) n LEFT JOIN read_parquet(?) nk ON nk.kind = n.kind "
            "WHERE n.kind = 7 OR UPPER(TRIM(CAST(nk.name AS VARCHAR))) = 'CONTAINER' "
            "LIMIT ?"
        )
        nodes_params: list[Any] = [
            shard_by_table["nodes"],
            shard_by_table["node_kinds"],
            _MAX_CONTAINER_NODES + 1,
        ]
    else:
        nodes_sql = (
            "SELECT n.id, n.name, n.def_ref "
            "FROM read_parquet(?) n "
            "WHERE n.kind = 7 "
            "LIMIT ?"
        )
        nodes_params = [shard_by_table["nodes"], _MAX_CONTAINER_NODES + 1]

    raw_nodes = _execute_sql(
        conn, nodes_sql, nodes_params, deadline=deadline, timeout_seconds=timeout_seconds
    ).fetchall()
    if len(raw_nodes) > _MAX_CONTAINER_NODES:
        if has_layer_filter:
            raise SpeckleClientError(
                "invalid_container_hierarchy",
                f"Container node count exceeds limit ({_MAX_CONTAINER_NODES})",
            )
        return None, True

    first_hierarchy_error: str | None = None

    def _record_error(msg: str) -> None:
        nonlocal first_hierarchy_error
        if has_layer_filter:
            raise SpeckleClientError("invalid_container_hierarchy", msg)
        if first_hierarchy_error is None:
            first_hierarchy_error = msg

    container_nodes: dict[int, tuple[Any, Any]] = {}
    duplicate_nids: set[int] = set()
    for raw_id, raw_name, raw_def_ref in raw_nodes:
        nid = int(raw_id)
        if nid in container_nodes:
            duplicate_nids.add(nid)
            _record_error(f"Duplicate container node id {nid} in bundle nodes shard")
        else:
            container_nodes[nid] = (raw_name, raw_def_ref)

    resolved: dict[int, tuple[str, str]] = {}

    for nid in container_nodes:
        if nid in duplicate_nids:
            continue
        _check_deadline(deadline, timeout_seconds)
        chain: list[int] = []
        visiting: set[int] = set()
        cur: int | None = nid
        broken = False
        while cur is not None:
            if cur in visiting:
                _record_error(f"Cycle detected in container hierarchy at node {cur}")
                broken = True
                break
            if cur in duplicate_nids:
                _record_error(f"Container {nid} references duplicate/ambiguous parent {cur}")
                broken = True
                break
            if cur not in container_nodes:
                _record_error(f"Container {nid} references missing or non-container parent {cur}")
                broken = True
                break
            visiting.add(cur)
            raw_name, raw_parent = container_nodes[cur]
            if not isinstance(raw_name, str) or not raw_name.strip():
                _record_error(f"Container node {cur} has missing or empty name")
                broken = True
                break
            chain.append(cur)
            if len(chain) > _MAX_CONTAINER_DEPTH:
                _record_error(f"Container hierarchy depth exceeded {_MAX_CONTAINER_DEPTH} at node {cur}")
                broken = True
                break
            cur = int(raw_parent) if raw_parent is not None else None
        if broken:
            continue

        # Build path top-down from root to leaf `nid` preserving exact non-empty whitespace.
        ordered_ids = list(reversed(chain))
        segments: list[str] = []
        for cid in ordered_ids:
            segments.append(_escape_layer_segment(str(container_nodes[cid][0])))
        leaf_name = str(container_nodes[nid][0])
        resolved[nid] = (leaf_name, "::".join(segments))

    conn.execute(
        "CREATE TEMP TABLE _rook_containers (node_id BIGINT, layer VARCHAR, layer_path VARCHAR)"
    )
    if resolved:
        conn.executemany(
            "INSERT INTO _rook_containers (node_id, layer, layer_path) VALUES (?, ?, ?)",
            [(cid, layer, lpath) for cid, (layer, lpath) in resolved.items()],
        )

    # Validate every IN_COLLECTION edge target exists as a valid resolved container via SQL anti-join.
    bad_dst_row = _execute_sql(
        conn,
        "SELECT r.dst FROM read_parquet(?) r "
        "LEFT JOIN _rook_containers c ON c.node_id = r.dst "
        "WHERE r.rel = ? AND (r.dst IS NULL OR c.node_id IS NULL) "
        "LIMIT 1",
        [shard_by_table["relations"], in_collection_rel_id],
        deadline=deadline,
        timeout_seconds=timeout_seconds,
    ).fetchone()
    if bad_dst_row is not None:
        _record_error(
            f"IN_COLLECTION edge references missing or invalid container node {bad_dst_row[0]!r}"
        )

    if "objects" in shard_by_table:
        bad_src_row = _execute_sql(
            conn,
            "SELECT r.src FROM read_parquet(?) r "
            "LEFT JOIN read_parquet(?) o ON o.object_index = r.src "
            "WHERE r.rel = ? AND (r.src IS NULL OR o.object_index IS NULL) "
            "LIMIT 1",
            [shard_by_table["relations"], shard_by_table["objects"], in_collection_rel_id],
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        ).fetchone()
        if bad_src_row is not None:
            _record_error(
                f"IN_COLLECTION edge references missing object index {bad_src_row[0]!r}"
            )

    return in_collection_rel_id, True


def query_parquet_bundle(
    manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    dataset: str = "objects",
    filters: Sequence[Mapping[str, Any]] | None = None,
    columns: Sequence[str] | None = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_limit: int = MAX_QUERY_LIMIT,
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
    clamped_limit = max(1, min(int(limit), max(1, int(max_limit))))
    parsed_filters = parse_structured_filters(filters)

    if any(f.op == "bbox_intersects" for f in parsed_filters):
        raise SpeckleClientError(
            "unsupported_query",
            "bbox_intersects requires decoded SGEO geometry bounds (not yet decoded in Phase 1)",
        )

    has_layer_filter = False
    for f in parsed_filters:
        if f.field in _VIRTUAL_LAYER_FIELDS:
            has_layer_filter = True
            if f.op in _NUMERIC_FILTER_OPS:
                raise SpeckleClientError(
                    "invalid_query",
                    f"Operator {f.op!r} is not supported on container layer field {f.field!r}",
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

    if dataset == "objects" and has_layer_filter:
        missing_container = [t for t in ("nodes", "relations", "rel_types") if t not in tmap]
        if missing_container:
            raise SpeckleClientError(
                "incomplete_bundle",
                f"Bundle manifest missing {missing_container} required for layer/layerPath filtering",
            )

    extra_tables: list[str] = [t for t in ("object_type", "type_eav") if t in tmap]
    has_container_shards = dataset == "objects" and all(
        t in tmap for t in ("nodes", "relations", "rel_types")
    )
    if has_container_shards:
        for t in ("nodes", "relations", "rel_types", "node_kinds"):
            if t in tmap and t not in extra_tables and t not in required_for_dataset:
                extra_tables.append(t)

    all_tables = [*required_for_dataset, *extra_tables]
    shard_paths = [Path(tmap[t]) for t in all_tables]

    conn, canonical_shards, effective_limits = open_locked_duckdb(
        shard_paths, cache_root=bundle_dir
    )
    shard_by_table = dict(zip(all_tables, canonical_shards))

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

            # dataset == "objects": query eav.objects and match filters on identity, container hierarchy, or EAV paths
            in_collection_rel_id: int | None = None
            has_in_collection_envelope = False
            if has_container_shards:
                in_collection_rel_id, has_in_collection_envelope = _build_container_hierarchy(
                    conn,
                    shard_by_table,
                    has_layer_filter=has_layer_filter,
                    deadline=deadline,
                    timeout_seconds=timeout_seconds,
                )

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
                elif in_collection_rel_id is not None and f.field in _VIRTUAL_LAYER_FIELDS:
                    col_name = "c.layer_path" if f.field == "layerPath" else "c.layer"
                    pred_sql, pvals = _compile_scalar_predicate(col_name, f.op, f.value)
                    where_parts.append(
                        "EXISTS (SELECT 1 FROM coll_rels cr "
                        "JOIN _rook_containers c ON c.node_id = cr.dst "
                        f"WHERE cr.src = o.object_index AND {pred_sql})"
                    )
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
            if in_collection_rel_id is not None:
                obj_sql = (
                    "WITH objs AS (SELECT object_index, application_id FROM read_parquet(?)), "
                    "paths AS (SELECT path_index, path FROM read_parquet(?)), "
                    f"all_eav AS ({eav_cte}), "
                    "coll_rels AS (SELECT src, dst, ord FROM read_parquet(?) WHERE rel = ?), "
                    "primary_coll AS ("
                    "  SELECT cr.src, c.layer, c.layer_path "
                    "  FROM ("
                    "    SELECT src, dst, ROW_NUMBER() OVER (PARTITION BY src ORDER BY ord ASC, dst ASC) AS rn "
                    "    FROM coll_rels"
                    "  ) cr "
                    "  JOIN _rook_containers c ON c.node_id = cr.dst "
                    "  WHERE cr.rn = 1"
                    ") "
                    "SELECT o.object_index AS bundleRowId, o.application_id AS applicationId, "
                    "pc.layer AS layer, pc.layer_path AS layerPath "
                    f"FROM objs o LEFT JOIN primary_coll pc ON pc.src = o.object_index{where_sql} "
                    "ORDER BY o.object_index LIMIT ?"
                )
                obj_params = [
                    shard_by_table["objects"],
                    shard_by_table["paths"],
                    *eav_params,
                    shard_by_table["relations"],
                    in_collection_rel_id,
                    *where_params,
                    clamped_limit + 1,
                ]
            else:
                obj_sql = (
                    "WITH objs AS (SELECT object_index, application_id FROM read_parquet(?)), "
                    "paths AS (SELECT path_index, path FROM read_parquet(?)), "
                    f"all_eav AS ({eav_cte}) "
                    "SELECT o.object_index AS bundleRowId, o.application_id AS applicationId "
                    f"FROM objs o{where_sql} ORDER BY o.object_index LIMIT ?"
                )
                obj_params = [
                    shard_by_table["objects"],
                    shard_by_table["paths"],
                    *eav_params,
                    *where_params,
                    clamped_limit + 1,
                ]

            cur = _execute_sql(conn, obj_sql, obj_params, deadline=deadline, timeout_seconds=timeout_seconds)

            col_projection = list(columns) if columns else None
            base_cols = {"bundleRowId", "applicationId"}
            if has_in_collection_envelope:
                base_cols |= {"layer", "layerPath", "container"}
            extra_prop_cols = (
                [c for c in col_projection if c not in base_cols]
                if col_projection is not None
                else None
            )

            def _project_obj_row(r: Mapping[str, Any]) -> dict[str, Any]:
                assert col_projection is not None
                out: dict[str, Any] = {}
                for c in col_projection:
                    if c == "container" and has_in_collection_envelope:
                        out[c] = r.get("layer")
                    else:
                        out[c] = r.get(c)
                return out

            # Identity/virtual-only projection needs zero EAV property enrichment
            if extra_prop_cols is not None and not extra_prop_cols:
                obj_rows, obj_truncated, obj_trunc_reason = _fetch_bounded_rows(
                    cur,
                    limit=clamped_limit,
                    max_bytes=max_response_bytes,
                    envelope_overhead_bytes=envelope_overhead_bytes,
                    deadline=deadline,
                    timeout_seconds=timeout_seconds,
                    project_row=_project_obj_row,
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
                        cand_item: dict[str, Any] = {
                            "bundleRowId": raw_row[0],
                            "applicationId": raw_row[1],
                        }
                        if in_collection_rel_id is not None:
                            cand_item["layer"] = raw_row[2]
                            cand_item["layerPath"] = raw_row[3]
                        cand_rows.append(cand_item)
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
                    cur_prop_bytes_est = 0
                    next_byte_check = max_response_bytes
                    next_size_check = 25
                    budget_exhausted = False

                    def _merge_cand(cand: dict[str, Any], props: dict[str, Any]) -> dict[str, Any]:
                        clean_props = (
                            {k: v for k, v in props.items() if k not in _VIRTUAL_LAYER_FIELDS}
                            if has_in_collection_envelope
                            else props
                        )
                        merged = {**clean_props, **cand}
                        if col_projection is not None:
                            return _project_obj_row(merged)
                        return merged

                    def _emit_object(cand: dict[str, Any], props: dict[str, Any]) -> bool:
                        nonlocal used_bytes, obj_truncated, obj_trunc_reason
                        merged = _merge_cand(cand, props)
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
                                cur_prop_bytes_est = 0
                                next_byte_check = max_response_bytes
                                next_size_check = 25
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
                            cur_prop_bytes_est += len(str(ppath)) + (len(val) if isinstance(val, str) else 16) + 12
                            if (
                                used_bytes + cur_prop_bytes_est > next_byte_check
                                or prop_count_for_cur >= next_size_check
                            ):
                                preview = _merge_cand(cand_rows[pos], cur_props)
                                exact_bytes = _rendered_mcp_row_bytes(preview)
                                if used_bytes + exact_bytes > max_response_bytes:
                                    obj_truncated = True
                                    obj_trunc_reason = (
                                        "row_exceeds_max_response_bytes" if not obj_rows else "byte_limit"
                                    )
                                    budget_exhausted = True
                                    break
                                cur_prop_bytes_est = exact_bytes
                                next_byte_check = max(max_response_bytes, used_bytes + exact_bytes + 4096)
                                if prop_count_for_cur >= next_size_check:
                                    next_size_check *= 2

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


_CANONICAL_UNIT_NAMES: dict[str, str] = {
    "m": "meters",
    "meter": "meters",
    "meters": "meters",
    "metre": "meters",
    "metres": "meters",
    "cm": "centimeters",
    "centimeter": "centimeters",
    "centimeters": "centimeters",
    "centimetre": "centimeters",
    "centimetres": "centimeters",
    "mm": "millimeters",
    "millimeter": "millimeters",
    "millimeters": "millimeters",
    "millimetre": "millimeters",
    "millimetres": "millimeters",
    "km": "kilometers",
    "kilometer": "kilometers",
    "kilometers": "kilometers",
    "kilometre": "kilometers",
    "kilometres": "kilometers",
    "ft": "feet",
    "foot": "feet",
    "feet": "feet",
    "in": "inches",
    "inch": "inches",
    "inches": "inches",
    "yd": "yards",
    "yard": "yards",
    "yards": "yards",
    "mi": "miles",
    "mile": "miles",
    "miles": "miles",
}


def canonical_unit_name(unit: str | None) -> str:
    """Return canonical Rhino/JSON unit spelling, failing closed if missing or unsupported."""
    unit_to_meters(unit)
    return _CANONICAL_UNIT_NAMES[str(unit).strip().lower()]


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
    max_limit: int = MAX_QUERY_LIMIT,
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
    clamped_limit = max(1, min(int(limit), max(1, int(max_limit))))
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


def _reconcile_sgeo_vs_eav_units(
    sgeo_units: str | None,
    eav_units: str | None,
    *,
    fallback_units: str | None = None,
) -> str:
    """Resolve authoritative unit for SGEO MESH: concrete SGEO header must match concrete EAV."""
    sgeo_clean = str(sgeo_units).strip() if sgeo_units and str(sgeo_units).strip() else None
    eav_clean = str(eav_units).strip() if eav_units and str(eav_units).strip() else None
    if sgeo_clean and eav_clean:
        if abs(unit_to_meters(sgeo_clean) - unit_to_meters(eav_clean)) > 1e-12:
            raise SpeckleClientError(
                "unit_mismatch",
                f"SGEO mesh header units {sgeo_clean!r} conflict with EAV object units {eav_clean!r}",
            )
        return sgeo_clean
    if sgeo_clean:
        return sgeo_clean
    if eav_clean:
        return eav_clean
    fb_clean = str(fallback_units).strip() if fallback_units and str(fallback_units).strip() else None
    if fb_clean:
        unit_to_meters(fb_clean)
        return fb_clean
    raise SpeckleClientError(
        "missing_element_units",
        "Mesh geometry has neither concrete SGEO header units nor EAV object units",
    )


def _merge_full_meshes(
    meshes: Sequence[Mapping[str, Any]],
    *,
    eav_units: str | None,
    fallback_units: str | None = None,
) -> dict[str, Any]:
    """Merge >= 1 decoded SGEO full meshes on one object into a single normalized mesh."""
    if not meshes:
        raise SpeckleClientError("unsupported_slice_geometry", "No SGEO meshes to merge")

    resolved_units = [
        _reconcile_sgeo_vs_eav_units(m.get("units"), eav_units, fallback_units=fallback_units)
        for m in meshes
    ]
    target_unit = resolved_units[0]
    target_m = unit_to_meters(target_unit)

    has_normals = meshes[0].get("normals") is not None
    has_uvs = meshes[0].get("uvs") is not None
    has_colors = meshes[0].get("colors") is not None

    merged_verts: list[list[float]] = []
    merged_faces: list[list[int]] = []
    merged_normals: list[list[float]] | None = [] if has_normals else None
    merged_uvs: list[list[float]] | None = [] if has_uvs else None
    merged_colors: list[int] | None = [] if has_colors else None

    for idx, m in enumerate(meshes):
        if (
            (m.get("normals") is not None) != has_normals
            or (m.get("uvs") is not None) != has_uvs
            or (m.get("colors") is not None) != has_colors
        ):
            raise SpeckleClientError(
                "unsupported_multi_display_object",
                "Multi-DISPLAY meshes on a single object have mismatched attribute channels (normals/uvs/colors)",
            )
        v_offset = len(merged_verts)
        verts = m.get("vertices") or []
        faces = m.get("faces") or []
        if v_offset + len(verts) > MAX_FULL_MESH_VERTICES:
            raise SpeckleClientError(
                "payload_limit_exceeded",
                f"Merged multi-DISPLAY mesh vertex count exceeds {MAX_FULL_MESH_VERTICES}",
            )
        if len(merged_faces) + len(faces) > MAX_FULL_MESH_FACES:
            raise SpeckleClientError(
                "payload_limit_exceeded",
                f"Merged multi-DISPLAY mesh face count exceeds {MAX_FULL_MESH_FACES}",
            )
        scale = unit_to_meters(resolved_units[idx]) / target_m
        if abs(scale - 1.0) <= 1e-12:
            merged_verts.extend([list(pt) for pt in verts])
        else:
            merged_verts.extend([[pt[0] * scale, pt[1] * scale, pt[2] * scale] for pt in verts])
        for f in faces:
            merged_faces.append([int(vi) + v_offset for vi in f])
        if merged_normals is not None and m.get("normals") is not None:
            merged_normals.extend([list(n) for n in m["normals"]])
        if merged_uvs is not None and m.get("uvs") is not None:
            merged_uvs.extend([list(uv) for uv in m["uvs"]])
        if merged_colors is not None and m.get("colors") is not None:
            merged_colors.extend([int(c) for c in m["colors"]])

    return {
        "kind": "mesh",
        "vertices": merged_verts,
        "faces": merged_faces,
        "normals": merged_normals,
        "uvs": merged_uvs,
        "colors": merged_colors,
        "units": target_unit,
    }


def enrich_parquet_pull_rows(
    bundle_manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    rows: list[dict[str, Any]],
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
    max_rows: int | None = MAX_QUERY_LIMIT,
    detail: str = "lightweight",
    return_trusted_full: bool = False,
) -> list[dict[str, Any]] | tuple[list[dict[str, Any]], dict[int, TrustedFullGeometry]]:
    """Enrich Parquet v4 `objects` rows with `nodes` + `DISPLAY_INSTANCE` and geometry blobs."""
    is_full = str(detail).strip().lower() == "full"
    shards_map: dict[str, str] = {}
    geom_shard_rel_paths: list[str] = []
    for entry in bundle_manifest.get("shards") or []:
        if isinstance(entry, Mapping) and entry.get("table") and entry.get("path"):
            tbl = str(entry["table"])
            path_str = str(entry["path"])
            if tbl == "geometries":
                geom_shard_rel_paths.append(path_str)
            else:
                if tbl in shards_map:
                    raise SpeckleClientError(
                        "incomplete_bundle",
                        f"Bundle manifest contains duplicate shards for singleton table {tbl!r}",
                    )
                shards_map[tbl] = path_str
    if not shards_map and isinstance(bundle_manifest.get("files"), Mapping):
        for k, v in bundle_manifest["files"].items():
            tbl = str(k)
            if tbl == "geometries" or tbl.startswith("geometries."):
                geom_shard_rel_paths.append(str(v))
            else:
                shards_map[tbl] = str(v)

    if is_full and not geom_shard_rel_paths:
        raise SpeckleClientError(
            "incomplete_bundle",
            "Bundle manifest missing geometries shard required for detail='full'",
        )

    if not rows:
        return ([], {}) if return_trusted_full else rows
    if "nodes" not in shards_map or "relations" not in shards_map:
        if is_full:
            raise SpeckleClientError(
                "incomplete_bundle",
                "Bundle manifest missing nodes/relations shards required for detail='full'",
            )
        return (list(rows), {}) if return_trusted_full else rows
    if is_full and "rel_types" not in shards_map:
        raise SpeckleClientError(
            "incomplete_bundle",
            "Bundle manifest missing rel_types shard required for detail='full'",
        )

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
        node_cols: set[str] = set()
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
            if is_full:
                raise SpeckleClientError(
                    "unsupported_slice_geometry",
                    "Requested detail='full' rows lack bundleRowId geometry bindings",
                )
            return (list(rows), {}) if return_trusted_full else rows
        placeholders = ", ".join("?" for _ in row_ids)
        limit_clause = " LIMIT ?" if max_rows is not None else ""
        has_def_ref = "def_ref" in node_cols
        def_ref_cte_col = ", def_ref" if has_def_ref else ""
        def_ref_sel_col = "n.def_ref" if has_def_ref else "NULL AS def_ref"
        if "rel_types" in shard_by_table:
            sql = (
                "WITH rels AS (SELECT rel, src, dst FROM read_parquet(?)), "
                "rtypes AS (SELECT rel, name FROM read_parquet(?)), "
                f"nds AS (SELECT id, name, transform, units, elevation{def_ref_cte_col} FROM read_parquet(?)) "
                "SELECT r.src AS object_index, r.dst AS rel_dst, n.id AS dst_node_id, "
                f"n.name, n.transform, n.units, n.elevation, {def_ref_sel_col} "
                "FROM rels r JOIN rtypes rt ON rt.rel = r.rel "
                "LEFT JOIN nds n ON n.id = r.dst "
                f"WHERE rt.name = 'DISPLAY_INSTANCE' AND r.src IN ({placeholders}) "
                f"ORDER BY r.src, r.dst{limit_clause}"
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
                f"nds AS (SELECT id, name, transform, units, elevation{def_ref_cte_col} FROM read_parquet(?)) "
                "SELECT r.src AS object_index, r.dst AS rel_dst, n.id AS dst_node_id, "
                f"n.name, n.transform, n.units, n.elevation, {def_ref_sel_col} "
                f"FROM rels r LEFT JOIN nds n ON n.id = r.dst WHERE r.src IN ({placeholders}) "
                f"ORDER BY r.src, r.dst{limit_clause}"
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
        by_oid: dict[int, list[tuple[Any, Any, Any, Any, int | None]]] = {}
        for oid, rel_dst, dst_node_id, nname, ntransform, nunits, nelev, ndef_ref in fetched_rels:
            if dst_node_id is None:
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Object {int(oid)} references dangling DISPLAY_INSTANCE placement node {rel_dst}",
                )
            by_oid.setdefault(int(oid), []).append(
                (nname, ntransform, nunits, nelev, int(ndef_ref) if ndef_ref is not None else None)
            )

        # Count total expanded instances referencing each bundleRowId for accurate pull byte budget.
        inst_counts_by_oid: dict[int, int] = {}
        for row in rows:
            bid_val = row.get("bundleRowId")
            if bid_val is None:
                continue
            oid_int = int(bid_val)
            p_count = len(by_oid.get(oid_int) or [])
            inst_counts_by_oid[oid_int] = inst_counts_by_oid.get(oid_int, 0) + max(1, p_count)

        geom_by_oid: dict[int, dict[str, Any]] = {}
        full_raw_by_oid: dict[int, dict[str, Any]] = {}
        geom_by_def_ref: dict[int, dict[str, Any]] = {}
        full_raw_by_def_ref: dict[int, dict[str, Any]] = {}
        direct_primary_oids: set[int] = set()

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
            if is_full and (not idx_col or not content_col):
                raise SpeckleClientError(
                    "incomplete_bundle",
                    "Geometries shard missing geometry_index/content columns required for detail='full'",
                )
            if idx_col and content_col:
                q_idx = _quote_ident(idx_col)
                q_content = _quote_ident(content_col)
                type_col = gcols.get("type")
                type_select_sql = (
                    f"LOWER(TRIM(CAST({_quote_ident(type_col)} AS VARCHAR))) AS geom_type"
                    if type_col
                    else "NULL AS geom_type"
                )
                union_sql = " UNION ALL ".join(
                    f"SELECT {q_idx} AS geom_idx, {q_content} AS content FROM read_parquet(?)"
                    for _ in geom_shard_canonical
                )
                union_preflight_sql = " UNION ALL ".join(
                    f"SELECT {q_idx} AS geom_idx, {q_content} AS content, {type_select_sql} FROM read_parquet(?)"
                    for _ in geom_shard_canonical
                )
                geom_fetch_cap = max(len(row_ids) * 16, 2000)

                if is_full:
                    # Preflight SOLID, DISPLAY, and CENTERLINE edges BEFORE transferring any BLOB content!
                    preflight_sql = (
                        f"WITH g_all AS ({union_preflight_sql}), "
                        "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                        "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                        "SELECT r.src AS object_index, rt.name AS rel_name, r.dst AS dst, "
                        "g_all.content IS NULL AS is_missing, "
                        "CAST(COALESCE(octet_length(g_all.content), 0) AS BIGINT) AS byte_len, "
                        "g_all.geom_type AS geom_type "
                        "FROM rels r "
                        "JOIN rtypes rt ON rt.rel = r.rel "
                        "LEFT JOIN g_all ON g_all.geom_idx = r.dst "
                        f"WHERE rt.name IN ('DISPLAY', 'SOLID', 'CENTERLINE') AND r.src IN ({placeholders}) "
                        "ORDER BY r.src ASC, r.ord ASC LIMIT ?"
                    )
                    preflight_params: list[Any] = [
                        *geom_shard_canonical,
                        shard_by_table["relations"],
                        shard_by_table["rel_types"],
                        *row_ids,
                        geom_fetch_cap + 1,
                    ]
                    preflight_rows = _execute_sql(
                        conn,
                        preflight_sql,
                        preflight_params,
                        deadline=deadline,
                        timeout_seconds=timeout_seconds,
                    ).fetchall()
                    if len(preflight_rows) > geom_fetch_cap:
                        raise SpeckleClientError(
                            "incomplete_slice_manifest",
                            f"Parquet geometry relation count exceeded limit ({geom_fetch_cap}); narrow filters.",
                        )
                    by_oid_edges: dict[int, dict[str, list[tuple[Any, bool, int, str]]]] = {}
                    for raw_oid, rel_name, raw_dst, is_missing, raw_byte_len, raw_gtype in preflight_rows:
                        oid_int = int(raw_oid)
                        rel_str = str(rel_name)
                        gtype_str = str(raw_gtype).strip().lower() if raw_gtype is not None else ""
                        by_oid_edges.setdefault(oid_int, {}).setdefault(rel_str, []).append(
                            (raw_dst, bool(is_missing), int(raw_byte_len or 0), gtype_str)
                        )

                    total_preflight_bytes = 0
                    wanted_geom_triples: list[tuple[int, str, int]] = []
                    for oid_int in sorted(by_oid_edges):
                        edges = by_oid_edges[oid_int]
                        solids = edges.get("SOLID", [])
                        displays = edges.get("DISPLAY", [])
                        centerlines = edges.get("CENTERLINE", [])
                        inst_mult = inst_counts_by_oid.get(oid_int, 1)

                        if solids:
                            for s_dst, s_miss, _, _ in solids:
                                if s_miss:
                                    raise SpeckleClientError(
                                        "incomplete_bundle",
                                        f"Object {oid_int} references dangling SOLID geometry row {s_dst}",
                                    )
                            if len(solids) > 1:
                                raise SpeckleClientError(
                                    "unsupported_multi_solid_object",
                                    f"Object {oid_int} has multiple SOLID geometry relations",
                                )
                            solid_dst, _, solid_len, _ = solids[0]
                            if solid_len > MAX_3DM_BLOB_BYTES:
                                raise SpeckleClientError(
                                    "payload_limit_exceeded",
                                    f"Object {oid_int} SOLID .3dm blob ({solid_len}B) exceeds 16 MiB limit",
                                )
                            for d_dst, d_miss, _, _ in displays:
                                if d_miss:
                                    raise SpeckleClientError(
                                        "incomplete_bundle",
                                        f"Object {oid_int} references dangling DISPLAY geometry row {d_dst}",
                                    )
                            total_preflight_bytes += inst_mult * (((solid_len + 2) // 3) * 4 + 1024)
                            if total_preflight_bytes > MAX_FULL_PULL_BYTES:
                                raise SpeckleClientError(
                                    "payload_limit_exceeded",
                                    f"Estimated full pull payload bytes exceed {MAX_FULL_PULL_BYTES} byte limit before fetch",
                                )
                            wanted_geom_triples.append((oid_int, "SOLID", int(solid_dst)))
                            if len(displays) == 1:
                                d_dst, _, d_len, d_type = displays[0]
                                if d_type in ("", "mesh"):
                                    total_preflight_bytes += inst_mult * (d_len * 4 + 1024)
                                    if total_preflight_bytes > MAX_FULL_PULL_BYTES:
                                        raise SpeckleClientError(
                                            "payload_limit_exceeded",
                                            f"Estimated full pull payload bytes exceed {MAX_FULL_PULL_BYTES} byte limit before fetch",
                                        )
                                    wanted_geom_triples.append((oid_int, "DISPLAY", int(d_dst)))
                        elif displays:
                            for d_dst, d_miss, d_len, _ in displays:
                                if d_miss:
                                    raise SpeckleClientError(
                                        "incomplete_bundle",
                                        f"Object {oid_int} references dangling DISPLAY geometry row {d_dst}",
                                    )
                                total_preflight_bytes += inst_mult * (d_len * 4 + 1024)
                                if total_preflight_bytes > MAX_FULL_PULL_BYTES:
                                    raise SpeckleClientError(
                                        "payload_limit_exceeded",
                                        f"Estimated full pull payload bytes exceed {MAX_FULL_PULL_BYTES} byte limit before fetch",
                                    )
                                wanted_geom_triples.append((oid_int, "DISPLAY", int(d_dst)))
                        elif centerlines:
                            for c_dst, c_miss, _, _ in centerlines:
                                if c_miss:
                                    raise SpeckleClientError(
                                        "incomplete_bundle",
                                        f"Object {oid_int} references dangling CENTERLINE geometry row {c_dst}",
                                    )
                            if len(centerlines) > 1:
                                raise SpeckleClientError(
                                    "unsupported_multi_display_object",
                                    f"Object {oid_int} has multiple CENTERLINE geometry relations",
                                )
                            c_dst, _, c_len, _ = centerlines[0]
                            total_preflight_bytes += inst_mult * (c_len * 4 + 1024)
                            if total_preflight_bytes > MAX_FULL_PULL_BYTES:
                                raise SpeckleClientError(
                                    "payload_limit_exceeded",
                                    f"Estimated full pull payload bytes exceed {MAX_FULL_PULL_BYTES} byte limit before fetch",
                                )
                            wanted_geom_triples.append((oid_int, "CENTERLINE", int(c_dst)))

                    if wanted_geom_triples:
                        conn.execute(
                            "CREATE TEMP TABLE _rook_wanted_geoms (object_index BIGINT, rel_name VARCHAR, geom_idx BIGINT)"
                        )
                        conn.executemany(
                            "INSERT INTO _rook_wanted_geoms (object_index, rel_name, geom_idx) VALUES (?, ?, ?)",
                            list(dict.fromkeys(wanted_geom_triples)),
                        )
                        geom_sql = (
                            f"WITH g_all AS ({union_sql}), "
                            "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                            "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                            "SELECT r.src AS object_index, rt.name AS rel_name, g_all.content "
                            "FROM rels r "
                            "JOIN rtypes rt ON rt.rel = r.rel "
                            "JOIN _rook_wanted_geoms w ON w.object_index = r.src AND w.rel_name = rt.name AND w.geom_idx = r.dst "
                            "JOIN g_all ON g_all.geom_idx = r.dst "
                            "ORDER BY r.src ASC, "
                            "CASE rt.name WHEN 'DISPLAY' THEN 0 WHEN 'CENTERLINE' THEN 1 ELSE 2 END ASC, "
                            "r.ord ASC LIMIT ?"
                        )
                        geom_params: list[Any] = [
                            *geom_shard_canonical,
                            shard_by_table["relations"],
                            shard_by_table["rel_types"],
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
                    else:
                        fetched_geoms = []
                else:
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
                    geom_params = [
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

                def _decode_sgeo_display_blobs(
                    owner_label: str, raw_blobs: list[bytes], *, rel_label: str = "DISPLAY"
                ) -> dict[str, Any]:
                    d_items: list[dict[str, Any]] = []
                    for dblob in raw_blobs:
                        if not is_sgeo_blob(dblob):
                            raise SpeckleClientError(
                                "unsupported_multi_display_object"
                                if len(raw_blobs) > 1
                                else "unsupported_slice_geometry",
                                f"{owner_label} {rel_label} payload is not valid SGEO",
                            )
                        try:
                            dec = decode_sgeo_to_full(dblob, verify_crc=True)
                        except SgeoDecodeError as exc:
                            raise SpeckleClientError(exc.code, str(exc)) from exc
                        if dec is None:
                            raise SpeckleClientError(
                                "unsupported_multi_display_object"
                                if len(raw_blobs) > 1
                                else "unsupported_slice_geometry",
                                f"{owner_label} contains unsupported {rel_label} SGEO primitive",
                            )
                        d_items.append(dec)
                    if d_items:
                        mesh_items = [d for d in d_items if d.get("kind") == "mesh"]
                        if len(mesh_items) == len(d_items):
                            return {
                                "kind": "mesh",
                                "meshes": mesh_items,
                            }
                        if len(d_items) == 1 and d_items[0].get("kind") in ("line", "polyline", "bbox"):
                            return {
                                "kind": "lightweight",
                                "lightweight": d_items[0],
                            }
                        raise SpeckleClientError(
                            "unsupported_multi_display_object",
                            f"{owner_label} has unsupported multi-{rel_label} primitive combination",
                        )
                    raise SpeckleClientError(
                        "unsupported_slice_geometry",
                        f"{owner_label} has no decodable SGEO geometry blobs",
                    )

                if is_full:
                    solid_blobs: dict[int, bytes] = {}
                    display_blobs_by_oid: dict[int, list[bytes]] = {}
                    centerline_blobs_by_oid: dict[int, list[bytes]] = {}
                    for oid, rel_name, raw_content in fetched_geoms:
                        if raw_content is None:
                            continue
                        oid_int = int(oid)
                        rel_str = str(rel_name)
                        blob_bytes = bytes(raw_content)
                        if rel_str == "SOLID":
                            solid_blobs[oid_int] = blob_bytes
                        elif rel_str == "DISPLAY":
                            display_blobs_by_oid.setdefault(oid_int, []).append(blob_bytes)
                        elif rel_str == "CENTERLINE":
                            centerline_blobs_by_oid.setdefault(oid_int, []).append(blob_bytes)

                    all_geom_oids = set(solid_blobs) | set(display_blobs_by_oid) | set(centerline_blobs_by_oid)
                    for oid_int in all_geom_oids:
                        if oid_int in solid_blobs:
                            raw_dm = solid_blobs[oid_int]
                            if len(raw_dm) > MAX_3DM_BLOB_BYTES:
                                raise SpeckleClientError(
                                    "payload_limit_exceeded",
                                    f"Object {oid_int} SOLID .3dm blob exceeds 16 MiB limit",
                                )
                            if len(raw_dm) < 32 or not raw_dm.startswith(b"3D Geometry File Format"):
                                raise SpeckleClientError(
                                    "invalid_3dm_blob",
                                    f"Object {oid_int} SOLID geometry lacks valid OpenNURBS .3dm header",
                                )
                            raw_displays = display_blobs_by_oid.get(oid_int, [])
                            fb_meshes: list[dict[str, Any]] = []
                            if len(raw_displays) == 1 and is_sgeo_blob(raw_displays[0]):
                                try:
                                    dec = decode_sgeo_to_full(raw_displays[0], verify_crc=True)
                                except SgeoDecodeError as exc:
                                    raise SpeckleClientError(exc.code, str(exc)) from exc
                                if dec is not None and dec.get("kind") == "mesh":
                                    fb_meshes = [dec]
                            full_raw_by_oid[oid_int] = {
                                "kind": "opennurbs_3dm",
                                "dm_bytes": raw_dm,
                                "fallback_meshes": fb_meshes,
                            }
                        elif oid_int in display_blobs_by_oid:
                            full_raw_by_oid[oid_int] = _decode_sgeo_display_blobs(
                                f"Object {oid_int}", display_blobs_by_oid[oid_int]
                            )
                        elif oid_int in centerline_blobs_by_oid:
                            raw_cls = centerline_blobs_by_oid[oid_int]
                            if len(raw_cls) != 1 or not is_sgeo_blob(raw_cls[0]):
                                raise SpeckleClientError(
                                    "unsupported_multi_display_object"
                                    if len(raw_cls) > 1
                                    else "unsupported_slice_geometry",
                                    f"Object {oid_int} CENTERLINE payload is unsupported for detail='full'",
                                )
                            try:
                                dec_cl = decode_sgeo_to_lightweight(raw_cls[0], verify_crc=True)
                            except SgeoDecodeError as exc:
                                raise SpeckleClientError(exc.code, str(exc)) from exc
                            if dec_cl is None:
                                raise SpeckleClientError(
                                    "unsupported_slice_geometry",
                                    f"Object {oid_int} CENTERLINE payload decoded to unsupported primitive",
                                )
                            full_raw_by_oid[oid_int] = {
                                "kind": "lightweight",
                                "lightweight": dec_cl,
                            }

                    # Resolve DISPLAY_INSTANCE -> def_ref -> DEFINES for objects lacking direct primary SOLID/DISPLAY geometry.
                    direct_primary_oids = {
                        oid_int
                        for oid_int, edges in by_oid_edges.items()
                        if edges.get("SOLID") or edges.get("DISPLAY")
                    }
                    needed_def_ref_counts: dict[int, int] = {}
                    for row in rows:
                        bid_val = row.get("bundleRowId")
                        if bid_val is None:
                            continue
                        oid_int = int(bid_val)
                        if oid_int in direct_primary_oids:
                            continue
                        for _, _, _, _, ndef_ref in by_oid.get(oid_int) or []:
                            if ndef_ref is not None:
                                needed_def_ref_counts[ndef_ref] = needed_def_ref_counts.get(ndef_ref, 0) + 1

                    if needed_def_ref_counts:
                        def_fetch_cap = max(len(needed_def_ref_counts) * 16, 2000)
                        conn.execute("CREATE TEMP TABLE _rook_def_refs (def_id BIGINT)")
                        conn.executemany(
                            "INSERT INTO _rook_def_refs (def_id) VALUES (?)",
                            [(d,) for d in sorted(needed_def_ref_counts)],
                        )
                        def_preflight_sql = (
                            f"WITH g_all AS ({union_sql}), "
                            "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                            "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                            "SELECT r.src AS def_id, r.dst AS dst, "
                            "g_all.content IS NULL AS is_missing, "
                            "CAST(COALESCE(octet_length(g_all.content), 0) AS BIGINT) AS byte_len "
                            "FROM rels r "
                            "JOIN rtypes rt ON rt.rel = r.rel "
                            "JOIN _rook_def_refs dr ON dr.def_id = r.src "
                            "LEFT JOIN g_all ON g_all.geom_idx = r.dst "
                            "WHERE rt.name = 'DEFINES' "
                            "ORDER BY r.src ASC, r.ord ASC LIMIT ?"
                        )
                        def_preflight_params: list[Any] = [
                            *geom_shard_canonical,
                            shard_by_table["relations"],
                            shard_by_table["rel_types"],
                            def_fetch_cap + 1,
                        ]
                        def_preflight_rows = _execute_sql(
                            conn,
                            def_preflight_sql,
                            def_preflight_params,
                            deadline=deadline,
                            timeout_seconds=timeout_seconds,
                        ).fetchall()
                        if len(def_preflight_rows) > def_fetch_cap:
                            raise SpeckleClientError(
                                "incomplete_slice_manifest",
                                f"Parquet DEFINES relation count exceeded limit ({def_fetch_cap}); narrow filters.",
                            )
                        wanted_def_pairs: list[tuple[int, int]] = []
                        for raw_def_id, raw_dst, is_missing, raw_byte_len in def_preflight_rows:
                            def_id_int = int(raw_def_id)
                            if bool(is_missing):
                                raise SpeckleClientError(
                                    "incomplete_bundle",
                                    f"Definition node {def_id_int} references dangling DEFINES geometry row {raw_dst}",
                                )
                            def_mult = needed_def_ref_counts.get(def_id_int, 1)
                            total_preflight_bytes += def_mult * (int(raw_byte_len or 0) * 4 + 1024)
                            if total_preflight_bytes > MAX_FULL_PULL_BYTES:
                                raise SpeckleClientError(
                                    "payload_limit_exceeded",
                                    f"Estimated full pull payload bytes exceed {MAX_FULL_PULL_BYTES} byte limit before fetch",
                                )
                            wanted_def_pairs.append((def_id_int, int(raw_dst)))

                        if wanted_def_pairs:
                            conn.execute(
                                "CREATE TEMP TABLE _rook_wanted_def_geoms (def_id BIGINT, geom_idx BIGINT)"
                            )
                            conn.executemany(
                                "INSERT INTO _rook_wanted_def_geoms (def_id, geom_idx) VALUES (?, ?)",
                                list(dict.fromkeys(wanted_def_pairs)),
                            )
                            def_geom_sql = (
                                f"WITH g_all AS ({union_sql}), "
                                "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                                "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                                "SELECT r.src AS def_id, g_all.content "
                                "FROM rels r "
                                "JOIN rtypes rt ON rt.rel = r.rel "
                                "JOIN _rook_wanted_def_geoms w ON w.def_id = r.src AND w.geom_idx = r.dst "
                                "JOIN g_all ON g_all.geom_idx = r.dst "
                                "WHERE rt.name = 'DEFINES' "
                                "ORDER BY r.src ASC, r.ord ASC LIMIT ?"
                            )
                            def_geom_params: list[Any] = [
                                *geom_shard_canonical,
                                shard_by_table["relations"],
                                shard_by_table["rel_types"],
                                def_fetch_cap + 1,
                            ]
                            fetched_def_geoms = _execute_sql(
                                conn,
                                def_geom_sql,
                                def_geom_params,
                                deadline=deadline,
                                timeout_seconds=timeout_seconds,
                            ).fetchall()
                            if len(fetched_def_geoms) > def_fetch_cap:
                                raise SpeckleClientError(
                                    "incomplete_slice_manifest",
                                    f"Parquet DEFINES expansion exceeded limit ({def_fetch_cap}); narrow filters before pulling.",
                                )
                            defines_blobs_by_def: dict[int, list[bytes]] = {}
                            for raw_def_id, raw_content in fetched_def_geoms:
                                if raw_content is None:
                                    continue
                                defines_blobs_by_def.setdefault(int(raw_def_id), []).append(bytes(raw_content))
                            for def_id_int, def_blobs in defines_blobs_by_def.items():
                                full_raw_by_def_ref[def_id_int] = _decode_sgeo_display_blobs(
                                    f"Definition {def_id_int}", def_blobs, rel_label="DEFINES"
                                )
                else:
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

                    direct_primary_oids = {
                        oid_int
                        for oid_int, (rel_str, _decoded_list) in buckets_by_oid.items()
                        if rel_str == "DISPLAY"
                    }
                    lw_def_refs = sorted(
                        {
                            ndef_ref
                            for row in rows
                            if row.get("bundleRowId") is not None
                            and int(row["bundleRowId"]) not in direct_primary_oids
                            for _, _, _, _, ndef_ref in (by_oid.get(int(row["bundleRowId"])) or [])
                            if ndef_ref is not None
                        }
                    )
                    if lw_def_refs:
                        def_fetch_cap = max(len(lw_def_refs) * 16, 2000)
                        conn.execute("CREATE TEMP TABLE _rook_lw_def_refs (def_id BIGINT)")
                        conn.executemany(
                            "INSERT INTO _rook_lw_def_refs (def_id) VALUES (?)",
                            [(d,) for d in lw_def_refs],
                        )
                        lw_def_sql = (
                            f"WITH g_all AS ({union_sql}), "
                            "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                            "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                            "SELECT r.src AS def_id, g_all.content "
                            "FROM rels r "
                            "JOIN rtypes rt ON rt.rel = r.rel "
                            "JOIN _rook_lw_def_refs dr ON dr.def_id = r.src "
                            "JOIN g_all ON g_all.geom_idx = r.dst "
                            "WHERE rt.name = 'DEFINES' "
                            "ORDER BY r.src ASC, r.ord ASC LIMIT ?"
                        )
                        lw_def_params: list[Any] = [
                            *geom_shard_canonical,
                            shard_by_table["relations"],
                            shard_by_table["rel_types"],
                            def_fetch_cap + 1,
                        ]
                        fetched_lw_def = _execute_sql(
                            conn,
                            lw_def_sql,
                            lw_def_params,
                            deadline=deadline,
                            timeout_seconds=timeout_seconds,
                        ).fetchall()
                        if len(fetched_lw_def) > def_fetch_cap:
                            raise SpeckleClientError(
                                "incomplete_slice_manifest",
                                f"Parquet DEFINES expansion exceeded limit ({def_fetch_cap}); narrow filters before pulling.",
                            )
                        lw_buckets_by_def: dict[int, list[dict[str, Any]]] = {}
                        for raw_def_id, raw_content in fetched_lw_def:
                            if raw_content is None:
                                continue
                            raw_view = memoryview(raw_content)
                            if not is_sgeo_blob(raw_view):
                                continue
                            decoded = decode_sgeo_to_lightweight(raw_view, verify_crc=True)
                            if decoded is None:
                                continue
                            lw_buckets_by_def.setdefault(int(raw_def_id), []).append(decoded)
                        for def_id_int, decoded_list in lw_buckets_by_def.items():
                            merged = merge_lightweight_geometries(decoded_list)
                            if merged is not None:
                                geom_by_def_ref[def_id_int] = merged

        def _row_has_explicit_geom(target: Mapping[str, Any]) -> bool:
            if all(target.get(k) is not None for k in ("minX", "minY", "maxX", "maxY")):
                return True
            if any(
                target.get(k) is not None
                for k in ("bbox", "bbox.min.x", "start", "baseLine.start", "line.start", "curvePoints")
            ):
                return True
            return False

        def _attach_decoded_geom(
            target: dict[str, Any],
            oid_value: Any,
            *,
            def_ref: int | None = None,
        ) -> None:
            if is_full or oid_value is None or _row_has_explicit_geom(target):
                return
            oid_int = int(oid_value)
            if oid_int in direct_primary_oids:
                decoded_geom = geom_by_oid.get(oid_int)
            elif def_ref is not None:
                decoded_geom = geom_by_def_ref.get(int(def_ref))
            else:
                decoded_geom = geom_by_oid.get(oid_int)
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

        def _build_trusted_entry(
            oid_int: int,
            *,
            def_ref: int | None = None,
            eav_units: str | None,
            fallback_units: str | None,
        ) -> TrustedFullGeometry | None:
            if oid_int in direct_primary_oids:
                raw_entry = full_raw_by_oid.get(oid_int)
            elif def_ref is not None:
                raw_entry = full_raw_by_def_ref.get(int(def_ref))
            else:
                raw_entry = full_raw_by_oid.get(oid_int)
            if raw_entry is None:
                return None
            r_kind = raw_entry["kind"]
            if r_kind == "opennurbs_3dm":
                fb_raw = raw_entry.get("fallback_meshes") or []
                fb_merged: dict[str, Any] | None = None
                if fb_raw:
                    fb_merged = _merge_full_meshes(
                        fb_raw, eav_units=eav_units, fallback_units=fallback_units
                    )
                return TrustedFullGeometry(
                    kind="opennurbs_3dm",
                    object_index=oid_int,
                    dm_bytes=raw_entry["dm_bytes"],
                    fallback_display_mesh=fb_merged,
                    source_units=eav_units,
                    eav_units=eav_units,
                    fallback_units=fallback_units,
                )
            if r_kind == "mesh":
                merged_mesh = _merge_full_meshes(
                    raw_entry["meshes"], eav_units=eav_units, fallback_units=fallback_units
                )
                return TrustedFullGeometry(
                    kind="mesh",
                    object_index=oid_int,
                    mesh=merged_mesh,
                    source_units=str(merged_mesh["units"]),
                    eav_units=eav_units,
                    fallback_units=fallback_units,
                )
            if r_kind == "lightweight":
                lw = dict(raw_entry["lightweight"])
                lw_units = lw.get("units")
                if not lw_units and (eav_units or fallback_units):
                    lw["units"] = eav_units or fallback_units
                return TrustedFullGeometry(
                    kind="lightweight",
                    object_index=oid_int,
                    lightweight=lw,
                    source_units=str(lw.get("units") or eav_units or fallback_units or ""),
                    eav_units=eav_units,
                    fallback_units=fallback_units,
                )
            return None

        enriched: list[dict[str, Any]] = []
        trusted_full_by_idx: dict[int, TrustedFullGeometry] = {}

        def _append_enriched_row(
            copy_row: dict[str, Any],
            oid_int: int | None,
            *,
            def_ref: int | None = None,
            eav_units: str | None,
            fallback_units: str | None,
        ) -> None:
            if max_rows is not None and len(enriched) + 1 > int(max_rows):
                raise SpeckleClientError(
                    "incomplete_slice_manifest",
                    f"Parquet placement expansion exceeded max_rows limit ({int(max_rows)}); narrow filters before pulling.",
                )
            idx_out = len(enriched)
            enriched.append(copy_row)
            if is_full and oid_int is not None:
                trusted = _build_trusted_entry(
                    oid_int, def_ref=def_ref, eav_units=eav_units, fallback_units=fallback_units
                )
                if trusted is not None:
                    trusted_full_by_idx[idx_out] = trusted

        for row in rows:
            bid = row.get("bundleRowId")
            oid_int = int(bid) if bid is not None else None
            orig_eav_units = (
                str(row["units"]).strip() if row.get("units") and str(row["units"]).strip() else None
            )
            placements = by_oid.get(oid_int) if oid_int is not None else None
            if not placements:
                copy_row = dict(row)
                _attach_decoded_geom(copy_row, bid)
                if default_units and not copy_row.get("units"):
                    copy_row["units"] = default_units
                _append_enriched_row(
                    copy_row,
                    oid_int,
                    eav_units=orig_eav_units,
                    fallback_units=default_units,
                )
                continue

            total_p = len(placements)
            for idx, (nname, ntransform, nunits, nelev, ndef_ref) in enumerate(placements):
                copy_row = dict(row)
                _attach_decoded_geom(copy_row, bid, def_ref=ndef_ref)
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
                _append_enriched_row(
                    copy_row,
                    oid_int,
                    def_ref=ndef_ref,
                    eav_units=orig_eav_units,
                    fallback_units=placement_units,
                )

        return (enriched, trusted_full_by_idx) if return_trusted_full else enriched
    finally:
        deadline_timer.cancel()
        conn.close()


def _extract_bundle_shard_maps(
    bundle_manifest: Mapping[str, Any],
) -> tuple[dict[str, str], list[str]]:
    """Extract singleton table map and geometries shard paths from a Parquet v4 manifest."""
    shards_map: dict[str, str] = {}
    geom_shard_rel_paths: list[str] = []
    for entry in bundle_manifest.get("shards") or []:
        if isinstance(entry, Mapping) and entry.get("table") and entry.get("path"):
            tbl = str(entry["table"])
            path_str = str(entry["path"])
            if tbl == "geometries":
                geom_shard_rel_paths.append(path_str)
            elif tbl not in shards_map:
                shards_map[tbl] = path_str
    if not shards_map and isinstance(bundle_manifest.get("files"), Mapping):
        for k, v in bundle_manifest["files"].items():
            tbl = str(k)
            if tbl == "geometries" or tbl.startswith("geometries."):
                geom_shard_rel_paths.append(str(v))
            else:
                shards_map[tbl] = str(v)
    return shards_map, geom_shard_rel_paths


def _query_nodes_default_units_and_cols(
    conn: Any,
    shard_by_table: Mapping[str, str],
    *,
    deadline: float,
    timeout_seconds: float,
) -> tuple[str | None, set[str]]:
    """Inspect `nodes` schema columns and extract bundle root/document default length units."""
    default_units: str | None = None
    node_cols: set[str] = set()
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
        urow = _execute_sql(
            conn,
            units_sql,
            units_params,
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        ).fetchone()
        if urow and urow[0]:
            default_units = str(urow[0]).strip() or None
    except Exception:
        default_units = None
    return default_units, node_cols


def _lightweight_geom_to_local_bounds(
    geom: Mapping[str, Any] | None,
) -> tuple[float, float, float, float, float, float] | None:
    """Convert a decoded lightweight SGEO dict (`bbox`/`line`/`polyline`) to finite local bounds."""
    if not isinstance(geom, Mapping):
        return None
    kind = geom.get("kind")
    if kind == "bbox":
        vals = (
            geom.get("minX"),
            geom.get("minY"),
            geom.get("minZ"),
            geom.get("maxX"),
            geom.get("maxY"),
            geom.get("maxZ"),
        )
        if any(v is None for v in vals):
            return None
        nums = tuple(float(v) for v in vals)  # type: ignore[arg-type]
        if not all(math.isfinite(x) for x in nums):
            return None
        return (
            min(nums[0], nums[3]),
            min(nums[1], nums[4]),
            min(nums[2], nums[5]),
            max(nums[0], nums[3]),
            max(nums[1], nums[4]),
            max(nums[2], nums[5]),
        )
    pts: Sequence[Sequence[Any]] = ()
    if kind == "line":
        s_pt, e_pt = geom.get("start"), geom.get("end")
        if isinstance(s_pt, Sequence) and isinstance(e_pt, Sequence):
            pts = (s_pt, e_pt)
    elif kind == "polyline":
        raw_pts = geom.get("curvePoints")
        if isinstance(raw_pts, Sequence):
            pts = raw_pts
    if not pts:
        return None
    xs: list[float] = []
    ys: list[float] = []
    zs: list[float] = []
    for pt in pts:
        if not isinstance(pt, Sequence) or len(pt) < 3:
            return None
        fx, fy, fz = float(pt[0]), float(pt[1]), float(pt[2])
        if not (math.isfinite(fx) and math.isfinite(fy) and math.isfinite(fz)):
            return None
        xs.append(fx)
        ys.append(fy)
        zs.append(fz)
    return (min(xs), min(ys), min(zs), max(xs), max(ys), max(zs))


def _world_bounds_meters_for_box(
    local_bounds: tuple[float, float, float, float, float, float],
    *,
    geom_units: str,
    obj_tf: Sequence[float] | None,
    obj_tf_units: str | None,
    place_tf: Sequence[float] | None,
    place_tf_units: str | None,
) -> tuple[float, float, float, float, float, float] | None:
    """Transform local AABB into world coordinates in meters; returns None on invalid math."""
    geom_scale = unit_to_meters(geom_units)
    lx0, ly0, lz0, lx1, ly1, lz1 = local_bounds
    if obj_tf is None and place_tf is None:
        return (
            lx0 * geom_scale,
            ly0 * geom_scale,
            lz0 * geom_scale,
            lx1 * geom_scale,
            ly1 * geom_scale,
            lz1 * geom_scale,
        )
    xs: list[float] = []
    ys: list[float] = []
    zs: list[float] = []
    for x in (lx0, lx1):
        for y in (ly0, ly1):
            for z in (lz0, lz1):
                cur = (x, y, z)
                if obj_tf is not None:
                    cur = apply_matrix4_in_units(
                        cur, obj_tf, tf_units=obj_tf_units, target_units=geom_units
                    )
                if place_tf is not None:
                    cur = apply_matrix4_in_units(
                        cur, place_tf, tf_units=place_tf_units, target_units=geom_units
                    )
                if not all(math.isfinite(v) for v in cur):
                    return None
                xs.append(cur[0] * geom_scale)
                ys.append(cur[1] * geom_scale)
                zs.append(cur[2] * geom_scale)
    return (min(xs), min(ys), min(zs), max(xs), max(ys), max(zs))


def enrich_parquet_diff_bounds(
    bundle_manifest: Mapping[str, Any],
    *,
    bundle_dir: Path,
    rows: list[dict[str, Any]],
    fallback_units: str | None = None,
    timeout_seconds: float = DEFAULT_DUCKDB_TIMEOUT_SECONDS,
) -> list[dict[str, Any]]:
    """Attach world-space `minX..maxZ` bounds (meters) from SGEO shards for diffing without mutating row identity."""
    if not rows:
        return []

    shards_map, geom_shard_rel_paths = _extract_bundle_shard_maps(bundle_manifest)
    if (
        not geom_shard_rel_paths
        or "nodes" not in shards_map
        or "relations" not in shards_map
        or "rel_types" not in shards_map
    ):
        return [dict(r) for r in rows]

    bounds_keys = ("minX", "minY", "minZ", "maxX", "maxY", "maxZ")
    target_oids = sorted(
        {
            int(r["bundleRowId"])
            for r in rows
            if r.get("bundleRowId") is not None
            and not all(r.get(k) is not None for k in bounds_keys)
        }
    )
    if not target_oids:
        return [dict(r) for r in rows]

    core_tables = [t for t in ("nodes", "relations", "rel_types", "node_kinds", "meta") if t in shards_map]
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
        default_units, node_cols = _query_nodes_default_units_and_cols(
            conn,
            shard_by_table,
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        )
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
        if not idx_col or not content_col:
            return [dict(r) for r in rows]

        conn.execute("CREATE TEMP TABLE _rook_diff_oids (oid BIGINT)")
        conn.executemany(
            "INSERT INTO _rook_diff_oids (oid) VALUES (?)",
            [(oid,) for oid in target_oids],
        )

        # 1. Resolve DISPLAY_INSTANCE placements (`transform`, `units`, `def_ref`)
        has_def_ref = "def_ref" in node_cols
        def_ref_cte_col = ", def_ref" if has_def_ref else ""
        def_ref_sel_col = "n.def_ref" if has_def_ref else "NULL AS def_ref"
        place_cap = max(len(target_oids) * 16, 10_000)
        place_sql = (
            "WITH rels AS (SELECT rel, src, dst FROM read_parquet(?)), "
            "rtypes AS (SELECT rel, name FROM read_parquet(?)), "
            f"nds AS (SELECT id, transform, units{def_ref_cte_col} FROM read_parquet(?)) "
            "SELECT r.src AS object_index, n.id AS dst_node_id, n.transform, n.units, "
            f"{def_ref_sel_col} "
            "FROM rels r "
            "JOIN rtypes rt ON rt.rel = r.rel "
            "JOIN _rook_diff_oids d ON d.oid = r.src "
            "LEFT JOIN nds n ON n.id = r.dst "
            "WHERE rt.name = 'DISPLAY_INSTANCE' "
            "ORDER BY r.src ASC, r.dst ASC LIMIT ?"
        )
        fetched_rels = _execute_sql(
            conn,
            place_sql,
            [
                shard_by_table["relations"],
                shard_by_table["rel_types"],
                shard_by_table["nodes"],
                place_cap + 1,
            ],
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        ).fetchall()
        placements_capped = len(fetched_rels) > place_cap
        by_oid: dict[int, list[tuple[Any, Any, int | None]]] = {}
        bad_placement_oids: set[int] = set()
        if not placements_capped:
            for raw_oid, dst_node_id, ntransform, nunits, ndef_ref in fetched_rels:
                oid_int = int(raw_oid)
                if dst_node_id is None:
                    bad_placement_oids.add(oid_int)
                    continue
                by_oid.setdefault(oid_int, []).append(
                    (ntransform, nunits, int(ndef_ref) if ndef_ref is not None else None)
                )

        # 2. Decode direct geometry blobs (`DISPLAY` > `CENTERLINE` > `SOLID`)
        q_idx = _quote_ident(idx_col)
        q_content = _quote_ident(content_col)
        union_sql = " UNION ALL ".join(
            f"SELECT {q_idx} AS geom_idx, {q_content} AS content FROM read_parquet(?)"
            for _ in geom_shard_canonical
        )
        geom_cap = max(len(target_oids) * 16, 20_000)
        geom_sql = (
            f"WITH g_all AS ({union_sql}), "
            "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
            "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
            "SELECT r.src AS object_index, rt.name AS rel_name, g_all.content "
            "FROM rels r "
            "JOIN rtypes rt ON rt.rel = r.rel "
            "JOIN _rook_diff_oids d ON d.oid = r.src "
            "JOIN g_all ON g_all.geom_idx = r.dst "
            "WHERE rt.name IN ('DISPLAY', 'SOLID', 'CENTERLINE') "
            "ORDER BY r.src ASC, "
            "CASE rt.name WHEN 'DISPLAY' THEN 0 WHEN 'CENTERLINE' THEN 1 ELSE 2 END ASC, "
            "r.ord ASC LIMIT ?"
        )
        fetched_geoms = _execute_sql(
            conn,
            geom_sql,
            [
                *geom_shard_canonical,
                shard_by_table["relations"],
                shard_by_table["rel_types"],
                geom_cap + 1,
            ],
            deadline=deadline,
            timeout_seconds=timeout_seconds,
        ).fetchall()
        if len(fetched_geoms) > geom_cap:
            return [dict(r) for r in rows]

        buckets_by_oid: dict[int, tuple[str, list[dict[str, Any]]]] = {}
        bad_geom_oids: set[int] = set()
        for raw_oid, rel_name, raw_content in fetched_geoms:
            if raw_content is None:
                continue
            oid_int = int(raw_oid)
            if oid_int in bad_geom_oids:
                continue
            rel_str = str(rel_name)
            existing = buckets_by_oid.get(oid_int)
            if existing is not None and existing[0] != rel_str:
                continue
            raw_view = memoryview(raw_content)
            if not is_sgeo_blob(raw_view):
                continue
            try:
                decoded = decode_sgeo_to_lightweight(raw_view, verify_crc=True)
            except SgeoDecodeError:
                bad_geom_oids.add(oid_int)
                buckets_by_oid.pop(oid_int, None)
                continue
            if decoded is None:
                continue
            if existing is None:
                buckets_by_oid[oid_int] = (rel_str, [decoded])
            else:
                existing[1].append(decoded)

        geom_by_oid: dict[int, dict[str, Any]] = {}
        for oid_int, (_rel_str, decoded_list) in buckets_by_oid.items():
            merged = merge_lightweight_geometries(decoded_list)
            if merged is not None:
                geom_by_oid[oid_int] = merged

        direct_primary_oids = {
            oid_int
            for oid_int, (rel_str, _decoded_list) in buckets_by_oid.items()
            if rel_str == "DISPLAY"
        }

        # 3. Decode `DEFINES` blobs referenced by `DISPLAY_INSTANCE` nodes for non-direct objects
        geom_by_def_ref: dict[int, dict[str, Any]] = {}
        bad_def_refs: set[int] = set()
        diff_def_refs = sorted(
            {
                ndef_ref
                for oid_int in target_oids
                if oid_int not in direct_primary_oids
                for _ntf, _nu, ndef_ref in (by_oid.get(oid_int) or [])
                if ndef_ref is not None
            }
        )
        if diff_def_refs:
            def_cap = max(len(diff_def_refs) * 16, 20_000)
            conn.execute("CREATE TEMP TABLE _rook_diff_def_refs (def_id BIGINT)")
            conn.executemany(
                "INSERT INTO _rook_diff_def_refs (def_id) VALUES (?)",
                [(d,) for d in diff_def_refs],
            )
            def_sql = (
                f"WITH g_all AS ({union_sql}), "
                "rels AS (SELECT rel, src, dst, ord FROM read_parquet(?)), "
                "rtypes AS (SELECT rel, name FROM read_parquet(?)) "
                "SELECT r.src AS def_id, g_all.content "
                "FROM rels r "
                "JOIN rtypes rt ON rt.rel = r.rel "
                "JOIN _rook_diff_def_refs dr ON dr.def_id = r.src "
                "JOIN g_all ON g_all.geom_idx = r.dst "
                "WHERE rt.name = 'DEFINES' "
                "ORDER BY r.src ASC, r.ord ASC LIMIT ?"
            )
            fetched_def = _execute_sql(
                conn,
                def_sql,
                [
                    *geom_shard_canonical,
                    shard_by_table["relations"],
                    shard_by_table["rel_types"],
                    def_cap + 1,
                ],
                deadline=deadline,
                timeout_seconds=timeout_seconds,
            ).fetchall()
            if len(fetched_def) <= def_cap:
                def_buckets: dict[int, list[dict[str, Any]]] = {}
                for raw_def_id, raw_content in fetched_def:
                    if raw_content is None:
                        continue
                    def_id_int = int(raw_def_id)
                    if def_id_int in bad_def_refs:
                        continue
                    raw_view = memoryview(raw_content)
                    if not is_sgeo_blob(raw_view):
                        continue
                    try:
                        decoded = decode_sgeo_to_lightweight(raw_view, verify_crc=True)
                    except SgeoDecodeError:
                        bad_def_refs.add(def_id_int)
                        def_buckets.pop(def_id_int, None)
                        continue
                    if decoded is not None:
                        def_buckets.setdefault(def_id_int, []).append(decoded)
                for def_id_int, decoded_list in def_buckets.items():
                    merged = merge_lightweight_geometries(decoded_list)
                    if merged is not None:
                        geom_by_def_ref[def_id_int] = merged

        # 4. Compute world-space bounds (meters) per row without mutating identity or non-ignored properties
        fb_clean = str(fallback_units).strip() if fallback_units and str(fallback_units).strip() else None
        out_rows: list[dict[str, Any]] = []
        for row in rows:
            copy_row = dict(row)
            bid = row.get("bundleRowId")
            if bid is None or all(row.get(k) is not None for k in bounds_keys):
                out_rows.append(copy_row)
                continue
            oid_int = int(bid)
            if oid_int in bad_geom_oids or oid_int in bad_placement_oids:
                out_rows.append(copy_row)
                continue

            row_units_clean = (
                str(row["units"]).strip() if row.get("units") and str(row["units"]).strip() else None
            )
            try:
                obj_tf = parse_transform_matrix(row)
            except SpeckleClientError:
                out_rows.append(copy_row)
                continue
            obj_tf_units = (
                (str(row["transformUnits"]).strip() if row.get("transformUnits") and str(row["transformUnits"]).strip() else None)
                or row_units_clean
                or default_units
                or fb_clean
            )

            placements = None if placements_capped else by_oid.get(oid_int)
            world_bounds: tuple[float, float, float, float, float, float] | None = None

            if placements:
                accum: list[tuple[float, float, float, float, float, float]] = []
                all_ok = True
                for ntransform, nunits, ndef_ref in placements:
                    if oid_int in direct_primary_oids:
                        geom = geom_by_oid.get(oid_int)
                    elif ndef_ref is not None:
                        if ndef_ref in bad_def_refs:
                            all_ok = False
                            break
                        geom = geom_by_def_ref.get(ndef_ref)
                    else:
                        geom = geom_by_oid.get(oid_int)
                    local_bounds = _lightweight_geom_to_local_bounds(geom)
                    if geom is None or local_bounds is None:
                        all_ok = False
                        break
                    place_units_clean = (
                        str(nunits).strip() if nunits and str(nunits).strip() else None
                    )
                    geom_units = (
                        (str(geom["units"]).strip() if geom.get("units") and str(geom["units"]).strip() else None)
                        or row_units_clean
                        or place_units_clean
                        or default_units
                        or fb_clean
                    )
                    if not geom_units:
                        all_ok = False
                        break
                    try:
                        place_tf = (
                            parse_transform_matrix({"transform": ntransform})
                            if ntransform is not None
                            else None
                        )
                        wb = _world_bounds_meters_for_box(
                            local_bounds,
                            geom_units=geom_units,
                            obj_tf=obj_tf,
                            obj_tf_units=obj_tf_units or geom_units,
                            place_tf=place_tf,
                            place_tf_units=place_units_clean or default_units or fb_clean or geom_units,
                        )
                    except (SpeckleClientError, TypeError, ValueError, ArithmeticError):
                        all_ok = False
                        break
                    if wb is None:
                        all_ok = False
                        break
                    accum.append(wb)
                if all_ok and accum:
                    world_bounds = (
                        min(b[0] for b in accum),
                        min(b[1] for b in accum),
                        min(b[2] for b in accum),
                        max(b[3] for b in accum),
                        max(b[4] for b in accum),
                        max(b[5] for b in accum),
                    )
            elif not placements_capped or oid_int in direct_primary_oids:
                geom = geom_by_oid.get(oid_int)
                local_bounds = _lightweight_geom_to_local_bounds(geom)
                if geom is not None and local_bounds is not None:
                    geom_units = (
                        (str(geom["units"]).strip() if geom.get("units") and str(geom["units"]).strip() else None)
                        or row_units_clean
                        or default_units
                        or fb_clean
                    )
                    if geom_units:
                        try:
                            world_bounds = _world_bounds_meters_for_box(
                                local_bounds,
                                geom_units=geom_units,
                                obj_tf=obj_tf,
                                obj_tf_units=obj_tf_units or geom_units,
                                place_tf=None,
                                place_tf_units=None,
                            )
                        except (SpeckleClientError, TypeError, ValueError, ArithmeticError):
                            world_bounds = None

            if world_bounds is not None:
                copy_row["minX"] = world_bounds[0]
                copy_row["minY"] = world_bounds[1]
                copy_row["minZ"] = world_bounds[2]
                copy_row["maxX"] = world_bounds[3]
                copy_row["maxY"] = world_bounds[4]
                copy_row["maxZ"] = world_bounds[5]
                copy_row["units"] = "m"
            out_rows.append(copy_row)
        return out_rows
    finally:
        deadline_timer.cancel()
        conn.close()
