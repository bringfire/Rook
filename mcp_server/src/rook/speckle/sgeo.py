"""Pure-Python SGEO v1 binary decoder for Speckle Parquet v4 `.geometries.parquet` shards."""

from __future__ import annotations

import math
import struct
import zlib
from dataclasses import dataclass
from enum import IntEnum, IntFlag
from typing import Any, Mapping, Sequence

MAGIC = b"SGEO"
VERSION_1 = 1
HEADER_SIZE = 16

MAX_SGEO_BLOB_BYTES = 32 * 1024 * 1024
MAX_SGEO_VERTICES = 2_000_000
MAX_SGEO_SEGMENTS = 10_000
MAX_SGEO_DEPTH = 4

MAX_FULL_MESH_VERTICES = 500_000
MAX_FULL_MESH_FACES = 1_000_000
MAX_FULL_MESH_FACE_WORDS = 5_000_000

_UNIT_BY_CODE: dict[int, str] = {
    1: "mm",
    2: "cm",
    3: "m",
    4: "km",
    5: "in",
    6: "ft",
    7: "yd",
    8: "mi",
}
_UNIT_METERS: dict[str, float] = {
    "mm": 0.001,
    "cm": 0.01,
    "m": 1.0,
    "km": 1000.0,
    "in": 0.0254,
    "ft": 0.3048,
    "yd": 0.9144,
    "mi": 1609.344,
}


class SgeoDecodeError(ValueError):
    """Raised when an SGEO binary blob is malformed, truncated, or unsafe."""

    def __init__(self, message: str, *, code: str = "sgeo_decode_error") -> None:
        super().__init__(message)
        self.code = code


class PrimitiveType(IntEnum):
    """SGEO primitive type codes (header offset 0x05)."""

    MESH = 0
    LINE = 1
    POLYLINE = 2
    POLYCURVE = 3
    CURVE = 4
    ARC = 5
    CIRCLE = 6
    POINTS = 7
    ELLIPSE = 8
    SPIRAL = 9
    BOX = 10
    REGION = 11
    TEXT = 12


class Flags(IntFlag):
    """SGEO header flags (header offset 0x06, uint16 bitfield)."""

    NONE = 0
    QUANTIZED = 1 << 0
    CLOSED = 1 << 1
    RATIONAL = 1 << 2
    PERIODIC = 1 << 3
    HAS_NORMALS = 1 << 4
    HAS_UVS = 1 << 5
    HAS_COLORS = 1 << 6
    HAS_SIZES = 1 << 7
    HAS_TRIM_DOMAIN = 1 << 8
    SCREEN_ORIENTED = 1 << 9
    HAS_MAX_WIDTH = 1 << 10


@dataclass(frozen=True, slots=True)
class SgeoHeader:
    """Parsed 16-byte little-endian SGEO v1 header."""

    version: int
    primitive_type: int
    flags: Flags
    units_code: int
    crc: int

    @property
    def primitive(self) -> PrimitiveType | None:
        try:
            return PrimitiveType(self.primitive_type)
        except ValueError:
            return None

    @property
    def units(self) -> str | None:
        return _UNIT_BY_CODE.get(self.units_code)


def is_sgeo_blob(blob: bytes | bytearray | memoryview | None) -> bool:
    """Return True iff *blob* starts with the 4-byte `SGEO` magic header."""
    if blob is None:
        return False
    view = memoryview(blob)
    return len(view) >= HEADER_SIZE and bytes(view[:4]) == MAGIC


def decode_sgeo_header(blob: bytes | bytearray | memoryview) -> SgeoHeader:
    """Parse and validate the 16-byte SGEO v1 header."""
    view = memoryview(blob)
    if len(view) > MAX_SGEO_BLOB_BYTES:
        raise SgeoDecodeError(f"SGEO blob exceeds {MAX_SGEO_BLOB_BYTES} byte limit ({len(view)})")
    if len(view) < HEADER_SIZE:
        raise SgeoDecodeError(f"SGEO blob truncated ({len(view)} < {HEADER_SIZE} bytes)")
    if bytes(view[:4]) != MAGIC:
        raise SgeoDecodeError(f"Bad SGEO magic {bytes(view[:4])!r}")
    version = view[4]
    if version != VERSION_1:
        raise SgeoDecodeError(f"Unsupported SGEO version {version}, expected {VERSION_1}")
    flags_raw, units_code, _reserved, crc = struct.unpack_from("<HHHI", view, 6)
    if units_code != 0 and units_code not in _UNIT_BY_CODE:
        raise SgeoDecodeError(
            f"Unsupported SGEO unit code {units_code}",
            code="unsupported_units",
        )
    return SgeoHeader(
        version=version,
        primitive_type=view[5],
        flags=Flags(flags_raw),
        units_code=units_code,
        crc=crc,
    )


def verify_sgeo_crc(blob: bytes | bytearray | memoryview) -> SgeoHeader:
    """Verify the IEEE CRC-32 checksum over the SGEO body (`blob[16:]`)."""
    header = decode_sgeo_header(blob)
    actual = zlib.crc32(memoryview(blob)[HEADER_SIZE:]) & 0xFFFFFFFF
    if actual != header.crc:
        raise SgeoDecodeError(
            f"SGEO CRC mismatch: header={header.crc:#010x}, actual={actual:#010x}"
        )
    return header


def _ensure_finite_point(x: float, y: float, z: float) -> list[float]:
    if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
        raise SgeoDecodeError("SGEO contains non-finite coordinate")
    return [float(x), float(y), float(z)]


def _ensure_finite_vec(x: float, y: float, z: float) -> tuple[float, float, float]:
    if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
        raise SgeoDecodeError("SGEO contains non-finite vector/coordinate")
    return (float(x), float(y), float(z))


def _flat_to_points(vals: Sequence[float]) -> list[list[float]]:
    if len(vals) % 3 != 0:
        raise SgeoDecodeError("SGEO flat coordinate array length must be a multiple of 3")
    pts: list[list[float]] = []
    for i in range(0, len(vals), 3):
        pts.append(_ensure_finite_point(vals[i], vals[i + 1], vals[i + 2]))
    return pts


def _close_loop(pts: list[list[float]]) -> list[list[float]]:
    if len(pts) >= 2:
        p0, p1 = pts[0], pts[-1]
        if (
            abs(p0[0] - p1[0]) > 1e-9
            or abs(p0[1] - p1[1]) > 1e-9
            or abs(p0[2] - p1[2]) > 1e-9
        ):
            pts.append(list(p0))
    return pts


def _norm2(v: tuple[float, float, float]) -> float:
    return math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])


def _normalize(v: tuple[float, float, float], fallback: tuple[float, float, float]) -> tuple[float, float, float]:
    n = _norm2(v)
    if n <= 1e-12:
        return fallback
    return (v[0] / n, v[1] / n, v[2] / n)


def _dot(a: tuple[float, float, float], b: tuple[float, float, float]) -> float:
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


class _BodyReader:
    """Bounded little-endian reader over SGEO body memoryview."""

    __slots__ = ("_body", "offset")

    def __init__(self, body: memoryview) -> None:
        self._body = body
        self.offset = 0

    def _take(self, size: int, label: str) -> int:
        if size < 0:
            raise SgeoDecodeError(f"Negative read size for {label}")
        start = self.offset
        if start + size > len(self._body):
            raise SgeoDecodeError(
                f"SGEO body truncated reading {label}: need {size}B at {start}, have {len(self._body) - start}B"
            )
        self.offset = start + size
        return start

    def u32(self) -> int:
        return struct.unpack_from("<I", self._body, self._take(4, "uint32"))[0]

    def f64(self) -> float:
        val = struct.unpack_from("<d", self._body, self._take(8, "float64"))[0]
        if not math.isfinite(val):
            raise SgeoDecodeError("SGEO contains non-finite float64")
        return float(val)

    def f64s(self, count: int, *, cap: int = MAX_SGEO_VERTICES * 3) -> tuple[float, ...]:
        if count < 0 or count > cap:
            raise SgeoDecodeError(f"SGEO float64 count {count} exceeds bound {cap}")
        if count == 0:
            return ()
        at = self._take(count * 8, f"{count} float64s")
        return struct.unpack_from(f"<{count}d", self._body, at)

    def i32s(self, count: int, *, cap: int = MAX_FULL_MESH_FACE_WORDS) -> tuple[int, ...]:
        if count < 0 or count > cap:
            raise SgeoDecodeError(f"SGEO int32 count {count} exceeds bound {cap}")
        if count == 0:
            return ()
        at = self._take(count * 4, f"{count} int32s")
        return struct.unpack_from(f"<{count}i", self._body, at)

    def blob(self, size: int) -> memoryview:
        if size < 0 or size > MAX_SGEO_BLOB_BYTES:
            raise SgeoDecodeError(f"SGEO nested blob size {size} exceeds bound")
        at = self._take(size, f"{size}-byte nested blob")
        return self._body[at : at + size]

    def align8(self) -> None:
        rem = self.offset % 8
        if rem:
            self._take(8 - rem, "align8 padding")

    def interval(self) -> tuple[float, float]:
        return (self.f64(), self.f64())

    def point(self) -> tuple[float, float, float]:
        return _ensure_finite_vec(self.f64(), self.f64(), self.f64())

    def plane(
        self,
    ) -> tuple[
        tuple[float, float, float],
        tuple[float, float, float],
        tuple[float, float, float],
        tuple[float, float, float],
    ]:
        origin = self.point()
        normal = self.point()
        xdir = self.point()
        ydir = self.point()
        return origin, normal, xdir, ydir

    def polyline_points(self, *, closed: bool = False) -> list[list[float]]:
        count = self.u32()
        _reserved = self.u32()
        if count > MAX_SGEO_VERTICES:
            raise SgeoDecodeError(f"Polyline vertex count {count} exceeds limit")
        coords = self.f64s(count * 3)
        self.align8()
        pts = _flat_to_points(coords)
        return _close_loop(pts) if closed else pts

    def curve_blob(self, *, depth: int) -> dict[str, Any] | None:
        length = self.u32()
        _reserved = self.u32()
        sub_view = self.blob(length)
        self.align8()
        return decode_sgeo_to_lightweight(sub_view, verify_crc=False, _depth=depth)


def _decode_line(header: SgeoHeader, r: _BodyReader) -> dict[str, Any]:
    _domain = r.interval()
    start = r.point()
    end = r.point()
    return {
        "kind": "line",
        "start": [start[0], start[1], start[2]],
        "end": [end[0], end[1], end[2]],
        "units": header.units,
    }


def _decode_polyline(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    count = r.u32()
    _reserved = r.u32()
    if count > MAX_SGEO_VERTICES:
        raise SgeoDecodeError(f"Polyline vertex count {count} exceeds limit")
    coords = r.f64s(count * 3)
    pts = _flat_to_points(coords)
    if header.flags & Flags.CLOSED:
        pts = _close_loop(pts)
    if len(pts) < 2:
        return None
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _decode_curve(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    closed = bool(header.flags & Flags.CLOSED)
    display_pts = r.polyline_points(closed=closed)
    _degree = r.u32()
    point_count = r.u32()
    knot_count = r.u32()
    _reserved = r.u32()
    if point_count > MAX_SGEO_VERTICES or knot_count > MAX_SGEO_VERTICES:
        raise SgeoDecodeError("Curve control point or knot count exceeds limit")
    _domain = r.interval()
    ctrl_coords = r.f64s(point_count * 3)
    if header.flags & Flags.RATIONAL:
        _weights = r.f64s(point_count)
    _knots = r.f64s(knot_count)
    pts = display_pts if len(display_pts) >= 2 else _flat_to_points(ctrl_coords)
    if closed and len(pts) >= 2:
        pts = _close_loop(pts)
    if len(pts) < 2:
        return None
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _tessellate_arc(
    origin: tuple[float, float, float],
    xdir: tuple[float, float, float],
    ydir: tuple[float, float, float],
    start: tuple[float, float, float],
    mid: tuple[float, float, float],
    end: tuple[float, float, float],
    segments: int = 16,
) -> list[list[float]]:
    ux_axis = _normalize(xdir, (1.0, 0.0, 0.0))
    uy_axis = _normalize(ydir, (0.0, 1.0, 0.0))

    def to_2d(p: tuple[float, float, float]) -> tuple[float, float]:
        rel = (p[0] - origin[0], p[1] - origin[1], p[2] - origin[2])
        return (_dot(rel, ux_axis), _dot(rel, uy_axis))

    sx, sy = to_2d(start)
    mx, my = to_2d(mid)
    ex, ey = to_2d(end)

    denom = 2.0 * (sx * (my - ey) + mx * (ey - sy) + ex * (sy - my))
    if abs(denom) <= 1e-12:
        return [
            [start[0], start[1], start[2]],
            [mid[0], mid[1], mid[2]],
            [end[0], end[1], end[2]],
        ]

    s2 = sx * sx + sy * sy
    m2 = mx * mx + my * my
    e2 = ex * ex + ey * ey
    cx = (s2 * (my - ey) + m2 * (ey - sy) + e2 * (sy - my)) / denom
    cy = (s2 * (ex - mx) + m2 * (sx - ex) + e2 * (mx - sx)) / denom
    radius = math.hypot(sx - cx, sy - cy)
    if not math.isfinite(radius) or radius <= 1e-12:
        return [
            [start[0], start[1], start[2]],
            [mid[0], mid[1], mid[2]],
            [end[0], end[1], end[2]],
        ]

    a_s = math.atan2(sy - cy, sx - cx)
    a_m = math.atan2(my - cy, mx - cx)
    a_e = math.atan2(ey - cy, ex - cx)
    tau = 2.0 * math.pi
    rel_m = (a_m - a_s) % tau
    rel_e = (a_e - a_s) % tau
    if rel_e <= 1e-9:
        # Full or near-full loop; pick winding from midpoint side.
        sweep = tau if rel_m > 0.0 else -tau
    elif 0.0 < rel_m < rel_e:
        sweep = rel_e
    else:
        sweep = rel_e - tau

    pts: list[list[float]] = [[start[0], start[1], start[2]]]
    for idx in range(1, segments):
        theta = a_s + sweep * (idx / segments)
        px = cx + radius * math.cos(theta)
        py = cy + radius * math.sin(theta)
        pts.append(
            _ensure_finite_point(
                origin[0] + px * ux_axis[0] + py * uy_axis[0],
                origin[1] + px * ux_axis[1] + py * uy_axis[1],
                origin[2] + px * ux_axis[2] + py * uy_axis[2],
            )
        )
    pts.append([end[0], end[1], end[2]])
    return pts


def _decode_arc(header: SgeoHeader, r: _BodyReader) -> dict[str, Any]:
    origin, _normal, xdir, ydir = r.plane()
    start = r.point()
    mid = r.point()
    end = r.point()
    _domain = r.interval()
    return {
        "kind": "polyline",
        "curvePoints": _tessellate_arc(origin, xdir, ydir, start, mid, end),
        "units": header.units,
    }


def _decode_circle(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    radius = r.f64()
    _domain = r.interval()
    origin, _normal, xdir, ydir = r.plane()
    if radius <= 1e-12:
        return None
    ux = _normalize(xdir, (1.0, 0.0, 0.0))
    uy = _normalize(ydir, (0.0, 1.0, 0.0))
    pts: list[list[float]] = []
    segments = 24
    for i in range(segments + 1):
        theta = (2.0 * math.pi * i) / segments
        c = radius * math.cos(theta)
        s = radius * math.sin(theta)
        pts.append(
            _ensure_finite_point(
                origin[0] + c * ux[0] + s * uy[0],
                origin[1] + c * ux[1] + s * uy[1],
                origin[2] + c * ux[2] + s * uy[2],
            )
        )
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _decode_ellipse(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    r1 = r.f64()
    r2 = r.f64()
    domain = r.interval()
    origin, _normal, xdir, ydir = r.plane()
    trim = r.interval() if (header.flags & Flags.HAS_TRIM_DOMAIN) else None
    if r1 <= 1e-12 or r2 <= 1e-12:
        return None
    t0, t1 = trim if trim is not None else domain
    if abs(t1 - t0) <= 1e-12:
        t0, t1 = 0.0, 2.0 * math.pi
    ux = _normalize(xdir, (1.0, 0.0, 0.0))
    uy = _normalize(ydir, (0.0, 1.0, 0.0))
    pts: list[list[float]] = []
    segments = 24
    for i in range(segments + 1):
        theta = t0 + (t1 - t0) * (i / segments)
        c = r1 * math.cos(theta)
        s = r2 * math.sin(theta)
        pts.append(
            _ensure_finite_point(
                origin[0] + c * ux[0] + s * uy[0],
                origin[1] + c * ux[1] + s * uy[1],
                origin[2] + c * ux[2] + s * uy[2],
            )
        )
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _points_from_lightweight(geom: Mapping[str, Any]) -> list[list[float]]:
    kind = geom.get("kind")
    if kind == "line":
        return [list(geom["start"]), list(geom["end"])]
    if kind == "polyline":
        return [list(p) for p in geom.get("curvePoints") or []]
    return []


def _decode_polycurve(header: SgeoHeader, r: _BodyReader, *, depth: int) -> dict[str, Any] | None:
    if depth >= MAX_SGEO_DEPTH:
        raise SgeoDecodeError(f"Nested SGEO depth exceeded {MAX_SGEO_DEPTH}")
    count = r.u32()
    _reserved = r.u32()
    if count > MAX_SGEO_SEGMENTS:
        raise SgeoDecodeError(f"Polycurve segment count {count} exceeds limit")
    stitched: list[list[float]] = []
    for _ in range(count):
        seg = r.curve_blob(depth=depth + 1)
        if not seg:
            continue
        seg_pts = _points_from_lightweight(seg)
        if not seg_pts:
            continue
        if stitched:
            p_last = stitched[-1]
            p_next = seg_pts[0]
            if (
                abs(p_last[0] - p_next[0]) <= 1e-9
                and abs(p_last[1] - p_next[1]) <= 1e-9
                and abs(p_last[2] - p_next[2]) <= 1e-9
            ):
                seg_pts = seg_pts[1:]
        stitched.extend(seg_pts)
    if header.flags & Flags.CLOSED:
        stitched = _close_loop(stitched)
    if len(stitched) < 2:
        return None
    return {"kind": "polyline", "curvePoints": stitched, "units": header.units}


def _decode_region(header: SgeoHeader, r: _BodyReader, *, depth: int) -> dict[str, Any] | None:
    if depth >= MAX_SGEO_DEPTH:
        raise SgeoDecodeError(f"Nested SGEO depth exceeded {MAX_SGEO_DEPTH}")
    _has_hatch = r.u32()
    loop_count = r.u32()
    if loop_count > MAX_SGEO_SEGMENTS:
        raise SgeoDecodeError(f"Region inner loop count {loop_count} exceeds limit")
    boundary = r.curve_blob(depth=depth + 1)
    for _ in range(loop_count):
        _ = r.curve_blob(depth=depth + 1)
    if not boundary:
        return None
    pts = _close_loop(_points_from_lightweight(boundary))
    if len(pts) < 2:
        return None
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _decode_spiral(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    pts = r.polyline_points(closed=bool(header.flags & Flags.CLOSED))
    if len(pts) < 2:
        return None
    return {"kind": "polyline", "curvePoints": pts, "units": header.units}


def _bbox_from_coords(coords: Sequence[float], units: str | None) -> dict[str, Any] | None:
    if len(coords) < 3 or len(coords) % 3 != 0:
        return None
    xs = coords[0::3]
    ys = coords[1::3]
    zs = coords[2::3]
    for x, y, z in zip(xs, ys, zs):
        if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
            raise SgeoDecodeError("SGEO contains non-finite coordinate")
    return {
        "kind": "bbox",
        "minX": float(min(xs)),
        "minY": float(min(ys)),
        "minZ": float(min(zs)),
        "maxX": float(max(xs)),
        "maxY": float(max(ys)),
        "maxZ": float(max(zs)),
        "units": units,
    }


def _decode_mesh(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    vertex_count = r.u32()
    _face_count = r.u32()
    if vertex_count == 0:
        return None
    if vertex_count > MAX_SGEO_VERTICES:
        raise SgeoDecodeError(f"Mesh vertex count {vertex_count} exceeds limit")
    coords = r.f64s(vertex_count * 3)
    return _bbox_from_coords(coords, header.units)


def _decode_box(header: SgeoHeader, r: _BodyReader) -> dict[str, Any]:
    origin, normal, xdir, ydir = r.plane()
    ux = _normalize(xdir, (1.0, 0.0, 0.0))
    uy = _normalize(ydir, (0.0, 1.0, 0.0))
    uz = _normalize(normal, (0.0, 0.0, 1.0))
    x0, x1 = r.interval()
    y0, y1 = r.interval()
    z0, z1 = r.interval()
    corners: list[float] = []
    for dx in (x0, x1):
        for dy in (y0, y1):
            for dz in (z0, z1):
                corners.extend(
                    (
                        origin[0] + dx * ux[0] + dy * uy[0] + dz * uz[0],
                        origin[1] + dx * ux[1] + dy * uy[1] + dz * uz[1],
                        origin[2] + dx * ux[2] + dy * uy[2] + dz * uz[2],
                    )
                )
    bbox = _bbox_from_coords(corners, header.units)
    assert bbox is not None
    return bbox


def _decode_points(header: SgeoHeader, r: _BodyReader) -> dict[str, Any] | None:
    count = r.u32()
    _reserved = r.u32()
    if count > MAX_SGEO_VERTICES:
        raise SgeoDecodeError(f"Points count {count} exceeds limit")
    coords = r.f64s(count * 3)
    if count < 2:
        return None
    return _bbox_from_coords(coords, header.units)


def _decode_full_mesh(header: SgeoHeader, r: _BodyReader) -> dict[str, Any]:
    vertex_count = r.u32()
    face_word_count = r.u32()
    if vertex_count < 3 or vertex_count > MAX_FULL_MESH_VERTICES:
        raise SgeoDecodeError(
            f"Full SGEO mesh vertex count {vertex_count} outside [3, {MAX_FULL_MESH_VERTICES}]"
        )
    if face_word_count < 4 or face_word_count > MAX_FULL_MESH_FACE_WORDS:
        raise SgeoDecodeError(
            f"Full SGEO mesh face word count {face_word_count} outside [4, {MAX_FULL_MESH_FACE_WORDS}]"
        )

    coords = r.f64s(vertex_count * 3, cap=MAX_FULL_MESH_VERTICES * 3)
    vertices = _flat_to_points(coords)

    face_words = r.i32s(face_word_count, cap=MAX_FULL_MESH_FACE_WORDS)
    faces: list[list[int]] = []
    wi = 0
    word_len = len(face_words)
    while wi < word_len:
        marker = face_words[wi]
        wi += 1
        if marker in (3, 0):
            arity = 3
        elif marker in (4, 1):
            arity = 4
        elif marker == 2 or marker >= 5:
            raise SgeoDecodeError(
                f"Unsupported SGEO mesh face marker {marker} (n-gon faces are rejected)",
                code="unsupported_mesh_ngon",
            )
        else:
            raise SgeoDecodeError(f"Invalid negative SGEO mesh face marker {marker}")

        if wi + arity > word_len:
            raise SgeoDecodeError("SGEO mesh face words truncated mid-face")
        tri_or_quad = [int(face_words[wi + k]) for k in range(arity)]
        wi += arity

        for idx in tri_or_quad:
            if idx < 0 or idx >= vertex_count:
                raise SgeoDecodeError(
                    f"SGEO mesh face vertex index {idx} out of range [0, {vertex_count})"
                )
        if len(set(tri_or_quad)) != arity:
            raise SgeoDecodeError(
                f"SGEO mesh face contains duplicate vertex indices: {tri_or_quad!r}"
            )
        faces.append(tri_or_quad)
        if len(faces) > MAX_FULL_MESH_FACES:
            raise SgeoDecodeError(
                f"Full SGEO mesh face count exceeds {MAX_FULL_MESH_FACES} limit"
            )

    if not faces:
        raise SgeoDecodeError("Full SGEO mesh produced zero faces")

    normals: list[list[float]] | None = None
    if header.flags & Flags.HAS_NORMALS:
        r.align8()
        n_vals = r.f64s(vertex_count * 3, cap=MAX_FULL_MESH_VERTICES * 3)
        normals = []
        for i in range(0, len(n_vals), 3):
            nx, ny, nz = float(n_vals[i]), float(n_vals[i + 1]), float(n_vals[i + 2])
            if not (math.isfinite(nx) and math.isfinite(ny) and math.isfinite(nz)):
                raise SgeoDecodeError("SGEO mesh normal contains non-finite value")
            len_sq = nx * nx + ny * ny + nz * nz
            if not math.isfinite(len_sq) or len_sq <= 1e-24:
                raise SgeoDecodeError("SGEO mesh normal cannot be zero or non-finite")
            inv_len = 1.0 / math.sqrt(len_sq)
            normals.append([nx * inv_len, ny * inv_len, nz * inv_len])

    uvs: list[list[float]] | None = None
    if header.flags & Flags.HAS_UVS:
        r.align8()
        uv_vals = r.f64s(vertex_count * 2, cap=MAX_FULL_MESH_VERTICES * 2)
        uvs = []
        for i in range(0, len(uv_vals), 2):
            u, v = float(uv_vals[i]), float(uv_vals[i + 1])
            if not (math.isfinite(u) and math.isfinite(v)):
                raise SgeoDecodeError("SGEO mesh UV contains non-finite value")
            try:
                packed = struct.pack("<ff", u, v)
            except OverflowError as exc:
                raise SgeoDecodeError("SGEO mesh UV overflows float32 finiteness") from exc
            fu, fv = struct.unpack("<ff", packed)
            if not (math.isfinite(fu) and math.isfinite(fv)):
                raise SgeoDecodeError("SGEO mesh UV overflows float32 finiteness")
            uvs.append([u, v])

    colors: list[int] | None = None
    if header.flags & Flags.HAS_COLORS:
        # Colors are unpadded int32 ARGB words immediately following previous sections.
        c_vals = r.i32s(vertex_count, cap=MAX_FULL_MESH_VERTICES)
        colors = [int(c) for c in c_vals]

    return {
        "kind": "mesh",
        "vertices": vertices,
        "faces": faces,
        "normals": normals,
        "uvs": uvs,
        "colors": colors,
        "units": header.units,
        "unitsCode": header.units_code,
    }


def decode_sgeo_to_full(
    blob: bytes | bytearray | memoryview,
    *,
    verify_crc: bool = True,
) -> dict[str, Any] | None:
    """Decode one SGEO v1 blob into full mesh geometry (`kind='mesh'`) or lightweight geometry."""
    view = memoryview(blob)
    if not is_sgeo_blob(view):
        return None
    header = verify_sgeo_crc(view) if verify_crc else decode_sgeo_header(view)
    prim = header.primitive
    if prim is None:
        raise SgeoDecodeError(f"Unknown SGEO primitive code {header.primitive_type}")
    if prim is PrimitiveType.MESH:
        r = _BodyReader(view[HEADER_SIZE:])
        return _decode_full_mesh(header, r)
    return decode_sgeo_to_lightweight(view, verify_crc=False)


def decode_sgeo_to_lightweight(
    blob: bytes | bytearray | memoryview,
    *,
    verify_crc: bool = True,
    _depth: int = 0,
) -> dict[str, Any] | None:
    """Decode one SGEO v1 blob into lightweight Rhino geometry (`line`, `polyline`, or `bbox`).

    Returns `None` for non-SGEO blobs (e.g. raw `3dm`) or annotation-only primitives (`TEXT`).
    """
    view = memoryview(blob)
    if not is_sgeo_blob(view):
        return None
    header = verify_sgeo_crc(view) if verify_crc else decode_sgeo_header(view)
    prim = header.primitive
    if prim is None:
        raise SgeoDecodeError(f"Unknown SGEO primitive code {header.primitive_type}")
    r = _BodyReader(view[HEADER_SIZE:])

    if prim is PrimitiveType.LINE:
        return _decode_line(header, r)
    if prim is PrimitiveType.POLYLINE:
        return _decode_polyline(header, r)
    if prim is PrimitiveType.CURVE:
        return _decode_curve(header, r)
    if prim is PrimitiveType.ARC:
        return _decode_arc(header, r)
    if prim is PrimitiveType.CIRCLE:
        return _decode_circle(header, r)
    if prim is PrimitiveType.ELLIPSE:
        return _decode_ellipse(header, r)
    if prim is PrimitiveType.POLYCURVE:
        return _decode_polycurve(header, r, depth=_depth)
    if prim is PrimitiveType.REGION:
        return _decode_region(header, r, depth=_depth)
    if prim is PrimitiveType.SPIRAL:
        return _decode_spiral(header, r)
    if prim is PrimitiveType.MESH:
        return _decode_mesh(header, r)
    if prim is PrimitiveType.BOX:
        return _decode_box(header, r)
    if prim is PrimitiveType.POINTS:
        return _decode_points(header, r)
    if prim is PrimitiveType.TEXT:
        return None
    return None


def _geom_to_bbox(geom: Mapping[str, Any], target_scale_to_m: float | None = None) -> tuple[float, float, float, float, float, float] | None:
    units = geom.get("units")
    scale = 1.0
    if target_scale_to_m is not None and isinstance(units, str) and units in _UNIT_METERS:
        scale = _UNIT_METERS[units] / target_scale_to_m

    kind = geom.get("kind")
    if kind == "bbox":
        return (
            float(geom["minX"]) * scale,
            float(geom["minY"]) * scale,
            float(geom["minZ"]) * scale,
            float(geom["maxX"]) * scale,
            float(geom["maxY"]) * scale,
            float(geom["maxZ"]) * scale,
        )
    pts = _points_from_lightweight(geom)
    if not pts:
        return None
    xs = [p[0] * scale for p in pts]
    ys = [p[1] * scale for p in pts]
    zs = [p[2] * scale for p in pts]
    return (min(xs), min(ys), min(zs), max(xs), max(ys), max(zs))


def merge_lightweight_geometries(geoms: Sequence[Mapping[str, Any]]) -> dict[str, Any] | None:
    """Collapse multiple geometry blobs attached to one object into one lightweight spec."""
    items = [dict(g) for g in geoms if isinstance(g, Mapping) and g.get("kind")]
    if not items:
        return None
    if len(items) == 1:
        return items[0]

    first_units = next(
        (str(g["units"]) for g in items if isinstance(g.get("units"), str) and g["units"] in _UNIT_METERS),
        None,
    )
    target_m = _UNIT_METERS.get(first_units or "", None)
    boxes = [_geom_to_bbox(g, target_m) for g in items]
    valid_boxes = [b for b in boxes if b is not None]
    if len(valid_boxes) == len(items):
        return {
            "kind": "bbox",
            "minX": min(b[0] for b in valid_boxes),
            "minY": min(b[1] for b in valid_boxes),
            "minZ": min(b[2] for b in valid_boxes),
            "maxX": max(b[3] for b in valid_boxes),
            "maxY": max(b[4] for b in valid_boxes),
            "maxZ": max(b[5] for b in valid_boxes),
            "units": first_units,
        }
    return items[0]
