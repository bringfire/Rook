"""Phase 2B-1 offline tests: IN_COLLECTION container filtering, detail='full', preflight budgets, Hatch fallback & indeterminate recovery."""

from __future__ import annotations

import base64
import hashlib
import json
import sqlite3
import struct
import zlib
from pathlib import Path
from typing import Any

import duckdb
import httpx
import pytest

from rook import bridge as native_bridge
from rook.speckle.client import SpeckleClient
from rook.speckle.impl import handle_speckle_pull_context, handle_speckle_query
from rook.speckle.paths import atomic_write_json
from rook.speckle.principals import PrincipalStorage
from rook.speckle.query import (
    TrustedFullGeometry,
    enrich_parquet_pull_rows,
    query_parquet_bundle,
)
from rook.speckle.reader import ensure_bundle_cached
from rook.speckle.ref_sync import (
    MAX_CREATE_WIRE_BYTES,
    TAG_APPLICATION_ID,
    TAG_GENERATION_ID,
    build_reference_create_specs,
)
from rook.speckle.sgeo import Flags, MAGIC, PrimitiveType


def _pack_sgeo(
    prim: PrimitiveType,
    body: bytes | bytearray,
    *,
    flags: int = 0,
    unit_code: int = 3,
) -> bytes:
    crc = zlib.crc32(body) & 0xFFFFFFFF
    header = struct.pack("<4sBBHHHI", MAGIC, 1, int(prim), int(flags), int(unit_code), 0, crc)
    return header + bytes(body)


def _pad8(buf: bytearray) -> None:
    while len(buf) % 8 != 0:
        buf.append(0)


def _mesh_blob(
    vertices: list[tuple[float, float, float]] | None = None,
    face_words: list[int] | None = None,
    *,
    unit_code: int = 3,
    normals: list[tuple[float, float, float]] | None = None,
) -> bytes:
    verts = vertices or [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)]
    fwords = face_words or [3, 0, 1, 2]
    flags = 0
    body = bytearray(struct.pack("<II", len(verts), len(fwords)))
    for x, y, z in verts:
        body += struct.pack("<3d", x, y, z)
    body += struct.pack(f"<{len(fwords)}i", *fwords)
    if normals is not None:
        flags |= int(Flags.HAS_NORMALS)
        _pad8(body)
        for nx, ny, nz in normals:
            body += struct.pack("<3d", nx, ny, nz)
    return _pack_sgeo(PrimitiveType.MESH, body, flags=flags, unit_code=unit_code)


def _minimal_3dm_bytes(tag: bytes = b"TEST") -> bytes:
    return b"3D Geometry File Format       70\x00" + tag


def _write_parquet(path: Path, sql: str) -> dict[str, Any]:
    path.parent.mkdir(parents=True, exist_ok=True)
    conn = duckdb.connect(":memory:")
    try:
        conn.execute(sql)
        conn.execute(f"COPY t TO '{path.as_posix()}' (FORMAT PARQUET)")
    finally:
        conn.close()
    raw = path.read_bytes()
    return {
        "name": path.name,
        "table": path.stem,
        "path": path.name,
        "bytes": len(raw),
        "sha256": hashlib.sha256(raw).hexdigest(),
    }


def _seed_account(userdata_parent: Path, *, user_id: str = "uid-1", token: str = "tok-1") -> None:
    db = userdata_parent / "Speckle" / "Accounts.db"
    db.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(db)
    try:
        conn.execute("CREATE TABLE IF NOT EXISTS objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
        rec = json.dumps(
            {
                "token": token,
                "isDefault": True,
                "serverInfo": {"url": "https://app.speckle.systems"},
                "userInfo": {"id": user_id, "email": f"{user_id}@example.com", "name": user_id},
            }
        )
        conn.execute("INSERT OR REPLACE INTO objects VALUES (?, ?)", (f"h-{user_id}", rec))
        conn.commit()
    finally:
        conn.close()


def _build_bundle(
    bundle_dir: Path,
    *,
    obj_rows: list[tuple[int, str]],
    eav_rows: list[tuple[int, int, str | None, float | None, bool | None, str | None]],
    path_rows: list[tuple[int, str]],
    nodes_rows: list[tuple[int, int, str | None, int | None, Any, str | None, str | None, float | None]],
    relations_rows: list[tuple[int, int, int, int]],
    rel_types_rows: list[tuple[int, str]] | None = None,
    geometries_rows: list[tuple[int, str, bytes]] | None = None,
    include_nodes_shard: bool = True,
    include_relations_shard: bool = True,
    include_rel_types_shard: bool = True,
    principal_key: str = "pk-test",
    project_id: str = "proj-1",
    model_id: str = "mod-1",
    version_id: str = "ver-1",
) -> dict[str, Any]:
    bundle_dir.mkdir(parents=True, exist_ok=True)
    shards: list[dict[str, Any]] = []

    def _add_rows(table_name: str, schema_cols: str, rows: list[tuple[Any, ...]]) -> None:
        out_p = bundle_dir / f"{table_name}.parquet"
        conn = duckdb.connect(":memory:")
        try:
            conn.execute(f"CREATE TABLE t ({schema_cols})")
            if rows:
                ph = ", ".join("?" for _ in range(len(rows[0])))
                conn.executemany(f"INSERT INTO t VALUES ({ph})", rows)
            conn.execute(f"COPY t TO '{out_p.as_posix()}' (FORMAT PARQUET)")
        finally:
            conn.close()
        raw = out_p.read_bytes()
        shards.append(
            {
                "name": out_p.name,
                "table": table_name,
                "path": str(out_p),
                "bytes": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            }
        )

    _add_rows("objects", "object_index BIGINT, application_id VARCHAR", obj_rows)
    _add_rows("paths", "path_index BIGINT, path VARCHAR", path_rows)
    _add_rows(
        "eav",
        "object_index BIGINT, path_index BIGINT, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR",
        [(o, p, s, d, b, u, None) for (o, p, s, d, b, u) in eav_rows],
    )
    _add_rows(
        "meta",
        "schema_version VARCHAR, produced_by VARCHAR",
        [("1.5.0", "rhinoextract")],
    )
    _add_rows("node_kinds", "kind BIGINT, name VARCHAR", [(7, "CONTAINER"), (1, "DEFINITION")])
    if include_nodes_shard:
        _add_rows(
            "nodes",
            "id BIGINT, kind BIGINT, name VARCHAR, def_ref BIGINT, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE",
            nodes_rows,
        )
    if include_relations_shard:
        _add_rows("relations", "rel BIGINT, src BIGINT, dst BIGINT, ord BIGINT", relations_rows)
    if include_rel_types_shard:
        rt = rel_types_rows if rel_types_rows is not None else [
            (1, "DISPLAY"),
            (2, "SOLID"),
            (3, "DISPLAY_INSTANCE"),
            (10, "IN_COLLECTION"),
        ]
        conn = duckdb.connect(":memory:")
        try:
            out_p = bundle_dir / "rel_types.parquet"
            conn.execute("CREATE TABLE t (rel BIGINT, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)")
            conn.executemany(
                "INSERT INTO t VALUES (?, ?, 'OBJECTS', 'NODES')",
                [(r, n) for r, n in rt],
            )
            conn.execute(f"COPY t TO '{out_p.as_posix()}' (FORMAT PARQUET)")
        finally:
            conn.close()
        raw = out_p.read_bytes()
        shards.append(
            {
                "name": out_p.name,
                "table": "rel_types",
                "path": str(out_p),
                "bytes": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            }
        )
    if geometries_rows is not None:
        _add_rows(
            "geometries",
            "geometry_index BIGINT, type VARCHAR, content BLOB",
            geometries_rows,
        )

    manifest = {
        "principalKey": principal_key,
        "canonicalOrigin": "https://app.speckle.systems",
        "projectId": project_id,
        "modelId": model_id,
        "versionId": version_id,
        "referencedObject": "root-1",
        "bundleSchemaVersion": "1.5.0",
        "includesGeometry": geometries_rows is not None,
        "shards": shards,
    }
    (bundle_dir / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    return manifest


def test_container_layer_filtering_hierarchy_and_colon_escaping(tmp_path: Path) -> None:
    bdir = tmp_path / "b_coll"
    # Nodes:
    # 1: "A:" (root) -> 2: "B" (parent 1) => path "A\:::B"
    # 3: "A" (root)  -> 4: ":B" (parent 3) => path "A::\:B"
    # 5: "Secondary" (root) — tests deterministic ROW_NUMBER() tie break (ord=0 node 4 vs ord=1 node 5)
    nodes = [
        (1, 7, "A:", None, None, "m", "Layer", None),
        (2, 7, "B", 1, None, "m", "Layer", None),
        (3, 7, "A", None, None, "m", "Layer", None),
        (4, 7, ":B", 3, None, "m", "Layer", None),
        (5, 7, "Secondary", None, None, "m", "Layer", None),
    ]
    objs = [(10, "app-1"), (11, "app-2"), (12, "app-uncollected")]
    paths = [(0, "units"), (1, "layer")]
    # Give obj 10 an EAV "layer" property that MUST be overridden by envelope hierarchy!
    eav = [
        (10, 0, "m", None, None, "m"),
        (10, 1, "SpoofedEavLayer", None, None, None),
        (11, 0, "m", None, None, "m"),
        (12, 0, "m", None, None, "m"),
    ]
    rels = [
        (10, 10, 2, 0),   # app-1 in ["A:", "B"]
        (10, 11, 4, 0),   # app-2 primary (ord=0) in ["A", ":B"]
        (10, 11, 5, 1),   # app-2 secondary (ord=1) in ["Secondary"]
    ]
    manifest = _build_bundle(
        bdir,
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=nodes,
        relations_rows=rels,
    )

    # Injective colon escaping distinguishes ["A:", "B"] from ["A", ":B"]
    q1 = query_parquet_bundle(
        manifest, bundle_dir=bdir, filters=[{"field": "layerPath", "op": "eq", "value": r"A\:::B"}]
    )
    assert [r["applicationId"] for r in q1["rows"]] == ["app-1"]
    assert q1["rows"][0]["layer"] == "B"  # envelope wins over SpoofedEavLayer

    q2 = query_parquet_bundle(
        manifest, bundle_dir=bdir, filters=[{"field": "layerPath", "op": "eq", "value": r"A::\:B"}]
    )
    assert [r["applicationId"] for r in q2["rows"]] == ["app-2"]
    assert q2["rows"][0]["layer"] == ":B"  # ord=0 beats ord=1 deterministically

    # Filtering on secondary collection still finds app-2 beyond EXISTS check
    q_sec = query_parquet_bundle(
        manifest,
        bundle_dir=bdir,
        filters=[{"field": "layer", "op": "eq", "value": "Secondary"}],
        columns=["applicationId", "container"],
    )
    assert q_sec["rows"] == [{"applicationId": "app-2", "container": ":B"}]

    # Identity + virtual column projection without EAV lookup
    q_id = query_parquet_bundle(
        manifest,
        bundle_dir=bdir,
        filters=[{"field": "layer", "op": "eq", "value": "B"}],
        columns=["applicationId"],
    )
    assert q_id["rows"] == [{"applicationId": "app-1"}]

    # Unfiltered LEFT JOIN preserves uncollected object 12
    q_all = query_parquet_bundle(manifest, bundle_dir=bdir)
    assert [r["applicationId"] for r in q_all["rows"]] == ["app-1", "app-2", "app-uncollected"]
    assert q_all["rows"][2]["layer"] is None

    # Numeric op on virtual field -> invalid_query
    with pytest.raises(Exception) as exc:
        query_parquet_bundle(
            manifest, bundle_dir=bdir, filters=[{"field": "layer", "op": "lt", "value": "Z"}]
        )
    assert getattr(exc.value, "code", None) == "invalid_query"


def test_container_hierarchy_fail_closed_validation(tmp_path: Path) -> None:
    objs = [(0, "app-0"), (1, "app-1")]
    paths = [(0, "units")]
    eav = [(0, 0, "m", None, None, "m"), (1, 0, "m", None, None, "m")]

    # Rootless cycle (node 1 <-> node 2)
    m_cycle = _build_bundle(
        tmp_path / "b_cycle",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=[(1, 7, "C1", 2, None, "m", "Layer", None), (2, 7, "C2", 1, None, "m", "Layer", None)],
        relations_rows=[(10, 0, 1, 0)],
    )
    with pytest.raises(Exception) as exc:
        query_parquet_bundle(
            m_cycle, bundle_dir=tmp_path / "b_cycle", filters=[{"field": "layer", "op": "eq", "value": "C1"}]
        )
    assert getattr(exc.value, "code", None) == "invalid_container_hierarchy"

    # Depth > 16 (chain of 17 nodes)
    deep_nodes = [(i, 7, f"L{i}", None if i == 1 else i - 1, None, "m", "Layer", None) for i in range(1, 18)]
    m_deep = _build_bundle(
        tmp_path / "b_deep",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=deep_nodes,
        relations_rows=[(10, 0, 17, 0)],
    )
    with pytest.raises(Exception) as exc_d:
        query_parquet_bundle(
            m_deep, bundle_dir=tmp_path / "b_deep", filters=[{"field": "layer", "op": "eq", "value": "L17"}]
        )
    assert getattr(exc_d.value, "code", None) == "invalid_container_hierarchy"

    # Missing nodes shard under layer filter -> incomplete_bundle
    m_nonodes = _build_bundle(
        tmp_path / "b_nonodes",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=[],
        relations_rows=[],
        include_nodes_shard=False,
    )
    with pytest.raises(Exception) as exc_nn:
        query_parquet_bundle(
            m_nonodes, bundle_dir=tmp_path / "b_nonodes", filters=[{"field": "layer", "op": "eq", "value": "X"}]
        )
    assert getattr(exc_nn.value, "code", None) == "incomplete_bundle"

    # Missing IN_COLLECTION in rel_types -> invalid_container_hierarchy
    m_nort = _build_bundle(
        tmp_path / "b_nort",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=[(1, 7, "Walls", None, None, "m", "Layer", None)],
        relations_rows=[],
        rel_types_rows=[(1, "DISPLAY")],
    )
    with pytest.raises(Exception) as exc_nort:
        query_parquet_bundle(
            m_nort, bundle_dir=tmp_path / "b_nort", filters=[{"field": "layer", "op": "eq", "value": "Walls"}]
        )
    assert getattr(exc_nort.value, "code", None) == "invalid_container_hierarchy"

    # Dangling IN_COLLECTION r.dst -> invalid_container_hierarchy
    m_dangle = _build_bundle(
        tmp_path / "b_dangle",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=[(1, 7, "Walls", None, None, "m", "Layer", None)],
        relations_rows=[(10, 0, 999, 0)],
    )
    with pytest.raises(Exception) as exc_dg:
        query_parquet_bundle(
            m_dangle, bundle_dir=tmp_path / "b_dangle", filters=[{"field": "layer", "op": "eq", "value": "Walls"}]
        )
    assert getattr(exc_dg.value, "code", None) == "invalid_container_hierarchy"

    # Null/empty container name -> invalid_container_hierarchy
    m_nullname = _build_bundle(
        tmp_path / "b_nullname",
        obj_rows=objs,
        eav_rows=eav,
        path_rows=paths,
        nodes_rows=[(1, 7, None, None, None, "m", "Layer", None)],
        relations_rows=[(10, 0, 1, 0)],
    )
    with pytest.raises(Exception) as exc_nl:
        query_parquet_bundle(
            m_nullname, bundle_dir=tmp_path / "b_nullname", filters=[{"field": "layer", "op": "eq", "value": "Walls"}]
        )
    assert getattr(exc_nl.value, "code", None) == "invalid_container_hierarchy"


def test_full_enrichment_security_completeness_merging_and_budgets(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    # 1. Empty rows under detail="full" with missing geometries shard MUST still raise incomplete_bundle
    b_nogeom = tmp_path / "b_nogeom"
    m_nogeom = _build_bundle(
        b_nogeom,
        obj_rows=[(0, "a0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[],
        geometries_rows=None,
    )
    assert m_nogeom["includesGeometry"] is False
    with pytest.raises(Exception) as exc_ng:
        enrich_parquet_pull_rows(
            m_nogeom, bundle_dir=b_nogeom, rows=[], detail="full", return_trusted_full=True
        )
    assert getattr(exc_ng.value, "code", None) == "incomplete_bundle"

    # 2. Untrusted EAV spoof keys ignored when building full specs
    spoof_row = {
        "bundleRowId": 0,
        "applicationId": "spoof-1",
        "units": "m",
        "openNurbs3dmBase64": base64.b64encode(_minimal_3dm_bytes()).decode("ascii"),
        "meshVertices": [[0, 0, 0], [1, 0, 0], [0, 1, 0]],
    }
    with pytest.raises(Exception) as exc_sp:
        build_reference_create_specs(
            [spoof_row],
            storage=storage,
            project_id="p1",
            model_id="m1",
            version_id="v1",
            slice_id="s1",
            generation_id="g1",
            layer_id="l1",
            doc_units="Millimeters",
            detail="full",
            reader_format="parquet_v4",
            trusted_full_geometries={},
        )
    assert getattr(exc_sp.value, "code", None) == "unsupported_slice_geometry"

    # 3. Legacy GraphQL detail="full" rejected -> unsupported_mode
    with pytest.raises(Exception) as exc_leg:
        build_reference_create_specs(
            [spoof_row],
            storage=storage,
            project_id="p1",
            model_id="m1",
            version_id="v1",
            slice_id="s1",
            generation_id="g1",
            layer_id="l1",
            doc_units="Millimeters",
            detail="full",
            reader_format="graphql_legacy",
            trusted_full_geometries={0: TrustedFullGeometry(kind="mesh", object_index=0, mesh={"vertices": [], "faces": [], "units": "m"})},
        )
    assert getattr(exc_leg.value, "code", None) == "unsupported_mode"

    # 4. Dangling SOLID -> incomplete_bundle
    b_dsolid = tmp_path / "b_dsolid"
    m_dsolid = _build_bundle(
        b_dsolid,
        obj_rows=[(0, "s0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(2, 0, 999, 0)],
        geometries_rows=[(0, "mesh", _mesh_blob())],
    )
    with pytest.raises(Exception) as exc_ds:
        enrich_parquet_pull_rows(
            m_dsolid, bundle_dir=b_dsolid, rows=[{"bundleRowId": 0, "applicationId": "s0", "units": "m"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_ds.value, "code", None) == "incomplete_bundle"

    # 5. Dangling DISPLAY alongside valid DISPLAY -> incomplete_bundle
    b_ddisp = tmp_path / "b_ddisp"
    m_ddisp = _build_bundle(
        b_ddisp,
        obj_rows=[(0, "d0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(1, 0, 0, 0), (1, 0, 888, 1)],
        geometries_rows=[(0, "mesh", _mesh_blob())],
    )
    with pytest.raises(Exception) as exc_dd:
        enrich_parquet_pull_rows(
            m_ddisp, bundle_dir=b_ddisp, rows=[{"bundleRowId": 0, "applicationId": "d0", "units": "m"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_dd.value, "code", None) == "incomplete_bundle"

    # 6. Multi-SOLID -> unsupported_multi_solid_object
    b_msolid = tmp_path / "b_msolid"
    m_msolid = _build_bundle(
        b_msolid,
        obj_rows=[(0, "ms0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(2, 0, 0, 0), (2, 0, 1, 1)],
        geometries_rows=[(0, "3dm", _minimal_3dm_bytes(b"1")), (1, "3dm", _minimal_3dm_bytes(b"2"))],
    )
    with pytest.raises(Exception) as exc_ms:
        enrich_parquet_pull_rows(
            m_msolid, bundle_dir=b_msolid, rows=[{"bundleRowId": 0, "applicationId": "ms0", "units": "m"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_ms.value, "code", None) == "unsupported_multi_solid_object"

    # 7. Multi-DISPLAY mesh merge (2 meshes, mixed units m + mm -> single merged mesh) & mixed-type refusal
    b_mdisp = tmp_path / "b_mdisp"
    line_blob = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0), unit_code=3)
    m_mdisp = _build_bundle(
        b_mdisp,
        obj_rows=[(0, "mm0"), (1, "mix0")],
        eav_rows=[],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(1, 0, 0, 0), (1, 0, 1, 1), (1, 1, 0, 0), (1, 1, 2, 1)],
        geometries_rows=[
            (0, "mesh", _mesh_blob(unit_code=3)),
            (1, "mesh", _mesh_blob([(1000.0, 0.0, 0.0), (2000.0, 0.0, 0.0), (1000.0, 1000.0, 0.0)], unit_code=1)),
            (2, "line", line_blob),
        ],
    )
    erows, trusted_m = enrich_parquet_pull_rows(
        m_mdisp, bundle_dir=b_mdisp, rows=[{"bundleRowId": 0, "applicationId": "mm0"}],
        detail="full", return_trusted_full=True,
    )
    assert trusted_m[0].kind == "mesh" and trusted_m[0].mesh is not None
    assert len(trusted_m[0].mesh["vertices"]) == 6
    assert trusted_m[0].mesh["faces"] == [[0, 1, 2], [3, 4, 5]]
    assert pytest.approx(trusted_m[0].mesh["vertices"][3]) == [1.0, 0.0, 0.0]

    with pytest.raises(Exception) as exc_mix:
        enrich_parquet_pull_rows(
            m_mdisp, bundle_dir=b_mdisp, rows=[{"bundleRowId": 1, "applicationId": "mix0"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_mix.value, "code", None) == "unsupported_multi_display_object"

    # 8. SGEO unit vs EAV unit conflict -> unit_mismatch
    with pytest.raises(Exception) as exc_um:
        enrich_parquet_pull_rows(
            m_mdisp,
            bundle_dir=b_mdisp,
            rows=[{"bundleRowId": 0, "applicationId": "mm0", "units": "ft"}],
            detail="full",
            return_trusted_full=True,
        )
    assert getattr(exc_um.value, "code", None) == "unit_mismatch"

    # 9. Placement expansion keeps distinct TrustedFullGeometry entries per instance
    b_place = tmp_path / "b_place"
    tf0 = json.dumps([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])
    tf1 = json.dumps([1, 0, 0, 5, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])
    m_place = _build_bundle(
        b_place,
        obj_rows=[(0, "inst-src")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[(10, 2, "P0", None, tf0, "m", "Instance", None), (11, 2, "P1", None, tf1, "m", "Instance", None)],
        relations_rows=[(3, 0, 10, 0), (3, 0, 11, 1), (2, 0, 0, 0)],
        geometries_rows=[(0, "3dm", _minimal_3dm_bytes(b"INST"))],
    )
    erows_p, trusted_p = enrich_parquet_pull_rows(
        m_place,
        bundle_dir=b_place,
        rows=[{"bundleRowId": 0, "applicationId": "inst-src", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert len(erows_p) == 2
    assert set(trusted_p.keys()) == {0, 1}
    specs_p = build_reference_create_specs(
        erows_p,
        storage=storage,
        project_id="p1",
        model_id="m1",
        version_id="v1",
        slice_id="s1",
        generation_id="g1",
        layer_id="l1",
        doc_units="Millimeters",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries=trusted_p,
    )
    assert specs_p[0]["transform"][3] == 0.0
    assert specs_p[1]["transform"][3] == 5.0

    # 10. Preflight byte-budget check BEFORE BLOB fetchall()!
    import rook.speckle.query as qmod
    with monkeypatch.context() as mp:
        mp.setattr(qmod, "MAX_3DM_BLOB_BYTES", 16)  # small threshold triggers before content fetch
        orig_exec = qmod._execute_sql

        def _forbid_blob_sql(conn, sql, params, **kw):
            assert "g_all.content FROM" not in sql, "BLOB fetchall query executed despite preflight overflow!"
            return orig_exec(conn, sql, params, **kw)

        mp.setattr(qmod, "_execute_sql", _forbid_blob_sql)
        with pytest.raises(Exception) as exc_lim:
            enrich_parquet_pull_rows(
                m_place,
                bundle_dir=b_place,
                rows=[{"bundleRowId": 0, "applicationId": "inst-src", "units": "m"}],
                detail="full",
                return_trusted_full=True,
            )
        assert getattr(exc_lim.value, "code", None) == "payload_limit_exceeded"


@pytest.mark.asyncio
async def test_ensure_bundle_cached_includes_geometry_accuracy(tmp_path: Path) -> None:
    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )
    seed_dir = tmp_path / "seed"
    _build_bundle(
        seed_dir,
        obj_rows=[(0, "a0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[],
        geometries_rows=None,
    )
    conn = duckdb.connect(":memory:")
    try:
        mp = seed_dir / "meta.parquet"
        conn.execute("CREATE TABLE t AS SELECT '1.5.0'::VARCHAR AS schema_version, 'rhino'::VARCHAR AS produced_by")
        conn.execute(f"COPY t TO '{mp.as_posix()}' (FORMAT PARQUET)")
    finally:
        conn.close()

    table_to_fname = {
        "objects": "m.eav.objects.parquet",
        "paths": "m.eav.paths.parquet",
        "eav": "m.eav.eav.parquet",
        "nodes": "m.envelope.nodes.parquet",
        "node_kinds": "m.envelope.node_kinds.parquet",
        "relations": "m.envelope.relations.parquet",
        "rel_types": "m.envelope.rel_types.parquet",
        "meta": "m.envelope.meta.parquet",
    }
    artifacts = {
        fname: (seed_dir / f"{tbl}.parquet").read_bytes()
        for tbl, fname in table_to_fname.items()
    }

    def _handler(req: httpx.Request) -> httpx.Response:
        if req.url.path == "/graphql":
            q = json.loads(req.content.decode("utf-8")).get("query", "")
            if "version(" in q:
                return httpx.Response(
                    200,
                    json={
                        "data": {
                            "project": {
                                "version": {
                                    "id": "v1",
                                    "referencedObject": "bundle.p1.m1.v1",
                                    "createdAt": "2026-12-09T00:00:00Z",
                                    "sourceApplication": "rhino",
                                    "model": {"id": "m1", "name": "M1"},
                                }
                            }
                        }
                    },
                )
        if req.url.path.endswith("/artifacts"):
            return httpx.Response(
                200,
                json={
                    "files": [
                        {"name": name, "url": f"https://cdn.example.com/{name}"}
                        for name in artifacts
                    ]
                },
            )
        if req.url.host == "cdn.example.com":
            fname = req.url.path.lstrip("/")
            if fname in artifacts:
                return httpx.Response(200, content=artifacts[fname])
        return httpx.Response(404)

    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok",
        storage=storage,
        api_transport=httpx.MockTransport(_handler),
        artifact_transport=httpx.MockTransport(_handler),
    )
    try:
        manifest = await ensure_bundle_cached(
            client, storage, project_id="p1", model_id="m1", version_id="v1", include_geometry=True
        )
        assert manifest["includesGeometry"] is False
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_pull_full_hatch_fallback_wire_cap_orphan_and_bridge_indeterminate(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    _seed_account(tmp_path / "appdata", user_id="uid-1", token="tok-1")
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")

    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )
    bdir = storage.bundle_cache_dir("proj-1", "mod-1", "ver-full")
    _build_bundle(
        bdir,
        obj_rows=[(0, "hatch-app"), (1, "brep-app")],
        eav_rows=[
            (0, 0, "m", None, None, "m"),
            (1, 0, "m", None, None, "m"),
        ],
        path_rows=[(0, "units")],
        nodes_rows=[(1, 7, "Regions", None, None, "m", "Layer", None)],
        relations_rows=[
            (2, 0, 0, 0),  # Hatch 3dm
            (1, 0, 1, 0),  # Hatch DISPLAY fallback mesh
            (2, 1, 2, 0),  # Brep 3dm
            (10, 0, 1, 0),
            (10, 1, 1, 0),
        ],
        geometries_rows=[
            (0, "3dm", _minimal_3dm_bytes(b"HATCH")),
            (1, "mesh", _mesh_blob(unit_code=3)),
            (2, "3dm", _minimal_3dm_bytes(b"BREP")),
        ],
        principal_key=storage.principal_key,
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-full",
    )

    class _MockNativePull:
        def __init__(self) -> None:
            self.host_gen = "gen-1"
            self.doc_sn = 10
            self.units = "Millimeters"
            self.layers: dict[str, dict[str, Any]] = {}
            self.objects: dict[str, dict[str, Any]] = {}
            self._next = 1
            self._lid = 1
            self.fail_on_create_mode: str | None = None
            self.fail_on_delete_mode: str | None = None
            self.calls: list[tuple[str, str, dict[str, Any]]] = []
            self.create_call_types: list[str] = []
            self.delete_call_count: int = 0

        async def __call__(
            self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any
        ) -> dict[str, Any]:
            req = dict(data or {})
            self.calls.append((method, endpoint, req))
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": self.host_gen,
                        "documentSerialNumber": self.doc_sn,
                        "name": "d.3dm",
                        "path": "",
                        "units": self.units,
                    },
                }
            if endpoint == "/layers" and method == "GET":
                return {"success": True, "data": {"layers": list(self.layers.values())}}
            if endpoint == "/layers" and method == "POST":
                lid = f"l-{self._lid}"
                self._lid += 1
                self.layers[lid] = {
                    "id": lid,
                    "name": req["name"],
                    "fullPath": f"{req.get('parent')}::{req['name']}" if req.get("parent") else req["name"],
                    "locked": False,
                }
                return {"success": True, "data": self.layers[lid]}
            if endpoint == "/layers/lock":
                self.layers[req["layerId"]]["locked"] = bool(req["locked"])
                return {"success": True, "data": {"id": req["layerId"]}}
            if endpoint == "/objects":
                lid = req.get("layerId")
                matched = [o for o in self.objects.values() if o["layerId"] == lid]
                return {"success": True, "data": {"totalCount": len(matched), "objects": matched}}
            if endpoint == "/create":
                self.create_call_types.append(str(req.get("type") or ""))
                if self.fail_on_create_mode == "hatch" and req.get("type") == "OPENNURBS_3DM" and b"HATCH" in base64.b64decode(req["dataBase64"]):
                    return {"success": False, "data": {"errorCode": "unsupported_3dm_geometry_type", "error": "ON_Hatch rejected"}}
                if self.fail_on_create_mode == "invalid_geom" and req.get("type") == "OPENNURBS_3DM" and b"HATCH" in base64.b64decode(req["dataBase64"]):
                    return {"success": False, "data": {"errorCode": "invalid_3dm_geometry", "error": "pre-transform IsValid() failed"}}
                if self.fail_on_create_mode in ("invalid_3dm_blob", "transform_failed") and req.get("type") == "OPENNURBS_3DM":
                    return {"success": False, "data": {"errorCode": self.fail_on_create_mode, "error": self.fail_on_create_mode}}
                if self.fail_on_create_mode == "unit_conflict_hatch" and req.get("type") == "OPENNURBS_3DM":
                    return {"success": False, "data": {"errorCode": "unit_mismatch", "error": "unit conflict"}}
                if self.fail_on_create_mode == "rollback_fail":
                    return {
                        "success": False,
                        "data": {
                            "errorCode": "atomic_tag_rollback_failed",
                            "error": "Failed rollback",
                            "orphanedObjectId": "orphan-uuid-999",
                        },
                    }
                if self.fail_on_create_mode == "timeout" and req.get("type") == "OPENNURBS_3DM":
                    return {"success": False, "data": {"code": "rook_native_request_timeout", "error": "timed out"}}
                if self.fail_on_create_mode == "read_error" and req.get("type") == "OPENNURBS_3DM":
                    return {"success": False, "data": {"code": "rook_native_transport_error", "reason": "ReadError"}}
                if self.fail_on_create_mode == "decode_error" and req.get("type") == "OPENNURBS_3DM":
                    return {"success": False, "data": "Expecting value: line 1 column 1 (char 0)"}

                oid = f"obj-{self._next}"
                self._next += 1
                self.objects[oid] = {
                    "id": oid,
                    "layerId": req["layerId"],
                    "type": req["type"],
                    "userStrings": dict(req["userStrings"]),
                }
                if self.fail_on_create_mode == "timeout_after_mutate" and self._next >= 3:
                    self.fail_on_create_mode = None
                    return {"success": False, "data": {"code": "rook_native_request_timeout", "error": "post-mutate timeout"}}
                return {"success": True, "data": self.objects[oid]}
            if endpoint == "/delete":
                self.delete_call_count += 1
                if self.fail_on_delete_mode == "null_data":
                    return {"success": True, "data": None}
                if self.fail_on_delete_mode == "zero_deleted":
                    return {"success": True, "data": {"deletedCount": 0, "failedIds": []}}

                # Enforce strict native custody predicates like GeometryOpsHandler.cpp
                exp_lid = req.get("expectedLayerId")
                exp_tags = req.get("expectedUserStrings") or {}
                exp_by_id = req.get("expectedUserStringsById") or {}
                for pres in (req.get("requirePresentObjects") or []):
                    pid = str(pres.get("id") or "")
                    pobj = self.objects.get(pid)
                    if not pobj or (pres.get("expectedLayerId") and pobj["layerId"] != pres["expectedLayerId"]):
                        return {"success": False, "data": {"errorCode": "atomic_cutover_precondition_failed", "error": "missing required new object"}}
                    for tk, tv in (pres.get("expectedUserStrings") or {}).items():
                        if str(pobj["userStrings"].get(tk) or "") != str(tv):
                            return {"success": False, "data": {"errorCode": "atomic_cutover_precondition_failed", "error": "tag mismatch"}}

                deleted_count = 0
                failed_ids: list[str] = []
                reasons: dict[str, str] = {}
                for raw_oid in (req.get("ids") or []):
                    oid = str(raw_oid)
                    obj = self.objects.get(oid)
                    if obj is None:
                        failed_ids.append(oid)
                        reasons[oid] = "not_found"
                        continue
                    mismatch = bool(exp_lid and obj["layerId"] != exp_lid)
                    if not mismatch:
                        for tk, tv in exp_tags.items():
                            if str(obj["userStrings"].get(tk) or "") != str(tv):
                                mismatch = True
                                break
                    if not mismatch and oid in exp_by_id:
                        for tk, tv in (exp_by_id[oid] or {}).items():
                            if str(obj["userStrings"].get(tk) or "") != str(tv):
                                mismatch = True
                                break
                    if mismatch:
                        failed_ids.append(oid)
                        reasons[oid] = "ownership_mismatch"
                        continue
                    self.objects.pop(oid, None)
                    deleted_count += 1

                if self.fail_on_delete_mode == "timeout_after_delete":
                    self.fail_on_delete_mode = None
                    return {"success": False, "data": {"code": "rook_native_request_timeout", "error": "post-delete timeout"}}
                return {
                    "success": True,
                    "data": {"deletedCount": deleted_count, "failedIds": failed_ids, "failureReasons": reasons},
                }
            raise AssertionError(f"Unexpected call {method} {endpoint}")

    fake = _MockNativePull()
    fake.fail_on_create_mode = "hatch"

    res_hatch = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "sfull",
            "detail": "full",
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_hatch["success"] is True, res_hatch
    assert res_hatch["data"]["detail"] == "full"
    assert res_hatch["data"]["createdCount"] == 2
    assert res_hatch["data"]["fallbackMeshCount"] == 1
    created_types = [fake.objects[cid]["type"] for cid in res_hatch["data"]["createdIds"]]
    assert created_types == ["MESH", "OPENNURBS_3DM"]

    # Pre-transform invalid_3dm_geometry (real-world bad Brep) triggers single DISPLAY MESH fallback too
    fake.fail_on_create_mode = "invalid_geom"
    res_ig = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "s_ig",
            "detail": "full",
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_ig["success"] is True, res_ig
    assert res_ig["data"]["fallbackMeshCount"] == 1

    # Corrupt blob or transform failure MUST NOT trigger fallback MESH retry
    for no_fb_code in ("invalid_3dm_blob", "transform_failed"):
        fake.fail_on_create_mode = no_fb_code
        res_nofb = await handle_speckle_pull_context(
            {
                "project_id": "proj-1",
                "model_id": "mod-1",
                "version_id": "ver-full",
                "slice_id": f"s_{no_fb_code}",
                "detail": "full",
                "offline_only": True,
            },
            env={"ROOK_MCP_TOOL_PROFILE": "full"},
            userdata_dir=tmp_path / "appdata" / "Speckle",
            data_root=tmp_path / "data",
            call_rhino_fn=fake,
        )
        assert res_nofb["success"] is False
        assert res_nofb["data"]["errorCode"] == no_fb_code

    # Unit-conflicting Hatch MUST NOT trigger fallback MESH retry
    fake.create_call_types.clear()
    fake.fail_on_create_mode = "unit_conflict_hatch"
    res_um = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "s_um",
            "detail": "full",
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_um["success"] is False
    assert res_um["data"]["errorCode"] == "unit_mismatch"
    assert fake.create_call_types == ["OPENNURBS_3DM"]

    # Rollback failure preserves orphanedObjectId into tool error response
    fake.fail_on_create_mode = "rollback_fail"
    res_rb = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "s_rb",
            "detail": "full",
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_rb["success"] is False
    assert res_rb["data"]["errorCode"] == "atomic_tag_rollback_failed"
    assert res_rb["data"]["orphanedObjectId"] == "orphan-uuid-999"

    # Timeout, ReadError transport drop, and decode failure on /create -> indeterminate_mutation
    for fail_mode in ("timeout", "read_error", "decode_error"):
        fake.fail_on_create_mode = fail_mode
        res_ind = await handle_speckle_pull_context(
            {
                "project_id": "proj-1",
                "model_id": "mod-1",
                "version_id": "ver-full",
                "slice_id": f"s_{fail_mode}",
                "detail": "full",
                "offline_only": True,
            },
            env={"ROOK_MCP_TOOL_PROFILE": "full"},
            userdata_dir=tmp_path / "appdata" / "Speckle",
            data_root=tmp_path / "data",
            call_rhino_fn=fake,
        )
        assert res_ind["success"] is False
        assert res_ind["data"]["errorCode"] == "indeterminate_mutation"

    # Cutover full -> lightweight -> zero-match recovered clear preserves detail="full"
    res_lw_mid = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "sfull",
            "detail": "lightweight",
            "filters": [{"field": "bundleRowId", "op": "eq", "value": 0}],
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_lw_mid["success"] is True, res_lw_mid
    assert res_lw_mid["data"]["detail"] == "lightweight"
    assert res_lw_mid["data"]["createdCount"] == 1
    assert res_lw_mid["data"]["deletedOldCount"] == 2

    fake.fail_on_create_mode = "hatch"
    # Inject interrupted verifiedClear journal with detail="full" simulation
    from rook.speckle.ref_sync import _journal_path, _local_doc_id, slice_journal_key

    s_key = slice_journal_key(
        storage,
        project_id="proj-1",
        model_id="mod-1",
        local_doc_id=_local_doc_id(fake.host_gen, fake.doc_sn, ""),
        slice_id="sfull",
    )
    jp = _journal_path(storage, s_key)
    owned_lid = res_lw_mid["data"]["ownedLayerId"]
    atomic_write_json(
        jp,
        {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": "proj-1",
            "modelId": "mod-1",
            "versionId": "ver-full",
            "hostGenerationId": fake.host_gen,
            "documentSerialNumber": fake.doc_sn,
            "localDocId": _local_doc_id(fake.host_gen, fake.doc_sn, ""),
            "sliceId": "sfull",
            "ownedLayerId": owned_lid,
            "priorLockState": True,
            "targetLockState": True,
            "oldGenerationId": fake.objects[res_lw_mid["data"]["createdIds"][0]]["userStrings"][TAG_GENERATION_ID],
            "expectedOldObjects": [
                {
                    "id": cid,
                    "applicationId": fake.objects[cid]["userStrings"][TAG_APPLICATION_ID],
                    "objectId": fake.objects[cid]["userStrings"]["rook.speckle.object_id"],
                    "versionId": "ver-full",
                }
                for cid in res_lw_mid["data"]["createdIds"]
            ],
            "newGenerationId": "gen-clear-next",
            "expectedCount": 0,
            "expectedNewApplicationIds": [],
            "verifiedClear": True,
            "phase": "cutover_started",
        },
        storage.speckle_root,
    )
    res_rec_clear = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "slice_id": "sfull",
            "detail": "full",
            "filters": [{"field": "bundleRowId", "op": "eq", "value": 999999}],
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_rec_clear["success"] is True
    assert res_rec_clear["data"]["detail"] == "full"
    assert res_rec_clear["data"]["createdCount"] == 0
    assert res_rec_clear["data"]["deletedOldCount"] == 1

    # Readonly profile blocks detail="full" pull
    res_ro = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-full",
            "detail": "full",
            "offline_only": True,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "readonly"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=fake,
    )
    assert res_ro["success"] is False
    assert res_ro["data"]["errorCode"] == "tool_profile_blocked"

    # Serialized /create wire cap (> MAX_CREATE_WIRE_BYTES including layerId & custody fields) -> payload_limit_exceeded before staging!
    import rook.speckle.ref_sync as rmod
    with monkeypatch.context() as mp:
        mp.setattr(rmod, "MAX_CREATE_WIRE_BYTES", 200)  # tiny cap forces overflow with layerId+custody
        res_wire = await handle_speckle_pull_context(
            {
                "project_id": "proj-1",
                "model_id": "mod-1",
                "version_id": "ver-full",
                "slice_id": "s_wire",
                "detail": "full",
                "offline_only": True,
            },
            env={"ROOK_MCP_TOOL_PROFILE": "full"},
            userdata_dir=tmp_path / "appdata" / "Speckle",
            data_root=tmp_path / "data",
            call_rhino_fn=fake,
        )
        assert res_wire["success"] is False
        assert res_wire["data"]["errorCode"] == "payload_limit_exceeded"


@pytest.mark.asyncio
async def test_real_bridge_post_send_read_error_and_decode_error_shapes(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # Exercise real rook.bridge.call_rhino paths for ReadTimeout, post-send ReadError, and invalid JSON
    fake_inst = {
        "session": "r-1",
        "processId": 999999,  # non-existent PID
        "port": 19999,
        "host": "127.0.0.1",
        "pluginType": "native",
    }

    class _FakeClient:
        def __init__(self, exc_or_resp: Any) -> None:
            self._exc_or_resp = exc_or_resp

        async def __aenter__(self) -> "_FakeClient":
            return self

        async def __aexit__(self, *args: Any) -> None:
            return None

        async def post(self, url: str, json: Any = None) -> Any:
            if isinstance(self._exc_or_resp, Exception):
                raise self._exc_or_resp
            return self._exc_or_resp

    monkeypatch.setattr(native_bridge, "discover_instances", lambda: [fake_inst])
    monkeypatch.setattr(native_bridge, "select_rhino_instance", lambda *a, **k: fake_inst)
    monkeypatch.setattr(native_bridge, "_panel_lock_state", lambda: (None, None))
    monkeypatch.setattr(native_bridge, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(
        native_bridge,
        "classify_session_liveness",
        lambda inst: {"state": "live", "pidAlive": True, "portListening": True},
    )

    from rook.speckle.ref_sync import _raise_on_native_error

    # 1. ReadTimeout -> structured rook_native_request_timeout -> indeterminate_mutation on /create
    monkeypatch.setattr(
        native_bridge,
        "native_client",
        lambda timeout=None: _FakeClient(httpx.ReadTimeout("timed out", request=httpx.Request("POST", "http://127.0.0.1:19999/create"))),
    )
    resp_to = await native_bridge.call_rhino("/create", method="POST", data={"type": "MESH"})
    assert resp_to["data"]["code"] == "rook_native_request_timeout"
    with pytest.raises(Exception) as exc_to:
        _raise_on_native_error(resp_to, action="POST /create", indeterminate_on_transport_error=True)
    assert getattr(exc_to.value, "code", None) == "indeterminate_mutation"

    # 2. Post-send ReadError -> structured rook_native_transport_error -> indeterminate_mutation on /create
    monkeypatch.setattr(
        native_bridge,
        "native_client",
        lambda timeout=None: _FakeClient(httpx.ReadError("connection reset", request=httpx.Request("POST", "http://127.0.0.1:19999/create"))),
    )
    resp_re = await native_bridge.call_rhino("/create", method="POST", data={"type": "MESH"})
    assert resp_re["data"]["code"] == "rook_native_transport_error"
    with pytest.raises(Exception) as exc_re:
        _raise_on_native_error(resp_re, action="POST /create", indeterminate_on_transport_error=True)
    assert getattr(exc_re.value, "code", None) == "indeterminate_mutation"

    # 3. Malformed JSON response -> unstructured string data -> indeterminate_mutation on /create
    bad_http_resp = httpx.Response(200, content=b"not-json")
    monkeypatch.setattr(native_bridge, "native_client", lambda timeout=None: _FakeClient(bad_http_resp))
    resp_dec = await native_bridge.call_rhino("/create", method="POST", data={"type": "MESH"})
    assert resp_dec["success"] is False and isinstance(resp_dec["data"], str)
    with pytest.raises(Exception) as exc_dec:
        _raise_on_native_error(resp_dec, action="POST /create", indeterminate_on_transport_error=True)
    assert getattr(exc_dec.value, "code", None) == "indeterminate_mutation"



@pytest.mark.asyncio
async def test_round1_query_and_enrichment_regressions(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import rook.speckle.query as qmod

    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    # L1: container whitespace preservation + EAV `container` alias suppression
    b_ws = tmp_path / "b_ws"
    m_ws = _build_bundle(
        b_ws,
        obj_rows=[(0, "o-lead"), (1, "o-trim")],
        eav_rows=[
            (0, 0, "wrong-eav-container", None, None, None),
            (1, 0, "wrong-eav-container", None, None, None),
        ],
        path_rows=[(0, "container")],
        nodes_rows=[
            (10, 7, " A", None, None, "m", "Layer", None),
            (11, 7, "A", None, None, "m", "Layer", None),
        ],
        relations_rows=[(10, 0, 10, 0), (10, 1, 11, 0)],
    )
    unproj = query_parquet_bundle(m_ws, bundle_dir=b_ws)
    assert [r["layerPath"] for r in unproj["rows"]] == [" A", "A"]
    assert ["container" in r for r in unproj["rows"]] == [False, False]
    proj_c = query_parquet_bundle(
        m_ws,
        bundle_dir=b_ws,
        columns=["bundleRowId", "container", "layerPath"],
    )
    assert proj_c["rows"] == [
        {"bundleRowId": 0, "container": " A", "layerPath": " A"},
        {"bundleRowId": 1, "container": "A", "layerPath": "A"},
    ]

    # H3: Reject partial multi-DISPLAY objects & multi-DISPLAY SOLID fallback
    b_h3 = tmp_path / "b_h3"
    text_blob = _pack_sgeo(PrimitiveType.TEXT, b"hello", unit_code=3)
    line_blob = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0), unit_code=3)
    m_h3 = _build_bundle(
        b_h3,
        obj_rows=[(0, "mesh-text"), (1, "two-lines"), (2, "solid-two-disp")],
        eav_rows=[(2, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[
            (1, 0, 0, 0),
            (1, 0, 1, 1),  # mesh + TEXT
            (1, 1, 2, 0),
            (1, 1, 2, 1),  # two DISPLAY lines
            (2, 2, 3, 0),
            (1, 2, 0, 0),
            (1, 2, 0, 1),  # SOLID with 2 DISPLAY meshes
        ],
        geometries_rows=[
            (0, "mesh", _mesh_blob(unit_code=3)),
            (1, "text", text_blob),
            (2, "line", line_blob),
            (3, "3dm", _minimal_3dm_bytes(b"HATCH")),
        ],
    )
    for bad_row in (
        {"bundleRowId": 0, "applicationId": "mesh-text"},
        {"bundleRowId": 1, "applicationId": "two-lines"},
    ):
        with pytest.raises(Exception) as exc_md:
            enrich_parquet_pull_rows(
                m_h3, bundle_dir=b_h3, rows=[bad_row], detail="full", return_trusted_full=True
            )
        assert getattr(exc_md.value, "code", None) == "unsupported_multi_display_object"

    _, trusted_solid2 = enrich_parquet_pull_rows(
        m_h3,
        bundle_dir=b_h3,
        rows=[{"bundleRowId": 2, "applicationId": "solid-two-disp", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert trusted_solid2[0].kind == "opennurbs_3dm"
    assert trusted_solid2[0].fallback_display_mesh is None

    # H4: Dangling DISPLAY_INSTANCE placement node -> incomplete_bundle (both sole & 1-of-2)
    for rels in ([(3, 0, 999, 0)], [(3, 0, 10, 0), (3, 0, 999, 1)]):
        b_h4 = tmp_path / f"b_h4_{len(rels)}"
        m_h4 = _build_bundle(
            b_h4,
            obj_rows=[(0, "dangling-inst")],
            eav_rows=[(0, 0, "m", None, None, "m")],
            path_rows=[(0, "units")],
            nodes_rows=[(10, 2, "ValidNode", None, None, "m", "Instance", None)],
            relations_rows=rels + [(2, 0, 0, 0)],
            geometries_rows=[(0, "3dm", _minimal_3dm_bytes(b"OK"))],
        )
        with pytest.raises(Exception) as exc_h4:
            enrich_parquet_pull_rows(
                m_h4,
                bundle_dir=b_h4,
                rows=[{"bundleRowId": 0, "applicationId": "dangling-inst", "units": "m"}],
                detail="full",
                return_trusted_full=True,
            )
        assert getattr(exc_h4.value, "code", None) == "incomplete_bundle"

    # H5: Base64 expansion pushes 4x SOLID past cumulative budget BEFORE BLOB fetchall
    b_h5 = tmp_path / "b_h5"
    dm_4000 = _minimal_3dm_bytes(b"X" * (4000 - 32))
    m_h5 = _build_bundle(
        b_h5,
        obj_rows=[(0, "s0"), (1, "s1"), (2, "s2"), (3, "s3")],
        eav_rows=[(i, 0, "m", None, None, "m") for i in range(4)],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(2, i, i, 0) for i in range(4)],
        geometries_rows=[(i, "3dm", dm_4000) for i in range(4)],
    )
    with monkeypatch.context() as mp:
        # Raw + overhead = 4*(4000+1024) = 20096 < 22000; base64 + overhead = 4*(5336+1024) = 25440 > 22000!
        mp.setattr(qmod, "MAX_FULL_PULL_BYTES", 22_000)
        orig_exec = qmod._execute_sql

        def _forbid_fetch(conn, sql, params, **kw):
            assert "g_all.content FROM" not in sql
            return orig_exec(conn, sql, params, **kw)

        mp.setattr(qmod, "_execute_sql", _forbid_fetch)
        with pytest.raises(Exception) as exc_h5:
            enrich_parquet_pull_rows(
                m_h5,
                bundle_dir=b_h5,
                rows=[{"bundleRowId": i, "applicationId": f"s{i}", "units": "m"} for i in range(4)],
                detail="full",
                return_trusted_full=True,
            )
        assert getattr(exc_h5.value, "code", None) == "payload_limit_exceeded"

    # R2 M4: Ineligible multi-DISPLAY blobs on SOLID are NOT charged or fetched in preflight
    b_m4 = tmp_path / "b_m4"
    dm_1000 = _minimal_3dm_bytes(b"S" * (1000 - 32))
    big_disp = _mesh_blob([(float(i), 0.0, 0.0) for i in range(250)], [3, 0, 1, 2], unit_code=3)
    m_m4 = _build_bundle(
        b_m4,
        obj_rows=[(0, "solid-big-md")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(2, 0, 0, 0), (1, 0, 1, 0), (1, 0, 2, 1)],
        geometries_rows=[(0, "3dm", dm_1000), (1, "mesh", big_disp), (2, "mesh", big_disp)],
    )
    with monkeypatch.context() as mp:
        # 2 * len(big_disp) * 4 > 12000, whereas retained SOLID is only ((1000+2)//3)*4 + 1024 = 2360 < 8000
        mp.setattr(qmod, "MAX_FULL_PULL_BYTES", 8000)
        erows_m4, trusted_m4 = enrich_parquet_pull_rows(
            m_m4,
            bundle_dir=b_m4,
            rows=[{"bundleRowId": 0, "applicationId": "solid-big-md", "units": "m"}],
            detail="full",
            return_trusted_full=True,
        )
        assert len(erows_m4) == 1
        assert trusted_m4[0].kind == "opennurbs_3dm" and trusted_m4[0].fallback_display_mesh is None

    # R3 M3: SOLID with a sole known non-mesh DISPLAY ('polyline') is NOT charged or fetched
    b_m3_solid = tmp_path / "b_m3_solid"
    big_poly_body = bytearray(struct.pack("<I", 400))
    big_poly_body += b"\x00" * (400 * 24)
    big_poly_blob = _pack_sgeo(PrimitiveType.POLYLINE, big_poly_body, unit_code=3)
    m_m3_solid = _build_bundle(
        b_m3_solid,
        obj_rows=[(0, "solid-poly-disp")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(2, 0, 0, 0), (1, 0, 1, 0)],
        geometries_rows=[(0, "3dm", dm_1000), (1, "polyline", big_poly_blob)],
    )
    with monkeypatch.context() as mp:
        mp.setattr(qmod, "MAX_FULL_PULL_BYTES", 8000)
        er_m3s, tr_m3s = enrich_parquet_pull_rows(
            m_m3_solid,
            bundle_dir=b_m3_solid,
            rows=[{"bundleRowId": 0, "applicationId": "solid-poly-disp", "units": "m"}],
            detail="full",
            return_trusted_full=True,
        )
        assert len(er_m3s) == 1
        assert tr_m3s[0].kind == "opennurbs_3dm" and tr_m3s[0].fallback_display_mesh is None

    # R3 H3: Duplicate singleton shard (two `relations` shards) rejected by reader AND query
    from rook.speckle.reader import load_cached_bundle_manifest
    b_dup_rel = tmp_path / "b_dup_rel"
    m_dup_rel = _build_bundle(
        b_dup_rel,
        obj_rows=[(0, "dup-o0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[(1, 7, "Walls", None, None, "m", "Layer", None)],
        relations_rows=[(10, 0, 1, 0)],
    )
    empty_rel_info = _write_parquet(
        b_dup_rel / "relations_extra.parquet",
        "CREATE TABLE t (rel BIGINT, src BIGINT, dst BIGINT, ord BIGINT)",
    )
    m_dup_rel["shards"].append({**empty_rel_info, "table": "relations", "path": str(b_dup_rel / "relations_extra.parquet")})
    (b_dup_rel / "manifest.json").write_text(json.dumps(m_dup_rel), encoding="utf-8")
    with pytest.raises(Exception) as exc_dup_q:
        query_parquet_bundle(m_dup_rel, bundle_dir=b_dup_rel)
    assert getattr(exc_dup_q.value, "code", None) == "incomplete_bundle"
    with pytest.raises(Exception) as exc_dup_r:
        stor_dup = PrincipalStorage.for_principal(
            data_root=tmp_path / "data_dup",
            canonical_origin="https://app.speckle.systems",
            user_id="u",
        )
        cdir_dup = stor_dup.bundle_cache_dir("proj-1", "mod-1", "ver-dup")
        _build_bundle(
            cdir_dup,
            obj_rows=[(0, "x")],
            eav_rows=[(0, 0, "m", None, None, "m")],
            path_rows=[(0, "units")],
            nodes_rows=[],
            relations_rows=[],
            principal_key=stor_dup.principal_key,
            version_id="ver-dup",
        )
        m_cd = json.loads((cdir_dup / "manifest.json").read_text(encoding="utf-8"))
        m_cd["shards"].append(dict(next(s for s in m_cd["shards"] if s["table"] == "relations")))
        atomic_write_json(cdir_dup / "manifest.json", m_cd, stor_dup.speckle_root)
        load_cached_bundle_manifest(stor_dup, project_id="proj-1", model_id="mod-1", version_id="ver-dup")
    assert getattr(exc_dup_r.value, "code", None) == "incomplete_bundle"

    # R2 M1: Dangling CENTERLINE (1 valid + 1 dangling) and multi-CENTERLINE must fail closed
    b_cl = tmp_path / "b_cl"
    m_cl = _build_bundle(
        b_cl,
        obj_rows=[(0, "cl-dang"), (1, "cl-two")],
        eav_rows=[],
        path_rows=[(0, "units")],
        nodes_rows=[],
        rel_types_rows=[(1, "DISPLAY"), (2, "SOLID"), (3, "DISPLAY_INSTANCE"), (4, "CENTERLINE"), (10, "IN_COLLECTION")],
        relations_rows=[(4, 0, 0, 0), (4, 0, 999, 1), (4, 1, 0, 0), (4, 1, 0, 1)],
        geometries_rows=[(0, "line", line_blob)],
    )
    with pytest.raises(Exception) as exc_cl1:
        enrich_parquet_pull_rows(
            m_cl, bundle_dir=b_cl, rows=[{"bundleRowId": 0, "applicationId": "cl-dang"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_cl1.value, "code", None) == "incomplete_bundle"
    with pytest.raises(Exception) as exc_cl2:
        enrich_parquet_pull_rows(
            m_cl, bundle_dir=b_cl, rows=[{"bundleRowId": 1, "applicationId": "cl-two"}],
            detail="full", return_trusted_full=True,
        )
    assert getattr(exc_cl2.value, "code", None) == "unsupported_multi_display_object"

    # R2 L2: Unresolved IN_COLLECTION (nodes missing def_ref) still suppresses EAV `container` alias
    b_l2_q = tmp_path / "b_l2_q"
    _build_bundle(
        b_l2_q,
        obj_rows=[(0, "o-l2")],
        eav_rows=[(0, 0, "eav-container-trap", None, None, None)],
        path_rows=[(0, "container")],
        nodes_rows=[(1, 7, "Walls", None, None, "m", "Layer", None)],
        relations_rows=[(10, 0, 1, 0)],
    )
    c_l2 = duckdb.connect(":memory:")
    try:
        c_l2.execute("CREATE TABLE t AS SELECT id, kind, name FROM read_parquet(?)", [(b_l2_q / "nodes.parquet").as_posix()])
        c_l2.execute(f"COPY t TO '{(b_l2_q / 'nodes.parquet').as_posix()}' (FORMAT PARQUET)")
    finally:
        c_l2.close()
    raw_nl2 = (b_l2_q / "nodes.parquet").read_bytes()
    m_l2_q = json.loads((b_l2_q / "manifest.json").read_text(encoding="utf-8"))
    for sh in m_l2_q["shards"]:
        if sh["table"] == "nodes":
            sh["bytes"] = len(raw_nl2)
            sh["sha256"] = hashlib.sha256(raw_nl2).hexdigest()
    unproj_l2 = query_parquet_bundle(m_l2_q, bundle_dir=b_l2_q)
    assert "container" not in unproj_l2["rows"][0]
    proj_l2 = query_parquet_bundle(m_l2_q, bundle_dir=b_l2_q, columns=["bundleRowId", "container"])
    assert proj_l2["rows"][0]["container"] is None

    # M1: Meter SGEO mesh + no EAV units + millimeter placement -> succeeds as meter mesh (no false unit_mismatch)
    b_m1 = tmp_path / "b_m1"
    m_m1 = _build_bundle(
        b_m1,
        obj_rows=[(0, "m1-mesh")],
        eav_rows=[],
        path_rows=[(0, "units")],
        nodes_rows=[(20, 2, "PlaceMM", None, None, "mm", "Instance", None)],
        relations_rows=[(1, 0, 0, 0), (3, 0, 20, 0)],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
    )
    erows_m1, trusted_m1 = enrich_parquet_pull_rows(
        m_m1,
        bundle_dir=b_m1,
        rows=[{"bundleRowId": 0, "applicationId": "m1-mesh"}],
        detail="full",
        return_trusted_full=True,
    )
    assert len(erows_m1) == 1
    assert trusted_m1[0].kind == "mesh" and trusted_m1[0].source_units == "m"

    # M7: Stale manifest with includesGeometry=True and NO geometry shard repairs from remote online
    seed_dir = tmp_path / "seed_m7"
    _build_bundle(
        seed_dir,
        obj_rows=[(0, "a0")],
        eav_rows=[(0, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
    )
    cache_bdir = storage.bundle_cache_dir("p_m7", "m_m7", "v_m7")
    cache_bdir.mkdir(parents=True, exist_ok=True)
    m7_names = {
        "objects": "m.eav.objects.parquet",
        "paths": "m.eav.paths.parquet",
        "eav": "m.eav.eav.parquet",
        "nodes": "m.envelope.nodes.parquet",
        "node_kinds": "m.envelope.node_kinds.parquet",
        "relations": "m.envelope.relations.parquet",
        "rel_types": "m.envelope.rel_types.parquet",
        "meta": "m.envelope.meta.parquet",
    }
    stale_shards = []
    for tbl, fname in m7_names.items():
        dst_p = cache_bdir / fname
        raw = (seed_dir / f"{tbl}.parquet").read_bytes()
        dst_p.write_bytes(raw)
        stale_shards.append(
            {
                "name": dst_p.name,
                "table": tbl,
                "path": str(dst_p),
                "bytes": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            }
        )
    stale_manifest = {
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "projectId": "p_m7",
        "modelId": "m_m7",
        "versionId": "v_m7",
        "referencedObject": "bundle.p_m7.m_m7.v_m7",
        "bundleSchemaVersion": "1.5.0",
        "includesGeometry": True,
        "shards": stale_shards,
    }
    atomic_write_json(cache_bdir / "manifest.json", stale_manifest, storage.speckle_root)

    geom_bytes = (seed_dir / "geometries.parquet").read_bytes()
    artifacts_m7 = {
        **{fname: (seed_dir / f"{tbl}.parquet").read_bytes() for tbl, fname in m7_names.items()},
        "m.geometries.parquet": geom_bytes,
    }

    def _m7_handler(req: httpx.Request) -> httpx.Response:
        if req.url.path == "/graphql":
            return httpx.Response(
                200,
                json={
                    "data": {
                        "project": {
                            "version": {
                                "id": "v_m7",
                                "referencedObject": "bundle.p_m7.m_m7.v_m7",
                                "createdAt": "2026-12-09T00:00:00Z",
                                "sourceApplication": "rhino",
                                "model": {"id": "m_m7", "name": "M7"},
                            }
                        }
                    }
                },
            )
        if req.url.path.endswith("/artifacts"):
            return httpx.Response(
                200,
                json={"files": [{"name": k, "url": f"https://cdn.example.com/{k}"} for k in artifacts_m7]},
            )
        if req.url.host == "cdn.example.com":
            return httpx.Response(200, content=artifacts_m7[req.url.path.lstrip("/")])
        return httpx.Response(404)

    client_m7 = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok",
        storage=storage,
        api_transport=httpx.MockTransport(_m7_handler),
        artifact_transport=httpx.MockTransport(_m7_handler),
    )
    try:
        repaired = await ensure_bundle_cached(
            client_m7, storage, project_id="p_m7", model_id="m_m7", version_id="v_m7", include_geometry=True
        )
        assert repaired["includesGeometry"] is True
        assert any(s.get("table") == "geometries" for s in repaired["shards"])
    finally:
        await client_m7.aclose()


@pytest.mark.asyncio
async def test_round1_sync_and_recovery_regressions(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from httpx._content import encode_json as httpx_encode_json
    from rook.speckle.paths import read_json_file
    from rook.speckle.ref_sync import (
        _journal_path,
        _local_doc_id,
        _serialized_wire_bytes,
        slice_journal_key,
    )

    _seed_account(tmp_path / "appdata", user_id="uid-1", token="tok-1")
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")

    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    # H2 + M2 + M6 + L2 direct build_reference_create_specs checks
    trusted_poly = {
        0: TrustedFullGeometry(
            kind="lightweight",
            object_index=0,
            lightweight={
                "kind": "polyline",
                "curvePoints": [[0.0, 0.0, 0.0], [1.0, 0.0, 0.0], [1.0, 2.0, 0.0]],
                "units": "m",
            },
            source_units="m",
        )
    }
    row_with_eav_line = {
        "bundleRowId": 0,
        "applicationId": "poly-1",
        "units": "m",
        "start.x": 0.0,
        "start.y": 0.0,
        "start.z": 0.0,
        "end.x": 9.0,
        "end.y": 9.0,
        "end.z": 9.0,
    }
    specs_h2 = build_reference_create_specs(
        [row_with_eav_line],
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l1",
        doc_units="millimetres",  # L2 canonicalization test
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries=trusted_poly,
    )
    assert specs_h2[0]["type"] == "POLYLINE"
    assert len(specs_h2[0]["points"]) == 3

    # L2: millimetres -> millimeters in OPENNURBS_3DM sourceUnits & expectedDocUnits
    specs_l2 = build_reference_create_specs(
        [{"bundleRowId": 0, "applicationId": "dm-1", "units": "millimetres"}],
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l1",
        doc_units="centimetres",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries={
            0: TrustedFullGeometry(kind="opennurbs_3dm", object_index=0, dm_bytes=_minimal_3dm_bytes(b"B"), source_units="millimetres")
        },
    )
    assert specs_l2[0]["sourceUnits"] == "millimeters"
    assert specs_l2[0]["expectedDocUnits"] == "centimeters"

    # M2: Projective / singular transform on full-pull SGEO polyline must fail closed
    for bad_mat in (
        [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 1],  # projective
        [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1],  # singular
    ):
        with pytest.raises(Exception) as exc_m2:
            build_reference_create_specs(
                [{**row_with_eav_line, "transform": bad_mat}],
                storage=storage,
                project_id="p",
                model_id="m",
                version_id="v",
                slice_id="s",
                generation_id="g",
                layer_id="l1",
                doc_units="Millimeters",
                detail="full",
                reader_format="parquet_v4",
                trusted_full_geometries=trusted_poly,
            )
        assert getattr(exc_m2.value, "code", None) == "invalid_transform_matrix"

    # R2 M3: Trusted full-pull LINE/POLYLINE/BOX emit expectedDocUnits and preserve full coordinate precision
    line_prec = build_reference_create_specs(
        [{"bundleRowId": 0, "applicationId": "ln-prec"}],
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l1",
        doc_units="meters",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries={
            0: TrustedFullGeometry(
                kind="lightweight",
                object_index=0,
                lightweight={"kind": "line", "units": "meters", "start": [1234567.0000001, 0.0, 0.0], "end": [1234567.0000004, 0.0, 0.0]},
            )
        },
    )[0]
    assert line_prec["expectedDocUnits"] == "meters"
    assert line_prec["start"][0] != line_prec["end"][0]
    assert line_prec["start"][0] == pytest.approx(1234567.0000001, rel=0, abs=1e-9)

    box_prec = build_reference_create_specs(
        [{"bundleRowId": 0, "applicationId": "bx-prec"}],
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l1",
        doc_units="meters",
        detail="full",
        reader_format="parquet_v4",
        use_axis_boxes=True,
        trusted_full_geometries={
            0: TrustedFullGeometry(
                kind="lightweight",
                object_index=0,
                lightweight={"kind": "bbox", "units": "meters", "minX": 0.0000001, "minY": 0.0, "minZ": 0.0, "maxX": 1.0000004, "maxY": 2.0, "maxZ": 3.0},
            )
        },
    )[0]
    assert box_prec["expectedDocUnits"] == "meters"
    assert box_prec["corner1"][0] == pytest.approx(0.0000001, rel=0, abs=1e-9)

    # R2 M2: Placement units without EAV units must NOT emit sourceUnits on OPENNURBS_3DM (uses fallbackSourceUnits & transformUnits)
    b_m2p = tmp_path / "b_m2p"
    m_m2p = _build_bundle(
        b_m2p,
        obj_rows=[(0, "solid-no-eav")],
        eav_rows=[],
        path_rows=[(0, "units")],
        nodes_rows=[(5, 2, "Pmm", None, [1, 0, 0, 5000.0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], "mm", "Instance", None)],
        relations_rows=[(2, 0, 0, 0), (3, 0, 5, 0)],
        geometries_rows=[(0, "3dm", _minimal_3dm_bytes(b"SOLID"))],
    )
    er_m2p, tr_m2p = enrich_parquet_pull_rows(
        m_m2p,
        bundle_dir=b_m2p,
        rows=[{"bundleRowId": 0, "applicationId": "solid-no-eav"}],
        detail="full",
        return_trusted_full=True,
    )
    sp_m2p = build_reference_create_specs(
        er_m2p,
        storage=storage,
        project_id="p",
        model_id="m",
        version_id="v",
        slice_id="s",
        generation_id="g",
        layer_id="l1",
        doc_units="mm",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries=tr_m2p,
    )[0]
    assert "sourceUnits" not in sp_m2p
    assert sp_m2p["fallbackSourceUnits"] == "millimeters"
    assert sp_m2p["transformUnits"] == "millimeters"
    assert sp_m2p["transform"][3] == 5000.0

    # R3 M1: Ambiguous mixed implicit object transform + explicit placement transform without EAV units fails closed
    with pytest.raises(Exception) as exc_r3_m1:
        build_reference_create_specs(
            [
                {
                    "bundleRowId": 0,
                    "applicationId": "mixed-tf-no-eav",
                    "transform": [1, 0, 0, 2.0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                    "placementTransform": [1, 0, 0, 1000.0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
                    "placementTransformUnits": "mm",
                }
            ],
            storage=storage,
            project_id="p",
            model_id="m",
            version_id="v",
            slice_id="s",
            generation_id="g",
            layer_id="l1",
            doc_units="mm",
            detail="full",
            reader_format="parquet_v4",
            trusted_full_geometries={
                0: TrustedFullGeometry(
                    kind="opennurbs_3dm",
                    object_index=0,
                    dm_bytes=_minimal_3dm_bytes(b"SOLID"),
                    fallback_units="mm",
                )
            },
        )
    assert getattr(exc_r3_m1.value, "code", None) == "missing_element_units"

    # R2 L1 & M6 & R3 L2: Scale 1e110 does NOT OverflowError in validator OR mesh normal/winding calculation
    from types import SimpleNamespace
    from rook.speckle.ref_sync import RhinoCustodyBridge, _transform_mesh_for_doc, _validate_canonical_affine
    assert _validate_canonical_affine([1e110, 0, 0, 0, 0, 1e110, 0, 0, 0, 0, 1e110, 0, 0, 0, 0, 1])[0] == 1e110
    mesh_110 = _transform_mesh_for_doc(
        {
            "vertices": [[0.0, 0.0, 0.0], [1e-110, 0.0, 0.0], [0.0, 1e-110, 0.0]],
            "faces": [[0, 1, 2]],
            "normals": [[0.0, 0.0, 1.0]] * 3,
        },
        source_units="m",
        doc_units="m",
        m_geom=[1e110, 0, 0, 0, 0, 1e110, 0, 0, 0, 0, 1e110, 0, 0, 0, 0, 1],
    )
    assert mesh_110["normals"][0] == [0.0, 0.0, 1.0]
    assert mesh_110["faces"] == [[0, 1, 2]]

    sample_payload = {"type": "LINE", "name": "Ümlaut \u2014 Wall", "start": [0.0, 0.0, 0.0]}
    _hdrs, httpx_stream = httpx_encode_json(sample_payload)
    assert _serialized_wire_bytes(sample_payload) == len(b"".join(httpx_stream))

    valid_scale_tf = [1000.0, 0, 0, 0, 0, 1000.0, 0, 0, 0, 0, 1000.0, 0, 0, 0, 0, 1]
    with pytest.raises(Exception) as exc_m6:
        build_reference_create_specs(
            [{"bundleRowId": 0, "applicationId": "ovf-mesh", "units": "m", "transform": valid_scale_tf}],
            storage=storage,
            project_id="p",
            model_id="m",
            version_id="v",
            slice_id="s",
            generation_id="g",
            layer_id="l1",
            doc_units="mm",
            detail="full",
            reader_format="parquet_v4",
            trusted_full_geometries={
                0: TrustedFullGeometry(
                    kind="mesh",
                    object_index=0,
                    mesh={"vertices": [[1e306, 0.0, 0.0], [2.0, 0.0, 0.0], [1.0, 1.0, 0.0]], "faces": [[0, 1, 2]], "units": "m"},
                    source_units="m",
                )
            },
        )
    assert getattr(exc_m6.value, "code", None) == "invalid_transform_matrix"

    # R2 M5: Bridge validates string id BEFORE reading tags -> indeterminate_mutation
    for bad_data in ({}, {"id": 123, "userStrings": {"k": "v"}}, {"id": "   ", "userStrings": {"k": "v"}}):
        async def _bad_id_call(_ep: str, **_kw: Any) -> dict[str, Any]:
            return {"success": True, "data": dict(bad_data)}

        br_m5 = RhinoCustodyBridge(_bad_id_call)
        br_m5.custody = SimpleNamespace(host_generation_id="hg", document_serial_number=1)  # type: ignore[assignment]
        with pytest.raises(Exception) as exc_m5:
            await br_m5.create_object({"userStrings": {"k": "v"}})
        assert getattr(exc_m5.value, "code", None) == "indeterminate_mutation"

    # Full-pull harness for H1, H6, and M9 (post-mutate create timeout + post-delete timeout)
    bdir = storage.bundle_cache_dir("p_rec", "m_rec", "v_rec")
    _build_bundle(
        bdir,
        obj_rows=[(0, "app-a"), (1, "app-b")],
        eav_rows=[(0, 0, "m", None, None, "m"), (1, 0, "m", None, None, "m")],
        path_rows=[(0, "units")],
        nodes_rows=[(1, 7, "Walls", None, None, "m", "Layer", None)],
        relations_rows=[(1, 0, 0, 0), (1, 1, 0, 0), (10, 0, 1, 0), (10, 1, 1, 0)],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
        principal_key=storage.principal_key,
        project_id="p_rec",
        model_id="m_rec",
        version_id="v_rec",
    )

    class _Harness:
        def __init__(self) -> None:
            self.host_gen = "hg-r1"
            self.doc_sn = 55
            self.layers: dict[str, dict[str, Any]] = {}
            self.objects: dict[str, dict[str, Any]] = {}
            self._next = 1
            self._lid = 1
            self.delete_calls = 0
            self.delete_requested_ids: list[list[str]] = []
            self.create_timeout_on_second = False
            self.delete_mode: str | None = None

        async def __call__(self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any) -> dict[str, Any]:
            req = dict(data or {})
            if endpoint == "/document":
                return {"success": True, "data": {"hostGenerationId": self.host_gen, "documentSerialNumber": self.doc_sn, "name": "r.3dm", "path": "", "units": "Millimeters"}}
            if endpoint == "/layers" and method == "GET":
                return {"success": True, "data": {"layers": list(self.layers.values())}}
            if endpoint == "/layers" and method == "POST":
                lid = f"l-{self._lid}"
                self._lid += 1
                self.layers[lid] = {"id": lid, "name": req["name"], "fullPath": f"_SpeckleRef::{req['name']}", "locked": False}
                return {"success": True, "data": self.layers[lid]}
            if endpoint == "/layers/lock":
                self.layers[req["layerId"]]["locked"] = bool(req["locked"])
                return {"success": True, "data": {"id": req["layerId"]}}
            if endpoint == "/objects":
                lid = req.get("layerId")
                matched = [o for o in self.objects.values() if o["layerId"] == lid]
                return {"success": True, "data": {"totalCount": len(matched), "objects": matched}}
            if endpoint == "/create":
                oid = f"o-{self._next}"
                self._next += 1
                self.objects[oid] = {"id": oid, "layerId": req["layerId"], "type": req["type"], "userStrings": dict(req["userStrings"])}
                if self.create_timeout_on_second and oid == "o-2":
                    self.create_timeout_on_second = False
                    return {"success": False, "data": {"code": "rook_native_request_timeout", "error": "lost ack after create"}}
                return {"success": True, "data": self.objects[oid]}
            if endpoint == "/delete":
                self.delete_calls += 1
                self.delete_requested_ids.append([str(x) for x in (req.get("ids") or [])])
                if self.delete_mode == "null_data":
                    return {"success": True, "data": None}
                if self.delete_mode == "zero_count":
                    return {"success": True, "data": {"deletedCount": 0, "failedIds": []}}
                if self.delete_mode == "overcount":
                    return {"success": True, "data": {"deletedCount": len(req.get("ids") or []) + 1}}
                if self.delete_mode == "foreign_failed_id":
                    return {"success": True, "data": {"deletedCount": max(0, len(req.get("ids") or []) - 1), "failedIds": ["foreign-999"], "failureReasons": {"foreign-999": "locked"}}}
                if self.delete_mode == "omitted_failure_fields":
                    for raw_id in (req.get("ids") or []):
                        self.objects.pop(str(raw_id), None)
                    return {"success": True, "data": {"deletedCount": len(req.get("ids") or [])}}
                if self.delete_mode == "false_envelope_claimed_delete":
                    return {"success": False, "data": {"deletedCount": len(req.get("ids") or [])}}
                if self.delete_mode == "contradictory_reason_key":
                    req_ids = [str(x) for x in (req.get("ids") or [])]
                    return {
                        "success": True,
                        "data": {
                            "deletedCount": len(req_ids),
                            "failedIds": [],
                            "failureReasons": {req_ids[0]: "ownership_mismatch"} if req_ids else {},
                        },
                    }
                exp_lid = req.get("expectedLayerId")
                exp_tags = req.get("expectedUserStrings") or {}
                exp_by_id = req.get("expectedUserStringsById") or {}
                for pres in (req.get("requirePresentObjects") or []):
                    pid = str(pres.get("id") or "")
                    pobj = self.objects.get(pid)
                    if not pobj or (pres.get("expectedLayerId") and pobj["layerId"] != pres["expectedLayerId"]):
                        return {"success": False, "data": {"errorCode": "atomic_cutover_precondition_failed", "error": "missing required new object"}}
                    for tk, tv in (pres.get("expectedUserStrings") or {}).items():
                        if str(pobj["userStrings"].get(tk) or "") != str(tv):
                            return {"success": False, "data": {"errorCode": "atomic_cutover_precondition_failed", "error": "tag mismatch"}}
                deleted = 0
                failed: list[str] = []
                reasons: dict[str, str] = {}
                for raw_id in (req.get("ids") or []):
                    oid = str(raw_id)
                    obj = self.objects.get(oid)
                    if obj is None:
                        failed.append(oid)
                        reasons[oid] = "not_found"
                        continue
                    mismatch = bool(exp_lid and obj["layerId"] != exp_lid)
                    if not mismatch:
                        for tk, tv in exp_tags.items():
                            if str(obj["userStrings"].get(tk) or "") != str(tv):
                                mismatch = True
                                break
                    if not mismatch and oid in exp_by_id:
                        for tk, tv in (exp_by_id[oid] or {}).items():
                            if str(obj["userStrings"].get(tk) or "") != str(tv):
                                mismatch = True
                                break
                    if mismatch:
                        failed.append(oid)
                        reasons[oid] = "ownership_mismatch"
                    else:
                        self.objects.pop(oid, None)
                        deleted += 1
                if self.delete_mode == "timeout_after_delete":
                    self.delete_mode = None
                    return {"success": False, "data": {"code": "rook_native_request_timeout", "error": "lost ack after delete"}}
                return {"success": True, "data": {"deletedCount": deleted, "failedIds": failed, "failureReasons": reasons}}
            raise AssertionError(endpoint)

    harness = _Harness()
    base_args = {
        "project_id": "p_rec",
        "model_id": "m_rec",
        "version_id": "v_rec",
        "slice_id": "srec",
        "detail": "full",
        "filters": [{"field": "layerPath", "op": "eq", "value": "Walls"}],
        "offline_only": True,
    }

    # M9a: Post-mutate /create timeout on 2nd object -> indeterminate_mutation; retry rolls back orphan o-1/o-2 and commits o-3/o-4
    harness.create_timeout_on_second = True
    r_ind_c = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_ind_c["success"] is False and r_ind_c["data"]["errorCode"] == "indeterminate_mutation"
    assert set(harness.objects.keys()) == {"o-1", "o-2"}

    r_ok1 = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_ok1["success"] is True
    assert r_ok1["data"]["recoveredPriorJournal"]["action"] == "rolled_back_staging_new"
    assert set(r_ok1["data"]["createdIds"]) == {"o-3", "o-4"}
    assert set(harness.objects.keys()) == {"o-3", "o-4"}

    # H6 / R2 H1 / R3 H1: Malformed or contradictory /delete responses -> indeterminate_mutation & cutover_started preserved
    jkey = slice_journal_key(storage, project_id="p_rec", model_id="m_rec", local_doc_id=_local_doc_id("hg-r1", 55, ""), slice_id="srec")
    jpath = _journal_path(storage, jkey)
    for bad_del in ("null_data", "zero_count", "overcount", "foreign_failed_id", "false_envelope_claimed_delete", "contradictory_reason_key"):
        harness.delete_mode = bad_del
        r_bad_del = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
        assert r_bad_del["success"] is False and r_bad_del["data"]["errorCode"] == "indeterminate_mutation"
        jdata_mid = read_json_file(jpath, storage.speckle_root)
        assert jdata_mid is not None and jdata_mid["phase"] == "cutover_started"
        # Retry against healthy native all-success response omitting failure fields; verify foreign-999 never targeted
        harness.delete_mode = "omitted_failure_fields"
        r_rec_del = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
        assert r_rec_del["success"] is True
        assert all("foreign-999" not in batch for batch in harness.delete_requested_ids)
        jdata_done = read_json_file(jpath, storage.speckle_root)
        assert jdata_done is not None and jdata_done["phase"] == "committed"
    harness.delete_mode = None

    # M9b / L3: Post-delete timeout AFTER old objects deleted -> check exact surviving IDs/gen tags against journal & final committed state after retry
    harness.delete_mode = "timeout_after_delete"
    r_to_del = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_to_del["success"] is False and r_to_del["data"]["errorCode"] == "indeterminate_mutation"
    j_cut = read_json_file(jpath, storage.speckle_root)
    assert j_cut is not None and j_cut["phase"] == "cutover_started"
    expected_new_ids = {str(e["id"]) for e in j_cut["expectedNewObjects"]}
    assert set(harness.objects.keys()) == expected_new_ids
    assert all(
        harness.objects[oid]["userStrings"][TAG_GENERATION_ID] == j_cut["newGenerationId"]
        for oid in expected_new_ids
    )

    r_after_del_to = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_after_del_to["success"] is True
    assert r_after_del_to["data"]["recoveredPriorJournal"]["action"] == "completed_cutover_started"
    assert harness.layers[r_after_del_to["data"]["ownedLayerId"]]["locked"] is True
    jdata_final = read_json_file(jpath, storage.speckle_root)
    assert jdata_final is not None and jdata_final["phase"] == "committed"
    final_expected_ids = {str(e["id"]) for e in jdata_final["expectedNewObjects"]}
    assert final_expected_ids == set(harness.objects.keys()) == set(r_after_del_to["data"]["createdIds"])
    assert jdata_final["newGenerationId"] == r_after_del_to["data"]["newGenerationId"]
    assert all(
        harness.objects[oid]["userStrings"][TAG_GENERATION_ID] == jdata_final["newGenerationId"]
        for oid in final_expected_ids
    )

    # H1 / R2 H2: Populated slice protected against missing columns AND ambiguous rel_types/duplicate container IDs
    surviving_ids = set(harness.objects.keys())
    del_calls_before = harness.delete_calls
    backup_nodes = bdir / "nodes_src.parquet"
    backup_nodes.write_bytes((bdir / "nodes.parquet").read_bytes())
    backup_rtypes = bdir / "rel_types_src.parquet"
    backup_rtypes.write_bytes((bdir / "rel_types.parquet").read_bytes())

    def _rewrite_shard(tbl: str, src_path: Path, sql: str) -> None:
        out_p = bdir / f"{tbl}.parquet"
        c_rw = duckdb.connect(":memory:")
        try:
            c_rw.execute(sql, [src_path.as_posix()])
            c_rw.execute(f"COPY t TO '{out_p.as_posix()}' (FORMAT PARQUET)")
        finally:
            c_rw.close()
        raw_new = out_p.read_bytes()
        m_doc = json.loads((bdir / "manifest.json").read_text(encoding="utf-8"))
        for sh in m_doc["shards"]:
            if sh["table"] == tbl:
                sh["bytes"] = len(raw_new)
                sh["sha256"] = hashlib.sha256(raw_new).hexdigest()
        (bdir / "manifest.json").write_text(json.dumps(m_doc), encoding="utf-8")

    # Missing def_ref, missing kind, and duplicate conflicting container node id=1
    for bad_nodes_sql in (
        "CREATE TABLE t AS SELECT id, kind, name FROM read_parquet(?)",
        "CREATE TABLE t AS SELECT id, name, def_ref FROM read_parquet(?)",
        "CREATE TABLE t AS SELECT * FROM read_parquet(?) UNION ALL SELECT 1::BIGINT AS id, 7::BIGINT AS kind, 'Other'::VARCHAR AS name, NULL::BIGINT AS def_ref, NULL::VARCHAR AS transform, 'm'::VARCHAR AS units, 'Layer'::VARCHAR AS subtype, NULL::DOUBLE AS elevation",
    ):
        _rewrite_shard("nodes", backup_nodes, bad_nodes_sql)
        r_h1 = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
        assert r_h1["success"] is False
        assert r_h1["data"]["errorCode"] == "invalid_container_hierarchy"
        assert harness.delete_calls == del_calls_before
        assert set(harness.objects.keys()) == surviving_ids

    # Restore valid nodes.parquet, then test ambiguous duplicate IN_COLLECTION relation IDs
    _rewrite_shard("nodes", backup_nodes, "CREATE TABLE t AS SELECT * FROM read_parquet(?)")
    _rewrite_shard(
        "rel_types",
        backup_rtypes,
        "CREATE TABLE t AS SELECT * FROM read_parquet(?) UNION ALL SELECT 99::BIGINT AS rel, 'IN_COLLECTION'::VARCHAR AS name, 'OBJECTS'::VARCHAR AS src_ns, 'NODES'::VARCHAR AS dst_ns",
    )
    r_ambig_rel = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_ambig_rel["success"] is False
    assert r_ambig_rel["data"]["errorCode"] == "invalid_container_hierarchy"
    assert harness.delete_calls == del_calls_before
    assert set(harness.objects.keys()) == surviving_ids

    # Restore valid rel_types.parquet, then test R3 H2 dangling IN_COLLECTION.src against populated slice
    _rewrite_shard("rel_types", backup_rtypes, "CREATE TABLE t AS SELECT * FROM read_parquet(?)")
    backup_rels = bdir / "relations_src.parquet"
    backup_rels.write_bytes((bdir / "relations.parquet").read_bytes())
    _rewrite_shard(
        "relations",
        backup_rels,
        "CREATE TABLE t AS SELECT rel, CASE WHEN rel = 10 THEN 9999::BIGINT ELSE src END AS src, dst, ord FROM read_parquet(?)",
    )
    r_dang_src = await handle_speckle_pull_context(base_args, env={"ROOK_MCP_TOOL_PROFILE": "full"}, userdata_dir=tmp_path / "appdata" / "Speckle", data_root=tmp_path / "data", call_rhino_fn=harness)
    assert r_dang_src["success"] is False
    assert r_dang_src["data"]["errorCode"] == "invalid_container_hierarchy"
    assert harness.delete_calls == del_calls_before
    assert set(harness.objects.keys()) == surviving_ids


def _polyline_blob(
    points: list[tuple[float, float, float]] | None = None,
    *,
    unit_code: int = 3,
) -> bytes:
    pts = points or [(0.0, 0.0, 0.0), (2.0, 0.0, 0.0), (2.0, 1.0, 0.0)]
    body = bytearray(struct.pack("<II", len(pts), 0))
    for x, y, z in pts:
        body += struct.pack("<3d", x, y, z)
    return _pack_sgeo(PrimitiveType.POLYLINE, body, unit_code=unit_code)


def test_display_instance_def_ref_defines_geometry_resolution(tmp_path: Path) -> None:
    """IFC parquet_v4 DISPLAY_INSTANCE -> nodes.def_ref -> DEFINES -> geometries resolution."""
    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    # 1. Single-instance mesh + multi-instance mixed mesh/polyline via def_ref -> DEFINES
    b_ifc = tmp_path / "b_ifc"
    m_ifc = _build_bundle(
        b_ifc,
        obj_rows=[(0, "ifc-col-1"), (1, "ifc-win-multi")],
        eav_rows=[
            (0, 0, "m", None, None, None),
            (0, 1, "IfcColumn", None, None, None),
            (1, 0, "m", None, None, None),
            (1, 1, "IfcWindow", None, None, None),
        ],
        path_rows=[(0, "units"), (1, "ifcType")],
        nodes_rows=[
            # Definition nodes (kind=1)
            (10, 1, "DefMesh", None, None, None, "Definition", None),
            (11, 1, "DefLine", None, None, None, "Definition", None),
            # Instance nodes (kind=2)
            (20, 2, "ColInst", 10, "1,0,0,5, 0,1,0,2, 0,0,1,1, 0,0,0,1", "m", "Instance", None),
            (21, 2, "WinMeshInst", 10, "1,0,0,10, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
            (22, 2, "WinLineInst", 11, "1,0,0,0, 0,1,0,3, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
        ],
        relations_rows=[
            (4, 10, 0, 0),  # DEFINES def 10 -> geom 0 (mesh)
            (4, 11, 1, 0),  # DEFINES def 11 -> geom 1 (polyline)
            (3, 0, 20, 0),  # DISPLAY_INSTANCE obj 0 -> node 20
            (3, 1, 21, 0),  # DISPLAY_INSTANCE obj 1 -> node 21
            (3, 1, 22, 1),  # DISPLAY_INSTANCE obj 1 -> node 22
        ],
        rel_types_rows=[
            (1, "DISPLAY"),
            (2, "SOLID"),
            (3, "DISPLAY_INSTANCE"),
            (4, "DEFINES"),
            (10, "IN_COLLECTION"),
        ],
        geometries_rows=[
            (0, "mesh", _mesh_blob([(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)], unit_code=3)),
            (1, "polyline", _polyline_blob([(0.0, 0.0, 0.0), (2.0, 0.0, 0.0)], unit_code=3)),
        ],
    )

    q_res = query_parquet_bundle(m_ifc, bundle_dir=b_ifc, dataset="objects")
    enriched_full, trusted_full = enrich_parquet_pull_rows(
        m_ifc,
        bundle_dir=b_ifc,
        rows=q_res["rows"],
        detail="full",
        return_trusted_full=True,
    )
    assert [r["applicationId"] for r in enriched_full] == ["ifc-col-1", "ifc-win-multi#inst0", "ifc-win-multi#inst1"]
    assert trusted_full[0].kind == "mesh"
    assert trusted_full[1].kind == "mesh"
    assert trusted_full[2].kind == "lightweight"
    assert trusted_full[2].lightweight is not None and trusted_full[2].lightweight["kind"] == "polyline"

    specs_full = build_reference_create_specs(
        enriched_full,
        storage=storage,
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-1",
        slice_id="s-ifc",
        generation_id="gen-1",
        layer_id="layer-1",
        doc_units="millimeters",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries=trusted_full,
    )
    assert [s["type"] for s in specs_full] == ["MESH", "MESH", "POLYLINE"]
    assert specs_full[0]["vertices"][0] == pytest.approx([5000.0, 2000.0, 1000.0])
    assert specs_full[1]["vertices"][0] == pytest.approx([10000.0, 0.0, 0.0])
    assert specs_full[2]["points"][0] == pytest.approx([0.0, 3000.0, 0.0])
    assert specs_full[2]["points"][1] == pytest.approx([2000.0, 3000.0, 0.0])

    # Lightweight mode attaches bbox/polyline bounds via def_ref -> DEFINES and preserves independent transforms
    enriched_lw = enrich_parquet_pull_rows(
        m_ifc,
        bundle_dir=b_ifc,
        rows=q_res["rows"],
        detail="lightweight",
    )
    assert enriched_lw[0]["minX"] == pytest.approx(0.0)
    assert enriched_lw[0]["maxX"] == pytest.approx(1.0)
    assert enriched_lw[1]["minX"] == pytest.approx(0.0)
    assert enriched_lw[1]["maxX"] == pytest.approx(1.0)
    assert enriched_lw[2]["curvePoints"] == [[0.0, 0.0, 0.0], [2.0, 0.0, 0.0]]
    assert enriched_lw[2]["curvePoints"] is not enriched_lw[0].get("curvePoints")
    specs_lw = build_reference_create_specs(
        enriched_lw,
        storage=storage,
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-1",
        slice_id="s-ifc-lw",
        generation_id="gen-1",
        layer_id="layer-1",
        doc_units="millimeters",
        detail="lightweight",
        reader_format="parquet_v4",
    )
    assert len(specs_lw) == 3
    assert specs_lw[0]["points"][0] != specs_lw[1]["points"][0]
    assert specs_lw[0]["points"][0] == pytest.approx([5000.0, 2000.0, 1000.0])
    assert specs_lw[1]["points"][0] == pytest.approx([10000.0, 0.0, 0.0])
    assert specs_lw[2]["points"] == [[0.0, 3000.0, 0.0], [2000.0, 3000.0, 0.0]]

    # 2. Dangling DEFINES geometry row -> incomplete_bundle
    b_dangling = tmp_path / "b_ifc_dangling"
    m_dangling = _build_bundle(
        b_dangling,
        obj_rows=[(0, "ifc-dangling")],
        eav_rows=[(0, 0, "m", None, None, None)],
        path_rows=[(0, "units")],
        nodes_rows=[
            (10, 1, "DefMissing", None, None, None, "Definition", None),
            (20, 2, "InstMissing", 10, "1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
        ],
        relations_rows=[(4, 10, 999, 0), (3, 0, 20, 0)],
        rel_types_rows=[(3, "DISPLAY_INSTANCE"), (4, "DEFINES"), (10, "IN_COLLECTION")],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
    )
    with pytest.raises(Exception) as exc_dang:
        enrich_parquet_pull_rows(
            m_dangling,
            bundle_dir=b_dangling,
            rows=[{"bundleRowId": 0, "applicationId": "ifc-dangling", "units": "m"}],
            detail="full",
            return_trusted_full=True,
        )
    assert getattr(exc_dang.value, "code", None) == "incomplete_bundle"


def test_def_ref_precedence_budgets_multi_defines_and_legacy_nodes(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    """Covers CENTERLINE precedence over def_ref, multi-DEFINES merge/errors, preflight budget, and legacy nodes."""
    from rook.speckle import query as speckle_query

    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    # 1. Object with BOTH direct CENTERLINE and DISPLAY_INSTANCE -> def_ref -> DEFINES (3D mesh must win)
    # Plus an object with CENTERLINE + dangling/empty def_ref -> must fail closed rather than transform CENTERLINE.
    b_mixed = tmp_path / "b_mixed"
    m_mixed = _build_bundle(
        b_mixed,
        obj_rows=[(0, "beam-with-cl"), (1, "beam-cl-missing-def")],
        eav_rows=[
            (0, 0, "m", None, None, None),
            (1, 0, "m", None, None, None),
        ],
        path_rows=[(0, "units")],
        nodes_rows=[
            (10, 1, "DefBeam", None, None, None, "Definition", None),
            (11, 1, "DefEmpty", None, None, None, "Definition", None),
            (20, 2, "BeamInst", 10, "1,0,0,5, 0,1,0,2, 0,0,1,1, 0,0,0,1", "m", "Instance", None),
            (21, 2, "MissingDefInst", 11, "1,0,0,7, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
        ],
        relations_rows=[
            (5, 0, 0, 0),   # CENTERLINE obj 0 -> geom 0 (world-space axis polyline)
            (4, 10, 1, 0),  # DEFINES def 10 -> geom 1 (mesh)
            (3, 0, 20, 0),  # DISPLAY_INSTANCE obj 0 -> node 20 (def_ref=10)
            (5, 1, 0, 0),   # CENTERLINE obj 1 -> geom 0
            (3, 1, 21, 0),  # DISPLAY_INSTANCE obj 1 -> node 21 (def_ref=11 with zero DEFINES)
        ],
        rel_types_rows=[
            (1, "DISPLAY"),
            (2, "SOLID"),
            (3, "DISPLAY_INSTANCE"),
            (4, "DEFINES"),
            (5, "CENTERLINE"),
            (10, "IN_COLLECTION"),
        ],
        geometries_rows=[
            (0, "polyline", _polyline_blob([(10.0, 0.0, 0.0), (20.0, 0.0, 0.0)], unit_code=3)),
            (1, "mesh", _mesh_blob([(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)], unit_code=3)),
        ],
    )
    enr_full_0, tr_full_0 = enrich_parquet_pull_rows(
        m_mixed,
        bundle_dir=b_mixed,
        rows=[{"bundleRowId": 0, "applicationId": "beam-with-cl", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert tr_full_0[0].kind == "mesh"
    specs_cl_win = build_reference_create_specs(
        enr_full_0,
        storage=storage,
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-1",
        slice_id="s-cl",
        generation_id="gen-1",
        layer_id="layer-1",
        doc_units="millimeters",
        detail="full",
        reader_format="parquet_v4",
        trusted_full_geometries=tr_full_0,
    )
    assert specs_cl_win[0]["type"] == "MESH"
    assert specs_cl_win[0]["vertices"][0] == pytest.approx([5000.0, 2000.0, 1000.0])

    enr_lw_0 = enrich_parquet_pull_rows(
        m_mixed,
        bundle_dir=b_mixed,
        rows=[{"bundleRowId": 0, "applicationId": "beam-with-cl", "units": "m"}],
        detail="lightweight",
    )
    assert "curvePoints" not in enr_lw_0[0]
    assert enr_lw_0[0]["minX"] == pytest.approx(0.0)
    assert enr_lw_0[0]["maxX"] == pytest.approx(1.0)

    # Non-null def_ref with zero DEFINES must fail closed instead of silently transforming CENTERLINE
    enr_full_1, tr_full_1 = enrich_parquet_pull_rows(
        m_mixed,
        bundle_dir=b_mixed,
        rows=[{"bundleRowId": 1, "applicationId": "beam-cl-missing-def", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert 0 not in tr_full_1
    with pytest.raises(Exception) as exc_fail_cl:
        build_reference_create_specs(
            enr_full_1,
            storage=storage,
            project_id="proj-1",
            model_id="mod-1",
            version_id="ver-1",
            slice_id="s-cl-fail",
            generation_id="gen-1",
            layer_id="layer-1",
            doc_units="millimeters",
            detail="full",
            reader_format="parquet_v4",
            trusted_full_geometries=tr_full_1,
        )
    assert getattr(exc_fail_cl.value, "code", None) == "unsupported_slice_geometry"

    # 2. Multi-DEFINES mesh merge + mixed/invalid DEFINES error payloads
    b_multi_def = tmp_path / "b_multi_def"
    m_multi_def = _build_bundle(
        b_multi_def,
        obj_rows=[(0, "merged-def"), (1, "bad-mix-def"), (2, "invalid-sgeo-def")],
        eav_rows=[
            (0, 0, "m", None, None, None),
            (1, 0, "m", None, None, None),
            (2, 0, "m", None, None, None),
        ],
        path_rows=[(0, "units")],
        nodes_rows=[
            (10, 1, "DefTwoMeshes", None, None, None, "Definition", None),
            (11, 1, "DefMix", None, None, None, "Definition", None),
            (12, 1, "DefBadBytes", None, None, None, "Definition", None),
            (20, 2, "InstMerged", 10, "1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
            (21, 2, "InstMix", 11, "1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
            (22, 2, "InstBad", 12, "1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None),
        ],
        relations_rows=[
            (4, 10, 0, 0),
            (4, 10, 1, 1),
            (4, 11, 0, 0),
            (4, 11, 2, 1),
            (4, 12, 3, 0),
            (3, 0, 20, 0),
            (3, 1, 21, 0),
            (3, 2, 22, 0),
        ],
        rel_types_rows=[(3, "DISPLAY_INSTANCE"), (4, "DEFINES"), (10, "IN_COLLECTION")],
        geometries_rows=[
            (0, "mesh", _mesh_blob([(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)], unit_code=3)),
            (1, "mesh", _mesh_blob([(2.0, 0.0, 0.0), (3.0, 0.0, 0.0), (2.0, 1.0, 0.0)], unit_code=3)),
            (2, "polyline", _polyline_blob([(0.0, 0.0, 0.0), (1.0, 0.0, 0.0)], unit_code=3)),
            (3, "mesh", b"NOT_VALID_SGEO"),
        ],
    )
    enr_merged, tr_merged = enrich_parquet_pull_rows(
        m_multi_def,
        bundle_dir=b_multi_def,
        rows=[{"bundleRowId": 0, "applicationId": "merged-def", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert tr_merged[0].kind == "mesh" and tr_merged[0].mesh is not None
    assert len(tr_merged[0].mesh["vertices"]) == 6
    assert len(tr_merged[0].mesh["faces"]) == 2

    with pytest.raises(Exception) as exc_mix:
        enrich_parquet_pull_rows(
            m_multi_def,
            bundle_dir=b_multi_def,
            rows=[{"bundleRowId": 1, "applicationId": "bad-mix-def", "units": "m"}],
            detail="full",
            return_trusted_full=True,
        )
    assert getattr(exc_mix.value, "code", None) == "unsupported_multi_display_object"
    assert "multi-DEFINES" in str(exc_mix.value)

    with pytest.raises(Exception) as exc_bad_sgeo:
        enrich_parquet_pull_rows(
            m_multi_def,
            bundle_dir=b_multi_def,
            rows=[{"bundleRowId": 2, "applicationId": "invalid-sgeo-def", "units": "m"}],
            detail="full",
            return_trusted_full=True,
        )
    assert getattr(exc_bad_sgeo.value, "code", None) == "unsupported_slice_geometry"
    assert "DEFINES" in str(exc_bad_sgeo.value)

    # 3. DEFINES preflight byte-budget check multiplies by instance count before decoding/fetching
    b_budget = tmp_path / "b_budget"
    m_budget = _build_bundle(
        b_budget,
        obj_rows=[(i, f"inst-{i}") for i in range(4)],
        eav_rows=[(i, 0, "m", None, None, None) for i in range(4)],
        path_rows=[(0, "units")],
        nodes_rows=[
            (10, 1, "DefBig", None, None, None, "Definition", None),
            *[(20 + i, 2, f"I-{i}", 10, "1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None) for i in range(4)],
        ],
        relations_rows=[(4, 10, 0, 0), *[(3, i, 20 + i, 0) for i in range(4)]],
        rel_types_rows=[(3, "DISPLAY_INSTANCE"), (4, "DEFINES"), (10, "IN_COLLECTION")],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
    )
    decode_calls = 0
    orig_decode = speckle_query.decode_sgeo_to_full

    def _spy_decode(*args: Any, **kwargs: Any) -> Any:
        nonlocal decode_calls
        decode_calls += 1
        return orig_decode(*args, **kwargs)

    monkeypatch.setattr(speckle_query, "decode_sgeo_to_full", _spy_decode)
    monkeypatch.setattr(speckle_query, "MAX_FULL_PULL_BYTES", 4_000)
    with pytest.raises(Exception) as exc_budget:
        enrich_parquet_pull_rows(
            m_budget,
            bundle_dir=b_budget,
            rows=[{"bundleRowId": i, "applicationId": f"inst-{i}", "units": "m"} for i in range(4)],
            detail="full",
            return_trusted_full=True,
        )
    assert getattr(exc_budget.value, "code", None) == "payload_limit_exceeded"
    assert decode_calls == 0

    # 4. Legacy nodes.parquet without def_ref column continues to resolve direct DISPLAY geometry
    b_legacy_nodes = tmp_path / "b_legacy_nodes"
    m_legacy_nodes = _build_bundle(
        b_legacy_nodes,
        obj_rows=[(0, "legacy-obj")],
        eav_rows=[(0, 0, "m", None, None, None)],
        path_rows=[(0, "units")],
        nodes_rows=[],
        relations_rows=[(1, 0, 0, 0), (3, 0, 50, 0)],
        rel_types_rows=[(1, "DISPLAY"), (3, "DISPLAY_INSTANCE"), (10, "IN_COLLECTION")],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
    )
    nodes_path = b_legacy_nodes / "nodes.parquet"
    conn_l = duckdb.connect(":memory:")
    try:
        conn_l.execute(
            "CREATE TABLE t (id BIGINT, kind BIGINT, name VARCHAR, transform VARCHAR, units VARCHAR, subtype VARCHAR, elevation DOUBLE)"
        )
        conn_l.execute(
            "INSERT INTO t VALUES (50, 2, 'LegacyInst', '1,0,0,2, 0,1,0,0, 0,0,1,0, 0,0,0,1', 'm', 'Instance', NULL)"
        )
        conn_l.execute(f"COPY t TO '{nodes_path.as_posix()}' (FORMAT PARQUET)")
    finally:
        conn_l.close()
    raw_nodes = nodes_path.read_bytes()
    for sh in m_legacy_nodes["shards"]:
        if sh["table"] == "nodes":
            sh["bytes"] = len(raw_nodes)
            sh["sha256"] = hashlib.sha256(raw_nodes).hexdigest()

    enr_leg, tr_leg = enrich_parquet_pull_rows(
        m_legacy_nodes,
        bundle_dir=b_legacy_nodes,
        rows=[{"bundleRowId": 0, "applicationId": "legacy-obj", "units": "m"}],
        detail="full",
        return_trusted_full=True,
    )
    assert tr_leg[0].kind == "mesh"
    assert enr_leg[0]["name"] == "LegacyInst"
    enr_leg_lw = enrich_parquet_pull_rows(
        m_legacy_nodes,
        bundle_dir=b_legacy_nodes,
        rows=[{"bundleRowId": 0, "applicationId": "legacy-obj", "units": "m"}],
        detail="lightweight",
    )
    assert enr_leg_lw[0]["maxX"] == pytest.approx(1.0)


@pytest.mark.asyncio
async def test_pull_context_allows_large_eav_property_bags_while_query_caps_at_256k(tmp_path: Path) -> None:
    """Internal pull uses 16 MiB query budget so rich IFC EAV bags don't trip incomplete_slice_manifest."""
    _seed_account(tmp_path / "appdata")
    storage = PrincipalStorage.for_principal(
        data_root=tmp_path / "data",
        canonical_origin="https://app.speckle.systems",
        user_id="uid-1",
    )

    n_objs = 10
    big_val = "PSET_" + ("X" * 36_000)  # 10 * ~36 KiB = ~360 KiB > 262 KiB DEFAULT_MAX_RESPONSE_BYTES
    obj_rows = [(i, f"ifc-elem-{i}") for i in range(n_objs + 1)]
    eav_rows: list[tuple[int, int, str | None, float | None, bool | None, str | None]] = []
    for i in range(n_objs):
        eav_rows.append((i, 0, "m", None, None, None))
        eav_rows.append((i, 1, big_val, None, None, None))
        eav_rows.append((i, 2, "IfcColumn", None, None, None))
    # Extra wall row that must be excluded by non-projected EAV filter (ifcType == 'IfcColumn')
    eav_rows.append((n_objs, 0, "m", None, None, None))
    eav_rows.append((n_objs, 2, "IfcWall", None, None, None))
    nodes_rows: list[tuple[int, int, str | None, int | None, Any, str | None, str | None, float | None]] = [
        (100, 1, "DefColMesh", None, None, None, "Definition", None),
    ]
    relations_rows: list[tuple[int, int, int, int]] = [(4, 100, 0, 0)]
    for i in range(n_objs + 1):
        inst_id = 200 + i
        nodes_rows.append(
            (inst_id, 2, f"Col-{i}", 100, f"1,0,0,{float(i)}, 0,1,0,0, 0,0,1,0, 0,0,0,1", "m", "Instance", None)
        )
        relations_rows.append((3, i, inst_id, 0))

    _build_bundle(
        storage.bundle_cache_dir("proj-1", "mod-1", "ver-big-eav"),
        obj_rows=obj_rows,
        eav_rows=eav_rows,
        path_rows=[(0, "units"), (1, "pset_long_payload"), (2, "ifcType")],
        nodes_rows=nodes_rows,
        relations_rows=relations_rows,
        rel_types_rows=[(3, "DISPLAY_INSTANCE"), (4, "DEFINES"), (10, "IN_COLLECTION")],
        geometries_rows=[(0, "mesh", _mesh_blob(unit_code=3))],
        principal_key=storage.principal_key,
        project_id="proj-1",
        model_id="mod-1",
        version_id="ver-big-eav",
    )

    # handle_speckle_query must STILL cap at 256 KiB and report truncated=True
    q_res = await handle_speckle_query(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-big-eav",
            "offline_only": True,
            "limit": 100,
        },
        env={},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
    )
    assert q_res["success"] is True, q_res
    assert q_res["data"]["truncated"] is True
    assert q_res["data"]["truncatedReason"] == "byte_limit"
    assert q_res["data"]["count"] < n_objs

    class _MockRhinoBigEav:
        def __init__(self) -> None:
            self.layers: dict[str, dict[str, Any]] = {}
            self.objects: dict[str, dict[str, Any]] = {}
            self._next = 1
            self._lid = 1

        async def __call__(
            self, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any
        ) -> dict[str, Any]:
            req = dict(data or {})
            if endpoint == "/document":
                return {
                    "success": True,
                    "data": {
                        "hostGenerationId": "gen-big",
                        "documentSerialNumber": 42,
                        "name": "big.3dm",
                        "path": "",
                        "units": "Millimeters",
                    },
                }
            if endpoint == "/layers" and method == "GET":
                return {"success": True, "data": {"layers": list(self.layers.values())}}
            if endpoint == "/layers" and method == "POST":
                lid = f"l-{self._lid}"
                self._lid += 1
                self.layers[lid] = {
                    "id": lid,
                    "name": req["name"],
                    "fullPath": f"{req.get('parent')}::{req['name']}" if req.get("parent") else req["name"],
                    "locked": False,
                }
                return {"success": True, "data": self.layers[lid]}
            if endpoint == "/layers/lock":
                self.layers[req["layerId"]]["locked"] = bool(req["locked"])
                return {"success": True, "data": {"id": req["layerId"]}}
            if endpoint == "/objects":
                lid = req.get("layerId")
                matched = [o for o in self.objects.values() if o["layerId"] == lid]
                return {"success": True, "data": {"totalCount": len(matched), "objects": matched}}
            if endpoint == "/create":
                oid = f"obj-{self._next}"
                self._next += 1
                self.objects[oid] = {
                    "id": oid,
                    "layerId": req["layerId"],
                    "type": req["type"],
                    "userStrings": dict(req["userStrings"]),
                }
                return {"success": True, "data": self.objects[oid]}
            raise AssertionError(f"Unexpected call {method} {endpoint}")

    mock_rhino = _MockRhinoBigEav()
    pull_res = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-big-eav",
            "slice_id": "s_big",
            "detail": "full",
            "filters": [{"field": "ifcType", "op": "eq", "value": "IfcColumn"}],
            "offline_only": True,
            "limit": 100,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=mock_rhino,
    )
    assert pull_res["success"] is True, pull_res
    assert pull_res["data"]["createdCount"] == n_objs
    assert len(pull_res["data"]["createdIds"]) == n_objs
    assert len(json.dumps(pull_res).encode("utf-8")) < 64_000
    assert all(mock_rhino.objects[cid]["type"] == "MESH" for cid in pull_res["data"]["createdIds"])

    # Lightweight mode must also succeed under the 16 MiB internal query budget
    pull_lw_res = await handle_speckle_pull_context(
        {
            "project_id": "proj-1",
            "model_id": "mod-1",
            "version_id": "ver-big-eav",
            "slice_id": "s_big_lw",
            "detail": "lightweight",
            "filters": [{"field": "ifcType", "op": "eq", "value": "IfcColumn"}],
            "offline_only": True,
            "limit": 100,
        },
        env={"ROOK_MCP_TOOL_PROFILE": "full"},
        userdata_dir=tmp_path / "appdata" / "Speckle",
        data_root=tmp_path / "data",
        call_rhino_fn=mock_rhino,
    )
    assert pull_lw_res["success"] is True, pull_lw_res
    assert pull_lw_res["data"]["createdCount"] == n_objs
    assert len(json.dumps(pull_lw_res).encode("utf-8")) < 64_000


def test_query_eav_byte_estimator_syncs_and_avoids_per_property_thrashing(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    """Overestimated numeric/boolean EAV byte estimates must sync back to exact rendered bytes without per-property thrashing."""
    from rook.speckle import query as speckle_query

    n_props = 400
    b_wide = tmp_path / "b_wide_bools"
    m_wide = _build_bundle(
        b_wide,
        obj_rows=[(0, "wide-bool-obj")],
        eav_rows=[(0, i, None, None, True, None) for i in range(n_props)],
        path_rows=[(i, f"b{i:03d}") for i in range(n_props)],
        nodes_rows=[],
        relations_rows=[],
    )

    # First measure exact rendered bytes for this 400-property object
    full_res = query_parquet_bundle(m_wide, bundle_dir=b_wide, dataset="objects", max_response_bytes=500_000)
    assert full_res["count"] == 1
    exact_row_bytes = speckle_query._rendered_mcp_row_bytes(full_res["rows"][0])
    # Set budget slightly above actual rendered size (e.g. +1024 B) so cur_prop_bytes_est (n_props * ~32 B)
    # exceeds max_response_bytes partway through while exact_row_bytes still fits cleanly.
    tight_budget = exact_row_bytes + 1024

    render_calls = 0
    orig_rendered = speckle_query._rendered_mcp_row_bytes

    def _spy_rendered(row: Any) -> int:
        nonlocal render_calls
        render_calls += 1
        return orig_rendered(row)

    monkeypatch.setattr(speckle_query, "_rendered_mcp_row_bytes", _spy_rendered)
    tight_res = query_parquet_bundle(m_wide, bundle_dir=b_wide, dataset="objects", max_response_bytes=tight_budget)
    assert tight_res["truncated"] is False
    assert tight_res["count"] == 1
    assert len(tight_res["rows"][0]) == len(full_res["rows"][0])
    assert all(f"b{i:03d}" in tight_res["rows"][0] for i in range(n_props))
    # Exponential checks + synced estimator + 1 final _emit_object check must stay O(log P), never per-property (400x)
    assert render_calls <= 15

