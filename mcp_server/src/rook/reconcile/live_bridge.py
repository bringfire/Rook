"""Async Live Rhino HTTP bridge with unit scaling, custody locks, and batch pre-validation."""

from __future__ import annotations

import logging
import math
from dataclasses import dataclass, field
from typing import Any, Awaitable, Callable, Mapping, Sequence

from .constants import (
    BATCH_CHUNK_SIZE,
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    MAX_ROOK_KEYS,
    MAX_TOTAL_BYTES,
    MAX_VALUE_BYTES,
    normalize_uuid_str,
    parse_derived_from,
)
from .models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    LineageObjectSummary,
    LineageReplaceRecord,
    ShapeMetrics,
    TagMutationItem,
)

logger = logging.getLogger(__name__)

CallRhinoAsync = Callable[..., Awaitable[dict[str, Any]]]

MAX_LIVE_OBJECTS = 10_000
_MIN_SCENE_GRAPH_OVERLAP = 0.50

_UNIT_SCALE_TO_METERS: dict[str, float] = {
    "meters": 1.0,
    "meter": 1.0,
    "m": 1.0,
    "millimeters": 0.001,
    "millimeter": 0.001,
    "mm": 0.001,
    "centimeters": 0.01,
    "centimeter": 0.01,
    "cm": 0.01,
    "decimeters": 0.1,
    "decimeter": 0.1,
    "dm": 0.1,
    "kilometers": 1000.0,
    "kilometer": 1000.0,
    "km": 1000.0,
    "feet": 0.3048,
    "foot": 0.3048,
    "ft": 0.3048,
    "inches": 0.0254,
    "inch": 0.0254,
    "in": 0.0254,
    "yards": 0.9144,
    "yard": 0.9144,
    "yd": 0.9144,
    "miles": 1609.344,
    "mile": 1609.344,
    "mi": 1609.344,
    "microns": 1e-6,
    "micron": 1e-6,
    "nanometers": 1e-9,
    "nanometer": 1e-9,
    "mils": 2.54e-5,
    "mil": 2.54e-5,
    "microinches": 2.54e-8,
    "microinch": 2.54e-8,
}


class LiveBridgeError(RuntimeError):
    """Typed custody/transport failure from live Rhino inspection or mutation."""

    def __init__(self, code: str, message: str, *, details: dict[str, Any] | None = None) -> None:
        super().__init__(message)
        self.code = code
        self.details = details or {}


def resolve_unit_scale_to_meters(units: str | None) -> float:
    """Resolve Rhino `SerializeDocument.units` into multiplicative meter factor."""
    key = str(units or "").strip().lower()
    if key in _UNIT_SCALE_TO_METERS:
        return _UNIT_SCALE_TO_METERS[key]
    raise LiveBridgeError(
        "unsupported_model_units",
        f"Unsupported or unknown Rhino document units {units!r}; cannot reconcile geometry safely.",
        details={"units": units},
    )


def _scale_shape(shape: ShapeMetrics | None, unit_scale: float) -> ShapeMetrics | None:
    if shape is None or not shape.is_valid:
        return shape
    return ShapeMetrics(
        bbox_min=(
            shape.bbox_min[0] * unit_scale,
            shape.bbox_min[1] * unit_scale,
            shape.bbox_min[2] * unit_scale,
        ),
        bbox_max=(
            shape.bbox_max[0] * unit_scale,
            shape.bbox_max[1] * unit_scale,
            shape.bbox_max[2] * unit_scale,
        ),
        area=(shape.area * (unit_scale ** 2)) if shape.area is not None else None,
        volume=(shape.volume * (unit_scale ** 3)) if shape.volume is not None else None,
        edge_length=(shape.edge_length * unit_scale) if shape.edge_length is not None else None,
    )


def _parse_shape_from_wire(obj: Mapping[str, Any], *, unit_scale: float) -> ShapeMetrics | None:
    bbox = obj.get("bbox")
    if not isinstance(bbox, Mapping):
        return None
    bmin = bbox.get("min")
    bmax = bbox.get("max")
    if not (isinstance(bmin, Sequence) and isinstance(bmax, Sequence) and len(bmin) == 3 and len(bmax) == 3):
        return None
    try:
        vals_min = tuple(float(x) * unit_scale for x in bmin)
        vals_max = tuple(float(x) * unit_scale for x in bmax)
    except (TypeError, ValueError):
        return None
    if not all(math.isfinite(v) for v in (*vals_min, *vals_max)):
        return None
    return ShapeMetrics(
        bbox_min=(vals_min[0], vals_min[1], vals_min[2]),
        bbox_max=(vals_max[0], vals_max[1], vals_max[2]),
    )


def _read_field_note_canonical(us: Mapping[str, str]) -> str | None:
    """Read canonical `field_note` key first, falling back read-only to legacy `rook:field_note`."""
    for key in ("field_note", "rook:field_note"):
        raw = us.get(key)
        if isinstance(raw, str) and raw.strip():
            return raw
    return None


@dataclass(slots=True)
class LiveSceneSnapshot:
    """Custody-verified, meter-scaled live Rhino snapshot + graph/BIM/lock context."""

    document_serial_number: int
    host_generation_id: str
    document_name: str
    document_path: str
    units: str
    unit_scale: float
    records: list[CanonicalSnapshotRecord] = field(default_factory=list)
    locked_object_ids: set[str] = field(default_factory=set)
    scene_neighbors: dict[str, list[dict[str, Any]]] = field(default_factory=dict)
    scene_node_meta: dict[str, dict[str, Any]] = field(default_factory=dict)
    revit_datums: dict[str, float] = field(default_factory=dict)
    warnings: list[str] = field(default_factory=list)


def _extract_error_code(resp: Mapping[str, Any]) -> str:
    data = resp.get("data")
    if isinstance(data, Mapping) and data.get("errorCode"):
        return str(data["errorCode"])
    if resp.get("errorCode"):
        return str(resp["errorCode"])
    return str(resp.get("error") or "")


def _check_response_ok(resp: Mapping[str, Any], *, action: str) -> dict[str, Any]:
    if resp.get("success") is True:
        data = resp.get("data")
        return dict(data) if isinstance(data, Mapping) else {}
    code = _extract_error_code(resp) or f"{action}_failed"
    raw_data = resp.get("data")
    data_map = raw_data if isinstance(raw_data, Mapping) else {}
    raw_data_str = raw_data.strip() if isinstance(raw_data, str) else ""
    msg = str(
        data_map.get("errorMessage")
        or data_map.get("error")
        or raw_data_str
        or resp.get("error")
        or f"{action} failed"
    )
    raise LiveBridgeError(code, msg, details=dict(resp))


def _record_from_wire(obj: Mapping[str, Any], *, unit_scale: float) -> tuple[CanonicalSnapshotRecord | None, bool]:
    uid = normalize_uuid_str(str(obj.get("id") or ""))
    if not uid:
        return None, False

    raw_us = obj.get("userStrings")
    us: dict[str, str] = {}
    if isinstance(raw_us, Mapping):
        for k, v in raw_us.items():
            if isinstance(k, str) and v is not None:
                us[k] = str(v)

    cid = normalize_uuid_str(us.get(KEY_CANONICAL_ID)) or uid
    epoch_val: int | None = None
    raw_ep = us.get(KEY_IDENTITY_EPOCH)
    if raw_ep is not None and raw_ep.strip().isdigit():
        epoch_val = int(raw_ep.strip())

    # Detect BakeKey GUID preserved on UserStrings if present
    bake_guid = normalize_uuid_str(us.get("rook:bake_object_guid") or us.get("BakeObjectGuid"))
    mode = str(obj.get("mode") or "").strip().lower()
    is_locked = mode == "locked" or bool(obj.get("layerLocked", False))

    rec = CanonicalSnapshotRecord(
        canonical_id=cid,
        rhino_object_guid=uid,
        geometry_type=str(obj.get("type") or "Unknown"),
        layer_path=str(obj.get("layer") or ""),
        shape=_parse_shape_from_wire(obj, unit_scale=unit_scale),
        subsystem=us.get("subsystem", ""),
        role=us.get("role", ""),
        category=us.get("category", ""),
        material_intent=us.get("material_intent", ""),
        clearance_rule=us.get("clearance_rule", ""),
        design_option=us.get("design_option", ""),
        field_note=_read_field_note_canonical(us),
        identity_source=us.get(KEY_IDENTITY_SOURCE),
        identity_epoch=epoch_val,
        derived_from=parse_derived_from(us.get(KEY_DERIVED_FROM)),
        bake_object_guid=bake_guid,
        user_strings=us,
        block_name=str(obj.get("blockName") or ""),
    )
    return rec, is_locked


async def _fetch_document_meta(call_rhino: CallRhinoAsync) -> dict[str, Any]:
    resp = await call_rhino("/document", method="GET")
    return _check_response_ok(resp, action="get_document")


async def capture_live_rhino_snapshot(
    call_rhino: CallRhinoAsync,
    *,
    expected_document_serial: int | None = None,
    expected_host_generation_id: str | None = None,
    include_unlisted: bool = False,
    include_scene_graph: bool = True,
    include_revit_datums: bool = True,
    max_objects: int = MAX_LIVE_OBJECTS,
) -> LiveSceneSnapshot:
    """Read live Rhino document + custody-locked objects + optional CSceneGraph/Revit datums."""
    doc_before = await _fetch_document_meta(call_rhino)
    doc_sn = doc_before.get("documentSerialNumber")
    if not isinstance(doc_sn, int) or doc_sn <= 0:
        raise LiveBridgeError("invalid_document_serial", f"Invalid documentSerialNumber: {doc_sn!r}")
    host_gen = str(doc_before.get("hostGenerationId") or "")

    if expected_document_serial is not None and int(expected_document_serial) != doc_sn:
        raise LiveBridgeError(
            "document_serial_mismatch",
            "The active Rhino document changed since this snapshot was taken.",
            details={
                "actual": doc_sn,
                "expected": expected_document_serial,
                "nextAction": "Switch back to the original Rhino document or refresh the snapshot, then retry.",
            },
        )
    if expected_host_generation_id and host_gen and expected_host_generation_id != host_gen:
        raise LiveBridgeError(
            "host_generation_mismatch",
            "The Rhino session restarted since this snapshot was taken.",
            details={
                "actual": host_gen,
                "expected": expected_host_generation_id,
                "nextAction": "Refresh the Rhino snapshot from the current session, then retry.",
            },
        )

    units = str(doc_before.get("units") or "")
    unit_scale = resolve_unit_scale_to_meters(units)
    doc_name = str(doc_before.get("name") or "")
    doc_path = str(doc_before.get("path") or "")

    records: list[CanonicalSnapshotRecord] = []
    locked_ids: set[str] = set()
    warnings: list[str] = []

    offset = 0
    page_sizes = (500, 250, 100, 25)
    page_idx = 0
    total_reported: int | None = None

    while True:
        page_limit = min(page_sizes[page_idx], max(1, max_objects - len(records)))
        query: dict[str, Any] = {
            "strictDocumentSerial": "true",
            "documentSerialNumber": doc_sn,
            "includeUserStrings": "true",
            "includeUnlisted": "true" if include_unlisted else "false",
            "limit": page_limit,
            "offset": offset,
        }
        if host_gen:
            query["expectedHostGenerationId"] = host_gen

        resp = await call_rhino("/objects", method="GET", data=query)
        if resp.get("success") is not True:
            err_code = _extract_error_code(resp)
            if err_code == "user_strings_budget_exceeded" and page_idx + 1 < len(page_sizes):
                page_idx += 1
                warnings.append(f"Halved /objects page size to {page_sizes[page_idx]} due to 2 MiB userStrings cap.")
                continue
            _check_response_ok(resp, action="get_objects")

        page_data = resp.get("data") or {}
        if total_reported is None and isinstance(page_data.get("totalCount"), int):
            total_reported = int(page_data["totalCount"])
            if total_reported > max_objects:
                raise LiveBridgeError(
                    "object_limit_exceeded",
                    f"Document has {total_reported} objects exceeding safety limit {max_objects}; scope via layer/ids.",
                    details={"totalCount": total_reported, "maxObjects": max_objects},
                )

        batch = page_data.get("objects") or []
        for raw_obj in batch:
            if not isinstance(raw_obj, Mapping):
                continue
            rec, is_locked = _record_from_wire(raw_obj, unit_scale=unit_scale)
            if rec is None:
                continue
            records.append(rec)
            if is_locked:
                locked_ids.add(rec.rhino_object_guid)

        fetched_count = len(batch)
        offset += fetched_count
        if fetched_count == 0 or (total_reported is not None and offset >= total_reported) or len(records) >= max_objects:
            break

    if total_reported is not None and total_reported > len(records) and total_reported > max_objects:
        raise LiveBridgeError(
            "object_limit_exceeded",
            f"Read truncated at {len(records)} / {total_reported} objects.",
        )

    # Mid-read custody verification: abort loudly if user opened/switched doc during pagination
    doc_after = await _fetch_document_meta(call_rhino)
    after_sn = doc_after.get("documentSerialNumber")
    after_gen = str(doc_after.get("hostGenerationId") or "")
    if after_sn != doc_sn or (host_gen and after_gen and after_gen != host_gen):
        raise LiveBridgeError(
            "document_changed_mid_reconcile",
            f"Active Rhino document changed during read ({doc_sn} -> {after_sn}); aborting safely.",
            details={"beforeSerial": doc_sn, "afterSerial": after_sn},
        )

    scene_neighbors: dict[str, list[dict[str, Any]]] = {}
    scene_node_meta: dict[str, dict[str, Any]] = {}

    if include_scene_graph and records:
        try:
            sg_resp = await call_rhino("/scene/graph", method="GET", data={"depth": "full"})
            if sg_resp.get("success") is True:
                sg_data = sg_resp.get("data") or {}
                sg_nodes = sg_data.get("nodes") or []
                live_guids = {r.rhino_object_guid for r in records}
                node_by_guid: dict[str, Mapping[str, Any]] = {}
                for node in sg_nodes:
                    if isinstance(node, Mapping):
                        nid = normalize_uuid_str(str(node.get("id") or ""))
                        if nid:
                            node_by_guid[nid] = node

                overlap_ok = True
                if node_by_guid and live_guids:
                    inter = len(set(node_by_guid.keys()) & live_guids)
                    overlap_ratio = inter / max(1, min(len(node_by_guid), len(live_guids)))
                    if overlap_ratio < _MIN_SCENE_GRAPH_OVERLAP:
                        overlap_ok = False
                        warnings.append(
                            f"Discarded CSceneGraph enrichment (UUID overlap {overlap_ratio:.2%} < 50% threshold)."
                        )

                if overlap_ok and node_by_guid:
                    enriched: list[CanonicalSnapshotRecord] = []
                    for rec in records:
                        nd = node_by_guid.get(rec.rhino_object_guid)
                        if nd is None or rec.shape is None or not rec.shape.is_valid:
                            enriched.append(rec)
                            continue
                        m = nd.get("metrics") if isinstance(nd.get("metrics"), Mapping) else {}
                        raw_vol = m.get("volume")
                        raw_area = m.get("floorArea")
                        vol_m3 = (
                            float(raw_vol) * (unit_scale ** 3)
                            if isinstance(raw_vol, (int, float)) and math.isfinite(float(raw_vol)) and float(raw_vol) > 0
                            else rec.shape.volume
                        )
                        area_m2 = (
                            float(raw_area) * (unit_scale ** 2)
                            if isinstance(raw_area, (int, float)) and math.isfinite(float(raw_area)) and float(raw_area) > 0
                            else rec.shape.area
                        )
                        updated_shape = ShapeMetrics(
                            bbox_min=rec.shape.bbox_min,
                            bbox_max=rec.shape.bbox_max,
                            area=area_m2,
                            volume=vol_m3,
                            edge_length=rec.shape.edge_length,
                        )
                        enriched.append(
                            CanonicalSnapshotRecord(
                                canonical_id=rec.canonical_id,
                                rhino_object_guid=rec.rhino_object_guid,
                                geometry_type=rec.geometry_type,
                                layer_path=rec.layer_path,
                                shape=updated_shape,
                                subsystem=rec.subsystem,
                                role=rec.role,
                                category=rec.category,
                                material_intent=rec.material_intent,
                                clearance_rule=rec.clearance_rule,
                                design_option=rec.design_option,
                                field_note=rec.field_note,
                                identity_source=rec.identity_source,
                                identity_epoch=rec.identity_epoch,
                                derived_from=rec.derived_from,
                                geometry_hash=rec.geometry_hash,
                                bake_object_guid=rec.bake_object_guid,
                                user_strings=rec.user_strings,
                                block_name=rec.block_name,
                            )
                        )
                        scene_node_meta[rec.rhino_object_guid] = {
                            "shapeClass": nd.get("shapeClass"),
                            "primaryAxis": m.get("primaryAxis"),
                            "isVertical": m.get("isVertical"),
                            "isHorizontal": m.get("isHorizontal"),
                            "elongation": m.get("elongation"),
                            "flatness": m.get("flatness"),
                        }
                    records = enriched

                    rec_role_by_guid = {r.rhino_object_guid: (r.role or r.layer_path) for r in records}
                    for edge in sg_data.get("edges") or ():
                        if not isinstance(edge, Mapping):
                            continue
                        src = normalize_uuid_str(str(edge.get("sourceId") or edge.get("source") or ""))
                        dst = normalize_uuid_str(str(edge.get("targetId") or edge.get("target") or ""))
                        rel = str(edge.get("relationship") or edge.get("rel") or "")
                        dist = edge.get("distance")
                        dist_m = float(dist) * unit_scale if isinstance(dist, (int, float)) else None
                        if src in live_guids and dst in live_guids:
                            scene_neighbors.setdefault(src, []).append(
                                {"relationship": rel, "neighbor_role": rec_role_by_guid.get(dst, ""), "dist_m": round(dist_m, 4) if dist_m is not None else None}
                            )
                            scene_neighbors.setdefault(dst, []).append(
                                {"relationship": rel, "neighbor_role": rec_role_by_guid.get(src, ""), "dist_m": round(dist_m, 4) if dist_m is not None else None}
                            )
        except Exception as exc:
            logger.debug("Best-effort CSceneGraph enrichment failed cleanly: %s", exc)
            warnings.append(f"SceneGraph enrichment skipped: {type(exc).__name__}")

    revit_datums: dict[str, float] = {}
    if include_revit_datums:
        try:
            bim_resp = await call_rhino("/bim/document-catalog", method="POST", data={"include": ["levels"]})
            if bim_resp.get("success") is True:
                bim_data = bim_resp.get("data") or {}
                raw_levels = bim_data.get("levels")
                level_items = raw_levels.get("items") if isinstance(raw_levels, Mapping) else raw_levels
                for lvl in level_items or ():
                    if not isinstance(lvl, Mapping):
                        continue
                    lvl_name = str(lvl.get("name") or "").strip()
                    elev = lvl.get("elevationMeters")
                    if elev is None:
                        elev = lvl.get("projectElevationMeters")
                    if lvl_name and isinstance(elev, (int, float)) and math.isfinite(float(elev)):
                        revit_datums[lvl_name] = round(float(elev), 4)
        except Exception:
            pass

    return LiveSceneSnapshot(
        document_serial_number=doc_sn,
        host_generation_id=host_gen,
        document_name=doc_name,
        document_path=doc_path,
        units=units,
        unit_scale=unit_scale,
        records=records,
        locked_object_ids=locked_ids,
        scene_neighbors=scene_neighbors,
        scene_node_meta=scene_node_meta,
        revit_datums=revit_datums,
        warnings=warnings,
    )


def _scale_lineage_summary(summary: LineageObjectSummary, unit_scale: float) -> LineageObjectSummary:
    if abs(unit_scale - 1.0) < 1e-12 or summary.shape is None:
        return summary
    return LineageObjectSummary(
        uuid=summary.uuid,
        geometry_type=summary.geometry_type,
        bbox_min=(
            summary.bbox_min[0] * unit_scale,
            summary.bbox_min[1] * unit_scale,
            summary.bbox_min[2] * unit_scale,
        ),
        bbox_max=(
            summary.bbox_max[0] * unit_scale,
            summary.bbox_max[1] * unit_scale,
            summary.bbox_max[2] * unit_scale,
        ),
        layer_path=summary.layer_path,
        user_strings=summary.user_strings,
    )


async def fetch_lineage_frames(
    call_rhino: CallRhinoAsync,
    *,
    document_serial_number: int,
    unit_scale: float = 1.0,
    since_seq: int = 0,
    include_reverted: bool = True,
) -> tuple[list[LineageFrame], int | None]:
    """Read raw `CLineageObserver` frames via `GET /session/lineage` and scale bboxes to meters."""
    resp = await call_rhino(
        "/session/lineage",
        method="GET",
        data={
            "docSn": int(document_serial_number),
            "sinceSeq": max(0, int(since_seq)),
            "includeReverted": "true" if include_reverted else "false",
        },
    )
    if resp.get("success") is not True:
        logger.debug("GET /session/lineage unavailable: %s", resp.get("error"))
        return [], None
    data = resp.get("data") or {}
    raw_frames = data.get("frames") or []
    latest_seq = data.get("latestSeq")
    frames: list[LineageFrame] = []
    for raw in raw_frames:
        if not isinstance(raw, Mapping):
            continue
        lf = LineageFrame.from_json(raw)
        if abs(unit_scale - 1.0) >= 1e-12:
            lf = LineageFrame(
                seq=lf.seq,
                doc_sn=lf.doc_sn,
                timestamp=lf.timestamp,
                source=lf.source,
                command_name=lf.command_name,
                undo_record_serials=lf.undo_record_serials,
                reverted_by_undo=lf.reverted_by_undo,
                truncated=lf.truncated,
                deleted=tuple(_scale_lineage_summary(s, unit_scale) for s in lf.deleted),
                added=tuple(_scale_lineage_summary(s, unit_scale) for s in lf.added),
                undeleted=tuple(_scale_lineage_summary(s, unit_scale) for s in lf.undeleted),
                replaced=tuple(
                    LineageReplaceRecord(
                        old_object=_scale_lineage_summary(r.old_object, unit_scale),
                        new_object=_scale_lineage_summary(r.new_object, unit_scale),
                    )
                    for r in lf.replaced
                ),
            )
        frames.append(lf)
    parsed_latest: int | None = int(latest_seq) if isinstance(latest_seq, int) else (
        max((f.seq for f in frames), default=None)
    )
    return frames, parsed_latest


def _sanitize_mutation_for_native_budget(
    item: TagMutationItem,
    *,
    existing_user_strings: Mapping[str, str] | None = None,
) -> TagMutationItem:
    cleaned: dict[str, str] = {}
    for k, v in item.user_strings.items():
        ks = str(k or "").strip()
        vs = str(v or "")
        if not ks or not vs:
            continue
        if len(vs.encode("utf-8")) > MAX_VALUE_BYTES:
            # Never split a multi-byte UTF-8 sequence or silently alter reserved keys
            if ks.startswith("rook:"):
                raise LiveBridgeError(
                    "budget_exceeded",
                    f"Reserved key {ks!r} exceeds {MAX_VALUE_BYTES} UTF-8 byte budget on {item.object_id}.",
                )
            encoded = vs.encode("utf-8")[: MAX_VALUE_BYTES - 3]
            vs = encoded.decode("utf-8", errors="ignore") + "..."
        cleaned[ks] = vs

    projected = dict(existing_user_strings or {})
    for dk in item.delete_keys:
        projected.pop(dk, None)
    projected.update(cleaned)
    rook_keys = [k for k in projected if k.startswith("rook:")]
    if len(rook_keys) > MAX_ROOK_KEYS:
        raise LiveBridgeError(
            "budget_exceeded",
            f"Object {item.object_id} would exceed {MAX_ROOK_KEYS} reserved rook:* keys.",
        )
    # Match UserTextHandler.cpp:1371 verbatim: count ONLY rook:* keys plus newly written keys
    total_bytes = sum(
        len(k.encode("utf-8")) + len(v.encode("utf-8"))
        for k, v in projected.items()
        if k.startswith("rook:") or k in cleaned
    )
    if total_bytes > MAX_TOTAL_BYTES:
        raise LiveBridgeError(
            "budget_exceeded",
            f"Object {item.object_id} would exceed {MAX_TOTAL_BYTES} byte UserStrings budget ({total_bytes}B).",
        )
    return TagMutationItem(object_id=item.object_id, user_strings=cleaned, delete_keys=item.delete_keys)


async def apply_tag_mutations_async(
    call_rhino: CallRhinoAsync,
    *,
    document_serial_number: int,
    mutations: Sequence[TagMutationItem],
    locked_object_ids: set[str] | frozenset[str] = frozenset(),
    existing_user_strings_by_id: Mapping[str, Mapping[str, str]] | None = None,
    host_generation_id: str | None = None,
    undo_description: str = "Rook Reconcile Tag Batch",
    chunk_size: int = BATCH_CHUNK_SIZE,
) -> dict[str, Any]:
    """Filter locked objects, validate UserStrings budgets, and commit atomic chunks."""
    if not mutations:
        return {
            "committed_count": 0,
            "committed_object_ids": [],
            "skipped_locked_ids": [],
            "chunks": 0,
        }

    locked_norm = {normalize_uuid_str(x) or x.lower() for x in locked_object_ids}
    ready: list[TagMutationItem] = []
    skipped_locked_ids: list[str] = []

    for item in mutations:
        oid = normalize_uuid_str(item.object_id) or item.object_id.lower()
        if oid in locked_norm:
            skipped_locked_ids.append(item.object_id)
            continue
        sanitized = _sanitize_mutation_for_native_budget(
            item,
            existing_user_strings=(existing_user_strings_by_id or {}).get(oid),
        )
        if sanitized.user_strings or sanitized.delete_keys:
            ready.append(sanitized)

    if not ready:
        return {
            "committed_count": 0,
            "committed_object_ids": [],
            "skipped_locked_ids": sorted(skipped_locked_ids),
            "chunks": 0,
        }

    step = max(1, min(int(chunk_size), BATCH_CHUNK_SIZE))
    chunks = 0
    committed_ids: list[str] = []
    for idx in range(0, len(ready), step):
        batch = ready[idx : idx + step]
        payload: dict[str, Any] = {
            "documentSerialNumber": int(document_serial_number),
            "undoDescription": undo_description,
            "items": [m.to_wire_dict() for m in batch],
        }
        if host_generation_id:
            payload["expectedHostGenerationId"] = host_generation_id
        resp = await call_rhino("/usertext/object-set-batch", method="POST", data=payload)
        _check_response_ok(resp, action="usertext_object_set_batch")
        chunks += 1
        committed_ids.extend(m.object_id for m in batch)

    return {
        "committed_count": len(committed_ids),
        "committed_object_ids": committed_ids,
        "skipped_locked_ids": sorted(skipped_locked_ids),
        "chunks": chunks,
    }
