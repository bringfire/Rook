"""Tests for real bundle-spec 1.5.0 DuckDB querying, Path B, legacy pagination, and diffing."""

from __future__ import annotations

from pathlib import Path

import duckdb
import pytest

from rook.speckle.client import SpeckleClientError
from rook.speckle.diff import diff_element_sets
from rook.speckle.principals import PrincipalStorage
from rook.speckle.query import (
    _extract_bundle_shard_maps,
    enrich_parquet_diff_bounds,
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


def test_diff_ignores_volatile_rook_bake_time() -> None:
    base = [
        {
            "bundleRowId": 0,
            "applicationId": "guid-1",
            "minX": 0.0,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 1.0,
            "maxY": 1.0,
            "maxZ": 1.0,
            "units": "mm",
            "properties.rook:bake_time": "2026-12-16T02:00:00Z",
            "properties.User Strings.rook:bake_time": "2026-12-16T02:00:00Z",
            "userStrings.rook:bake_time": "2026-12-16T02:00:00Z",
            "rook:bake_time": "2026-12-16T02:00:00Z",
            "properties.rook:bake_branch": "{0;0}",
        }
    ]
    target = [
        {
            "bundleRowId": 0,
            "applicationId": "guid-1",
            "minX": 0.0,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 1.0,
            "maxY": 1.0,
            "maxZ": 1.0,
            "units": "mm",
            "properties.rook:bake_time": "2026-12-16T03:00:00Z",
            "properties.User Strings.rook:bake_time": "2026-12-16T03:00:00Z",
            "userStrings.rook:bake_time": "2026-12-16T03:00:00Z",
            "rook:bake_time": "2026-12-16T03:00:00Z",
            "properties.rook:bake_branch": "{0;0}",
        }
    ]
    res = diff_element_sets(base, target)
    assert res["summary"] == {
        "addedCount": 0,
        "removedCount": 0,
        "modifiedCount": 0,
        "unchangedCount": 1,
    }
    assert res["modified"] == []


@pytest.mark.asyncio
async def test_handle_speckle_diff_scales_past_500_and_bounds_detail_payload(tmp_path: Path) -> None:
    import hashlib
    import json
    import sqlite3
    import httpx
    from rook.speckle.client import SpeckleClient
    from rook.speckle.impl import handle_speckle_diff
    from rook.speckle.paths import atomic_write_json
    from rook.speckle.query import DEFAULT_MAX_RESPONSE_BYTES

    userdata = tmp_path / "AppData"
    db = userdata / "Speckle" / "Accounts.db"
    db.parent.mkdir(parents=True, exist_ok=True)
    sconn = sqlite3.connect(db)
    try:
        sconn.execute("CREATE TABLE IF NOT EXISTS objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
        sconn.execute(
            "INSERT OR REPLACE INTO objects VALUES (?, ?)",
            (
                "h-uid-1",
                json.dumps(
                    {
                        "token": "tok-1",
                        "isDefault": True,
                        "serverInfo": {"url": "https://app.speckle.systems"},
                        "userInfo": {"id": "uid-1", "email": "uid-1@example.com", "name": "uid-1"},
                    }
                ),
            ),
        )
        sconn.commit()
    finally:
        sconn.close()

    data_root = tmp_path / "data"
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="uid-1", data_root=data_root
    )
    env = {"SPECKLE_USERDATA_PATH": str(userdata)}

    def _build_parquet_version(version_id: str, count: int, changed_indices: set[int], extra_val_len: int = 0) -> None:
        bdir = storage.bundle_cache_dir("p1", "m1", version_id)
        bdir.mkdir(parents=True, exist_ok=True)
        objs = [(i, f"guid-{i:04d}") for i in range(count)]
        paths = [(0, "units"), (1, "tag"), (2, "properties.rook:bake_time")]
        eav = []
        for i in range(count):
            eav.append((i, 0, "m", None, None, None, None))
            val = f"changed-{'X' * extra_val_len}-{i}" if i in changed_indices else f"base-{i}"
            eav.append((i, 1, val, None, None, None, None))
            eav.append((i, 2, f"t-{version_id}", None, None, None, None))
        shards = []
        for tname, ddl, rdata in (
            ("objects", "CREATE TABLE t (object_index BIGINT, application_id VARCHAR)", objs),
            ("paths", "CREATE TABLE t (path_index BIGINT, path VARCHAR)", paths),
            (
                "eav",
                "CREATE TABLE t (object_index BIGINT, path_index BIGINT, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)",
                eav,
            ),
            ("nodes", "CREATE TABLE t (id BIGINT, kind BIGINT, name VARCHAR, def_ref BIGINT, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE)", []),
            ("relations", "CREATE TABLE t (rel BIGINT, src BIGINT, dst BIGINT, ord BIGINT)", []),
            ("rel_types", "CREATE TABLE t (rel BIGINT, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)", [(10, "IN_COLLECTION", "OBJECTS", "NODES")]),
            ("node_kinds", "CREATE TABLE t (kind BIGINT, name VARCHAR)", [(7, "CONTAINER")]),
            ("meta", "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR)", [("1.5.0", "rhinoextract")]),
        ):
            ns = "eav" if tname in ("objects", "paths", "eav") else "envelope"
            p = bdir / f"v1.{ns}.{tname}.parquet"
            _write_table(p, ddl, rdata)
            raw = p.read_bytes()
            shards.append({"name": p.name, "table": tname, "path": str(p), "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()})
        atomic_write_json(
            bdir / "manifest.json",
            {
                "format": "parquet_v4",
                "schemaVersion": "1.5.0",
                "principalKey": storage.principal_key,
                "canonicalOrigin": storage.canonical_origin,
                "projectId": "p1",
                "modelId": "m1",
                "versionId": version_id,
                "shards": shards,
            },
            storage.speckle_root,
        )

    # Case A: 600 elements (past the old 500 cap) -> zero truncation on rows and exact summary counts
    _build_parquet_version("v-base", 600, set())
    _build_parquet_version("v-target", 600, set(range(10)))

    # Case B: 600 elements with huge modified deltas exceeding 256 KiB -> summary stays exact while detail list is bounded
    _build_parquet_version("v-huge-mod", 600, set(range(600)), extra_val_len=450)

    def _mock_transport(request: httpx.Request) -> httpx.Response:
        if request.method == "GET" and request.url.path.endswith("/artifacts"):
            vid = request.url.path.split("/")[-2]
            bdir = storage.bundle_cache_dir("p1", "m1", vid)
            files = [{"name": p.name, "url": f"https://cdn.example.test/{p.name}"} for p in sorted(bdir.glob("*.parquet"))]
            return httpx.Response(200, json={"files": files})
        body = json.loads(request.content.decode("utf-8"))
        q = body.get("query") or ""
        if "activeUser" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-1", "email": "uid-1@example.com"}}})
        if "version(" in q:
            vid = (body.get("variables") or {}).get("versionId")
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "version": {
                                "id": vid,
                                "referencedObject": f"bundle.p1.m1.{vid}",
                                "sourceApplication": "rhino3d",
                                "model": {"id": "m1"},
                            }
                        }
                    }
                },
            )
        return httpx.Response(404, json={"errors": [{"message": "unexpected"}]})

    factory = lambda acct, st: SpeckleClient(
        canonical_origin=acct.canonical_origin,
        token=acct.token,
        storage=st,
        api_transport=httpx.MockTransport(_mock_transport),
    )

    res_a = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v-base", "target_version_id": "v-target"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_a["success"] is True, res_a
    assert res_a["data"]["truncatedSides"] == []
    assert res_a["data"]["detailsTruncated"] is False
    assert res_a["data"]["summary"] == {
        "addedCount": 0,
        "removedCount": 0,
        "modifiedCount": 10,
        "unchangedCount": 590,
    }

    res_b = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v-base", "target_version_id": "v-huge-mod"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert res_b["success"] is True, res_b
    assert res_b["data"]["summary"]["modifiedCount"] == 600
    assert res_b["data"]["detailsTruncated"] is True
    assert res_b["data"]["incomplete"] is True
    assert res_b["data"]["definitive"] is False
    assert "details_truncated" in res_b["data"]["incompletenessReasons"]
    assert res_b["data"]["truncatedSides"] == []
    assert res_b["data"]["returnedDetailCounts"]["modified"] == len(res_b["data"]["modified"]) < 600
    wire_bytes = len(json.dumps(res_b["data"], indent=2, default=str, ensure_ascii=True).encode("ascii"))
    assert wire_bytes <= DEFAULT_MAX_RESPONSE_BYTES

    # Case C: High-volume 2,000-element detail truncation finishes fast (<2s) via O(log N) trimming & preserves complete bbox metadata check
    import time as _time
    _build_parquet_version("v-base-2k", 2000, set())
    _build_parquet_version("v-mod-2k", 2000, set(range(2000)), extra_val_len=450)
    t0 = _time.perf_counter()
    res_2k = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v-base-2k", "target_version_id": "v-mod-2k"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    elapsed_2k = _time.perf_counter() - t0
    assert res_2k["success"] is True, res_2k
    assert res_2k["data"]["summary"]["modifiedCount"] == 2000
    assert res_2k["data"]["detailsTruncated"] is True
    assert res_2k["data"]["incomplete"] is True
    assert res_2k["data"]["definitive"] is False
    assert "details_truncated" in res_2k["data"]["incompletenessReasons"]
    assert elapsed_2k < 2.0
    assert len(json.dumps(res_2k["data"], indent=2, default=str, ensure_ascii=True).encode("ascii")) <= DEFAULT_MAX_RESPONSE_BYTES

    # Case D: limit validation rejects invalid values fail-closed before touching client, while limit=None uses default 2000
    for bad_lim in ("abc", True, False, 0, -5, 5001):
        bad_res = await handle_speckle_diff(
            {
                "project_id": "p1",
                "base_model_id": "m1",
                "base_version_id": "v-base",
                "target_version_id": "v-target",
                "limit": bad_lim,
            },
            env=env,
            data_root=data_root,
            client_factory=factory,
        )
        assert bad_res["success"] is False, bad_lim
        assert bad_res["data"]["errorCode"] == "invalid_arguments", bad_lim

    none_lim_res = await handle_speckle_diff(
        {
            "project_id": "p1",
            "base_model_id": "m1",
            "base_version_id": "v-base",
            "target_version_id": "v-target",
            "limit": None,
        },
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert none_lim_res["success"] is True
    assert none_lim_res["data"]["summary"]["unchangedCount"] == 590

    # Case E: max_limit isolation — handle_speckle_query(limit=2000) still caps at 500
    from rook.speckle.impl import handle_speckle_query
    q_cap_res = await handle_speckle_query(
        {"project_id": "p1", "model_id": "m1", "version_id": "v-base", "limit": 2000},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert q_cap_res["success"] is True, q_cap_res
    assert q_cap_res["data"]["count"] == 500
    assert q_cap_res["data"]["truncated"] is True


def test_diff_float_tolerance_id_preservation_and_submicron_displacement() -> None:
    base = [
        {
            "bundleRowId": 0,
            "applicationId": "unchanged-jitter",
            "properties.area": "3356799.9999999222",
            "properties.volume": 79212000.00002217,
            "properties.stepId": "688341",
            "properties.code": "001",
            "properties.longId": "10000000000000001",
            "properties.flag": True,
            "minX": 0.0,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 1.0,
            "maxY": 1.0,
            "maxZ": 1.0,
            "units": "m",
        },
        {
            "bundleRowId": 1,
            "applicationId": "real-delta",
            "properties.area": "73467427.24435902",
            "properties.stepId": "688341",
            "properties.code": "001",
            "properties.longId": "10000000000000001",
            "properties.flag": True,
            "properties.typed": "1.0",
            "minX": 0.0,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 2.0,
            "maxY": 2.0,
            "maxZ": 2.0,
            "units": "m",
        },
    ]
    target = [
        {
            "bundleRowId": 0,
            "applicationId": "unchanged-jitter",
            "properties.area": "3356800.000000018",
            "properties.volume": 79211999.99999979,
            "properties.stepId": "688341",
            "properties.code": "001",
            "properties.longId": "10000000000000001",
            "properties.flag": True,
            "minX": 1e-8,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 1.0 + 1e-8,
            "maxY": 1.0,
            "maxZ": 1.0,
            "units": "m",
        },
        {
            "bundleRowId": 1,
            "applicationId": "real-delta",
            "properties.area": "75163635.22618528",
            "properties.stepId": "688342",
            "properties.code": "1",
            "properties.longId": "10000000000000002",
            "properties.flag": 1,
            "properties.typed": 1.0,
            "minX": 0.0,
            "minY": 0.0,
            "minZ": 0.0,
            "maxX": 2.0,
            "maxY": 2.0,
            "maxZ": 2.0,
            "units": "m",
        },
    ]
    diff = diff_element_sets(base, target)
    assert diff["geometryComparisonState"] == "complete"
    assert diff["definitive"] is True
    assert diff["summary"] == {"addedCount": 0, "removedCount": 0, "modifiedCount": 1, "unchangedCount": 1}
    mod = diff["modified"][0]
    assert mod["applicationId"] == "real-delta"
    assert "centroidDisplacementMeters" not in mod
    assert set(mod["propertyDeltas"]) == {
        "properties.area",
        "properties.stepId",
        "properties.code",
        "properties.longId",
        "properties.flag",
        "properties.typed",
    }


@pytest.mark.asyncio
async def test_handle_speckle_diff_sgeo_world_bounds_and_mixed_units(tmp_path: Path) -> None:
    import hashlib
    import json
    import sqlite3
    import struct
    import zlib
    import httpx
    from rook.speckle.client import SpeckleClient
    from rook.speckle.impl import handle_speckle_diff
    from rook.speckle.principals import PrincipalStorage
    from rook.speckle.sgeo import MAGIC, PrimitiveType

    def _pack_mesh(verts: list[tuple[float, float, float]], *, unit_code: int) -> bytes:
        body = bytearray(struct.pack("<II", len(verts), 4))
        for x, y, z in verts:
            body += struct.pack("<3d", x, y, z)
        body += struct.pack("<4i", 3, 0, 1, 2)
        crc = zlib.crc32(body) & 0xFFFFFFFF
        return struct.pack("<4sBBHHHI", MAGIC, 1, int(PrimitiveType.MESH), 0, unit_code, 0, crc) + bytes(body)

    userdata = tmp_path / "AppData"
    db = userdata / "Speckle" / "Accounts.db"
    db.parent.mkdir(parents=True, exist_ok=True)
    sconn = sqlite3.connect(db)
    try:
        sconn.execute("CREATE TABLE IF NOT EXISTS objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
        sconn.execute(
            "INSERT OR REPLACE INTO objects VALUES (?, ?)",
            (
                "h-uid-1",
                json.dumps(
                    {
                        "id": "h-uid-1",
                        "isDefault": True,
                        "token": "tok-diff-sgeo",
                        "serverInfo": {"url": "https://app.speckle.systems"},
                        "userInfo": {"id": "uid-1", "email": "uid-1@example.com"},
                    }
                ),
            ),
        )
        sconn.commit()
    finally:
        sconn.close()

    data_root = tmp_path / "data"
    env = {"SPECKLE_USERDATA_PATH": str(userdata)}

    def _build_version_bytes(version_id: str, *, dx_beam: float, dy_inst: float, area_jit: str, bad_tf: bool = False) -> dict[str, bytes]:
        vdir = tmp_path / "remote_builds" / version_id
        vdir.mkdir(parents=True, exist_ok=True)
        # 0: beam (direct DISPLAY in m), 1: louver (direct DISPLAY in m, unchanged w/ float jitter),
        # 2: canopy rib instance (DISPLAY_INSTANCE -> def_ref -> DEFINES in mm with m transform),
        # 3: malformed placement transform item (should fail-closed for that element when bad_tf=True)
        objs = [(0, "beam-rigid"), (1, "louver-jitter"), (2, "rib-inst"), (3, "broken-tf")]
        paths = [(0, "units"), (1, "properties.area")]
        eav = [
            (0, 0, "m", None, None, None, None),
            (0, 1, "10.0", None, None, None, None),
            (1, 0, "mm", None, None, None, None),
            (1, 1, area_jit, None, None, None, None),
            (2, 0, "mm", None, None, None, None),
            (3, 0, "m", None, None, None, None),
        ]
        # Beam in m; louver in mm (1000mm = 1m); rib definition in mm (0..1000mm = 0..1m)
        geoms = [
            (0, _pack_mesh([(0.0 + dx_beam, 0.0, 0.0), (1.0 + dx_beam, 0.0, 0.0), (1.0 + dx_beam, 1.0, 2.0)], unit_code=3)),
            (1, _pack_mesh([(0.0, 0.0, 0.0), (1000.0, 500.0, 250.0), (0.0, 500.0, 0.0)], unit_code=1)),
            (2, _pack_mesh([(0.0, 0.0, 0.0), (1000.0, 1000.0, 1000.0), (0.0, 1000.0, 0.0)], unit_code=1)),
        ]
        inst_tf = json.dumps([1, 0, 0, 0, 0, 1, 0, dy_inst, 0, 0, 1, 0, 0, 0, 0, 1])
        static_tf = json.dumps([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])
        nodes = [
            (0, 1, "Root", None, None, "m", "Document", 0.0),
            (10, 2, "RibPlace", 20, inst_tf, "m", "Instance", 0.0),
            (20, 3, "RibDef", None, None, "mm", "Definition", 0.0),
            (30, 2, "BrokenPlace", 20, "not-a-matrix" if bad_tf else static_tf, "m", "Instance", 0.0),
        ]
        rel_types = [
            (1, "DISPLAY", "OBJECTS", "GEOMETRIES"),
            (4, "DEFINES", "NODES", "GEOMETRIES"),
            (8, "DISPLAY_INSTANCE", "OBJECTS", "NODES"),
        ]
        relations = [
            (1, 0, 0, 0),
            (1, 1, 1, 0),
            (8, 2, 10, 0),
            (4, 20, 2, 0),
            (8, 3, 30, 0),
        ]
        bundle_files: dict[str, bytes] = {}
        for name, ddl, rows in (
            ("v1.eav.objects.parquet", "CREATE TABLE t (object_index BIGINT, application_id VARCHAR)", objs),
            ("v1.eav.paths.parquet", "CREATE TABLE t (path_index BIGINT, path VARCHAR)", paths),
            ("v1.eav.eav.parquet", "CREATE TABLE t (object_index BIGINT, path_index BIGINT, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)", eav),
            ("v1.envelope.nodes.parquet", "CREATE TABLE t (id BIGINT, kind BIGINT, name VARCHAR, def_ref BIGINT, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE)", nodes),
            ("v1.envelope.relations.parquet", "CREATE TABLE t (rel BIGINT, src BIGINT, dst BIGINT, ord BIGINT)", relations),
            ("v1.envelope.rel_types.parquet", "CREATE TABLE t (rel BIGINT, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)", rel_types),
            ("v1.envelope.node_kinds.parquet", "CREATE TABLE t (kind BIGINT, name VARCHAR)", [(1, "Document"), (2, "Instance"), (3, "Definition")]),
            ("v1.envelope.meta.parquet", "CREATE TABLE t (schema_version VARCHAR, produced_by VARCHAR)", [("1.5.0", "rhinoextract")]),
            ("v1.geometries.parquet", "CREATE TABLE t (geometry_index BIGINT, content BLOB)", geoms),
        ):
            p = vdir / name
            _write_table(p, ddl, rows)
            bundle_files[name] = p.read_bytes()
        return bundle_files

    versions_data = {
        "v-a": _build_version_bytes("v-a", dx_beam=0.0, dy_inst=0.0, area_jit="3356799.9999999222", bad_tf=False),
        "v-b": _build_version_bytes("v-b", dx_beam=2.0, dy_inst=3.5, area_jit="3356800.000000018", bad_tf=False),
        "v-bad": _build_version_bytes("v-bad", dx_beam=2.0, dy_inst=3.5, area_jit="3356800.000000018", bad_tf=True),
    }

    def _api_handler(request: httpx.Request) -> httpx.Response:
        if request.method == "GET" and request.url.path.endswith("/artifacts"):
            vid = request.url.path.split("/")[-2]
            files = [
                {"name": name, "url": f"https://cdn.example.test/{vid}/{name}"}
                for name in sorted(versions_data[vid])
            ]
            return httpx.Response(200, json={"files": files})
        body = json.loads(request.content.decode("utf-8"))
        q = body.get("query") or ""
        if "activeUser" in q:
            return httpx.Response(200, json={"data": {"activeUser": {"id": "uid-1", "email": "uid-1@example.com"}}})
        if "version(" in q:
            vid = (body.get("variables") or {}).get("versionId")
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "version": {
                                "id": vid,
                                "referencedObject": f"bundle.p1.m1.{vid}",
                                "sourceApplication": "rhino3d",
                                "model": {"id": "m1"},
                            }
                        }
                    }
                },
            )
        return httpx.Response(404)

    def _artifact_handler(request: httpx.Request) -> httpx.Response:
        parts = request.url.path.lstrip("/").split("/", 1)
        vid, name = parts[0], parts[1]
        return httpx.Response(200, content=versions_data[vid][name])

    factory = lambda acct, st: SpeckleClient(
        canonical_origin=acct.canonical_origin,
        token=acct.token,
        storage=st,
        api_transport=httpx.MockTransport(_api_handler),
        artifact_transport=httpx.MockTransport(_artifact_handler),
    )

    clean_res = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v-a", "target_version_id": "v-b"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert clean_res["success"] is True, clean_res
    d = clean_res["data"]
    assert d["geometryComparisonState"] == "complete"
    assert d["definitive"] is True
    assert d["incomplete"] is False
    assert d["summary"] == {"addedCount": 0, "removedCount": 0, "modifiedCount": 2, "unchangedCount": 2}
    by_app = {item["applicationId"]: item for item in d["modified"]}
    assert set(by_app) == {"beam-rigid", "rib-inst"}
    assert by_app["beam-rigid"]["boundsChanged"] is True
    assert by_app["beam-rigid"]["centroidDisplacementMeters"] == pytest.approx(2.0)
    assert by_app["beam-rigid"]["boundsDeltaMeters"]["minX"] == pytest.approx(2.0)
    assert by_app["rib-inst"]["boundsChanged"] is True
    assert by_app["rib-inst"]["centroidDisplacementMeters"] == pytest.approx(3.5)

    # Malformed placement transform fails closed on that element without breaking valid comparisons
    partial_res = await handle_speckle_diff(
        {"project_id": "p1", "base_model_id": "m1", "base_version_id": "v-a", "target_version_id": "v-bad"},
        env=env,
        data_root=data_root,
        client_factory=factory,
    )
    assert partial_res["success"] is True, partial_res
    dp = partial_res["data"]
    assert dp["geometryComparisonState"] == "partial"
    assert dp["incomplete"] is True
    assert dp["definitive"] is False
    assert "geometry_not_compared" in dp["incompletenessReasons"]


def test_diff_bounds_cap_duplicate_shards_and_submicron_consistency(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import json
    import struct
    import zlib
    import rook.speckle.query as qmod
    from rook.speckle.sgeo import MAGIC, PrimitiveType

    # 1. _extract_bundle_shard_maps rejects duplicate singleton shards
    with pytest.raises(SpeckleClientError) as exc_info:
        _extract_bundle_shard_maps(
            {
                "shards": [
                    {"table": "nodes", "path": "v1.envelope.nodes.0.parquet"},
                    {"table": "nodes", "path": "v1.envelope.nodes.1.parquet"},
                ]
            }
        )
    assert exc_info.value.code == "incomplete_bundle"

    # 2. (4e-7, 4e-7, 4e-7) sub-micron shift keeps boundsChanged=False & no displacement
    base_sub = [{"bundleRowId": 0, "applicationId": "sub", "minX": 0.0, "minY": 0.0, "minZ": 0.0, "maxX": 1.0, "maxY": 1.0, "maxZ": 1.0, "units": "m"}]
    target_sub = [{"bundleRowId": 0, "applicationId": "sub", "minX": 4e-7, "minY": 4e-7, "minZ": 4e-7, "maxX": 1.0 + 4e-7, "maxY": 1.0 + 4e-7, "maxZ": 1.0 + 4e-7, "units": "m"}]
    sub_diff = diff_element_sets(base_sub, target_sub)
    assert sub_diff["summary"] == {"addedCount": 0, "removedCount": 0, "modifiedCount": 0, "unchangedCount": 1}

    # 3. Capped DISPLAY_INSTANCE rows fail closed even for direct DISPLAY rows
    bdir = tmp_path / "capped_bundle"
    bdir.mkdir(parents=True, exist_ok=True)
    body = bytearray(struct.pack("<II", 3, 4))
    for x, y, z in [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (1.0, 1.0, 1.0)]:
        body += struct.pack("<3d", x, y, z)
    body += struct.pack("<4i", 3, 0, 1, 2)
    blob = struct.pack("<4sBBHHHI", MAGIC, 1, int(PrimitiveType.MESH), 0, 3, 0, zlib.crc32(body) & 0xFFFFFFFF) + bytes(body)
    ident = json.dumps([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])

    _write_table(
        bdir / "v1.envelope.nodes.parquet",
        "CREATE TABLE t (id BIGINT, kind BIGINT, name VARCHAR, def_ref BIGINT, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE)",
        [(i, 2, f"Inst{i}", None, ident, "m", "Instance", 0.0) for i in range(1, 18)],
    )
    _write_table(
        bdir / "v1.envelope.rel_types.parquet",
        "CREATE TABLE t (rel BIGINT, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)",
        [(1, "DISPLAY", "OBJECTS", "GEOMETRIES"), (8, "DISPLAY_INSTANCE", "OBJECTS", "NODES")],
    )
    _write_table(
        bdir / "v1.envelope.relations.parquet",
        "CREATE TABLE t (rel BIGINT, src BIGINT, dst BIGINT, ord BIGINT)",
        [(1, 0, 0, 0), *[(8, 0, i, i - 1) for i in range(1, 18)]],
    )
    _write_table(
        bdir / "v1.geometries.parquet",
        "CREATE TABLE t (geometry_index BIGINT, content BLOB)",
        [(0, blob)],
    )
    manifest = {
        "shards": [
            {"table": "nodes", "path": "v1.envelope.nodes.parquet"},
            {"table": "rel_types", "path": "v1.envelope.rel_types.parquet"},
            {"table": "relations", "path": "v1.envelope.relations.parquet"},
            {"table": "geometries", "path": "v1.geometries.parquet"},
        ]
    }
    monkeypatch.setattr(qmod, "_DIFF_MIN_PLACE_CAP", 1)
    out = enrich_parquet_diff_bounds(
        manifest,
        bundle_dir=bdir,
        rows=[{"bundleRowId": 0, "applicationId": "obj-0"}],
        fallback_units="m",
    )
    assert len(out) == 1
    assert "minX" not in out[0]


def test_diff_ignores_volatile_rook_identity_keys_but_keeps_derived_from() -> None:
    base = [
        {
            "bundleRowId": 0,
            "applicationId": "elem-1",
            "properties.rook:identity_source": "exact_uuid",
            "properties.User Strings.rook:identity_epoch": "1",
            "properties.rook:derived_from": '["00000000-0000-4000-8000-000000000001"]',
            "properties.role": "VaultRib",
        }
    ]
    target_volatile_only = [
        {
            "bundleRowId": 0,
            "applicationId": "elem-1",
            "properties.rook:identity_source": "command_lineage",
            "properties.User Strings.rook:identity_epoch": "2",
            "properties.rook:derived_from": '["00000000-0000-4000-8000-000000000001"]',
            "properties.role": "VaultRib",
        }
    ]
    unchanged_diff = diff_element_sets(base, target_volatile_only)
    assert unchanged_diff["summary"] == {"addedCount": 0, "removedCount": 0, "modifiedCount": 0, "unchangedCount": 1}

    target_lineage_changed = [
        {
            "bundleRowId": 0,
            "applicationId": "elem-1",
            "properties.rook:identity_source": "command_lineage",
            "properties.User Strings.rook:identity_epoch": "2",
            "properties.rook:derived_from": '["00000000-0000-4000-8000-000000000099"]',
            "properties.role": "VaultRib",
        }
    ]
    modified_diff = diff_element_sets(base, target_lineage_changed)
    assert modified_diff["summary"] == {"addedCount": 0, "removedCount": 0, "modifiedCount": 1, "unchangedCount": 0}
    assert set(modified_diff["modified"][0]["propertyDeltas"]) == {"properties.rook:derived_from"}




