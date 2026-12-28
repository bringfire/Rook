"""Typed dataclasses for Rook 2.0 Pillar 1 correspondence and lineage tracking."""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Any, Mapping, Sequence

from .constants import (
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    normalize_uuid_str,
    parse_derived_from,
)


@dataclass(frozen=True, slots=True)
class ShapeMetrics:
    bbox_min: tuple[float, float, float]
    bbox_max: tuple[float, float, float]
    area: float | None = None
    volume: float | None = None
    edge_length: float | None = None

    @property
    def is_valid(self) -> bool:
        return all(
            math.isfinite(self.bbox_min[i])
            and math.isfinite(self.bbox_max[i])
            and self.bbox_max[i] >= self.bbox_min[i]
            for i in range(3)
        )

    @property
    def centroid(self) -> tuple[float, float, float]:
        return (
            0.5 * (self.bbox_min[0] + self.bbox_max[0]),
            0.5 * (self.bbox_min[1] + self.bbox_max[1]),
            0.5 * (self.bbox_min[2] + self.bbox_max[2]),
        )

    @property
    def extents(self) -> tuple[float, float, float]:
        return (
            max(0.0, self.bbox_max[0] - self.bbox_min[0]),
            max(0.0, self.bbox_max[1] - self.bbox_min[1]),
            max(0.0, self.bbox_max[2] - self.bbox_min[2]),
        )

    @property
    def diagonal(self) -> float:
        dx, dy, dz = self.extents
        return math.sqrt(dx * dx + dy * dy + dz * dz)

    def bbox_iou(self, other: ShapeMetrics) -> float:
        ix = max(0.0, min(self.bbox_max[0], other.bbox_max[0]) - max(self.bbox_min[0], other.bbox_min[0]))
        iy = max(0.0, min(self.bbox_max[1], other.bbox_max[1]) - max(self.bbox_min[1], other.bbox_min[1]))
        iz = max(0.0, min(self.bbox_max[2], other.bbox_max[2]) - max(self.bbox_min[2], other.bbox_min[2]))
        inter = ix * iy * iz
        if inter <= 0.0:
            # Handle planar/1D degenerate bboxes by falling back to 2D projected area IoU when thin in one axis
            a_ext = self.extents
            b_ext = other.extents
            axes = [i for i in range(3) if a_ext[i] > 1e-6 or b_ext[i] > 1e-6]
            if len(axes) == 2:
                i0, i1 = axes
                ia = (
                    max(0.0, min(self.bbox_max[i0], other.bbox_max[i0]) - max(self.bbox_min[i0], other.bbox_min[i0]))
                    * max(0.0, min(self.bbox_max[i1], other.bbox_max[i1]) - max(self.bbox_min[i1], other.bbox_min[i1]))
                )
                ua = (a_ext[i0] * a_ext[i1]) + (b_ext[i0] * b_ext[i1]) - ia
                return ia / ua if ua > 1e-12 else 0.0
            return 0.0
        ax, ay, az = self.extents
        bx, by, bz = other.extents
        union = ax * ay * az + bx * by * bz - inter
        return inter / union if union > 1e-12 else 0.0

    def overlaps_expanded(self, other: ShapeMetrics, padding: float) -> bool:
        for i in range(3):
            if self.bbox_max[i] + padding < other.bbox_min[i]:
                return False
            if other.bbox_max[i] + padding < self.bbox_min[i]:
                return False
        return True

    def union_with(self, other: ShapeMetrics) -> ShapeMetrics:
        return ShapeMetrics(
            bbox_min=(
                min(self.bbox_min[0], other.bbox_min[0]),
                min(self.bbox_min[1], other.bbox_min[1]),
                min(self.bbox_min[2], other.bbox_min[2]),
            ),
            bbox_max=(
                max(self.bbox_max[0], other.bbox_max[0]),
                max(self.bbox_max[1], other.bbox_max[1]),
                max(self.bbox_max[2], other.bbox_max[2]),
            ),
        )


@dataclass(frozen=True, slots=True)
class CanonicalSnapshotRecord:
    canonical_id: str
    rhino_object_guid: str | None = None
    geometry_type: str = "Unknown"
    layer_path: str = ""
    shape: ShapeMetrics | None = None
    subsystem: str = ""
    role: str = ""
    category: str = ""
    material_intent: str = ""
    clearance_rule: str = ""
    design_option: str = ""
    field_note: str | None = None
    identity_source: str | None = None
    identity_epoch: int | None = None
    derived_from: tuple[str, ...] = ()
    ordinal_index: float | None = None
    geometry_hash: str | None = None
    bake_object_guid: str | None = None
    user_strings: Mapping[str, str] = field(default_factory=dict)
    block_name: str = ""
    obb_extents: tuple[float, float, float] | None = None
    obb_pitch_deg: float | None = None
    obb_normal_pitch_deg: float | None = None
    obb_yaw_deg: float | None = None
    obb_volume: float | None = None
    is_solid: bool | None = None
    is_closed: bool | None = None
    planar_face_ratio: float | None = None
    curved_face_ratio: float | None = None
    obb_idef_truncated: bool = False
    topo_idef_truncated: bool = False
    # Native `bboxMethod` of `shape`. Empty for baselines saved before native
    # reported one, when every box was the untrimmed, larger one.
    bbox_method: str = ""

    @property
    def semantic_class_key(self) -> tuple[str, str, str]:
        if self.subsystem or self.role:
            return (self.subsystem, self.role, "")
        return ("", "", f"{self.layer_path}::{self.geometry_type}")

    @classmethod
    def from_user_strings_and_bounds(
        cls,
        *,
        live_guid: str,
        geometry_type: str,
        layer_path: str,
        bbox_min: Sequence[float] | None,
        bbox_max: Sequence[float] | None,
        user_strings: Mapping[str, str],
        area: float | None = None,
        volume: float | None = None,
        geometry_hash: str | None = None,
        bake_object_guid: str | None = None,
    ) -> CanonicalSnapshotRecord:
        norm_live = normalize_uuid_str(live_guid) or live_guid.strip().lower()
        norm_canonical = normalize_uuid_str(user_strings.get(KEY_CANONICAL_ID)) or norm_live
        epoch_raw = user_strings.get(KEY_IDENTITY_EPOCH)
        epoch: int | None = None
        if isinstance(epoch_raw, str) and epoch_raw.strip().isdigit():
            epoch = int(epoch_raw.strip())
        shape: ShapeMetrics | None = None
        if (
            bbox_min is not None
            and bbox_max is not None
            and len(bbox_min) == 3
            and len(bbox_max) == 3
        ):
            shape = ShapeMetrics(
                bbox_min=(float(bbox_min[0]), float(bbox_min[1]), float(bbox_min[2])),
                bbox_max=(float(bbox_max[0]), float(bbox_max[1]), float(bbox_max[2])),
                area=area,
                volume=volume,
            )
        return cls(
            canonical_id=norm_canonical,
            rhino_object_guid=norm_live,
            geometry_type=geometry_type,
            layer_path=layer_path,
            shape=shape,
            subsystem=user_strings.get("subsystem", ""),
            role=user_strings.get("role", ""),
            category=user_strings.get("category", ""),
            material_intent=user_strings.get("material_intent", ""),
            clearance_rule=user_strings.get("clearance_rule", ""),
            design_option=user_strings.get("design_option", ""),
            field_note=user_strings.get(KEY_FIELD_NOTE),
            identity_source=user_strings.get(KEY_IDENTITY_SOURCE),
            identity_epoch=epoch,
            derived_from=parse_derived_from(user_strings.get(KEY_DERIVED_FROM)),
            geometry_hash=geometry_hash,
            bake_object_guid=normalize_uuid_str(bake_object_guid),
            user_strings=dict(user_strings),
        )


@dataclass(frozen=True, slots=True)
class LineageObjectSummary:
    uuid: str
    geometry_type: str = "Unknown"
    bbox_min: tuple[float, float, float] | None = None
    bbox_max: tuple[float, float, float] | None = None
    layer_path: str = ""
    user_strings: dict[str, str] = field(default_factory=dict)

    @property
    def shape(self) -> ShapeMetrics | None:
        if self.bbox_min is None or self.bbox_max is None:
            return None
        return ShapeMetrics(bbox_min=self.bbox_min, bbox_max=self.bbox_max)

    @classmethod
    def from_json(cls, data: Mapping[str, Any]) -> LineageObjectSummary:
        raw_min = data.get("bboxMin")
        raw_max = data.get("bboxMax")
        bmin: tuple[float, float, float] | None = None
        bmax: tuple[float, float, float] | None = None
        if (
            data.get("bboxValid", True)
            and isinstance(raw_min, Sequence)
            and isinstance(raw_max, Sequence)
            and len(raw_min) == 3
            and len(raw_max) == 3
        ):
            bmin = (float(raw_min[0]), float(raw_min[1]), float(raw_min[2]))
            bmax = (float(raw_max[0]), float(raw_max[1]), float(raw_max[2]))
        raw_us = data.get("userStrings")
        us: dict[str, str] = {}
        if isinstance(raw_us, Mapping):
            for k, v in raw_us.items():
                if isinstance(k, str) and isinstance(v, str):
                    us[k] = v
        raw_uuid = str(data.get("uuid") or "").strip().lower()
        return cls(
            uuid=normalize_uuid_str(raw_uuid) or raw_uuid,
            geometry_type=str(data.get("geometryType") or "Unknown"),
            bbox_min=bmin,
            bbox_max=bmax,
            layer_path=str(data.get("layerPath") or ""),
            user_strings=us,
        )


@dataclass(frozen=True, slots=True)
class LineageReplaceRecord:
    old_object: LineageObjectSummary
    new_object: LineageObjectSummary


@dataclass(frozen=True, slots=True)
class LineageFrame:
    seq: int
    doc_sn: int
    timestamp: str
    source: str
    command_name: str
    undo_record_serials: tuple[int, ...] = ()
    reverted_by_undo: bool = False
    truncated: bool = False
    deleted: tuple[LineageObjectSummary, ...] = ()
    added: tuple[LineageObjectSummary, ...] = ()
    undeleted: tuple[LineageObjectSummary, ...] = ()
    replaced: tuple[LineageReplaceRecord, ...] = ()

    @classmethod
    def from_json(cls, data: Mapping[str, Any]) -> LineageFrame:
        return cls(
            seq=int(data.get("seq", 0)),
            doc_sn=int(data.get("documentSerialNumber", 0)),
            timestamp=str(data.get("timestamp") or ""),
            source=str(data.get("source") or "user"),
            command_name=str(data.get("commandName") or ""),
            undo_record_serials=tuple(int(x) for x in (data.get("undoRecordSerials") or ())),
            reverted_by_undo=bool(data.get("revertedByUndo", False)),
            truncated=bool(data.get("truncated", False)),
            deleted=tuple(LineageObjectSummary.from_json(o) for o in (data.get("deleted") or ())),
            added=tuple(LineageObjectSummary.from_json(o) for o in (data.get("added") or ())),
            undeleted=tuple(LineageObjectSummary.from_json(o) for o in (data.get("undeleted") or ())),
            replaced=tuple(
                LineageReplaceRecord(
                    old_object=LineageObjectSummary.from_json(r["oldObject"]),
                    new_object=LineageObjectSummary.from_json(r["newObject"]),
                )
                for r in (data.get("replaced") or ())
            ),
        )


@dataclass(frozen=True, slots=True)
class TagMutationItem:
    object_id: str
    user_strings: dict[str, str] = field(default_factory=dict)
    delete_keys: tuple[str, ...] = ()

    def to_wire_dict(self) -> dict[str, Any]:
        payload: dict[str, Any] = {"id": self.object_id}
        if self.user_strings:
            payload["userStrings"] = dict(self.user_strings)
        if self.delete_keys:
            payload["deleteKeys"] = list(self.delete_keys)
        return payload


@dataclass(frozen=True, slots=True)
class MatchCandidate:
    before_canonical_id: str
    cost: float
    score: float
    bbox_iou: float
    centroid_dist_norm: float
    shape_log_ratio: float
    reason: str


@dataclass(frozen=True, slots=True)
class MatchOutcome:
    after_uuid: str
    canonical_id: str
    identity_source: str
    before_canonical_id: str | None = None
    derived_from: tuple[str, ...] = ()
    carried_field_note: str | None = None
    stripped_field_note: bool = False
    stripped_provenance: bool = False
    reason: str = ""


@dataclass(frozen=True, slots=True)
class UnresolvedCluster:
    after_uuids: tuple[str, ...]
    before_canonical_ids: tuple[str, ...]
    kind: str  # "symmetric_cluster" | "ambiguous_shift" | "truncated_lineage"
    reason: str
    shortlist: dict[str, list[MatchCandidate]] = field(default_factory=dict)


@dataclass(slots=True)
class ReconcileReport:
    matched: list[MatchOutcome] = field(default_factory=list)
    unchanged_ids: list[str] = field(default_factory=list)
    copy_minted: list[MatchOutcome] = field(default_factory=list)
    new_minted: list[MatchOutcome] = field(default_factory=list)
    removed_canonical_ids: list[str] = field(default_factory=list)
    unresolved: list[UnresolvedCluster] = field(default_factory=list)
    mutations: list[TagMutationItem] = field(default_factory=list)
    counts_by_source: dict[str, int] = field(default_factory=dict)
    warning_notes: list[str] = field(default_factory=list)
