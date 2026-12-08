"""Tests for locked DuckDB querying, Path A/B dispatch, legacy querying, and semantic diffing."""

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


def _write_test_parquet(path: Path, rows: list[tuple[str, str, str, float, float, float, float, float, float, str]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    conn = duckdb.connect(":memory:")
    try:
        conn.execute(
            "CREATE TABLE t (bundleRowId VARCHAR, applicationId VARCHAR, category VARCHAR, "
            "minX DOUBLE, minY DOUBLE, minZ DOUBLE, maxX DOUBLE, maxY DOUBLE, maxZ DOUBLE, units VARCHAR)"
        )
        conn.executemany("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)", rows)
        conn.execute(f"COPY t TO '{path.resolve().as_posix()}' (FORMAT PARQUET)")
    finally:
        conn.close()


def test_duckdb_lock_order_and_foreign_partition_denial(tmp_path: Path) -> None:
    s_a = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    s_b = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-b", data_root=tmp_path
    )
    s_a.ensure_dirs()
    s_b.ensure_dirs()

    shard_a = s_a.bundle_cache_dir("p1", "m1", "v1") / "objects.parquet"
    shard_b = s_b.bundle_cache_dir("p1", "m1", "v1") / "objects.parquet"
    _write_test_parquet(
        shard_a,
        [("r1", "app-1", "Walls", 0.0, 0.0, 0.0, 10.0, 1.0, 3.0, "m")],
    )
    _write_test_parquet(
        shard_b,
        [("r2", "app-secret", "Walls", 0.0, 0.0, 0.0, 1.0, 1.0, 1.0, "m")],
    )

    conn, allowed, limits = open_locked_duckdb([shard_a], cache_root=s_a.cache_dir)
    try:
        assert limits["enable_external_access"] == "false"
        assert limits["lock_configuration"] == "true"
        assert limits["threads"] == "2"

        # Authorized shard succeeds
        rows = conn.execute("SELECT applicationId FROM read_parquet(?)", [allowed]).fetchall()
        assert rows == [("app-1",)]

        # Foreign principal shard MUST be denied under the exact locked connection
        with pytest.raises(duckdb.PermissionException):
            conn.execute("SELECT * FROM read_parquet(?)", [str(shard_b.resolve())]).fetchall()

        # Cannot alter locked configuration
        with pytest.raises(duckdb.InvalidInputException):
            conn.execute("SET enable_external_access = true")
    finally:
        conn.close()

    # Path outside cache_root is rejected before DuckDB even opens
    with pytest.raises(Exception):
        open_locked_duckdb([shard_b], cache_root=s_a.cache_dir)


def test_structured_filters_and_bbox_over_parquet_bundle(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    shard = storage.bundle_cache_dir("p1", "m1", "v1") / "objects.parquet"
    _write_test_parquet(
        shard,
        [
            ("r1", "col-1", "Structural Columns", 0.0, 0.0, 0.0, 0.5, 0.5, 4.0, "m"),
            ("r2", "wall-1", "Walls", 5.0, 5.0, 0.0, 12.0, 5.3, 3.0, "m"),
            ("r3", "beam-1", "Structural Framing", 20.0, 20.0, 3.0, 25.0, 20.4, 3.5, "m"),
        ],
    )
    manifest = {
        "shards": [{"dataset": "objects", "name": "objects.parquet", "path": str(shard)}]
    }

    res = query_parquet_bundle(
        manifest,
        cache_root=storage.cache_dir,
        dataset="objects",
        filters=[
            {"field": "category", "op": "contains", "value": "Structural"},
            {"op": "bbox_intersects", "min": [-1, -1, -1], "max": [2, 2, 5]},
        ],
    )
    assert res["readerFormat"] == "parquet_v4"
    assert res["count"] == 1
    assert res["rows"][0]["applicationId"] == "col-1"

    # Unknown column/operator is refused
    with pytest.raises(SpeckleClientError) as exc_col:
        query_parquet_bundle(
            manifest,
            cache_root=storage.cache_dir,
            filters=[{"field": "nonexistent_col", "op": "eq", "value": "x"}],
        )
    assert exc_col.value.code == "invalid_query"


def test_path_b_refuses_parquet_when_duckdb_absent(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    monkeypatch.setattr("rook.speckle.query._import_duckdb", lambda: None)
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-a", data_root=tmp_path
    )
    shard = storage.bundle_cache_dir("p1", "m1", "v1") / "objects.parquet"
    shard.parent.mkdir(parents=True, exist_ok=True)
    shard.write_bytes(b"PAR1")

    with pytest.raises(SpeckleClientError) as exc:
        open_locked_duckdb([shard], cache_root=storage.cache_dir)
    assert exc.value.code == "unsupported_format"
    assert "parquet_reader_not_installed" in exc.value.message


def test_legacy_graphql_query_and_semantic_diff_with_ambiguity() -> None:
    legacy_root = {
        "id": "root-hash",
        "speckleType": "Speckle.Core.Models.Collection",
        "data": {"name": "Root"},
        "children": {
            "objects": [
                {
                    "id": "wall-hash",
                    "speckleType": "Objects.BuiltElements.Wall",
                    "data": {
                        "applicationId": "app-wall-1",
                        "level": "Level 1",
                        "bbox": {"min": {"x": 0, "y": 0, "z": 0}, "max": {"x": 4, "y": 0.3, "z": 3}},
                    },
                }
            ]
        },
    }
    q = query_legacy_objects(
        legacy_root,
        filters=[{"field": "level", "op": "eq", "value": "Level 1"}],
    )
    assert q["readerFormat"] == "graphql_legacy"
    assert q["count"] == 1
    assert q["rows"][0]["applicationId"] == "app-wall-1"

    base = [
        {"bundleRowId": "b1", "applicationId": "w1", "level": "L1", "minX": 0, "minY": 0, "minZ": 0, "maxX": 2, "maxY": 1, "maxZ": 3, "units": "m"},
        {"bundleRowId": "b2", "applicationId": "w2", "level": "L1"},
        {"bundleRowId": "b3", "applicationId": None, "level": "L1"},
    ]
    target = [
        {"bundleRowId": "t1", "applicationId": "w1", "level": "L2", "minX": 3000, "minY": 0, "minZ": 0, "maxX": 5000, "maxY": 1000, "maxZ": 3000, "units": "mm"},
        {"bundleRowId": "t2", "applicationId": "w3", "level": "L1"},
        {"bundleRowId": "t3", "applicationId": "dup-1", "level": "L1"},
        {"bundleRowId": "t4", "applicationId": "dup-1", "level": "L1"},
    ]
    diff = diff_element_sets(base, target, base_meta={"modelId": "m1"}, target_meta={"modelId": "m1"})
    assert diff["ambiguous"] is True
    assert diff["ambiguityDetails"]["baseMissingApplicationIdCount"] == 1
    assert diff["ambiguityDetails"]["targetDuplicateApplicationIds"] == ["dup-1"]
    assert [x["applicationId"] for x in diff["added"]] == ["w3"]
    assert [x["applicationId"] for x in diff["removed"]] == ["w2"]
    assert len(diff["modified"]) == 1
    assert diff["modified"][0]["propertyDeltas"] == {"level": {"base": "L1", "target": "L2"}}
    # Centroid moved from x=1.0m to x=4.0m (3000..5000 mm) => 3.0m
    assert diff["modified"][0]["centroidDisplacementMeters"] == pytest.approx(3.0)

    cross = diff_element_sets(base, target, base_meta={"modelId": "m1"}, target_meta={"modelId": "m2"})
    assert cross["ambiguous"] is True
    assert cross["reason"] == "cross_model_collision_refused"
