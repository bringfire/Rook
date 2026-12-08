"""Semantic element-level version diffing with explicit ambiguity and collision detection."""

from __future__ import annotations

import math
from typing import Any, Iterable, Mapping, Sequence

_UNIT_TO_METERS = {
    "m": 1.0,
    "meter": 1.0,
    "meters": 1.0,
    "cm": 0.01,
    "centimeter": 0.01,
    "centimeters": 0.01,
    "mm": 0.001,
    "millimeter": 0.001,
    "millimeters": 0.001,
    "ft": 0.3048,
    "foot": 0.3048,
    "feet": 0.3048,
    "in": 0.0254,
    "inch": 0.0254,
    "inches": 0.0254,
}

_IGNORED_DIFF_KEYS = frozenset(
    {
        "bundleRowId",
        "legacyObjectId",
        "objectId",
        "versionId",
        "minX",
        "minY",
        "minZ",
        "maxX",
        "maxY",
        "maxZ",
        "units",
    }
)


def _unit_scale_to_meters(units: str | None) -> float | None:
    if not units:
        return None
    return _UNIT_TO_METERS.get(units.strip().lower())


def _extract_centroid_meters(elem: Mapping[str, Any], default_units: str | None) -> tuple[float, float, float] | None:
    keys = ("minX", "minY", "minZ", "maxX", "maxY", "maxZ")
    if not all(k in elem and elem[k] is not None for k in keys):
        return None
    scale = _unit_scale_to_meters(str(elem.get("units") or default_units or ""))
    if scale is None:
        return None
    cx = 0.5 * (float(elem["minX"]) + float(elem["maxX"])) * scale
    cy = 0.5 * (float(elem["minY"]) + float(elem["maxY"])) * scale
    cz = 0.5 * (float(elem["minZ"]) + float(elem["maxZ"])) * scale
    return (cx, cy, cz)


def _index_elements(
    elements: Sequence[Mapping[str, Any]],
) -> tuple[dict[str, Mapping[str, Any]], int, list[str]]:
    indexed: dict[str, Mapping[str, Any]] = {}
    missing_count = 0
    duplicates: list[str] = []
    for elem in elements:
        app_id = elem.get("applicationId")
        if not isinstance(app_id, str) or not app_id.strip():
            missing_count += 1
            continue
        key = app_id.strip()
        if key in indexed:
            if key not in duplicates:
                duplicates.append(key)
            continue
        indexed[key] = elem
    for dup in duplicates:
        indexed.pop(dup, None)
    return indexed, missing_count, duplicates


def _format_element_ref(elem: Mapping[str, Any]) -> dict[str, Any]:
    ref: dict[str, Any] = {"applicationId": elem.get("applicationId")}
    if "bundleRowId" in elem and elem["bundleRowId"] is not None:
        ref["bundleRowId"] = elem["bundleRowId"]
    if "legacyObjectId" in elem and elem["legacyObjectId"] is not None:
        ref["legacyObjectId"] = elem["legacyObjectId"]
    if "speckleType" in elem and elem["speckleType"] is not None:
        ref["speckleType"] = elem["speckleType"]
    return ref


def diff_element_sets(
    base_elements: Sequence[Mapping[str, Any]],
    target_elements: Sequence[Mapping[str, Any]],
    *,
    base_meta: Mapping[str, Any] | None = None,
    target_meta: Mapping[str, Any] | None = None,
    allow_cross_model: bool = False,
) -> dict[str, Any]:
    """Diff two Speckle element sets keyed by `applicationId` with explicit ambiguity checks."""
    base_model = (base_meta or {}).get("modelId")
    target_model = (target_meta or {}).get("modelId")
    cross_model = bool(base_model and target_model and base_model != target_model)
    if cross_model and not allow_cross_model:
        return {
            "ambiguous": True,
            "reason": "cross_model_collision_refused",
            "baseModelId": base_model,
            "targetModelId": target_model,
            "added": [],
            "removed": [],
            "modified": [],
        }

    base_idx, base_missing, base_dups = _index_elements(base_elements)
    target_idx, target_missing, target_dups = _index_elements(target_elements)
    ambiguous = bool(base_missing or target_missing or base_dups or target_dups)

    base_units = (base_meta or {}).get("units")
    target_units = (target_meta or {}).get("units")

    added: list[dict[str, Any]] = []
    removed: list[dict[str, Any]] = []
    modified: list[dict[str, Any]] = []

    for app_id in sorted(set(target_idx) - set(base_idx)):
        added.append(_format_element_ref(target_idx[app_id]))

    for app_id in sorted(set(base_idx) - set(target_idx)):
        removed.append(_format_element_ref(base_idx[app_id]))

    for app_id in sorted(set(base_idx) & set(target_idx)):
        b = base_idx[app_id]
        t = target_idx[app_id]
        prop_deltas: dict[str, dict[str, Any]] = {}
        all_keys = (set(b.keys()) | set(t.keys())) - _IGNORED_DIFF_KEYS
        for k in sorted(all_keys):
            bv = b.get(k)
            tv = t.get(k)
            if bv != tv:
                prop_deltas[k] = {"base": bv, "target": tv}

        bc = _extract_centroid_meters(b, base_units)
        tc = _extract_centroid_meters(t, target_units)
        displacement_m: float | None = None
        if bc is not None and tc is not None:
            dist = math.sqrt(
                (tc[0] - bc[0]) ** 2 + (tc[1] - bc[1]) ** 2 + (tc[2] - bc[2]) ** 2
            )
            if dist > 1e-9:
                displacement_m = round(dist, 6)

        if prop_deltas or displacement_m is not None:
            entry = {
                "applicationId": app_id,
                "baseRef": _format_element_ref(b),
                "targetRef": _format_element_ref(t),
                "propertyDeltas": prop_deltas,
            }
            if displacement_m is not None:
                entry["centroidDisplacementMeters"] = displacement_m
            modified.append(entry)

    return {
        "ambiguous": ambiguous,
        "crossModel": cross_model,
        "ambiguityDetails": {
            "baseMissingApplicationIdCount": base_missing,
            "targetMissingApplicationIdCount": target_missing,
            "baseDuplicateApplicationIds": base_dups,
            "targetDuplicateApplicationIds": target_dups,
        },
        "summary": {
            "addedCount": len(added),
            "removedCount": len(removed),
            "modifiedCount": len(modified),
            "unchangedCount": len(set(base_idx) & set(target_idx)) - len(modified),
        },
        "added": added,
        "removed": removed,
        "modified": modified,
    }
