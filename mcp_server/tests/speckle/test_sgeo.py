"""Unit tests for SGEO v1 binary decoding, geometry shard upgrades, and Parquet enrichment."""

from __future__ import annotations

import hashlib
import json
import math
import sqlite3
import struct
import zlib
from pathlib import Path
from typing import Any

import duckdb
import httpx
import pytest

from rook.speckle.client import SpeckleClient
from rook.speckle.impl import handle_speckle_pull_context, handle_speckle_session_inspect
from rook.speckle.principals import PrincipalStorage
from rook.speckle.query import enrich_parquet_pull_rows
from rook.speckle.reader import classify_bundle_file, ensure_bundle_cached
from rook.speckle.sgeo import (
    HEADER_SIZE,
    MAGIC,
    MAX_SGEO_DEPTH,
    MAX_SGEO_VERTICES,
    Flags,
    PrimitiveType,
    SgeoDecodeError,
    decode_sgeo_header,
    decode_sgeo_to_lightweight,
    is_sgeo_blob,
    merge_lightweight_geometries,
)


def _pack_sgeo(
    prim: PrimitiveType,
    body: bytes | bytearray,
    *,
    flags: int = 0,
    unit_code: int = 3,
) -> bytes:
    crc = zlib.crc32(body) & 0xFFFFFFFF
    header = struct.pack("<4sBBHHHI", MAGIC, 1, int(prim), int(flags), int(unit_code), 0, crc)
    assert len(header) == HEADER_SIZE
    return header + bytes(body)


def _pad8(buf: bytearray) -> None:
    while len(buf) % 8 != 0:
        buf.append(0)


def _pack_plane(
    origin: tuple[float, float, float] = (0.0, 0.0, 0.0),
    normal: tuple[float, float, float] = (0.0, 0.0, 1.0),
    xdir: tuple[float, float, float] = (1.0, 0.0, 0.0),
    ydir: tuple[float, float, float] = (0.0, 1.0, 0.0),
) -> bytes:
    return struct.pack("<12d", *origin, *normal, *xdir, *ydir)


def _parquet_bytes(sql: str, tmp_dir: Path) -> bytes:
    out = tmp_dir / "tmp_out.parquet"
    conn = duckdb.connect(":memory:")
    try:
        conn.execute(sql)
        conn.execute(f"COPY t TO '{out.as_posix()}' (FORMAT PARQUET)")
    finally:
        conn.close()
    return out.read_bytes()


def test_sgeo_primitives_decode_to_lightweight() -> None:
    # LINE
    line_blob = _pack_sgeo(
        PrimitiveType.LINE,
        struct.pack("<8d", 0.0, 1.0, 1.0, 2.0, 3.0, 4.0, 5.0, 6.0),
        unit_code=3,
    )
    line = decode_sgeo_to_lightweight(line_blob)
    assert line == {"kind": "line", "start": [1.0, 2.0, 3.0], "end": [4.0, 5.0, 6.0], "units": "m"}

    # POLYLINE open and CLOSED
    pl_body = struct.pack("<II6d", 2, 0, 0.0, 0.0, 0.0, 5.0, 0.0, 0.0)
    assert decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.POLYLINE, pl_body, unit_code=1)) == {
        "kind": "polyline",
        "curvePoints": [[0.0, 0.0, 0.0], [5.0, 0.0, 0.0]],
        "units": "mm",
    }
    pl_closed_body = struct.pack("<II9d", 3, 0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 2.0, 3.0, 0.0)
    pl_closed = decode_sgeo_to_lightweight(
        _pack_sgeo(PrimitiveType.POLYLINE, pl_closed_body, flags=Flags.CLOSED, unit_code=3)
    )
    assert pl_closed is not None
    assert pl_closed["curvePoints"][-1] == [0.0, 0.0, 0.0]
    assert len(pl_closed["curvePoints"]) == 4

    # CURVE: display polyline preferred + fallback to control points when display is empty
    disp_body = bytearray(struct.pack("<II6d", 2, 0, 0.0, 0.0, 0.0, 3.0, 1.0, 0.0))
    _pad8(disp_body)
    disp_body += struct.pack("<4I2d6d2d", 1, 2, 2, 0, 0.0, 1.0, 9.0, 9.0, 0.0, 8.0, 8.0, 0.0, 0.0, 1.0)
    curve = decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.CURVE, disp_body))
    assert curve == {"kind": "polyline", "curvePoints": [[0.0, 0.0, 0.0], [3.0, 1.0, 0.0]], "units": "m"}

    empty_disp_body = bytearray(struct.pack("<II", 0, 0))
    _pad8(empty_disp_body)
    empty_disp_body += struct.pack("<4I2d6d2d2d", 1, 2, 2, 0, 0.0, 1.0, 1.0, 0.0, 0.0, 4.0, 0.0, 0.0, 1.0, 1.0, 0.0, 1.0)
    curve_fb = decode_sgeo_to_lightweight(
        _pack_sgeo(PrimitiveType.CURVE, empty_disp_body, flags=Flags.RATIONAL)
    )
    assert curve_fb == {"kind": "polyline", "curvePoints": [[1.0, 0.0, 0.0], [4.0, 0.0, 0.0]], "units": "m"}

    # ARC
    arc_body = _pack_plane() + struct.pack("<9d2d", 2.0, 0.0, 0.0, 0.0, 2.0, 0.0, -2.0, 0.0, 0.0, 0.0, math.pi)
    arc = decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.ARC, arc_body))
    assert arc is not None and arc["kind"] == "polyline"
    assert len(arc["curvePoints"]) == 17
    assert arc["curvePoints"][0] == [2.0, 0.0, 0.0]
    assert arc["curvePoints"][-1] == [-2.0, 0.0, 0.0]
    assert pytest.approx(arc["curvePoints"][8][1], abs=1e-6) == 2.0

    # CIRCLE
    circle_body = struct.pack("<3d", 3.0, 0.0, 2.0 * math.pi) + _pack_plane(origin=(1.0, 2.0, 0.0))
    circle = decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.CIRCLE, circle_body))
    assert circle is not None and circle["kind"] == "polyline"
    assert len(circle["curvePoints"]) == 25
    assert pytest.approx(circle["curvePoints"][0], abs=1e-6) == [4.0, 2.0, 0.0]
    assert pytest.approx(circle["curvePoints"][-1], abs=1e-6) == [4.0, 2.0, 0.0]

    # ELLIPSE with trim domain
    ell_body = struct.pack("<4d", 4.0, 2.0, 0.0, 2.0 * math.pi) + _pack_plane() + struct.pack("<2d", 0.0, math.pi)
    ellipse = decode_sgeo_to_lightweight(
        _pack_sgeo(PrimitiveType.ELLIPSE, ell_body, flags=Flags.HAS_TRIM_DOMAIN)
    )
    assert ellipse is not None and len(ellipse["curvePoints"]) == 25
    assert pytest.approx(ellipse["curvePoints"][0], abs=1e-6) == [4.0, 0.0, 0.0]
    assert pytest.approx(ellipse["curvePoints"][12], abs=1e-6) == [0.0, 2.0, 0.0]
    assert pytest.approx(ellipse["curvePoints"][-1], abs=1e-6) == [-4.0, 0.0, 0.0]

    # POLYCURVE stitching deduplicating seam vertex
    l1 = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0))
    l2 = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 2.0, 0.0, 0.0, 2.0, 3.0, 0.0))
    pc_body = bytearray(struct.pack("<II", 2, 0))
    for sub in (l1, l2):
        pc_body += struct.pack("<II", len(sub), 0) + sub
        _pad8(pc_body)
    polycurve = decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.POLYCURVE, pc_body))
    assert polycurve == {
        "kind": "polyline",
        "curvePoints": [[0.0, 0.0, 0.0], [2.0, 0.0, 0.0], [2.0, 3.0, 0.0]],
        "units": "m",
    }

    # REGION
    reg_body = bytearray(struct.pack("<III", 1, 1, len(pc_body + bytearray())))
    reg_boundary = _pack_sgeo(PrimitiveType.POLYLINE, pl_closed_body, flags=Flags.CLOSED, unit_code=3)
    reg_inner = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.5, 0.5, 0.0, 1.0, 0.5, 0.0))
    reg_body = bytearray(struct.pack("<II", 1, 1))
    for sub in (reg_boundary, reg_inner):
        reg_body += struct.pack("<II", len(sub), 0) + sub
        _pad8(reg_body)
    region = decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.REGION, reg_body))
    assert region is not None and region["kind"] == "polyline" and len(region["curvePoints"]) == 4

    # SPIRAL
    sp_body = bytearray(struct.pack("<II6d", 2, 0, 0.0, 0.0, 0.0, 1.0, 1.0, 2.0))
    _pad8(sp_body)
    sp_body += struct.pack("<II", 0, 0) + struct.pack("<6d", 0.0, 0.0, 0.0, 1.0, 1.0, 2.0) + _pack_plane() + struct.pack("<7d", 1.0, 0.0, 0.0, 1.0, 2.0, 0.0, 1.0)
    assert decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.SPIRAL, sp_body)) == {
        "kind": "polyline",
        "curvePoints": [[0.0, 0.0, 0.0], [1.0, 1.0, 2.0]],
        "units": "m",
    }

    # MESH with flags
    mesh_body = bytearray(struct.pack("<II9d4i", 3, 4, 0.0, 0.0, 0.0, 2.0, 1.0, 3.0, -1.0, 4.0, 0.5, 3, 0, 1, 2))
    _pad8(mesh_body)
    mesh_body += struct.pack("<9d", *([0.0, 0.0, 1.0] * 3))
    mesh_bbox = decode_sgeo_to_lightweight(
        _pack_sgeo(PrimitiveType.MESH, mesh_body, flags=Flags.HAS_NORMALS, unit_code=3)
    )
    assert mesh_bbox == {
        "kind": "bbox",
        "minX": -1.0,
        "minY": 0.0,
        "minZ": 0.0,
        "maxX": 2.0,
        "maxY": 4.0,
        "maxZ": 3.0,
        "units": "m",
    }

    # BOX
    box_body = _pack_plane(origin=(10.0, 20.0, 30.0)) + struct.pack("<6d", -1.0, 2.0, 0.0, 3.0, 0.0, 4.0)
    assert decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.BOX, box_body)) == {
        "kind": "bbox",
        "minX": 9.0,
        "minY": 20.0,
        "minZ": 30.0,
        "maxX": 12.0,
        "maxY": 23.0,
        "maxZ": 34.0,
        "units": "m",
    }

    # POINTS
    pts_body = struct.pack("<II6d", 2, 0, -2.0, 1.0, 0.0, 3.0, 4.0, 5.0)
    assert decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.POINTS, pts_body)) == {
        "kind": "bbox",
        "minX": -2.0,
        "minY": 1.0,
        "minZ": 0.0,
        "maxX": 3.0,
        "maxY": 4.0,
        "maxZ": 5.0,
        "units": "m",
    }

    # TEXT and non-SGEO (3dm) return None
    text_body = struct.pack("<IId", 0, 0, 1.0) + _pack_plane() + struct.pack("<II", 2, 0) + b"hi"
    assert decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.TEXT, text_body)) is None
    assert not is_sgeo_blob(b"3D Geometry File Format       70")
    assert decode_sgeo_to_lightweight(b"3D Geometry File Format       70") is None


def test_sgeo_security_and_corruption_guards() -> None:
    good = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0))
    bad_crc = bytearray(good)
    bad_crc[-1] ^= 0xFF
    with pytest.raises(SgeoDecodeError, match="CRC mismatch"):
        decode_sgeo_to_lightweight(bad_crc)

    with pytest.raises(SgeoDecodeError, match="Unsupported SGEO version"):
        decode_sgeo_header(b"SGEO\x02\x01" + b"\x00" * 10)

    with pytest.raises(SgeoDecodeError, match="Bad SGEO magic"):
        decode_sgeo_header(b"NOPE" + b"\x00" * 12)

    with pytest.raises(SgeoDecodeError, match="truncated"):
        decode_sgeo_to_lightweight(_pack_sgeo(PrimitiveType.LINE, b"\x00" * 16))

    with pytest.raises(SgeoDecodeError, match="non-finite"):
        decode_sgeo_to_lightweight(
            _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, float("nan"), 0.0, 0.0, 1.0, 0.0, 0.0))
        )

    huge_mesh = _pack_sgeo(PrimitiveType.MESH, struct.pack("<II", MAX_SGEO_VERTICES + 1, 0))
    with pytest.raises(SgeoDecodeError, match="exceeds"):
        decode_sgeo_to_lightweight(huge_mesh)

    # Depth limit on nested POLYCURVE
    leaf = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0))
    cur = leaf
    for _ in range(MAX_SGEO_DEPTH + 1):
        b = bytearray(struct.pack("<IIII", 1, 0, len(cur), 0)) + cur
        _pad8(b)
        cur = _pack_sgeo(PrimitiveType.POLYCURVE, b)
    with pytest.raises(SgeoDecodeError, match="depth exceeded"):
        decode_sgeo_to_lightweight(cur)

    # Multi-geometry merge respects mixed units
    merged = merge_lightweight_geometries(
        [
            {"kind": "bbox", "minX": 0.0, "minY": 0.0, "minZ": 0.0, "maxX": 1.0, "maxY": 1.0, "maxZ": 1.0, "units": "m"},
            {"kind": "line", "start": [2000.0, 0.0, 0.0], "end": [3000.0, 2000.0, 500.0], "units": "mm"},
        ]
    )
    assert merged == {
        "kind": "bbox",
        "minX": 0.0,
        "minY": 0.0,
        "minZ": 0.0,
        "maxX": 3.0,
        "maxY": 2.0,
        "maxZ": 1.0,
        "units": "m",
    }


@pytest.mark.asyncio
async def test_bundle_geometry_upgrade_sharded_parquet_and_live_pull(tmp_path: Path) -> None:
    assert classify_bundle_file("model.geometries.parquet", include_geometry=False) is None
    assert classify_bundle_file("model.geometries.parquet", include_geometry=True) == "geometries"
    assert classify_bundle_file("model.geometries.1.parquet", include_geometry=True) == "geometries"

    # Build a realistic sharded v4 bundle (`geometries.0.parquet` + `geometries.1.parquet`)
    line_blob = _pack_sgeo(PrimitiveType.LINE, struct.pack("<8d", 0.0, 1.0, 0.0, 0.0, 0.0, 4.0, 0.0, 0.0), unit_code=3)
    mesh_blob = _pack_sgeo(
        PrimitiveType.MESH,
        struct.pack("<II9d3i", 3, 3, 0.0, 0.0, 0.0, 2.0, 2.0, 3.0, 1.0, 0.0, 1.5, 0, 1, 2),
        unit_code=3,
    )
    solid_3dm = b"3D Geometry File Format       70\x00"

    raw_td = tmp_path / "gen_pq"
    raw_td.mkdir()

    def pq_param(sql: str, rows: list[tuple[Any, ...]]) -> bytes:
        p = raw_td / "param.parquet"
        c = duckdb.connect(":memory:")
        try:
            c.execute(sql)
            c.executemany(f"INSERT INTO t VALUES ({', '.join('?' for _ in rows[0])})", rows)
            c.execute(f"COPY t TO '{p.as_posix()}' (FORMAT PARQUET)")
        finally:
            c.close()
        return p.read_bytes()

    artifacts: dict[str, bytes] = {
        "m.eav.objects.parquet": _parquet_bytes(
            "CREATE TABLE t AS SELECT * FROM (VALUES (0, 'app-line'), (1, 'app-brep')) t(object_index, application_id)",
            raw_td,
        ),
        "m.eav.paths.parquet": _parquet_bytes(
            "CREATE TABLE t AS SELECT * FROM (VALUES (0, 'speckle_type'), (1, 'units')) t(path_index, path)",
            raw_td,
        ),
        "m.eav.eav.parquet": pq_param(
            "CREATE TABLE t (object_index INTEGER, path_index INTEGER, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)",
            [
                (0, 0, "Objects.Geometry.Line", None, None, None, None),
                (0, 1, "m", None, None, None, None),
                (1, 0, "Objects.Geometry.BrepX", None, None, None, None),
                (1, 1, "m", None, None, None, None),
            ],
        ),
        "m.envelope.nodes.parquet": _parquet_bytes(
            "CREATE TABLE t AS SELECT 0::INTEGER AS id, 7::INTEGER AS kind, 'Default'::VARCHAR AS name, NULL::INTEGER AS def_ref, NULL::VARCHAR AS transform, 'm'::VARCHAR AS units, 'Model'::VARCHAR AS subtype, NULL::DOUBLE AS elevation, NULL::VARCHAR AS gh_topology",
            raw_td,
        ),
        "m.envelope.node_kinds.parquet": _parquet_bytes(
            "CREATE TABLE t AS SELECT 7::INTEGER AS kind, 'CONTAINER'::VARCHAR AS name",
            raw_td,
        ),
        "m.envelope.rel_types.parquet": pq_param(
            "CREATE TABLE t (rel INTEGER, name VARCHAR, src_ns VARCHAR, dst_ns VARCHAR)",
            [(1, "DISPLAY", "object", "geometry"), (2, "SOLID", "object", "geometry"), (10, "IN_COLLECTION", "object", "node")],
        ),
        "m.envelope.relations.parquet": pq_param(
            "CREATE TABLE t (rel INTEGER, src INTEGER, dst INTEGER, ord INTEGER)",
            [(1, 0, 100, 0), (1, 1, 200, 0), (2, 1, 201, 0), (10, 0, 0, 0), (10, 1, 0, 0)],
        ),
        "m.envelope.meta.parquet": _parquet_bytes(
            "CREATE TABLE t AS SELECT '1.5.0'::VARCHAR AS schema_version, 'rhinoextract'::VARCHAR AS produced_by",
            raw_td,
        ),
        "m.geometries.0.parquet": pq_param(
            "CREATE TABLE t (geometryIndex INTEGER, content BLOB, id VARCHAR, type VARCHAR)",
            [(100, line_blob, "id-0", "line")],
        ),
        "m.geometries.1.parquet": pq_param(
            "CREATE TABLE t (geometryIndex INTEGER, content BLOB, id VARCHAR, type VARCHAR)",
            [(200, mesh_blob, "id-1", "mesh"), (201, solid_3dm, "id-2", "3dm")],
        ),
    }

    downloads: list[str] = []

    def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/graphql":
            body = json.loads(request.content.decode("utf-8"))
            q = body.get("query", "")
            if "activeUser" in q:
                return httpx.Response(200, json={"data": {"activeUser": {"id": "u1", "email": "u1@x.com", "name": "U1"}}})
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
        if request.url.path.endswith("/artifacts"):
            return httpx.Response(
                200,
                json={"files": [{"name": k, "url": f"https://cdn.example/dl/{k}"} for k in artifacts]},
            )
        if request.url.path.startswith("/dl/"):
            fname = request.url.path.split("/dl/", 1)[1]
            downloads.append(fname)
            return httpx.Response(200, content=artifacts[fname])
        return httpx.Response(404)

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems", user_id="u1", data_root=tmp_path / "data"
    )
    transport = httpx.MockTransport(handler)
    client = SpeckleClient(
        canonical_origin="https://app.speckle.systems",
        token="tok-1",
        api_transport=transport,
        artifact_transport=transport,
    )
    try:
        m_meta = await ensure_bundle_cached(
            client, storage, project_id="p1", model_id="m1", version_id="v1", include_geometry=False
        )
        assert not m_meta["includesGeometry"]
        assert "m.geometries.0.parquet" not in downloads
        dl_count_meta = len(downloads)

        # Upgrading cached version with include_geometry=True reuses core shards and fetches only geometry shards!
        m_full = await ensure_bundle_cached(
            client, storage, project_id="p1", model_id="m1", version_id="v1", include_geometry=True
        )
        assert m_full["includesGeometry"] is True
        newly_downloaded = downloads[dl_count_meta:]
        assert sorted(newly_downloaded) == ["m.geometries.0.parquet", "m.geometries.1.parquet"]

        bdir = storage.bundle_cache_dir("p1", "m1", "v1")
        enriched = enrich_parquet_pull_rows(
            m_full,
            bundle_dir=bdir,
            rows=[
                {"bundleRowId": 0, "applicationId": "app-line", "units": "m"},
                {"bundleRowId": 1, "applicationId": "app-brep", "units": "m"},
            ],
        )
        assert enriched[0]["start"] == [0.0, 0.0, 0.0] and enriched[0]["end"] == [4.0, 0.0, 0.0]
        assert enriched[1]["minX"] == 0.0 and enriched[1]["maxX"] == 2.0 and enriched[1]["maxZ"] == 3.0
    finally:
        await client.aclose()

    # Seed isolated Accounts.db + pull via handle_speckle_pull_context (offline_only against upgraded cache)
    ud = tmp_path / "ud" / "Speckle"
    ud.mkdir(parents=True)
    con = sqlite3.connect(ud / "Accounts.db")
    con.execute("CREATE TABLE objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
    con.execute(
        "INSERT INTO objects VALUES (?, ?)",
        (
            "h1",
            json.dumps(
                {
                    "token": "tok-1",
                    "serverInfo": {"url": "https://app.speckle.systems"},
                    "userInfo": {"id": "u1", "email": "u1@x.com", "name": "U1"},
                    "isDefault": True,
                }
            ),
        ),
    )
    con.commit()
    con.close()

    created: list[dict[str, Any]] = []
    layers = {"l1": {"id": "l1", "name": "_SpeckleRef", "fullPath": "_SpeckleRef", "locked": False}}

    async def fake_rhino(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
        del kw
        if endpoint == "/document":
            return {"success": True, "data": {"hostGenerationId": "hg-1", "documentSerialNumber": 9, "units": "millimeters", "documentId": "d1"}}
        if endpoint == "/layers" and method == "GET":
            return {"success": True, "data": {"layers": list(layers.values())}}
        if endpoint == "/layers" and method == "POST":
            lid = f"l{len(layers) + 1}"
            full_path = f"{data['parent']}::{data['name']}" if (data or {}).get("parent") else data["name"]
            layers[lid] = {"id": lid, "name": data["name"], "fullPath": full_path, "locked": False}
            return {"success": True, "data": dict(layers[lid])}
        if endpoint == "/layers/lock":
            layers[data["layerId"]]["locked"] = bool(data["locked"])
            return {"success": True, "data": {}}
        if endpoint == "/objects":
            lid_filter = (data or {}).get("layerId")
            objs = [o for o in created if not lid_filter or o.get("layerId") == lid_filter]
            return {"success": True, "data": {"objects": objs, "totalCount": len(objs)}}
        if endpoint == "/create":
            obj = dict(data or {})
            obj_id = f"obj-{len(created) + 1}"
            obj["id"] = obj_id
            created.append(obj)
            return {"success": True, "data": {"id": obj_id, "userStrings": dict(obj.get("userStrings") or {})}}
        return {"success": True, "data": {}}

    pull_res = await handle_speckle_pull_context(
        {"project_id": "p1", "model_id": "m1", "version_id": "v1", "offline_only": True},
        env={"SPECKLE_USERDATA_PATH": str(ud.parent)},
        data_root=tmp_path / "data",
        call_rhino_fn=fake_rhino,
    )
    assert pull_res["success"] is True, pull_res
    assert pull_res["data"]["createdCount"] == 2
    assert created[0]["type"] == "LINE" and created[0]["end"] == [4000.0, 0.0, 0.0]
    assert created[1]["type"] == "POLYLINE"


@pytest.mark.asyncio
async def test_session_inspect_env_token_resolves_user_id_by_default_and_respects_offline_only(
    tmp_path: Path,
) -> None:
    """Default `speckle_session_inspect` resolves env-token `userId` via activeUser without staleness queries."""
    gql_queries: list[str] = []

    def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/graphql":
            q = json.loads(request.content.decode("utf-8")).get("query", "")
            gql_queries.append(q)
            if "activeUser" in q:
                return httpx.Response(
                    200,
                    json={"data": {"activeUser": {"id": "env-u1", "email": "e@x.com", "name": "Env User"}}},
                )
        return httpx.Response(500)

    def _factory(acct: Any, st: PrincipalStorage | None) -> SpeckleClient:
        return SpeckleClient(
            canonical_origin=acct.canonical_origin,
            token=acct.token,
            storage=st,
            api_transport=httpx.MockTransport(handler),
        )

    async def fake_rhino(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **kw: Any) -> dict[str, Any]:
        del method, data, kw
        if endpoint == "/document":
            return {"success": True, "data": {"hostGenerationId": "hg-env", "documentSerialNumber": 11, "units": "millimeters", "documentId": "doc-env"}}
        if endpoint == "/layers":
            return {"success": True, "data": {"layers": []}}
        if endpoint == "/objects":
            return {"success": True, "data": {"objects": [], "totalCount": 0}}
        return {"success": True, "data": {}}

    env = {
        "SPECKLE_USERDATA_PATH": str(tmp_path / "empty_ud"),
        "ROOK_SPECKLE_SERVER": "https://app.speckle.systems",
        "ROOK_SPECKLE_TOKEN": "tok-env-123",
    }

    ok_res = await handle_speckle_session_inspect(
        {"include_gh": False},
        env=env,
        data_root=tmp_path / "data",
        client_factory=_factory,
        call_rhino_fn=fake_rhino,
    )
    assert ok_res["success"] is True, ok_res
    assert ok_res["data"]["readOnly"] is True
    assert len(gql_queries) == 1 and "activeUser" in gql_queries[0]

    offline_res = await handle_speckle_session_inspect(
        {"include_gh": False, "offline_only": True},
        env=env,
        data_root=tmp_path / "data",
        client_factory=_factory,
        call_rhino_fn=fake_rhino,
    )
    assert offline_res["success"] is False
    assert offline_res["data"]["errorCode"] == "no_principal_binding"

    bad_online_flag = await handle_speckle_session_inspect(
        {"offline_only": True, "require_online_auth": True},
        env=env,
        data_root=tmp_path / "data",
        call_rhino_fn=fake_rhino,
    )
    assert bad_online_flag["success"] is False
    assert bad_online_flag["data"]["errorCode"] == "unauthorized"

    bad_stale_flag = await handle_speckle_session_inspect(
        {"offline_only": True, "check_staleness": True},
        env=env,
        data_root=tmp_path / "data",
        call_rhino_fn=fake_rhino,
    )
    assert bad_stale_flag["success"] is False
    assert bad_stale_flag["data"]["errorCode"] == "invalid_arguments"


def test_wireframe_box_points_handles_planar_and_degenerate_boxes() -> None:
    from rook.speckle.ref_sync import _wireframe_box_points

    def _corners(x0: float, y0: float, z0: float, x1: float, y1: float, z1: float) -> list[tuple[float, float, float]]:
        return [
            (x0, y0, z0), (x1, y0, z0), (x1, y1, z0), (x0, y1, z0),
            (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1),
        ]

    # 3D box keeps 17-vertex full hexahedron
    b3d = _wireframe_box_points(_corners(0, 0, 0, 1, 2, 3))
    assert len(b3d) == 17 and b3d[0] == b3d[-1]

    # Planar boxes (`dz=0`, `dy=0`, `dx=0`) emit 5-vertex closed rectangles without adjacent duplicates
    for c in (_corners(0, 0, 5, 2, 3, 5), _corners(0, 4, 0, 2, 4, 3), _corners(7, 0, 0, 7, 2, 3)):
        rect = _wireframe_box_points(c)
        assert len(rect) == 5 and rect[0] == rect[-1]
        assert all(rect[i] != rect[i + 1] for i in range(len(rect) - 1))

    # 1D linear box -> 2 endpoints; 0D point box -> []
    assert len(_wireframe_box_points(_corners(0, 0, 0, 5, 0, 0))) == 2
    assert len(_wireframe_box_points(_corners(0, 0, 0, 0, 5, 0))) == 2
    assert len(_wireframe_box_points(_corners(0, 0, 0, 0, 0, 5))) == 2
    assert _wireframe_box_points(_corners(1, 2, 3, 1, 2, 3)) == []


def test_decode_sgeo_to_full_mesh_variants_and_limits() -> None:
    from rook.speckle.sgeo import decode_sgeo_to_full

    def _build_full_mesh_blob(
        vertices: list[tuple[float, float, float]],
        face_words: list[int],
        *,
        normals: list[tuple[float, float, float]] | None = None,
        uvs: list[tuple[float, float]] | None = None,
        colors: list[int] | None = None,
        unit_code: int = 3,
    ) -> bytes:
        flags = 0
        body = bytearray(struct.pack("<II", len(vertices), len(face_words)))
        for x, y, z in vertices:
            body += struct.pack("<3d", x, y, z)
        if face_words:
            body += struct.pack(f"<{len(face_words)}i", *face_words)
        if normals is not None:
            flags |= int(Flags.HAS_NORMALS)
            _pad8(body)
            for nx, ny, nz in normals:
                body += struct.pack("<3d", nx, ny, nz)
        if uvs is not None:
            flags |= int(Flags.HAS_UVS)
            _pad8(body)
            for u, v in uvs:
                body += struct.pack("<2d", u, v)
        if colors is not None:
            flags |= int(Flags.HAS_COLORS)
            # Colors are unpadded int32 ARGB words immediately following preceding section.
            body += struct.pack(f"<{len(colors)}i", *colors)
        return _pack_sgeo(PrimitiveType.MESH, body, flags=flags, unit_code=unit_code)

    # Tris (marker 3 & legacy 0) + Quads (marker 4 & legacy 1) + odd vertex count + unpadded colors
    verts5 = [
        (0.0, 0.0, 0.0),
        (1.0, 0.0, 0.0),
        (1.0, 1.0, 0.0),
        (0.0, 1.0, 0.0),
        (0.5, 0.5, 1.0),
    ]
    n5 = [(0.0, 0.0, 2.0)] * 5  # intentionally non-unit -> normalized
    uv5 = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0), (0.5, 0.5)]
    c5 = [-16776961, -65536, 0x7F00FF00, 0x00112233, -1]
    blob_all = _build_full_mesh_blob(
        verts5,
        [3, 0, 1, 2, 0, 0, 2, 3, 4, 0, 1, 2, 3, 1, 0, 3, 4, 1],
        normals=n5,
        uvs=uv5,
        colors=c5,
        unit_code=1,
    )
    dec_all = decode_sgeo_to_full(blob_all)
    assert dec_all is not None and dec_all["kind"] == "mesh"
    assert dec_all["units"] == "mm"
    assert dec_all["faces"] == [[0, 1, 2], [0, 2, 3], [0, 1, 2, 3], [0, 3, 4, 1]]
    assert dec_all["normals"] == [[0.0, 0.0, 1.0]] * 5
    assert dec_all["uvs"] == [[float(u), float(v)] for u, v in uv5]
    assert dec_all["colors"] == c5

    # Colors-only (odd 5 face_words for single quad so colors sit at 4-mod-8 unpadded offset)
    dec_col = decode_sgeo_to_full(
        _build_full_mesh_blob(verts5[:4], [4, 0, 1, 2, 3], colors=[10, 20, -30, 40])
    )
    assert dec_col is not None and dec_col["colors"] == [10, 20, -30, 40]
    assert dec_col["faces"] == [[0, 1, 2, 3]]

    # Unknown non-zero SGEO unit code 99 must fail closed with unsupported_units (whereas 0 = unspecified -> None)
    assert decode_sgeo_header(_pack_sgeo(PrimitiveType.LINE, b"\x00" * 64, unit_code=0)).units is None
    with pytest.raises(SgeoDecodeError, match="Unsupported SGEO unit code") as exc_unit:
        decode_sgeo_header(_pack_sgeo(PrimitiveType.LINE, b"\x00" * 64, unit_code=99))
    assert exc_unit.value.code == "unsupported_units"

    # UV + colors without normals (odd face_word_count tests align8 before UV + unpadded colors after UV)
    dec_uv_col = decode_sgeo_to_full(
        _build_full_mesh_blob(
            verts5[:3],
            [3, 0, 1, 2],
            uvs=[(0.1, 0.2), (0.3, 0.4), (0.5, 0.6)],
            colors=[-1, -2, -3],
        )
    )
    assert dec_uv_col is not None
    assert dec_uv_col["uvs"] == [[0.1, 0.2], [0.3, 0.4], [0.5, 0.6]]
    assert dec_uv_col["colors"] == [-1, -2, -3]

    # Reject float32-overflowing UV
    bad_uv = _build_full_mesh_blob(verts5[:3], [3, 0, 1, 2], uvs=[(1e40, 0.0), (0.0, 0.0), (1.0, 1.0)])
    with pytest.raises(SgeoDecodeError, match="float32 finiteness"):
        decode_sgeo_to_full(bad_uv)

    # Reject marker 2 and >=5 n-gon faces
    for bad_marker in (2, 5, 6):
        ngon_words = [*([bad_marker] + list(range(bad_marker))), 3, 0, 1, 2]
        with pytest.raises(SgeoDecodeError, match="n-gon") as exc_info:
            decode_sgeo_to_full(_build_full_mesh_blob(verts5, ngon_words))
        assert exc_info.value.code == "unsupported_mesh_ngon"

    # Reject degenerate quad [0, 1, 2, 2]
    with pytest.raises(SgeoDecodeError, match="duplicate vertex indices"):
        decode_sgeo_to_full(_build_full_mesh_blob(verts5[:3], [4, 0, 1, 2, 2]))

    # Live emitted face limit > 1,000,000 even while face_word_count <= 5,000,000 (1,000,001 tris = 4,000,004 words)
    tri_pattern = [3, 0, 1, 2] * 1_000_001
    huge_faces_blob = _build_full_mesh_blob(verts5[:3], tri_pattern)
    with pytest.raises(SgeoDecodeError, match="1000000"):
        decode_sgeo_to_full(huge_faces_blob)


def test_mesh_transform_units_and_reflection_normals() -> None:
    from rook.speckle.ref_sync import _compose_row_transform_in_units, _transform_mesh_for_doc

    def _tri_normal(verts: list[list[float]], f: list[int]) -> tuple[float, float, float]:
        ax, ay, az = (verts[f[1]][i] - verts[f[0]][i] for i in range(3))
        bx, by, bz = (verts[f[2]][i] - verts[f[0]][i] for i in range(3))
        nx, ny, nz = ay * bz - az * by, az * bx - ax * bz, ax * by - ay * bx
        ln = math.sqrt(nx * nx + ny * ny + nz * nz)
        return (nx / ln, ny / ln, nz / ln)

    # Unit + composed object translation (m) + placement translation (mm) -> destination mm
    m_comp = _compose_row_transform_in_units(
        source_units="m",
        obj_tf=[1, 0, 0, 0, 0, 1, 0, 2.0, 0, 0, 1, 0, 0, 0, 0, 1],
        obj_tf_units="m",
        place_tf=[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1000.0, 0, 0, 0, 1],
        place_tf_units="mm",
    )
    mesh_base = {
        "vertices": [[1.0, 0.0, 0.0], [2.0, 0.0, 0.0], [1.0, 1.0, 0.0]],
        "faces": [[0, 1, 2]],
        "normals": [[0.0, 0.0, 1.0], [0.0, 0.0, 1.0], [0.0, 0.0, 1.0]],
    }
    t_mm = _transform_mesh_for_doc(mesh_base, source_units="m", doc_units="mm", m_geom=m_comp)
    assert pytest.approx(t_mm["vertices"][0]) == [1000.0, 2000.0, 1000.0]

    # Positive-determinant anisotropic non-uniform scale [2, 1, 0.5] + rotation:
    # vertex normals use M^-T n (unit length) matching rotated/sheared face normal!
    m_aniso = [
        0.0, -1.0, 0.0, 0.0,
        2.0, 0.0, 0.0, 0.0,
        0.0, 0.0, 0.5, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    slanted = {
        "vertices": [[0.0, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 1.0]],
        "faces": [[0, 1, 2]],
        "normals": [[0.0, -math.sqrt(0.5), math.sqrt(0.5)]] * 3,
    }
    t_aniso = _transform_mesh_for_doc(slanted, source_units="m", doc_units="m", m_geom=m_aniso)
    fn_aniso = _tri_normal(t_aniso["vertices"], t_aniso["faces"][0])
    vn_aniso = t_aniso["normals"][0]
    assert pytest.approx(math.sqrt(sum(c * c for c in vn_aniso)), rel=1e-9) == 1.0
    assert sum(fn_aniso[i] * vn_aniso[i] for i in range(3)) > 0.9999

    # Reflected mesh (det < 0): flips face winding AND transforms normals by M^-T -> positive alignment!
    m_reflect = [
        -1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    side_tri = {
        "vertices": [[1.0, 0.0, 0.0], [1.0, 1.0, 0.0], [1.0, 0.0, 1.0]],
        "faces": [[0, 1, 2]],
        "normals": [[1.0, 0.0, 0.0]] * 3,
    }
    t_ref = _transform_mesh_for_doc(side_tri, source_units="m", doc_units="m", m_geom=m_reflect)
    assert t_ref["faces"][0] == [0, 2, 1]
    fn_ref = _tri_normal(t_ref["vertices"], t_ref["faces"][0])
    vn_ref = t_ref["normals"][0]
    assert sum(fn_ref[i] * vn_ref[i] for i in range(3)) > 0.9999


def test_cached_casa_rhino_all_meshes_audit() -> None:
    from rook.speckle.sgeo import decode_sgeo_to_full

    root = Path(r"C:\repos\Rook-speckle\knowledge\speckle\principals\2c71735bcd6409472cb0442240d18c26\cache")
    if not root.exists():
        pytest.skip("Cached live casa_rhino bundle not present on this machine")
    matches = list(root.rglob("*.geometries.parquet"))
    if not matches:
        pytest.skip("Cached casa_rhino geometries shard not present")
    conn = duckdb.connect(":memory:")
    try:
        rows = conn.execute(
            "SELECT content FROM read_parquet(?) WHERE type = 'mesh'", [str(matches[0])]
        ).fetchall()
    finally:
        conn.close()
    assert len(rows) > 0
    total_faces = 0
    for (raw,) in rows:
        dec = decode_sgeo_to_full(bytes(raw), verify_crc=True)
        assert dec is not None and dec["kind"] == "mesh"
        total_faces += len(dec["faces"])
    assert len(rows) == 6469
    assert total_faces == 330184
