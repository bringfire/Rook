"""Tests for real bundle-spec 1.5.0 DuckDB querying, Path B, legacy pagination, and diffing."""

from __future__ import annotations

from pathlib import Path

import duckdb
import pytest

from rook.speckle.client import SpeckleClientError
from rook.speckle.diff import diff_element_sets
from rook.speckle.principals import PrincipalStorage
from rook.speckle.query import (
    open_locked_duckdb,
    query_legacy_objects,
    query_parquet_bundle,
)


def _write_table(path: Path, ddl: str, rows: list[tuple]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    conn = duckdb.connect(":memory:")
    try:
        conn.execute(ddl)
        if rows:
            placeholders = ", ".join("?" for _ in rows[0])
            conn.executemany(f"INSERT INTO t VALUES ({placeholders})", rows)
        conn.execute(f"COPY t TO '{path.resolve().as_posix()}' (FORMAT PARQUET)")
    finally:
        conn.close()


def _create_bundle_spec_dir(bundle_dir: Path) -> dict[str, object]:
    files = {
        "objects": bundle_dir / "v1.eav.objects.parquet",
        "paths": bundle_dir / "v1.eav.paths.parquet",
        "eav": bundle_dir / "v1.eav.eav.parquet",
        "object_type": bundle_dir / "v1.eav.object_type.parquet",
        "type_eav": bundle_dir / "v1.eav.type_eav.parquet",
        "nodes": bundle_dir / "v1.envelope.nodes.parquet",
        "relations": bundle_dir / "v1.envelope.relations.parquet",
        "rel_types": bundle_dir / "v1.envelope.rel_types.parquet",
        "node_kinds": bundle_dir / "v1.envelope.node_kinds.parquet",
        "meta": bundle_dir / "v1.envelope.meta.parquet",
    }
    _write_table(
        files["objects"],
        "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)",
        [(0, "col-1"), (1, "wall-1"), (2, "beam-1")],
    )
    _write_table(
        files["paths"],
        "CREATE TABLE t (path_index INTEGER, path VARCHAR)",
        [(0, "category"), (1, "level"), (2, "units"), (3, "TypeName"), (4, "Width"), (5, "Note")],
    )
    _write_table(
        files["eav"],
        "CREATE TABLE t (object_index INTEGER, path_index INTEGER, value_string VARCHAR, "
        "value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)",
        [
            (0, 0, "Structural Columns", None, None, None, None),
            (0, 1, "Level 1", None, None, None, None),
            (0, 2, "m", None, None, None, None),
            (0, 4, None, 10.0, None, "m", None),
            (0, 5, "\u03c0" * 600, None, None, None, None),
            (1, 0, "Walls", None, None, None, None),
            (1, 1, "Level 2", None, None, None, None),
            (1, 4, None, 25.0, None, "m", None),
            (2, 0, "Structural Framing", None, None, None, None),
        ],
    )
    _write_table(
        files["object_type"],
        "CREATE TABLE t (object_index INTEGER, type_index INTEGER)",
        [(0, 10)],
    )
    _write_table(
        files["type_eav"],
        "CREATE TABLE t (type_index INTEGER, path_index INTEGER, value_string VARCHAR, "
        "value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)",
        [(10, 3, "W310x97", None, None, None, None)],
    )
    _write_table(
        files["nodes"],
        "CREATE TABLE t (id INTEGER, kind INTEGER, name VARCHAR, def_ref INTEGER, transform VARCHAR, "
        "units VARCHAR, subtype VARCHAR, elevation DOUBLE, gh_topology VARCHAR)",
        [(0, 1, "Level 1", None, None, "m", "Collection", 0.0, None)],
    )
    _write_table(
        files["relations"],
        "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER, ord INTEGER)",
        [(1, 0, 0, 0)],
    )
    _write_table(
        files["rel_types"],
        "CREATE TABLE t (rel INTEGER, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)",
        [(1, "IN_LEVEL", "object", "node")],
    )
    _write_table(
        files["node_kinds"],
        "CREATE TABLE t (kind INTEGER, name VARCHAR)",
        [(1, "Collection")],
    )
    _write_table(
        files["meta"],
        "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR)",
        [("1.5.0", "revit-connector")],
    )
    return {
        "shards": [{"table": k, "name": p.name, "path": str(p)} for k, p in files.items()]
    }


def test_duckdb_lock_order_and_exact_version_dir_isolation(tmp_path: Path) -> None:
    s_a = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    s_b = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-b", data_root=tmp_path
    )
    dir_a_v1 = s_a.bundle_cache_dir("p1", "m1", "v1")
    dir_a_v2 = s_a.bundle_cache_dir("p1", "m1", "v2")
    dir_b_v1 = s_b.bundle_cache_dir("p1", "m1", "v1")

    shard_a1 = dir_a_v1 / "v1.eav.objects.parquet"
    shard_a2 = dir_a_v2 / "v2.eav.objects.parquet"
    shard_b1 = dir_b_v1 / "v1.eav.objects.parquet"
    _write_table(shard_a1, "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)", [(0, "app-1")])
    _write_table(shard_a2, "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)", [(0, "app-v2")])
    _write_table(shard_b1, "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)", [(0, "app-secret")])

    conn, allowed, limits = open_locked_duckdb([shard_a1], cache_root=dir_a_v1)
    try:
        assert limits["enable_external_access"] == "false"
        assert limits["lock_configuration"] == "true"
        assert limits["threads"] == "2"

        assert conn.execute("SELECT application_id FROM read_parquet(?)", [allowed]).fetchall() == [("app-1",)]
        # Both foreign principal shard AND sibling version shard in same account MUST be denied!
        with pytest.raises(duckdb.PermissionException):
            conn.execute("SELECT * FROM read_parquet(?)", [str(shard_b1.resolve())]).fetchall()
        with pytest.raises(duckdb.PermissionException):
            conn.execute("SELECT * FROM read_parquet(?)", [str(shard_a2.resolve())]).fetchall()
        with pytest.raises(duckdb.InvalidInputException):
            conn.execute("SET enable_external_access = true")
    finally:
        conn.close()

    with pytest.raises(Exception):
        open_locked_duckdb([shard_a2], cache_root=dir_a_v1)


def test_real_bundle_spec_datasets_and_strict_byte_cap(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    bundle_dir = storage.bundle_cache_dir("p1", "m1", "v1")
    manifest = _create_bundle_spec_dir(bundle_dir)

    # 1. objects dataset with EAV path filter + inherited type_eav attribute
    objs = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="objects",
        filters=[{"field": "category", "op": "contains", "value": "Structural"}],
    )
    assert objs["readerFormat"] == "parquet_v4"
    assert objs["count"] == 2
    col_row = next(r for r in objs["rows"] if r["applicationId"] == "col-1")
    assert col_row["TypeName"] == "W310x97"  # inherited from type_eav!

    # 2. properties dataset
    props = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="properties",
        filters=[{"field": "path", "op": "eq", "value": "level"}],
    )
    assert props["count"] == 2

    # 3. relations dataset
    rels = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="relations",
        filters=[{"field": "relName", "op": "eq", "value": "IN_LEVEL"}],
    )
    assert rels["count"] == 1
    assert rels["rows"][0]["srcNs"] == "object"

    # 4. nodes dataset
    nodes = query_parquet_bundle(manifest, bundle_dir=bundle_dir, dataset="nodes")
    assert nodes["count"] == 1
    assert nodes["rows"][0]["name"] == "Level 1"

    # 5. First-row strict max_response_bytes cap
    tiny = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="properties",
        max_response_bytes=10,
    )
    assert tiny["rows"] == []
    assert tiny["count"] == 0
    assert tiny["truncated"] is True
    assert tiny["truncatedReason"] == "row_exceeds_max_response_bytes"

    # 6. bbox_intersects explicitly refused on undecoded SGEO bundle
    with pytest.raises(SpeckleClientError) as exc_bbox:
        query_parquet_bundle(
            manifest,
            bundle_dir=bundle_dir,
            filters=[{"op": "bbox_intersects", "min": [0, 0, 0], "max": [1, 1, 1]}],
        )
    assert exc_bbox.value.code == "unsupported_query"


def test_path_b_refuses_parquet_when_duckdb_absent(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    monkeypatch.setattr("rook.speckle.query._import_duckdb", lambda: None)
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    bundle_dir = storage.bundle_cache_dir("p1", "m1", "v1")
    shard = bundle_dir / "v1.eav.objects.parquet"
    shard.parent.mkdir(parents=True, exist_ok=True)
    shard.write_bytes(b"PAR1")

    with pytest.raises(SpeckleClientError) as exc:
        open_locked_duckdb([shard], cache_root=bundle_dir)
    assert exc.value.code == "unsupported_format"
    assert "parquet_reader_not_installed" in exc.value.message


def test_legacy_dataset_rejection_truncation_and_diff_correctness() -> None:
    legacy_root = {
        "id": "root-hash",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"name": "Root"},
        "children": {
            "totalCount": 5,
            "objects": [
                {
                    "id": "wall-hash",
                    "speckleType": "Objects.BuiltElements.Wall",
                    "data": {"applicationId": "app-wall-1", "level": "Level 1"},
                }
            ],
        },
        "childrenTruncated": True,
    }
    with pytest.raises(SpeckleClientError) as exc_ds:
        query_legacy_objects(legacy_root, dataset="properties")
    assert exc_ds.value.code == "unsupported_format"

    q = query_legacy_objects(legacy_root, filters=[{"field": "level", "op": "eq", "value": "Missing"}])
    assert q["count"] == 0
    assert q["truncated"] is True  # Honest even when matched rows == 0!

    # Diff P1.11: (1) 1 base vs 2 target duplicate applicationId yields 0 removals;
    # (2) symmetric box scaling around same center is detected via boundsChanged.
    base = [
        {"bundleRowId": 1, "applicationId": "dup-one-side", "level": "L1"},
        {"bundleRowId": 2, "applicationId": "sym-box", "minX": -1, "minY": -1, "minZ": -1, "maxX": 1, "maxY": 1, "maxZ": 1, "units": "m"},
    ]
    target = [
        {"bundleRowId": 1, "applicationId": "dup-one-side", "level": "L1"},
        {"bundleRowId": 2, "applicationId": "dup-one-side", "level": "L2"},
        {"bundleRowId": 3, "applicationId": "sym-box", "minX": -2, "minY": -2, "minZ": -2, "maxX": 2, "maxY": 2, "maxZ": 2, "units": "m"},
    ]
    diff = diff_element_sets(
        base,
        target,
        base_meta={"modelId": "m1"},
        target_meta={"modelId": "m1"},
        target_truncated=True,
    )
    assert diff["ambiguous"] is True
    assert diff["incomplete"] is True
    assert diff["definitive"] is False
    assert diff["truncatedSides"] == ["target"]
    assert diff["summary"]["removedCount"] == 0
    assert diff["summary"]["addedCount"] == 0
    assert diff["summary"]["modifiedCount"] == 1
    assert diff["modified"][0]["applicationId"] == "sym-box"
    assert diff["modified"][0]["boundsChanged"] is True
    assert "centroidDisplacementMeters" not in diff["modified"][0]
    assert diff["modified"][0]["boundsDeltaMeters"]["maxX"] == pytest.approx(1.0)


def test_numeric_between_identity_projection_unicode_cap_and_box_diff(tmp_path: Path) -> None:
    import json

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    bundle_dir = storage.bundle_cache_dir("p1", "m1", "v1")
    manifest = _create_bundle_spec_dir(bundle_dir)

    # 1. Numeric EAV `between` works without DuckDB BinderException
    num = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="objects",
        filters=[{"field": "Width", "op": "between", "value": [5, 15]}],
        columns=["bundleRowId", "applicationId", "Width"],
    )
    assert num["count"] == 1
    assert num["rows"][0]["applicationId"] == "col-1"

    # 2. Identity-only projection returns cleanly even when objects have large Unicode props
    ident_only = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="objects",
        columns=["bundleRowId", "applicationId"],
        max_response_bytes=400,
    )
    assert ident_only["count"] == 3
    assert set(ident_only["rows"][0].keys()) == {"bundleRowId", "applicationId"}

    # 3. Unicode row under 1,100-byte rendered JSON cap is refused cleanly
    unicode_capped = query_parquet_bundle(
        manifest,
        bundle_dir=bundle_dir,
        dataset="objects",
        filters=[{"field": "applicationId", "op": "eq", "value": "col-1"}],
        max_response_bytes=1100,
    )
    assert unicode_capped["rows"] == []
    assert unicode_capped["truncated"] is True
    assert unicode_capped["truncatedReason"] == "row_exceeds_max_response_bytes"

    # 4. Legacy nested properties, Speckle Box geometry, contentId change, and bundle geometry completeness
    box_root_v1 = {
        "id": "root-1",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"name": "Root"},
        "children": {
            "totalCount": 1,
            "objects": [
                {
                    "id": "wall-hash-v1",
                    "speckleType": "Objects.BuiltElements.Wall",
                    "data": {
                        "applicationId": "app-w1",
                        "units": "m",
                        "parameters": {"Height": 3.0},
                        "bbox": {
                            "basePlane": {
                                "origin": {"x": 0.0, "y": 0.0, "z": 0.0},
                                "xdir": {"x": 1.0, "y": 0.0, "z": 0.0},
                                "ydir": {"x": 0.0, "y": 1.0, "z": 0.0},
                                "normal": {"x": 0.0, "y": 0.0, "z": 1.0},
                            },
                            "xSize": {"start": 0.0, "end": 1.0},
                            "ySize": {"start": 0.0, "end": 1.0},
                            "zSize": {"start": 0.0, "end": 1.0},
                        },
                    },
                }
            ],
        },
        "childrenTruncated": False,
    }
    box_root_v2 = json.loads(json.dumps(box_root_v1))
    box_root_v2["children"]["objects"][0]["id"] = "wall-hash-v2"
    box_root_v2["children"]["objects"][0]["data"]["parameters"]["Height"] = 4.0

    q_box = query_legacy_objects(
        box_root_v1,
        filters=[
            {"field": "parameters.Height", "op": "eq", "value": 3.0},
            {"op": "bbox_intersects", "min": [0.5, 0.5, 0.5], "max": [2.0, 2.0, 2.0]},
        ],
    )
    assert q_box["count"] == 1
    assert q_box["rows"][0]["parameters.Height"] == 3.0

    q_v2 = query_legacy_objects(
        box_root_v2,
        filters=[{"field": "applicationId", "op": "eq", "value": "app-w1"}],
    )
    box_diff = diff_element_sets(q_box["rows"], q_v2["rows"])
    assert box_diff["summary"]["modifiedCount"] == 1
    assert box_diff["modified"][0]["propertyDeltas"]["parameters.Height"] == {"base": 3.0, "target": 4.0}
    assert box_diff["modified"][0]["contentIdChanged"] is True
    assert box_diff["geometryComparisonState"] == "complete"
    assert box_diff["definitive"] is True

    # EAV bundle rows without decoded bounds must report incomplete geometry comparison
    no_geom_diff = diff_element_sets(
        [{"bundleRowId": 0, "applicationId": "a1", "category": "Walls"}],
        [{"bundleRowId": 0, "applicationId": "a1", "category": "Walls"}],
    )
    assert no_geom_diff["geometryComparisonState"] == "unavailable"
    assert no_geom_diff["incomplete"] is True
    assert no_geom_diff["definitive"] is False
    assert "geometry_not_compared" in no_geom_diff["incompletenessReasons"]


def test_array_legacy_bbox_rejected_and_fetchmany_errors_translated() -> None:
    from rook.speckle.query import _fetch_bounded_rows

    array_bbox_root = {
        "id": "wall-arr",
        "speckleType": "Objects.BuiltElements.Wall",
        "data": {"applicationId": "w-arr", "bbox": [0, 0, 0, 1, 1, 1]},
    }
    with pytest.raises(SpeckleClientError) as exc_arr:
        query_legacy_objects(
            array_bbox_root,
            filters=[{"op": "bbox_intersects", "min": [0, 0, 0], "max": [1, 1, 1]}],
        )
    assert exc_arr.value.code == "unsupported_query"

    class _FailingCursor:
        description = [("id",)]

        def __init__(self, exc: Exception) -> None:
            self._exc = exc

        def fetchmany(self, _size: int):
            raise self._exc

    with pytest.raises(SpeckleClientError) as exc_sql:
        _fetch_bounded_rows(_FailingCursor(RuntimeError("boom")), limit=10, max_bytes=1024)
    assert exc_sql.value.code == "invalid_query"

    with pytest.raises(SpeckleClientError) as exc_int:
        _fetch_bounded_rows(_FailingCursor(RuntimeError("Interrupted!")), limit=10, max_bytes=1024)
    assert exc_int.value.code == "query_timeout"
