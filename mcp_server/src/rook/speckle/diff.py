"""Semantic element-level version diffing with explicit ambiguity and bounds checks."""

from __future__ import annotations

import math
import re
from typing import Any, Mapping, Sequence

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
        "properties.rook:bake_time",
        "rook:bake_time",
        "properties.rook:identity_source",
        "rook:identity_source",
        "properties.rook:identity_epoch",
        "rook:identity_epoch",
        "minX",
        "minY",
        "minZ",
        "maxX",
        "maxY",
        "maxZ",
        "units",
    }
)


_STRICT_FLOAT_STR_RE = re.compile(
    r"^[+-]?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$|^[+-]?\.\d+(?:[eE][+-]?\d+)?$"
)


def _is_ignored_diff_key(key: str) -> bool:
    return (
        key in _IGNORED_DIFF_KEYS
        or key.endswith(".rook:bake_time")
        or key.endswith(".rook:identity_source")
        or key.endswith(".rook:identity_epoch")
    )


def _values_equal_for_diff(
    bv: Any,
    tv: Any,
    *,
    rel_tol: float = 1e-6,
    abs_tol: float = 1e-6,
) -> bool:
    """Compare element property values with numeric tolerance for floats while keeping IDs/bools exact."""
    if isinstance(bv, bool) != isinstance(tv, bool):
        return False
    if isinstance(bv, bool):
        return bv == tv
    if isinstance(bv, (int, float)) and isinstance(tv, (int, float)):
        if isinstance(bv, int) and isinstance(tv, int):
            return bv == tv
        fb = float(bv)
        ft = float(tv)
        return math.isfinite(fb) and math.isfinite(ft) and math.isclose(
            fb, ft, rel_tol=rel_tol, abs_tol=abs_tol
        )
    if bv == tv:
        return True
    if isinstance(bv, str) and isinstance(tv, str):
        if not (_STRICT_FLOAT_STR_RE.match(bv) and _STRICT_FLOAT_STR_RE.match(tv)):
            return False
        if not any(ch in bv or ch in tv for ch in (".", "e", "E")):
            return False
        try:
            fb = float(bv)
            ft = float(tv)
        except ValueError:
            return False
        return math.isfinite(fb) and math.isfinite(ft) and math.isclose(
            fb, ft, rel_tol=rel_tol, abs_tol=abs_tol
        )
    return False


def _unit_scale_to_meters(units: str | None) -> float | None:
    if not units:
        return None
    return _UNIT_TO_METERS.get(units.strip().lower())


def _extract_bounds_meters(
    elem: Mapping[str, Any], default_units: str | None
) -> tuple[float, float, float, float, float, float] | None:
    keys = ("minX", "minY", "minZ", "maxX", "maxY", "maxZ")
    if not all(k in elem and elem[k] is not None for k in keys):
        return None
    scale = _unit_scale_to_meters(str(elem.get("units") or default_units or ""))
    if scale is None:
        return None
    return (
        float(elem["minX"]) * scale,
        float(elem["minY"]) * scale,
        float(elem["minZ"]) * scale,
        float(elem["maxX"]) * scale,
        float(elem["maxY"]) * scale,
        float(elem["maxZ"]) * scale,
    )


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
    base_truncated: bool = False,
    target_truncated: bool = False,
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
            "incomplete": base_truncated or target_truncated,
            "definitive": False,
            "added": [],
            "removed": [],
            "modified": [],
        }

    base_idx, base_missing, base_dups = _index_elements(base_elements)
    target_idx, target_missing, target_dups = _index_elements(target_elements)

    # Exclude any ID that was duplicated on EITHER side from both sides so duplicates
    # never produce false `added` or `removed` entries.
    ambiguous_ids = set(base_dups) | set(target_dups)
    for amb_id in ambiguous_ids:
        base_idx.pop(amb_id, None)
        target_idx.pop(amb_id, None)

    ambiguous = bool(base_missing or target_missing or ambiguous_ids)
    truncated_sides = [
        side
        for side, flag in (("base", base_truncated), ("target", target_truncated))
        if flag
    ]

    base_units = (base_meta or {}).get("units")
    target_units = (target_meta or {}).get("units")

    added: list[dict[str, Any]] = []
    removed: list[dict[str, Any]] = []
    modified: list[dict[str, Any]] = []

    for app_id in sorted(set(target_idx) - set(base_idx)):
        added.append(_format_element_ref(target_idx[app_id]))

    for app_id in sorted(set(base_idx) - set(target_idx)):
        removed.append(_format_element_ref(base_idx[app_id]))

    geometry_compared_count = 0
    geometry_unavailable_count = 0
    for app_id in sorted(set(base_idx) & set(target_idx)):
        b = base_idx[app_id]
        t = target_idx[app_id]
        prop_deltas: dict[str, dict[str, Any]] = {}
        all_keys = {k for k in (set(b.keys()) | set(t.keys())) if not _is_ignored_diff_key(k)}
        for k in sorted(all_keys):
            bv = b.get(k)
            tv = t.get(k)
            if not _values_equal_for_diff(bv, tv):
                prop_deltas[k] = {"base": bv, "target": tv}

        b_cid = str(b.get("legacyObjectId") or "").strip()
        t_cid = str(t.get("legacyObjectId") or "").strip()
        content_id_changed = bool(b_cid and t_cid and b_cid != t_cid)

        bb = _extract_bounds_meters(b, base_units)
        tb = _extract_bounds_meters(t, target_units)
        displacement_m: float | None = None
        bounds_changed = False
        bounds_delta: dict[str, float] | None = None
        if bb is not None and tb is not None:
            geometry_compared_count += 1
            bc = (0.5 * (bb[0] + bb[3]), 0.5 * (bb[1] + bb[4]), 0.5 * (bb[2] + bb[5]))
            tc = (0.5 * (tb[0] + tb[3]), 0.5 * (tb[1] + tb[4]), 0.5 * (tb[2] + tb[5]))
            dist = math.sqrt(
                (tc[0] - bc[0]) ** 2 + (tc[1] - bc[1]) ** 2 + (tc[2] - bc[2]) ** 2
            )
            deltas = [round(tb[i] - bb[i], 6) for i in range(6)]
            if any(abs(d) > 1e-9 for d in deltas):
                bounds_changed = True
                bounds_delta = dict(
                    zip(("minX", "minY", "minZ", "maxX", "maxY", "maxZ"), deltas)
                )
            rounded_dist = round(dist, 6)
            if bounds_changed and rounded_dist > 0.0:
                displacement_m = rounded_dist
        else:
            geometry_unavailable_count += 1

        if prop_deltas or content_id_changed or displacement_m is not None or bounds_changed:
            entry: dict[str, Any] = {
                "applicationId": app_id,
                "baseRef": _format_element_ref(b),
                "targetRef": _format_element_ref(t),
                "propertyDeltas": prop_deltas,
                "boundsChanged": bounds_changed,
            }
            if content_id_changed:
                entry["contentIdChanged"] = True
            if displacement_m is not None:
                entry["centroidDisplacementMeters"] = displacement_m
            if bounds_delta is not None:
                entry["boundsDeltaMeters"] = bounds_delta
            modified.append(entry)

    if geometry_unavailable_count == 0:
        geometry_state = "complete"
    elif geometry_compared_count > 0:
        geometry_state = "partial"
    else:
        geometry_state = "unavailable"

    incompleteness_reasons: list[str] = []
    if base_truncated:
        incompleteness_reasons.append("truncated_base")
    if target_truncated:
        incompleteness_reasons.append("truncated_target")
    if geometry_unavailable_count > 0:
        incompleteness_reasons.append("geometry_not_compared")

    incomplete = bool(incompleteness_reasons)

    return {
        "ambiguous": ambiguous,
        "incomplete": incomplete,
        "definitive": not ambiguous and not incomplete,
        "incompletenessReasons": incompleteness_reasons,
        "geometryComparisonState": geometry_state,
        "truncatedSides": truncated_sides,
        "crossModel": cross_model,
        "ambiguityDetails": {
            "baseMissingApplicationIdCount": base_missing,
            "targetMissingApplicationIdCount": target_missing,
            "baseDuplicateApplicationIds": sorted(base_dups),
            "targetDuplicateApplicationIds": sorted(target_dups),
            "excludedAmbiguousIds": sorted(ambiguous_ids),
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
