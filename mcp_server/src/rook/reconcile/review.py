"""Edge Case #3: Human Cognitive-Load review session, triage, 3D overlay, and zero-LLM commit."""

from __future__ import annotations

import hashlib
import json
import math
import os
import tempfile
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping, Sequence

from ..decisions.diff_renderer import render_three_view_diff_png
from ..decisions.models import ConfirmationProposal
from ..speckle.paths import (
    SpecklePathError,
    assert_contained_path,
    assert_not_existing_reparse_leaf,
    atomic_write_json,
    ensure_contained_dir,
    read_json_file,
)
from .baseline import load_local_snapshot, save_local_snapshot
from .constants import (
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_GH2_BAKE_TIME,
    KEY_GH2_PROVENANCE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    mint_canonical_uuid,
    normalize_uuid_str,
    parse_derived_from,
)
from .engine import _build_mutation_for_outcome
from .live_bridge import (
    CallRhinoAsync,
    LiveBridgeError,
    LiveSceneSnapshot,
    _check_response_ok,
    apply_tag_mutations_async,
    capture_live_rhino_snapshot,
    fetch_lineage_frames,
)
from .models import CanonicalSnapshotRecord, MatchOutcome, ReconcileReport, ShapeMetrics, TagMutationItem

REVIEW_SCHEMA_VERSION = 1
MAX_REVIEW_DIFFS = 50
MAX_BADGE_UTF8_BYTES = 96
BBOX_DRIFT_TOL_M = 1e-5
# The sizes that POST /viewport takes.
CAPTURE_MIN_PX, CAPTURE_MAX_PX = 100, 4000

RISK_TIER_ORDER: tuple[str, ...] = (
    "critical_field_note",
    "topology_change",
    "ambiguous_sibling",
    "routine_proposal",
)
_RISK_RANK: dict[str, int] = {tier: idx for idx, tier in enumerate(RISK_TIER_ORDER)}

_GH2_PROVENANCE_KEY = KEY_GH2_PROVENANCE
_GH2_BAKE_TIME_KEY = KEY_GH2_BAKE_TIME
_GH2_IDENTITY_SOURCE_KEY = KEY_IDENTITY_SOURCE


# ---------------------------------------------------------------------------
# Risk-tier triage & plain-language copy
# ---------------------------------------------------------------------------


def classify_risk_tier(prop: ConfirmationProposal) -> str:
    """Assign exactly one deterministic risk tier in strict priority order."""
    if prop.has_field_note_conflict:
        return "critical_field_note"
    if prop.is_topology_change:
        return "topology_change"
    if (
        prop.selected_option == "ESCALATE"
        or not prop.proposed_canonical_id
        or (prop.runner_up_margin is not None and prop.runner_up_margin < 0.15)
        or (len(prop.candidate_canonical_ids) > 1 and prop.probability < 0.70)
    ):
        return "ambiguous_sibling"
    return "routine_proposal"


def _centroid_dist_m(
    a_min: Sequence[float] | None,
    a_max: Sequence[float] | None,
    b_min: Sequence[float] | None,
    b_max: Sequence[float] | None,
) -> float | None:
    if not (a_min and a_max and b_min and b_max):
        return None
    if not (len(a_min) == len(a_max) == len(b_min) == len(b_max) == 3):
        return None
    ac = (0.5 * (a_min[0] + a_max[0]), 0.5 * (a_min[1] + a_max[1]), 0.5 * (a_min[2] + a_max[2]))
    bc = (0.5 * (b_min[0] + b_max[0]), 0.5 * (b_min[1] + b_max[1]), 0.5 * (b_min[2] + b_max[2]))
    d = math.sqrt((ac[0] - bc[0]) ** 2 + (ac[1] - bc[1]) ** 2 + (ac[2] - bc[2]) ** 2)
    return d if math.isfinite(d) else None


def build_plain_language_summary(
    *,
    risk_tier: str,
    after_role: str,
    after_geometry_type: str,
    selected_option: str | None,
    candidate_count: int,
    probability: float,
    shift_dist_m: float | None,
    has_field_note_conflict: bool,
    is_topology_change: bool,
) -> tuple[str, str]:
    """Return `(summary_line, why_needs_review)` in plain architectural English."""
    subject = (after_role or after_geometry_type or "Element").replace("_", " ").strip().capitalize()
    shift_part = f" — shifted {shift_dist_m:.2f} m" if shift_dist_m is not None and shift_dist_m >= 0.005 else ""
    target_part = f" ({selected_option})" if selected_option and selected_option != "ESCALATE" else ""

    if risk_tier == "critical_field_note":
        summary = f"{subject} overlaps a prior element with a field note{target_part}{shift_part}"
        why = "A prior candidate carries a field note that cannot be dropped or copied silently; choose carry_field_note=true or false."
    elif risk_tier == "topology_change":
        summary = f"{subject} changed shape or split/merged{target_part}{shift_part}"
        why = "Geometry proportions or topology changed enough that identity should be confirmed before updating tracking IDs."
    elif risk_tier == "ambiguous_sibling":
        if candidate_count > 1:
            summary = f"{subject} could match {candidate_count} nearby prior elements{shift_part}"
        else:
            summary = f"{subject} has uncertain match evidence{shift_part}"
        why = "Competing nearby candidates or low confidence prevented an automatic match; inspect in 3D and confirm which element it represents."
    else:
        pct = round(max(0.0, min(1.0, probability)) * 100.0)
        summary = f"{subject} likely matches {selected_option or 'prior element'} ({pct}% confidence){shift_part}"
        why = "No field-note conflict or topology change detected, but confidence fell slightly below the automatic-merge threshold."

    if has_field_note_conflict and risk_tier != "critical_field_note":
        why += " Includes a field-note conflict."
    if is_topology_change and risk_tier != "topology_change":
        why += " Includes a topology change."
    return summary, why


# ---------------------------------------------------------------------------
# Ecosystem Readiness Summary (`coordination_status`)
# ---------------------------------------------------------------------------


def _is_gh2_tracked_record(rec: CanonicalSnapshotRecord) -> bool:
    if rec.bake_object_guid:
        return True
    if rec.identity_source == "gh2_bake_slot":
        return True
    us = rec.user_strings
    if us.get(_GH2_IDENTITY_SOURCE_KEY) == "gh2_bake_slot":
        return True
    if _GH2_PROVENANCE_KEY in us or _GH2_BAKE_TIME_KEY in us:
        return True
    return False


def build_coordination_status(
    live: LiveSceneSnapshot,
    *,
    baseline_source: str,
    epoch: int | None,
    ready_for_publish: bool,
) -> dict[str, Any]:
    """Zero-extra-latency cross-ecosystem status summary from already-captured snapshot signals."""
    gh2_count = sum(1 for rec in live.records if _is_gh2_tracked_record(rec))
    return {
        "rhino": {
            "document_name": live.document_name,
            "units": live.units,
            "object_count": len(live.records),
            "locked_count": len(live.locked_object_ids),
            "host_generation_id": live.host_generation_id,
        },
        "gh2": {
            "tracked_object_count": gh2_count,
            "status": "linked" if gh2_count > 0 else "none",
        },
        "speckle": {
            "baseline_source": baseline_source,
            "epoch": epoch,
            "ready_for_publish": bool(ready_for_publish),
        },
        "revit": {
            "has_datums": bool(live.revit_datums),
            "datum_count": len(live.revit_datums),
        },
    }


# ---------------------------------------------------------------------------
# Coordinate scaling & OBB/AABB 8-corner geometry
# ---------------------------------------------------------------------------


def meters_to_doc_units(pt: Sequence[float], unit_scale: float) -> list[float]:
    """Convert a 3D point from meters into Rhino document units (`1.0 / unit_scale`)."""
    if not math.isfinite(unit_scale) or unit_scale <= 0.0:
        raise LiveBridgeError(
            "unsupported_model_units",
            f"Invalid unit_scale {unit_scale!r}; cannot convert overlay coordinates safely.",
        )
    if len(pt) != 3 or not all(math.isfinite(float(v)) for v in pt):
        raise ValueError(f"Expected 3 finite coordinates, got {pt!r}")
    factor = 1.0 / float(unit_scale)
    return [float(pt[0]) * factor, float(pt[1]) * factor, float(pt[2]) * factor]


def _vec3_norm(v: Sequence[float]) -> float:
    return math.sqrt(float(v[0]) ** 2 + float(v[1]) ** 2 + float(v[2]) ** 2)


def _vec3_unit(v: Sequence[float]) -> tuple[float, float, float] | None:
    if len(v) != 3:
        return None
    try:
        x, y, z = float(v[0]), float(v[1]), float(v[2])
    except (TypeError, ValueError):
        return None
    if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
        return None
    n = math.sqrt(x * x + y * y + z * z)
    if n <= 1e-6 or not math.isfinite(n):
        return None
    return (x / n, y / n, z / n)


def _vec3_cross(a: tuple[float, float, float], b: tuple[float, float, float]) -> tuple[float, float, float]:
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def _vec3_dot(a: tuple[float, float, float], b: tuple[float, float, float]) -> float:
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def _aabb_corners_m(bmin: Sequence[float], bmax: Sequence[float]) -> list[tuple[float, float, float]]:
    """Standard 8 corners matching `kBoxEdges`: 0..3 bottom CCW, 4..7 top CCW."""
    x0, y0, z0 = float(bmin[0]), float(bmin[1]), float(bmin[2])
    x1, y1, z1 = float(bmax[0]), float(bmax[1]), float(bmax[2])
    return [
        (x0, y0, z0),
        (x1, y0, z0),
        (x1, y1, z0),
        (x0, y1, z0),
        (x0, y0, z1),
        (x1, y0, z1),
        (x1, y1, z1),
        (x0, y1, z1),
    ]


def build_ghost_box_corners_m(
    bbox_min: Sequence[float],
    bbox_max: Sequence[float],
    *,
    obb_extents: Sequence[float] | None = None,
    obb_primary_axis: Sequence[float] | None = None,
    obb_normal_axis: Sequence[float] | None = None,
) -> list[tuple[float, float, float]]:
    """Return 8 ghost-box corners in meters.

    Reconstructs an oriented 3D box **only** when orthogonal unit axis vectors
    (`primaryAxis`, `normalAxis`) and ascending positive `obb_extents`
    `(d_min, d_mid, d_max)` are supplied. Falls back deterministically to AABB
    corners otherwise (scalar polar yaw/pitch angles in `CSceneGraph` are
    canonicalized and cannot recover full 3D orientation).
    """
    if obb_extents and obb_primary_axis and obb_normal_axis and len(obb_extents) == 3:
        try:
            d_min, d_mid, d_max = (float(obb_extents[0]), float(obb_extents[1]), float(obb_extents[2]))
        except (TypeError, ValueError):
            d_min = d_mid = d_max = -1.0
        u_p = _vec3_unit(obb_primary_axis)
        u_n = _vec3_unit(obb_normal_axis)
        if (
            u_p is not None
            and u_n is not None
            and all(math.isfinite(d) and d > 0.0 for d in (d_min, d_mid, d_max))
            and abs(_vec3_dot(u_p, u_n)) < 0.15
        ):
            u_m_raw = _vec3_cross(u_n, u_p)
            u_m = _vec3_unit(u_m_raw)
            if u_m is not None:
                # Re-orthogonalize u_n against (u_p, u_m) for exact right-handed box frame.
                u_n_ortho = _vec3_unit(_vec3_cross(u_p, u_m))
                if u_n_ortho is not None:
                    cx = 0.5 * (float(bbox_min[0]) + float(bbox_max[0]))
                    cy = 0.5 * (float(bbox_min[1]) + float(bbox_max[1]))
                    cz = 0.5 * (float(bbox_min[2]) + float(bbox_max[2]))
                    hp = 0.5 * d_max
                    hm = 0.5 * d_mid
                    hn = 0.5 * d_min

                    def _pt(sp: float, sm: float, sn: float) -> tuple[float, float, float]:
                        return (
                            cx + sp * hp * u_p[0] + sm * hm * u_m[0] + sn * hn * u_n_ortho[0],
                            cy + sp * hp * u_p[1] + sm * hm * u_m[1] + sn * hn * u_n_ortho[1],
                            cz + sp * hp * u_p[2] + sm * hm * u_m[2] + sn * hn * u_n_ortho[2],
                        )

                    corners = [
                        _pt(-1.0, -1.0, -1.0),
                        _pt(+1.0, -1.0, -1.0),
                        _pt(+1.0, +1.0, -1.0),
                        _pt(-1.0, +1.0, -1.0),
                        _pt(-1.0, -1.0, +1.0),
                        _pt(+1.0, -1.0, +1.0),
                        _pt(+1.0, +1.0, +1.0),
                        _pt(-1.0, +1.0, +1.0),
                    ]
                    if all(math.isfinite(c) for p in corners for c in p):
                        return corners

    return _aabb_corners_m(bbox_min, bbox_max)


def _truncate_utf8(text: str, max_bytes: int = MAX_BADGE_UTF8_BYTES) -> str:
    raw = text.encode("utf-8")
    if len(raw) <= max_bytes:
        return text
    clipped = raw[: max(0, max_bytes - 3)].decode("utf-8", errors="ignore")
    return f"{clipped}..."


def build_overlay_payload_with_meta(
    item: Mapping[str, Any],
    *,
    document_serial_number: int,
    unit_scale: float,
    frame_camera: bool = True,
) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    """Build doc-unit `POST /reconcile/overlay/show` payload + omitted far-candidate metadata."""
    boxes: list[dict[str, Any]] = []
    lines: list[dict[str, Any]] = []
    badges: list[dict[str, Any]] = []
    omitted_far_candidates: list[dict[str, Any]] = []

    after_bounds = item.get("after_bounds_m")
    after_centroid_m: tuple[float, float, float] | None = None
    target_bounds_doc: dict[str, list[float]] | None = None
    target_z_max_m: float | None = None
    local_radius_m: float | None = None
    if isinstance(after_bounds, Mapping):
        amin = after_bounds.get("min")
        amax = after_bounds.get("max")
        if isinstance(amin, Sequence) and isinstance(amax, Sequence) and len(amin) == 3 and len(amax) == 3:
            target_z_max_m = float(amax[2])
            after_centroid_m = (
                0.5 * (float(amin[0]) + float(amax[0])),
                0.5 * (float(amin[1]) + float(amax[1])),
                0.5 * (float(amin[2]) + float(amax[2])),
            )
            dx = float(amax[0]) - float(amin[0])
            dy = float(amax[1]) - float(amin[1])
            dz = float(amax[2]) - float(amin[2])
            target_diag_m = math.sqrt(dx * dx + dy * dy + dz * dz)
            local_radius_m = min(10.0, max(5.0, 1.5 * target_diag_m))
            target_bounds_doc = {
                "min": meters_to_doc_units(amin, unit_scale),
                "max": meters_to_doc_units(amax, unit_scale),
            }

    proposed_cid = item.get("proposed_canonical_id")
    raw_cands = list((item.get("candidates") or [])[:32])

    # Precompute valid candidate centroids & distances to pick a deterministic primary candidate.
    cand_entries: list[tuple[int, Mapping[str, Any], tuple[float, float, float], float | None]] = []
    for c_idx, cand in enumerate(raw_cands):
        bmin = cand.get("bbox_min_m")
        bmax = cand.get("bbox_max_m")
        if not (isinstance(bmin, Sequence) and isinstance(bmax, Sequence) and len(bmin) == 3 and len(bmax) == 3):
            continue
        cc_m = (
            0.5 * (float(bmin[0]) + float(bmax[0])),
            0.5 * (float(bmin[1]) + float(bmax[1])),
            0.5 * (float(bmin[2]) + float(bmax[2])),
        )
        dist_m: float | None = None
        if after_centroid_m is not None:
            dist_m = math.sqrt(
                (after_centroid_m[0] - cc_m[0]) ** 2
                + (after_centroid_m[1] - cc_m[1]) ** 2
                + (after_centroid_m[2] - cc_m[2]) ** 2
            )
        cand_entries.append((c_idx, cand, cc_m, dist_m))

    primary_idx: int | None = None
    if proposed_cid:
        for c_idx, cand, _cc, _d in cand_entries:
            if cand.get("canonical_id") == proposed_cid:
                primary_idx = c_idx
                break
    if primary_idx is None and cand_entries:
        with_dist = [(d, c_idx) for c_idx, _c, _cc, d in cand_entries if d is not None]
        if with_dist:
            with_dist.sort(key=lambda pair: (pair[0], pair[1]))
            primary_idx = with_dist[0][1]
        else:
            primary_idx = cand_entries[0][0]

    included_idx = 0
    for c_idx, cand, cc_m, dist_m in cand_entries:
        bmin = cand["bbox_min_m"]
        bmax = cand["bbox_max_m"]
        is_proposed = bool(proposed_cid and cand.get("canonical_id") == proposed_cid)
        is_primary = c_idx == primary_idx
        raw_lbl = str(cand.get("label") or "C?")

        if (
            not is_primary
            and local_radius_m is not None
            and dist_m is not None
            and dist_m > local_radius_m
        ):
            omitted_far_candidates.append(
                {
                    "label": raw_lbl,
                    "canonical_id": str(cand.get("canonical_id") or ""),
                    "dist_m": round(dist_m, 2),
                }
            )
            continue

        has_fn = bool(cand.get("has_field_note"))
        corners_m = build_ghost_box_corners_m(
            bmin,
            bmax,
            obb_extents=cand.get("obb_extents"),
            obb_primary_axis=cand.get("obb_primary_axis"),
            obb_normal_axis=cand.get("obb_normal_axis"),
        )
        color = [200, 45, 45] if has_fn else ([235, 110, 30] if is_proposed else [180, 65, 65])
        boxes.append(
            {
                "label": cand.get("label") or "",
                "corners": [meters_to_doc_units(c, unit_scale) for c in corners_m],
                "color": color,
                "thickness": 3 if is_proposed else 2,
            }
        )
        base_lbl = f"{raw_lbl}*" if is_proposed else raw_lbl
        lbl_parts = [base_lbl]
        if has_fn:
            lbl_parts.append("[FIELD NOTE]")
        badges.append(
            {
                "position": meters_to_doc_units(
                    (cc_m[0], cc_m[1], float(bmin[2]) - 0.18 - 0.28 * included_idx),
                    unit_scale,
                ),
                "text": _truncate_utf8(" ".join(lbl_parts)),
                "color": color,
            }
        )
        included_idx += 1

        if after_centroid_m is not None and dist_m is not None and dist_m > 1e-4 and len(lines) < 64:
            lines.append(
                {
                    "from": meters_to_doc_units(cc_m, unit_scale),
                    "to": meters_to_doc_units(after_centroid_m, unit_scale),
                    "color": [245, 158, 11],
                    "thickness": 2,
                }
            )
            if is_primary and dist_m >= 0.50:
                mid_m = (
                    0.5 * (cc_m[0] + after_centroid_m[0]),
                    0.5 * (cc_m[1] + after_centroid_m[1]),
                    0.5 * (cc_m[2] + after_centroid_m[2]),
                )
                badges.append(
                    {
                        "position": meters_to_doc_units(mid_m, unit_scale),
                        "text": _truncate_utf8(f"Δ {dist_m:.2f}m"),
                        "color": [180, 110, 10],
                    }
                )

    # Append T1 badge AFTER candidate loop so (+N far) reflects omitted candidates cleanly.
    if after_centroid_m is not None and target_z_max_m is not None:
        t1_text = f"T1 ({item['item_id']})"
        if omitted_far_candidates:
            t1_text = f"{t1_text} (+{len(omitted_far_candidates)} far)"
        badges.insert(
            0,
            {
                "position": meters_to_doc_units(
                    (after_centroid_m[0], after_centroid_m[1], target_z_max_m + 0.65),
                    unit_scale,
                ),
                "text": _truncate_utf8(t1_text),
                "color": [31, 119, 180],
            },
        )

    payload: dict[str, Any] = {
        "documentSerialNumber": int(document_serial_number),
        "itemId": str(item["item_id"]),
        "frameCamera": bool(frame_camera),
        "paddingFactor": 0.55,
        "boxes": boxes[:32],
        "lines": lines[:64],
        "badges": badges[:64],
    }
    if target_bounds_doc is not None:
        payload["targetBounds"] = target_bounds_doc
    return payload, omitted_far_candidates


def build_overlay_payload(
    item: Mapping[str, Any],
    *,
    document_serial_number: int,
    unit_scale: float,
    frame_camera: bool = True,
) -> dict[str, Any]:
    """Build doc-unit `POST /reconcile/overlay/show` payload for a single review item."""
    payload, _omitted = build_overlay_payload_with_meta(
        item,
        document_serial_number=document_serial_number,
        unit_scale=unit_scale,
        frame_camera=frame_camera,
    )
    return payload


# ---------------------------------------------------------------------------
# Path-contained persistence & diff PNG saving
# ---------------------------------------------------------------------------


def _resolve_anchor_dir(
    *,
    project_root: str | None,
    snapshot_path: Path | str | None,
    document_path: str | None,
) -> Path | None:
    if project_root:
        return Path(os.path.abspath(project_root))
    if snapshot_path:
        sp = Path(os.path.abspath(str(snapshot_path)))
        parent = sp.parent
        # If snapshot sits at <anchor>/.rook/last_reconcile_snapshot.json, anchor above .rook
        if parent.name == ".rook":
            return parent.parent
        return parent
    if document_path:
        dp = Path(os.path.abspath(document_path))
        anc = dp.parent if dp.suffix else dp
        if anc.exists():
            return anc
    return None


def resolve_review_session_path(
    *,
    review_path: str | None = None,
    project_root: str | None = None,
    snapshot_path: Path | str | None = None,
    document_path: str | None = None,
) -> tuple[Path, Path] | None:
    """Return `(session_path, anchor_root)` contained inside `anchor_root`, or `None` if unanchored.

    Rejects explicit `review_path` when no `project_root` or saved `document_path` anchors it.
    """
    anchor = _resolve_anchor_dir(
        project_root=project_root,
        snapshot_path=snapshot_path,
        document_path=document_path,
    )
    if review_path:
        if anchor is None:
            raise SpecklePathError(
                "Explicit review_path requires project_root or a saved document_path anchor."
            )
        return assert_contained_path(Path(review_path), anchor), anchor
    if anchor is None:
        return None
    return assert_contained_path(anchor / ".rook" / "reconcile_review.json", anchor), anchor


def save_review_session(path: Path, session: Mapping[str, Any], anchor_root: Path) -> None:
    atomic_write_json(path, session, anchor_root)


def load_review_session(path: Path, anchor_root: Path) -> dict[str, Any]:
    data = read_json_file(path, anchor_root)
    if data.get("schema_version") != REVIEW_SCHEMA_VERSION:
        raise LiveBridgeError(
            "invalid_review_session",
            f"Unsupported review session schema_version {data.get('schema_version')!r}; re-run rook_reconcile_changes(dry_run=true).",
        )
    return data


def _atomic_write_bytes(path: Path, content: bytes, root: Path) -> Path:
    canon_target = assert_contained_path(path, root)
    assert_not_existing_reparse_leaf(path)
    canon_parent = ensure_contained_dir(path.parent, root)
    fd, tmp_name = tempfile.mkstemp(prefix=".tmp-", suffix=".png", dir=str(canon_parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(content)
            handle.flush()
            os.fsync(handle.fileno())
        assert_not_existing_reparse_leaf(path)
        os.replace(tmp_path, canon_target)
        return canon_target
    except BaseException:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def render_review_diff_pngs(
    *,
    anchor_root: Path,
    session_id: str,
    items: Sequence[dict[str, Any]],
    before_by_cid: Mapping[str, CanonicalSnapshotRecord],
    after_by_uid: Mapping[str, CanonicalSnapshotRecord],
    revit_datums: Mapping[str, float] | None = None,
    max_renders: int = MAX_REVIEW_DIFFS,
) -> list[str]:
    """Render and persist 3-view orthographic diff PNGs for pending review items."""
    warnings: list[str] = []
    diffs_dir = assert_contained_path(anchor_root / ".rook" / "review_diffs" / session_id, anchor_root)

    for idx, item in enumerate(items):
        if idx >= max_renders:
            warnings.append(
                f"Rendered first {max_renders} review diff PNG(s); skipped remaining {len(items) - max_renders}."
            )
            break
        a_rec = after_by_uid.get(item["after_uuid"])
        if a_rec is None or a_rec.shape is None or not a_rec.shape.is_valid:
            item["diff_image_path"] = None
            continue
        cand_shapes: list[tuple[str, ShapeMetrics]] = []
        for cand in item.get("candidates") or []:
            b_rec = before_by_cid.get(cand["canonical_id"])
            if b_rec is not None and b_rec.shape is not None and b_rec.shape.is_valid:
                cand_shapes.append((str(cand.get("label") or "C?"), b_rec.shape))
        try:
            ascii_title = (
                f"{item['item_id']} [{item['risk_tier']}] - {item['summary_line']}"
                .replace("\u2014", "-")
                .replace("\u2013", "-")
            )
            asset = render_three_view_diff_png(
                title=ascii_title,
                target_shape=a_rec.shape,
                candidate_shapes=cand_shapes,
                revit_datums=revit_datums,
                target_label="T1",
            )
            if asset is not None and asset.data:
                out_path = _atomic_write_bytes(diffs_dir / f"{item['item_id']}.png", asset.data, anchor_root)
                item["diff_image_path"] = str(out_path)
            else:
                item["diff_image_path"] = None
        except Exception as exc:  # pragma: no cover - defensive render guard
            item["diff_image_path"] = None
            warnings.append(f"Failed to render diff PNG for {item['item_id']}: {exc}")
    return warnings


# ---------------------------------------------------------------------------
# Fingerprinting & outcome serialization (Zero-LLM Deterministic Commit)
# ---------------------------------------------------------------------------


def _user_strings_sha256(us: Mapping[str, str]) -> str:
    canonical = json.dumps(dict(sorted((str(k), str(v)) for k, v in us.items())), sort_keys=True, ensure_ascii=False)
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


def compute_record_fingerprint(rec: CanonicalSnapshotRecord) -> dict[str, Any]:
    fp: dict[str, Any] = {
        "geometry_type": rec.geometry_type,
        "layer_path": rec.layer_path,
        "user_strings_sha256": _user_strings_sha256(rec.user_strings),
    }
    if rec.shape is not None and rec.shape.is_valid:
        fp["bbox_min_m"] = [float(x) for x in rec.shape.bbox_min]
        fp["bbox_max_m"] = [float(x) for x in rec.shape.bbox_max]
    else:
        fp["bbox_min_m"] = None
        fp["bbox_max_m"] = None
    return fp


def _serialize_mutation(mut: TagMutationItem) -> dict[str, Any]:
    return {
        "object_id": mut.object_id,
        "user_strings": dict(mut.user_strings),
        "delete_keys": list(mut.delete_keys),
    }


def _deserialize_mutation(raw: Mapping[str, Any]) -> TagMutationItem:
    return TagMutationItem(
        object_id=str(raw["object_id"]),
        user_strings={str(k): str(v) for k, v in (raw.get("user_strings") or {}).items()},
        delete_keys=tuple(str(k) for k in (raw.get("delete_keys") or ())),
    )


def _serialize_outcome(out: MatchOutcome) -> dict[str, Any]:
    return {
        "after_uuid": out.after_uuid,
        "canonical_id": out.canonical_id,
        "identity_source": out.identity_source,
        "before_canonical_id": out.before_canonical_id,
        "derived_from": list(out.derived_from),
        "carried_field_note": out.carried_field_note,
        "stripped_field_note": bool(out.stripped_field_note),
        "stripped_provenance": bool(out.stripped_provenance),
        "reason": out.reason,
    }


def _extract_obb_axes(
    live: LiveSceneSnapshot,
    uid: str | None,
) -> tuple[list[float] | None, list[float] | None, list[float] | None]:
    if not uid:
        return None, None, None
    meta = live.scene_node_meta.get(uid) or {}
    obb = meta.get("obb")
    if not isinstance(obb, Mapping):
        return None, None, None
    ext = obb.get("extents")
    pa = obb.get("primaryAxis")
    na = obb.get("normalAxis")
    ext_l = [float(x) for x in ext] if isinstance(ext, Sequence) and len(ext) == 3 else None
    pa_l = [float(x) for x in pa] if isinstance(pa, Sequence) and len(pa) == 3 else None
    na_l = [float(x) for x in na] if isinstance(na, Sequence) and len(na) == 3 else None
    return ext_l, pa_l, na_l


def build_review_items(
    proposals: Sequence[ConfirmationProposal],
    *,
    before_by_cid: Mapping[str, CanonicalSnapshotRecord],
    after_by_uid: Mapping[str, CanonicalSnapshotRecord],
    live: LiveSceneSnapshot,
) -> list[dict[str, Any]]:
    """Classify, sort, assign `ITEM-1..ITEM-N` handles, and attach plain-language descriptions."""
    enriched: list[tuple[int, str, dict[str, Any]]] = []
    for p in proposals:
        tier = classify_risk_tier(p)
        a_rec = after_by_uid.get(p.after_uuid)
        a_min = [round(x, 6) for x in a_rec.shape.bbox_min] if (a_rec and a_rec.shape and a_rec.shape.is_valid) else None
        a_max = [round(x, 6) for x in a_rec.shape.bbox_max] if (a_rec and a_rec.shape and a_rec.shape.is_valid) else None

        cand_infos: list[dict[str, Any]] = []
        proposed_shift_m: float | None = None
        for c_idx, cid in enumerate(p.candidate_canonical_ids):
            label = f"C{c_idx + 1}"
            b = before_by_cid.get(cid)
            b_min = [round(x, 6) for x in b.shape.bbox_min] if (b and b.shape and b.shape.is_valid) else None
            b_max = [round(x, 6) for x in b.shape.bbox_max] if (b and b.shape and b.shape.is_valid) else None
            # Prior baseline records carry no OBB axis vectors yet; fall back cleanly to AABB.
            ext_l, pa_l, na_l = (None, None, None)
            if p.proposed_canonical_id == cid:
                proposed_shift_m = _centroid_dist_m(a_min, a_max, b_min, b_max)
            cand_infos.append(
                {
                    "label": label,
                    "canonical_id": cid,
                    "role": b.role if b else "",
                    "subsystem": b.subsystem if b else "",
                    "has_field_note": bool(b and b.field_note),
                    "field_note_preview": b.field_note[:120] if (b and b.field_note) else None,
                    "bbox_min_m": b_min,
                    "bbox_max_m": b_max,
                    "obb_extents": ext_l,
                    "obb_primary_axis": pa_l,
                    "obb_normal_axis": na_l,
                }
            )
        if proposed_shift_m is None and cand_infos:
            proposed_shift_m = _centroid_dist_m(a_min, a_max, cand_infos[0]["bbox_min_m"], cand_infos[0]["bbox_max_m"])

        summary_line, why_needs_review = build_plain_language_summary(
            risk_tier=tier,
            after_role=a_rec.role if a_rec else "",
            after_geometry_type=a_rec.geometry_type if a_rec else "",
            selected_option=p.selected_option,
            candidate_count=len(cand_infos),
            probability=float(p.probability),
            shift_dist_m=proposed_shift_m,
            has_field_note_conflict=p.has_field_note_conflict,
            is_topology_change=p.is_topology_change,
        )

        # Attach live target OBB axes metadata for diagnostic completeness
        a_ext, a_pa, a_na = _extract_obb_axes(live, p.after_uuid)

        item = {
            "proposal_id": p.after_uuid,
            "after_uuid": p.after_uuid,
            "risk_tier": tier,
            "summary_line": summary_line,
            "why_needs_review": why_needs_review,
            "after_bounds_m": {"min": a_min, "max": a_max} if (a_min is not None and a_max is not None) else None,
            "after_summary": {
                "role": a_rec.role if a_rec else "",
                "subsystem": a_rec.subsystem if a_rec else "",
                "layer_path": a_rec.layer_path if a_rec else "",
                "geometry_type": a_rec.geometry_type if a_rec else "",
                "dims_m": [round(x, 4) for x in a_rec.shape.extents] if (a_rec and a_rec.shape and a_rec.shape.is_valid) else None,
                "obb_extents": a_ext,
                "obb_primary_axis": a_pa,
                "obb_normal_axis": a_na,
            },
            "candidates": cand_infos,
            "selected_option": p.selected_option,
            "proposed_canonical_id": p.proposed_canonical_id,
            "probability": round(float(p.probability), 4),
            "runner_up_margin": round(float(p.runner_up_margin), 4) if p.runner_up_margin is not None else None,
            "has_field_note_conflict": bool(p.has_field_note_conflict),
            "is_topology_change": bool(p.is_topology_change),
            "calibrated": bool(p.calibrated),
            "provider_id": p.provider_id,
            "reason": p.reason,
            "diff_image_path": None,
            "resolution": None,
        }
        enriched.append((_RISK_RANK[tier], p.after_uuid, item))

    enriched.sort(key=lambda tup: (tup[0], tup[1]))
    ordered: list[dict[str, Any]] = []
    for idx, (_rank, _uid, item) in enumerate(enriched, start=1):
        item["item_id"] = f"ITEM-{idx}"
        ordered.append(item)
    return ordered


def build_review_session(
    *,
    live: LiveSceneSnapshot,
    items: list[dict[str, Any]],
    report: ReconcileReport,
    before_by_cid: Mapping[str, CanonicalSnapshotRecord],
    after_by_uid: Mapping[str, CanonicalSnapshotRecord],
    already_claimed_before: set[str],
    clean_escape_uids: Sequence[str],
    clean_escape_reasons: Mapping[str, str] | None = None,
    baseline_source: str,
    snapshot_path: Path | None,
    next_epoch: int,
    latest_lineage_seq: int | None,
    coordination_status: Mapping[str, Any],
    provider_id: str,
    calibrated: bool,
    speckle_args: Mapping[str, Any] | None = None,
) -> dict[str, Any]:
    """Build complete `schema_version = 1` review session with frozen zero-LLM commit plan."""
    session_id = uuid.uuid4().hex[:12]

    # Record shortlist mappings for apply_auto_only=True removed_canonical_ids.
    unresolved_before_by_uid: dict[str, list[str]] = {}
    for item in items:
        cids = [str(c["canonical_id"]) for c in item.get("candidates") or []]
        unresolved_before_by_uid[item["after_uuid"]] = cids

    # Store non-empty field notes & derived_from across ALL before_by_cid entries
    # so allow_arbitrary_before=True never silently drops metadata.
    before_field_notes: dict[str, str] = {}
    before_derived_from: dict[str, list[str]] = {}
    for cid in sorted(before_by_cid.keys()):
        b = before_by_cid[cid]
        if b.field_note:
            before_field_notes[cid] = b.field_note
        if b.derived_from:
            before_derived_from[cid] = list(b.derived_from)

    # Fingerprint every auto-mutation target + every pending confirmation target.
    fp_uids: set[str] = {mut.object_id for mut in report.mutations}
    fp_uids.update(item["after_uuid"] for item in items)
    target_fingerprints: dict[str, dict[str, Any]] = {}
    for uid in sorted(fp_uids):
        rec = after_by_uid.get(uid)
        if rec is not None:
            target_fingerprints[uid] = compute_record_fingerprint(rec)

    safe_speckle_keys = (
        "project_id",
        "model_id",
        "version_id",
        "server",
        "account_id",
        "user_email",
        "speckle_bundle_dir",
    )
    clean_speckle_args = {
        k: speckle_args[k]
        for k in safe_speckle_keys
        if speckle_args and speckle_args.get(k)
    }

    return {
        "schema_version": REVIEW_SCHEMA_VERSION,
        "session_id": session_id,
        "created_at": datetime.now(timezone.utc).isoformat(),
        "document_serial_number": live.document_serial_number,
        "host_generation_id": live.host_generation_id,
        "units": live.units,
        "unit_scale": live.unit_scale,
        "baseline_source": baseline_source,
        "snapshot_path": str(snapshot_path) if snapshot_path is not None else None,
        "next_epoch": next_epoch,
        "latest_lineage_seq": latest_lineage_seq,
        "speckle_args": clean_speckle_args,
        "coordination_status": dict(coordination_status),
        "items": items,
        "frozen_plan": {
            "auto_matched_outcomes": [_serialize_outcome(o) for o in report.matched],
            "auto_copy_minted_outcomes": [_serialize_outcome(o) for o in report.copy_minted],
            "auto_mutations": [_serialize_mutation(m) for m in report.mutations],
            "clean_escape_uids": sorted(set(clean_escape_uids)),
            "clean_escape_reasons": dict(clean_escape_reasons or {}),
            "unchanged_ids": list(report.unchanged_ids),
            "already_claimed_before_ids": sorted(already_claimed_before),
            "unresolved_before_ids_by_after_uuid": unresolved_before_by_uid,
            "before_field_notes_by_cid": before_field_notes,
            "before_derived_from_by_cid": before_derived_from,
            "before_canonical_ids": sorted(before_by_cid.keys()),
            "provider_id": provider_id,
            "calibrated": bool(calibrated),
            "counts_by_source": dict(report.counts_by_source),
            "latest_lineage_seq": latest_lineage_seq,
            "object_count": len(live.records),
            "units": live.units,
            "target_fingerprints": target_fingerprints,
        },
    }


def counts_by_risk_tier(items: Sequence[Mapping[str, Any]], *, pending_only: bool = True) -> dict[str, int]:
    counts = {tier: 0 for tier in RISK_TIER_ORDER}
    for item in items:
        if pending_only and item.get("resolution") is not None:
            continue
        tier = str(item.get("risk_tier") or "ambiguous_sibling")
        counts[tier] = counts.get(tier, 0) + 1
    return counts


def _next_pending_item(items: Sequence[dict[str, Any]]) -> dict[str, Any] | None:
    for item in items:
        if item.get("resolution") is None:
            return item
    return None


def _claimed_before_ids_from_session(session: Mapping[str, Any], *, exclude_item_id: str | None = None) -> set[str]:
    claimed = set(session["frozen_plan"].get("already_claimed_before_ids") or ())
    for item in session.get("items") or []:
        if exclude_item_id and item.get("item_id") == exclude_item_id:
            continue
        res = item.get("resolution")
        if isinstance(res, Mapping) and res.get("decision") == "match" and res.get("before_canonical_id"):
            claimed.add(str(res["before_canonical_id"]))
    return claimed


# ---------------------------------------------------------------------------
# Custody & overlay HTTP helpers
# ---------------------------------------------------------------------------


async def _clear_overlay_best_effort(call_rhino: CallRhinoAsync, doc_sn: int | None = None) -> bool:
    try:
        body: dict[str, Any] = {}
        if doc_sn:
            body["documentSerialNumber"] = int(doc_sn)
        resp = await call_rhino("/reconcile/overlay/clear", method="POST", data=body)
        return resp.get("success") is True
    except Exception:
        return False


async def _verify_interactive_custody(call_rhino: CallRhinoAsync, session: Mapping[str, Any]) -> None:
    """Verify `GET /document` custody and `GET /session/lineage` `latestSeq` before interactive steps."""
    expected_sn = int(session["document_serial_number"])
    expected_gen = str(session["host_generation_id"])
    expected_units = str(session["units"])
    expected_seq = session["frozen_plan"].get("latest_lineage_seq")

    doc_resp = await call_rhino("/document", method="GET")
    doc_data = doc_resp.get("data") if isinstance(doc_resp.get("data"), Mapping) else doc_resp
    if doc_resp.get("success") is not True or not isinstance(doc_data, Mapping):
        await _clear_overlay_best_effort(call_rhino, expected_sn)
        raise LiveBridgeError("review_session_stale", "Could not verify live Rhino document; re-run rook_reconcile_changes(dry_run=true).")

    actual_sn = doc_data.get("documentSerialNumber")
    actual_gen = doc_data.get("hostGenerationId")
    actual_units = doc_data.get("units")
    if actual_sn != expected_sn or (expected_gen and actual_gen != expected_gen) or (expected_units and actual_units != expected_units):
        await _clear_overlay_best_effort(call_rhino, expected_sn)
        raise LiveBridgeError(
            "review_session_stale",
            "Active Rhino document changed since this review session was created. Re-run rook_reconcile_changes(dry_run=true).",
            details={
                "expectedDocumentSerialNumber": expected_sn,
                "actualDocumentSerialNumber": actual_sn,
                "expectedHostGenerationId": expected_gen,
                "actualHostGenerationId": actual_gen,
            },
        )

    if isinstance(expected_seq, int):
        _, actual_seq = await fetch_lineage_frames(
            call_rhino,
            document_serial_number=expected_sn,
            unit_scale=float(session["unit_scale"]),
            since_seq=max(0, expected_seq),
            include_reverted=True,
        )
        if actual_seq is not None and actual_seq != expected_seq:
            await _clear_overlay_best_effort(call_rhino, expected_sn)
            raise LiveBridgeError(
                "review_session_stale",
                f"Rhino model lineage advanced ({expected_seq} -> {actual_seq}) during review. Re-run rook_reconcile_changes(dry_run=true).",
                details={"expectedLineageSeq": expected_seq, "actualLineageSeq": actual_seq},
            )


def _fingerprints_match(expected_fp: Mapping[str, Any], actual_fp: Mapping[str, Any]) -> bool:
    if expected_fp.get("geometry_type") != actual_fp.get("geometry_type"):
        return False
    if expected_fp.get("layer_path") != actual_fp.get("layer_path"):
        return False
    if expected_fp.get("user_strings_sha256") != actual_fp.get("user_strings_sha256"):
        return False
    for key in ("bbox_min_m", "bbox_max_m"):
        eb = expected_fp.get(key)
        ab = actual_fp.get(key)
        if (eb is None) != (ab is None):
            return False
        if eb is not None and ab is not None:
            if any(abs(float(eb[i]) - float(ab[i])) > BBOX_DRIFT_TOL_M for i in range(3)):
                return False
    return True


def _capture_size(viewport: Any) -> tuple[int, int]:
    """The size of the viewport, or the nearest one of the same shape that /viewport takes.

    In a picture of another shape Rhino shows less of the view, and then the overlay's
    framing does not hold.
    """
    if not isinstance(viewport, Mapping):
        raise LiveBridgeError(
            "viewport_size_missing",
            "The Rook plug-in in Rhino did not report the size of the viewport, so the picture could "
            "leave out a part of what the overlay shows. Update Rook in Rhino and restart Rhino",
        )
    width, height = int(viewport.get("width") or 0), int(viewport.get("height") or 0)
    if width > 0 and height > 0:
        scale = max(1.0, CAPTURE_MIN_PX / min(width, height))
        scale = min(scale, CAPTURE_MAX_PX / max(width, height))
        size = round(width * scale), round(height * scale)
        if min(size) >= CAPTURE_MIN_PX:
            return size
    raise LiveBridgeError(
        "viewport_size_unusable",
        f"No picture can have the shape of the active viewport, {width} x {height} pixels. "
        "Restore or enlarge the viewport",
    )


async def _capture_overlay(
    call_rhino: CallRhinoAsync, doc_sn: int, ov_resp: Mapping[str, Any]
) -> tuple[str | None, str | None]:
    """The path of a picture of all that the overlay framed, or the reason why there is none."""
    try:
        overlay = _check_response_ok(ov_resp, action="overlay_show")
        width, height = _capture_size(overlay.get("viewportSize"))
        vp_resp = await call_rhino(
            "/viewport",
            method="POST",
            data={"documentSerialNumber": doc_sn, "width": width, "height": height},
        )
        path = _check_response_ok(vp_resp, action="viewport_capture").get("filePath")
        if not path:
            raise LiveBridgeError("viewport_capture_failed", "Rhino returned no picture")
    except LiveBridgeError as exc:
        return None, f"{str(exc).rstrip('.')}. When that is fixed, call action='focus' again for a picture."
    return str(path), None


async def _focus_item(
    call_rhino: CallRhinoAsync,
    session: Mapping[str, Any],
    item: Mapping[str, Any],
    *,
    frame_camera: bool = True,
    capture_viewport: bool = False,
) -> dict[str, Any]:
    doc_sn = int(session["document_serial_number"])
    unit_scale = float(session["unit_scale"])

    # Select target object cleanly using exact native SelectionHandler.cpp `"clear"` key.
    await call_rhino(
        "/select",
        method="POST",
        data={
            "ids": [item["after_uuid"]],
            "clear": True,
            "documentSerialNumber": doc_sn,
        },
    )

    overlay_payload, omitted_far_candidates = build_overlay_payload_with_meta(
        item,
        document_serial_number=doc_sn,
        unit_scale=unit_scale,
        frame_camera=frame_camera,
    )
    ov_resp = await call_rhino("/reconcile/overlay/show", method="POST", data=overlay_payload)
    ov_data = ov_resp.get("data") if isinstance(ov_resp.get("data"), Mapping) else {}
    camera_framed = bool(ov_data.get("cameraFramed", False)) if ov_resp.get("success") is True else False

    viewport_path: str | None = None
    viewport_error: str | None = None
    if capture_viewport:
        viewport_path, viewport_error = await _capture_overlay(call_rhino, doc_sn, ov_resp)

    return {
        "item_id": item["item_id"],
        "after_uuid": item["after_uuid"],
        "risk_tier": item["risk_tier"],
        "summary_line": item["summary_line"],
        "why_needs_review": item["why_needs_review"],
        "proposed_canonical_id": item.get("proposed_canonical_id"),
        "selected_option": item.get("selected_option"),
        "candidates": item.get("candidates") or [],
        "has_field_note_conflict": bool(item.get("has_field_note_conflict")),
        "is_topology_change": bool(item.get("is_topology_change")),
        "diff_image_path": item.get("diff_image_path"),
        "viewport_image_path": viewport_path,
        "viewport_image_error": viewport_error,
        "camera_framed": camera_framed,
        "overlay_active": ov_resp.get("success") is True,
        "omitted_far_candidates": omitted_far_candidates,
    }


def _find_item(session: Mapping[str, Any], *, item_id: str | None, after_uuid: str | None) -> dict[str, Any]:
    norm_id = (item_id or "").strip().upper()
    norm_uid = normalize_uuid_str(after_uuid or "")
    for item in session.get("items") or []:
        if norm_id and str(item.get("item_id") or "").upper() == norm_id:
            return item
        if norm_uid and str(item.get("after_uuid") or "").lower() == norm_uid:
            return item
    raise LiveBridgeError(
        "review_item_not_found",
        f"Review item {(item_id or after_uuid)!r} was not found in the active review session.",
    )


def _apply_committed_mutations_minimal(
    records: Sequence[CanonicalSnapshotRecord],
    mutations: Sequence[TagMutationItem],
    *,
    excluded_object_ids: set[str] | frozenset[str],
) -> list[CanonicalSnapshotRecord]:
    from .workflow import _apply_committed_mutations_to_records

    return _apply_committed_mutations_to_records(
        records,
        mutations,
        excluded_object_ids=excluded_object_ids,
    )


def _build_status_payload(session: Mapping[str, Any], session_path: Path) -> dict[str, Any]:
    items = session.get("items") or []
    pending_items = [i for i in items if i.get("resolution") is None]
    resolved_items = [i for i in items if i.get("resolution") is not None]
    nxt = pending_items[0] if pending_items else None
    tier_counts = counts_by_risk_tier(items, pending_only=True)
    ready_to_commit = len(pending_items) == 0
    return {
        "status": "ready_to_commit" if ready_to_commit else "review_in_progress",
        "session_id": session["session_id"],
        "review_path": str(session_path),
        "pending_count": len(pending_items),
        "resolved_count": len(resolved_items),
        "counts_by_risk_tier": tier_counts,
        "ready_to_commit": ready_to_commit,
        "next_pending_item_id": nxt["item_id"] if nxt else None,
        "coordination_status": session.get("coordination_status") or {},
        "items": [
            {
                "item_id": i["item_id"],
                "after_uuid": i["after_uuid"],
                "risk_tier": i["risk_tier"],
                "summary_line": i["summary_line"],
                "why_needs_review": i["why_needs_review"],
                "selected_option": i.get("selected_option"),
                "proposed_canonical_id": i.get("proposed_canonical_id"),
                "has_field_note_conflict": bool(i.get("has_field_note_conflict")),
                "is_topology_change": bool(i.get("is_topology_change")),
                "diff_image_path": i.get("diff_image_path"),
                "resolution": i.get("resolution"),
            }
            for i in items
        ],
    }


# ---------------------------------------------------------------------------
# Main MCP entry point (`rook_reconcile_review`)
# ---------------------------------------------------------------------------


async def run_reconcile_review(
    call_rhino: CallRhinoAsync,
    arguments: Mapping[str, Any],
) -> dict[str, Any]:
    """Execute interactive zero-LLM reconciliation review actions."""
    action = str(arguments.get("action") or "status").strip().lower()
    if action == "clear_overlay":
        raw_sn = arguments.get("document_serial_number")
        doc_sn = int(raw_sn) if raw_sn is not None else None
        cleared = await _clear_overlay_best_effort(call_rhino, doc_sn)
        return {
            "success": True,
            "data": {
                "status": "overlay_cleared" if cleared else "overlay_clear_attempted",
                "active": False,
            },
        }

    project_root = str(arguments.get("project_root") or "") or None
    review_path_arg = str(arguments.get("review_path") or "") or None
    snapshot_path_arg = str(arguments.get("snapshot_path") or "") or None

    # Resolve document path lazily only if no project_root / snapshot_path anchors the session.
    doc_path: str | None = None
    if not project_root and not snapshot_path_arg:
        doc_resp = await call_rhino("/document", method="GET")
        doc_data = doc_resp.get("data") if isinstance(doc_resp.get("data"), Mapping) else {}
        if doc_resp.get("success") is True and (doc_data.get("path") or doc_data.get("filePath")):
            doc_path = str(doc_data.get("path") or doc_data.get("filePath"))

    resolved = resolve_review_session_path(
        review_path=review_path_arg,
        project_root=project_root,
        snapshot_path=snapshot_path_arg,
        document_path=doc_path,
    )
    if resolved is None:
        raise LiveBridgeError(
            "review_session_missing",
            "No project_root or saved Rhino document path is available to locate .rook/reconcile_review.json.",
        )
    session_path, anchor_root = resolved
    if not session_path.is_file():
        raise LiveBridgeError(
            "review_session_missing",
            "No active reconciliation review session exists. Run rook_reconcile_changes(dry_run=true) first.",
            details={"review_path": str(session_path)},
        )
    session = load_review_session(session_path, anchor_root)

    if action == "status":
        await _verify_interactive_custody(call_rhino, session)
        return {"success": True, "data": _build_status_payload(session, session_path)}

    if action == "focus":
        await _verify_interactive_custody(call_rhino, session)
        item = _find_item(
            session,
            item_id=str(arguments.get("item_id") or "") or None,
            after_uuid=str(arguments.get("after_uuid") or "") or None,
        )
        focused = await _focus_item(
            call_rhino,
            session,
            item,
            frame_camera=bool(arguments.get("frame_camera", True)),
            capture_viewport=bool(arguments.get("capture_viewport", False)),
        )
        return {
            "success": True,
            "data": {
                "status": "focused",
                "session_id": session["session_id"],
                "focused": focused,
                "counts_by_risk_tier": counts_by_risk_tier(session["items"], pending_only=True),
            },
        }

    if action == "resolve":
        await _verify_interactive_custody(call_rhino, session)
        item = _find_item(
            session,
            item_id=str(arguments.get("item_id") or "") or None,
            after_uuid=str(arguments.get("after_uuid") or "") or None,
        )
        if isinstance(item.get("resolution"), Mapping) and item["resolution"].get("committed") is True:
            raise LiveBridgeError(
                "invalid_input",
                f"{item['item_id']} is already committed and cannot be re-resolved.",
                details={"item_id": item["item_id"]},
            )
        decision = str(arguments.get("decision") or "").strip().lower()
        auto_advance = bool(arguments.get("auto_advance", True))
        allow_arb = bool(arguments.get("allow_arbitrary_before", False))

        if decision == "skip":
            item["resolution"] = {"decision": "skip"}
        elif decision == "new_element":
            item["resolution"] = {"decision": "new_element"}
        elif decision == "match":
            bcid_raw = str(arguments.get("before_canonical_id") or "").strip()
            label_raw = str(arguments.get("candidate_label") or "").strip().upper()
            cands = item.get("candidates") or []
            if not bcid_raw and label_raw:
                matched_cand = next((c for c in cands if str(c.get("label") or "").upper() == label_raw), None)
                if matched_cand is None:
                    raise LiveBridgeError(
                        "invalid_input",
                        f"candidate_label {label_raw!r} not found for {item['item_id']}.",
                    )
                bcid_raw = str(matched_cand["canonical_id"])
            if not bcid_raw and item.get("proposed_canonical_id"):
                bcid_raw = str(item["proposed_canonical_id"])
            bcid = normalize_uuid_str(bcid_raw)
            valid_before = set(session["frozen_plan"].get("before_canonical_ids") or ())
            if not bcid or bcid not in valid_before:
                raise LiveBridgeError(
                    "invalid_input",
                    f"before_canonical_id {bcid_raw!r} is not in the frozen baseline snapshot.",
                )
            shortlist_cids = {str(c["canonical_id"]) for c in cands}
            if not allow_arb and shortlist_cids and bcid not in shortlist_cids:
                raise LiveBridgeError(
                    "invalid_input",
                    f"before_canonical_id {bcid} is outside candidate shortlist for {item['item_id']}; pass allow_arbitrary_before=true to override.",
                )
            claimed = _claimed_before_ids_from_session(session, exclude_item_id=item["item_id"])
            if bcid in claimed:
                raise LiveBridgeError(
                    "confirmation_collision",
                    f"before_canonical_id {bcid} is already claimed (global 1:1 invariant).",
                    details={"before_canonical_id": bcid, "item_id": item["item_id"]},
                )
            carry_fn = arguments.get("carry_field_note")
            arb_has_note = (
                allow_arb
                and bcid not in shortlist_cids
                and bool((session["frozen_plan"].get("before_field_notes_by_cid") or {}).get(bcid))
            )
            if (item.get("has_field_note_conflict") or arb_has_note) and not isinstance(carry_fn, bool):
                raise LiveBridgeError(
                    "field_note_choice_required",
                    f"{item['item_id']} targets a prior element with a field_note; explicit boolean 'carry_field_note' is required.",
                    details={"item_id": item["item_id"], "after_uuid": item["after_uuid"]},
                )
            item["resolution"] = {
                "decision": "match",
                "before_canonical_id": bcid,
                "carry_field_note": carry_fn if isinstance(carry_fn, bool) else None,
            }
        else:
            raise LiveBridgeError(
                "invalid_input",
                f"Unsupported resolve decision {decision!r}; expected 'match', 'new_element', or 'skip'.",
            )

        save_review_session(session_path, session, anchor_root)
        nxt = _next_pending_item(session["items"])
        focused_next: dict[str, Any] | None = None
        if nxt is None:
            await _clear_overlay_best_effort(call_rhino, int(session["document_serial_number"]))
        elif auto_advance:
            focused_next = await _focus_item(
                call_rhino,
                session,
                nxt,
                frame_camera=bool(arguments.get("frame_camera", True)),
            )

        status_payload = _build_status_payload(session, session_path)
        return {
            "success": True,
            "data": {
                **status_payload,
                "resolved_item_id": item["item_id"],
                "resolved_decision": item["resolution"],
                "focused_next": focused_next,
            },
        }

    if action == "accept_routine":
        await _verify_interactive_custody(call_rhino, session)
        auto_advance = bool(arguments.get("auto_advance", True))
        claimed = _claimed_before_ids_from_session(session)
        accepted_ids: list[str] = []
        skipped_collisions: list[dict[str, str]] = []

        for item in session["items"]:
            if item.get("resolution") is not None:
                continue
            # Strict safety gate: ONLY routine_proposal with zero conflicts/topology shifts & concrete proposal.
            if (
                item.get("risk_tier") != "routine_proposal"
                or bool(item.get("has_field_note_conflict"))
                or bool(item.get("is_topology_change"))
                or not item.get("proposed_canonical_id")
            ):
                continue
            prop_cid = normalize_uuid_str(str(item["proposed_canonical_id"]))
            if not prop_cid:
                continue
            if prop_cid in claimed:
                skipped_collisions.append({"item_id": item["item_id"], "before_canonical_id": prop_cid})
                continue
            claimed.add(prop_cid)
            item["resolution"] = {
                "decision": "match",
                "before_canonical_id": prop_cid,
                "carry_field_note": None,
                "batch_accepted": True,
            }
            accepted_ids.append(item["item_id"])

        save_review_session(session_path, session, anchor_root)
        nxt = _next_pending_item(session["items"])
        focused_next = None
        if nxt is None:
            await _clear_overlay_best_effort(call_rhino, int(session["document_serial_number"]))
        elif auto_advance:
            focused_next = await _focus_item(
                call_rhino,
                session,
                nxt,
                frame_camera=bool(arguments.get("frame_camera", True)),
            )

        status_payload = _build_status_payload(session, session_path)
        return {
            "success": True,
            "data": {
                **status_payload,
                "accepted_item_ids": accepted_ids,
                "skipped_collisions": skipped_collisions,
                "focused_next": focused_next,
            },
        }

    if action == "commit":
        apply_auto_only = bool(arguments.get("apply_auto_only", False))
        frozen = session["frozen_plan"]
        expected_sn = int(session["document_serial_number"])
        expected_gen = str(session["host_generation_id"])
        expected_units = str(frozen.get("units") or session["units"])

        # Full zero-LLM live snapshot custody & fingerprint verification.
        try:
            live = await capture_live_rhino_snapshot(
                call_rhino,
                expected_document_serial=expected_sn,
                expected_host_generation_id=expected_gen,
                include_unlisted=False,
                include_scene_graph=False,
                include_revit_datums=False,
            )
        except LiveBridgeError as exc:
            await _clear_overlay_best_effort(call_rhino, expected_sn)
            raise LiveBridgeError("review_session_stale", f"Live Rhino custody changed before commit: {exc}") from exc

        if live.units != expected_units or len(live.records) != int(frozen.get("object_count", -1)):
            await _clear_overlay_best_effort(call_rhino, expected_sn)
            raise LiveBridgeError(
                "review_session_stale",
                "Rhino model object count or units changed since review started. Re-run rook_reconcile_changes(dry_run=true).",
            )

        live_by_uid = {r.rhino_object_guid: r for r in live.records}
        for uid, expected_fp in (frozen.get("target_fingerprints") or {}).items():
            a_rec = live_by_uid.get(uid)
            if a_rec is None or not _fingerprints_match(expected_fp, compute_record_fingerprint(a_rec)):
                await _clear_overlay_best_effort(call_rhino, expected_sn)
                raise LiveBridgeError(
                    "review_session_stale",
                    f"Target object {uid} changed or was deleted during review. Re-run rook_reconcile_changes(dry_run=true).",
                    details={"after_uuid": uid},
                )

        remaining_pending = [
            i for i in session["items"]
            if i.get("resolution") is None or (i["resolution"] or {}).get("decision") == "skip"
        ]
        if remaining_pending and not apply_auto_only:
            raise LiveBridgeError(
                "unresolved_confirmations_required",
                f"{len(remaining_pending)} item(s) remain unresolved or skipped; resolve them or pass apply_auto_only=true.",
                details={"remaining_item_ids": [i["item_id"] for i in remaining_pending]},
            )

        epoch_str = str(int(session["next_epoch"]))
        mutations: list[TagMutationItem] = [_deserialize_mutation(m) for m in (frozen.get("auto_mutations") or [])]
        mut_by_oid: dict[str, TagMutationItem] = {m.object_id: m for m in mutations}
        already_claimed = set(frozen.get("already_claimed_before_ids") or ())
        new_claimed: set[str] = set()
        before_field_notes: dict[str, str] = dict(frozen.get("before_field_notes_by_cid") or {})
        before_derived: dict[str, list[str]] = dict(frozen.get("before_derived_from_by_cid") or {})
        resolved_confirmations: list[dict[str, Any]] = []
        human_new_uids: list[str] = []
        confirmed_uids: set[str] = set()
        counts_by_source: dict[str, int] = dict(frozen.get("counts_by_source") or {})
        base_counts_by_source: dict[str, int] = dict(counts_by_source)
        newly_committed_items: list[dict[str, Any]] = []

        for item in session["items"]:
            res = item.get("resolution")
            if not isinstance(res, Mapping):
                continue
            uid = str(item["after_uuid"])
            decision = str(res.get("decision") or "").lower()
            if decision == "skip":
                continue
            if res.get("committed") is True:
                # Already committed in an earlier partial commit; keep counted without replaying.
                confirmed_uids.add(uid)
                continue
            if decision == "new_element":
                confirmed_uids.add(uid)
                human_new_uids.append(uid)
                newly_committed_items.append(item)
                resolved_confirmations.append({"item_id": item["item_id"], "after_uuid": uid, "action": "new_element"})
                continue
            if decision == "match":
                bcid = normalize_uuid_str(str(res.get("before_canonical_id") or ""))
                if not bcid or bcid in already_claimed or bcid in new_claimed:
                    raise LiveBridgeError(
                        "confirmation_collision",
                        f"before_canonical_id {bcid} is already claimed (global 1:1 invariant).",
                        details={"item_id": item["item_id"], "before_canonical_id": bcid},
                    )
                carry_fn = res.get("carry_field_note")
                shortlist_cids = {str(c["canonical_id"]) for c in (item.get("candidates") or ())}
                arb_has_note = bcid not in shortlist_cids and bool(before_field_notes.get(bcid))
                if (item.get("has_field_note_conflict") or arb_has_note) and not isinstance(carry_fn, bool):
                    raise LiveBridgeError(
                        "field_note_choice_required",
                        f"{item['item_id']} targets a prior element with a field_note; explicit boolean 'carry_field_note' is required.",
                    )
                a_rec = live_by_uid[uid]
                b_fn = before_field_notes.get(bcid)
                # Replicate workflow.py:430-465 verbatim across all 3 carry_field_note branches.
                carried_note: str | None = None
                stripped_note = False
                if carry_fn is True and b_fn:
                    carried_note = b_fn
                elif carry_fn is False and a_rec.field_note:
                    stripped_note = True
                elif carry_fn is None and b_fn and not a_rec.field_note:
                    carried_note = b_fn

                new_claimed.add(bcid)
                confirmed_uids.add(uid)
                newly_committed_items.append(item)
                outcome = MatchOutcome(
                    after_uuid=uid,
                    before_canonical_id=bcid,
                    canonical_id=bcid,
                    identity_source="human_confirmed",
                    derived_from=tuple(before_derived.get(bcid) or ()),
                    carried_field_note=carried_note,
                    stripped_field_note=stripped_note,
                    reason="human_confirmation_review_commit",
                )
                counts_by_source["human_confirmed"] = counts_by_source.get("human_confirmed", 0) + 1
                mut = _build_mutation_for_outcome(
                    a_rec,
                    outcome,
                    epoch_str=epoch_str,
                    strip_field_note=stripped_note,
                )
                if mut is not None:
                    mutations.append(mut)
                    mut_by_oid[mut.object_id] = mut
                resolved_confirmations.append(
                    {"item_id": item["item_id"], "after_uuid": uid, "action": "match", "before_canonical_id": bcid}
                )

        # Clean escapes + human new_element creations — NEVER duplicate mutations already in auto_mutations.
        all_new_uids = sorted(set(frozen.get("clean_escape_uids") or ()) | set(human_new_uids))
        esc_reasons = frozen.get("clean_escape_reasons") or {}
        new_elements: list[dict[str, Any]] = []
        for uid in all_new_uids:
            existing_mut = mut_by_oid.get(uid)
            if existing_mut is not None:
                # Already emitted by workflow.py into frozen["auto_mutations"] (and already counted).
                existing_cid = existing_mut.user_strings.get(KEY_CANONICAL_ID, "")
                new_elements.append(
                    {
                        "after_uuid": uid,
                        "canonical_id": existing_cid,
                        "reason": (
                            "human_new_element"
                            if uid in human_new_uids
                            else str(esc_reasons.get(uid) or "decision_clean_escape_new_mint")
                        ),
                    }
                )
                continue
            a_rec = live_by_uid.get(uid)
            if a_rec is None:
                continue
            fresh_cid = mint_canonical_uuid()
            new_out = MatchOutcome(
                after_uuid=uid,
                before_canonical_id=None,
                canonical_id=fresh_cid,
                identity_source="new_mint",
                reason=(
                    "human_new_element"
                    if uid in human_new_uids
                    else str(esc_reasons.get(uid) or "decision_clean_escape_new_mint")
                ),
            )
            counts_by_source["new_mint"] = counts_by_source.get("new_mint", 0) + 1
            mut = _build_mutation_for_outcome(a_rec, new_out, epoch_str=epoch_str)
            if mut is not None:
                mutations.append(mut)
                mut_by_oid[mut.object_id] = mut
            new_elements.append({"after_uuid": uid, "canonical_id": fresh_cid, "reason": new_out.reason})

        # Accurate removed_canonical_ids under apply_auto_only=True
        consumed_all_before = already_claimed | new_claimed
        unresolved_before_by_uid = frozen.get("unresolved_before_ids_by_after_uuid") or {}
        unresolved_before_pool: set[str] = set()
        for uid, cids in unresolved_before_by_uid.items():
            if uid not in confirmed_uids:
                for cid in cids:
                    if cid not in consumed_all_before:
                        unresolved_before_pool.add(cid)
        removed_cids = sorted(
            cid
            for cid in (frozen.get("before_canonical_ids") or ())
            if cid not in consumed_all_before and cid not in unresolved_before_pool
        )

        # Apply with FRESH live locked_object_ids & existing_user_strings_by_id.
        existing_us = {r.rhino_object_guid: r.user_strings for r in live.records}
        batch_res = await apply_tag_mutations_async(
            call_rhino,
            document_serial_number=live.document_serial_number,
            mutations=mutations,
            locked_object_ids=live.locked_object_ids,
            existing_user_strings_by_id=existing_us,
            host_generation_id=live.host_generation_id,
            undo_description="Rook Pre-Publish Reconcile Review Commit",
        )
        committed_count = int(batch_res["committed_count"])
        committed_ids = list(batch_res["committed_object_ids"])
        skipped_locked = set(batch_res["skipped_locked_ids"])

        updated_records = _apply_committed_mutations_minimal(
            live.records,
            mutations,
            excluded_object_ids=skipped_locked,
        )
        finalized_snapshot = len(remaining_pending) == 0 and len(skipped_locked) == 0
        snap_path_str = session.get("snapshot_path")
        warnings: list[str] = []
        if finalized_snapshot and snap_path_str:
            snap_path = assert_contained_path(Path(snap_path_str), anchor_root)
            assert_not_existing_reparse_leaf(snap_path)
            save_local_snapshot(
                snap_path,
                updated_records,
                epoch=int(session["next_epoch"]),
                document_serial=live.document_serial_number,
                host_generation_id=live.host_generation_id,
                last_lineage_seq=frozen.get("latest_lineage_seq"),
                snapshot_origin="reconcile_baseline",
            )
        elif skipped_locked:
            warnings.append(
                f"Local snapshot checkpoint not finalized because {len(skipped_locked)} target object(s) were locked."
            )
        elif remaining_pending:
            warnings.append(
                f"Local snapshot checkpoint not finalized because {len(remaining_pending)} confirmation(s) remain pending."
            )

        await _clear_overlay_best_effort(call_rhino, live.document_serial_number)
        if finalized_snapshot:
            try:
                session_path.unlink(missing_ok=True)
            except OSError:
                pass
        else:
            # Update frozen_plan atomically so subsequent status/resolve/commit calls succeed!
            committed_set = set(committed_ids)
            newly_generated_oids = {str(it["after_uuid"]) for it in newly_committed_items}
            updated_by_uid = {r.rhino_object_guid: r for r in updated_records}
            frozen["auto_mutations"] = [
                _serialize_mutation(m)
                for m in mutations
                if m.object_id not in committed_set and m.object_id not in newly_generated_oids
            ]
            frozen["clean_escape_uids"] = [
                uid for uid in (frozen.get("clean_escape_uids") or ()) if uid not in committed_set
            ]
            frozen["already_claimed_before_ids"] = sorted(already_claimed | {
                str((it.get("resolution") or {}).get("before_canonical_id"))
                for it in newly_committed_items
                if it["after_uuid"] in committed_set
                and isinstance(it.get("resolution"), Mapping)
                and it["resolution"].get("decision") == "match"
                and it["resolution"].get("before_canonical_id")
            })
            persisted_counts = dict(base_counts_by_source)
            for it in newly_committed_items:
                if it["after_uuid"] in committed_set and isinstance(it.get("resolution"), dict):
                    it["resolution"]["committed"] = True
                    dec = str(it["resolution"].get("decision") or "").lower()
                    if dec == "match":
                        persisted_counts["human_confirmed"] = persisted_counts.get("human_confirmed", 0) + 1
                    elif dec == "new_element":
                        persisted_counts["new_mint"] = persisted_counts.get("new_mint", 0) + 1
            target_fps = dict(frozen.get("target_fingerprints") or {})
            for uid in committed_set:
                u_rec = updated_by_uid.get(uid)
                if u_rec is not None:
                    target_fps[uid] = compute_record_fingerprint(u_rec)
            frozen["target_fingerprints"] = target_fps
            frozen["counts_by_source"] = persisted_counts
            counts_by_source = persisted_counts
            # Refresh latest_lineage_seq after our own UndoScope batch write.
            _, post_seq = await fetch_lineage_frames(
                call_rhino,
                document_serial_number=live.document_serial_number,
                unit_scale=live.unit_scale,
                since_seq=max(0, int(frozen.get("latest_lineage_seq") or 0)),
                include_reverted=True,
            )
            if post_seq is not None:
                frozen["latest_lineage_seq"] = post_seq
                session["latest_lineage_seq"] = post_seq
            save_review_session(session_path, session, anchor_root)

        canonical_bindings = {r.rhino_object_guid: r.canonical_id for r in updated_records}
        ready_for_publish = finalized_snapshot

        return {
            "success": True,
            "data": {
                "status": "reconciled" if ready_for_publish else "needs_confirmation",
                "message": (
                    f"Reconciliation review committed to {committed_count} object(s) (epoch {session['next_epoch']})."
                    if ready_for_publish
                    else f"Partial commit applied to {committed_count} object(s); {len(remaining_pending)} item(s) still pending."
                ),
                "nextAction": (
                    "Proceed with Speckle publish or Grasshopper handoff."
                    if ready_for_publish
                    else "Resolve remaining items or unlock skipped objects and commit again."
                ),
                "dry_run": False,
                "zero_llm_commit": True,
                "epoch": int(session["next_epoch"]),
                "document_serial_number": live.document_serial_number,
                "host_generation_id": live.host_generation_id,
                "summary": {
                    "unchanged_zero_write_count": len(frozen.get("unchanged_ids") or ()),
                    "auto_reconciled_count": len(frozen.get("auto_matched_outcomes") or ()) + len(frozen.get("auto_copy_minted_outcomes") or ()),
                    "needs_confirmation_count": len(remaining_pending),
                    "added_count": len(new_elements),
                    "removed_count": len(removed_cids),
                    "mutation_item_count": len(mutations),
                    "committed_count": committed_count,
                    "skipped_locked_count": len(skipped_locked),
                    "finalize_snapshot": finalized_snapshot,
                    "ready_for_publish": ready_for_publish,
                    "provider_id": frozen.get("provider_id", "unconfigured"),
                    "calibrated": bool(frozen.get("calibrated", False)),
                },
                "auto_reconciled": {
                    "counts_by_source": counts_by_source,
                    "resolved_confirmations": resolved_confirmations,
                },
                "added_removed": {
                    "new_elements": new_elements,
                    "removed_canonical_ids": removed_cids,
                },
                "skipped_locked_ids": sorted(skipped_locked),
                "committed_object_ids": committed_ids,
                "speckle_handoff": {
                    "ready_for_publish": ready_for_publish,
                    "ids": [r.rhino_object_guid for r in updated_records],
                    "document_serial_number": live.document_serial_number,
                    "expected_host_generation_id": live.host_generation_id,
                    "canonical_id_bindings": canonical_bindings,
                },
                "coordination_status": session.get("coordination_status") or {},
                "warnings": warnings,
            },
        }

    raise LiveBridgeError(
        "invalid_input",
        f"Unsupported review action {action!r}; expected one of: status, focus, resolve, accept_routine, clear_overlay, commit.",
    )
