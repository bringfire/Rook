"""Pillar 3 messy single-layer intake workflow (`rook_classify_and_tag`)."""

from __future__ import annotations

import asyncio
import hashlib
import json
import math
import re
import statistics
from collections import deque
from dataclasses import dataclass, replace
from pathlib import Path
from typing import AbstractSet, Any, Mapping, Sequence

from rook.decisions import (
    ChoiceQuestion,
    DecisionAnswer,
    DecisionProvider,
    DecisionState,
    MicroDecisionGraphRunner,
    MicroDecisionItemContext,
    MicroDecisionStage,
    NoulQuestion,
    ProviderCalibrationProfile,
    compute_shannon_entropy,
    create_decision_provider,
    evaluate_noul_gate,
    evaluate_tagging_policy,
    get_calibration_profile,
    render_plan_zone_highlight_png,
    render_three_view_diff_png,
)
from rook.decisions.calibration import _validate_threshold_override
from rook.speckle.paths import SpecklePathError, assert_contained_path

from .baseline import load_local_snapshot, save_local_snapshot
from .constants import (
    KEY_CANONICAL_ID,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    is_valid_canonical_uuid,
    mint_canonical_uuid,
    normalize_uuid_str,
)
from .conventions import ProjectTaxonomy, load_project_conventions
from .live_bridge import (
    CallRhinoAsync,
    LiveBridgeError,
    LiveSceneSnapshot,
    apply_tag_mutations_async,
    capture_live_rhino_snapshot,
    fetch_exact_adjacency_async,
    fetch_geometry_features_async,
)
from .models import CanonicalSnapshotRecord, ShapeMetrics, TagMutationItem


@dataclass(frozen=True, slots=True)
class IntakeCluster:
    cluster_id: str
    representative: CanonicalSnapshotRecord
    member_records: tuple[CanonicalSnapshotRecord, ...]
    neighbor_roles: tuple[str, ...]
    z_band_datum: str | None
    exact_contact: dict[str, Any] | None = None
    array_pattern: dict[str, Any] | None = None


@dataclass(frozen=True, slots=True)
class ParsedRevitBlockName:
    family: str
    type_name: str
    element_id: str
    view_name: str | None
    family_key: str


_REVIT_BLOCK_WITH_VIEW_RE = re.compile(r"^(?P<base>.+?)-(?P<eid>[0-9]{5,9})-(?P<view>[^-]*[^0-9\s-][^-]*)$")
_REVIT_BLOCK_NO_VIEW_RE = re.compile(r"^(?P<base>.+?)-(?P<eid>[0-9]{5,9})$")

_DETERMINISTIC_NON_3D_TYPES: frozenset[str] = frozenset({
    "Annotation",
    "AnnotationDot",
    "TextDot",
    "Hatch",
    "ClippingPlane",
    "Light",
    "TextEntity",
    "DimLinear",
    "DimAligned",
    "Leader",
})
_HELPER_LAYER_LEAVES: frozenset[str] = frozenset({
    "section boxes",
    "defpoints",
    "guides",
})
_GENERIC_NON_3D_TYPES: frozenset[str] = frozenset({
    "Curve",
    "Point",
    "PointSet",
})


def parse_revit_block_name(block_name: str) -> ParsedRevitBlockName | None:
    """Conservatively parse Revit DWG export block names (`<Family> - <Type>-<ElementId>[-<ViewName>]`)."""
    raw = str(block_name or "").strip()
    if not raw:
        return None
    m = _REVIT_BLOCK_WITH_VIEW_RE.match(raw)
    view_name: str | None = None
    if m is not None:
        base = m.group("base").strip()
        eid = m.group("eid")
        view_raw = m.group("view").strip()
        view_name = view_raw if view_raw else None
    else:
        m = _REVIT_BLOCK_NO_VIEW_RE.match(raw)
        if m is None:
            return None
        base = m.group("base").strip()
        eid = m.group("eid")
    if not base:
        return None
    if " - " in base:
        fam_raw, type_raw = base.split(" - ", 1)
        family = fam_raw.strip()
        type_name = type_raw.strip()
    else:
        family = base
        type_name = ""
    if not family or not any(ch.isalpha() for ch in family):
        return None
    family_key = f"{family} - {type_name}" if type_name else family
    return ParsedRevitBlockName(
        family=family,
        type_name=type_name,
        element_id=eid,
        view_name=view_name,
        family_key=family_key,
    )


def _block_cluster_key(rec: CanonicalSnapshotRecord) -> Any:
    """Return `('revit_family', family_key)` for Revit `InstanceReference` blocks, else raw `block_name`."""
    if rec.geometry_type == "InstanceReference" and rec.block_name:
        parsed = parse_revit_block_name(rec.block_name)
        if parsed is not None:
            return ("revit_family", parsed.family_key)
    return rec.block_name


def _is_revit_family_block(rec: CanonicalSnapshotRecord) -> bool:
    return isinstance(_block_cluster_key(rec), tuple)


def _cluster_revit_telemetry(cluster: IntakeCluster) -> dict[str, Any]:
    """Extract strictly advisory Revit ElementId telemetry from block names (never written to UserStrings)."""
    eids: set[str] = set()
    for m in cluster.member_records:
        if m.geometry_type == "InstanceReference" and m.block_name:
            parsed = parse_revit_block_name(m.block_name)
            if parsed is not None:
                eids.add(parsed.element_id)
    if not eids:
        return {}
    sorted_eids = sorted(eids)
    return {
        "revit_element_ids": sorted_eids[:64],
        "revit_element_id_count": len(sorted_eids),
    }


def _is_helper_layer(layer_path: str) -> bool:
    leaf = str(layer_path or "").split("::")[-1].strip().lower()
    return leaf in _HELPER_LAYER_LEAVES


def _is_deterministic_non_3d_noise(rec: CanonicalSnapshotRecord) -> bool:
    if rec.geometry_type in _DETERMINISTIC_NON_3D_TYPES:
        return True
    if rec.geometry_type in _GENERIC_NON_3D_TYPES and _is_helper_layer(rec.layer_path):
        return True
    return False


def partition_deterministic_noise(
    records: Sequence[CanonicalSnapshotRecord],
) -> tuple[list[CanonicalSnapshotRecord], list[dict[str, Any]]]:
    """Split unambiguous non-3D helper records into transparent `unclassified` entries (0 API calls)."""
    kept: list[CanonicalSnapshotRecord] = []
    noise_groups: dict[tuple[str, str], list[CanonicalSnapshotRecord]] = {}
    for rec in records:
        if _is_deterministic_non_3d_noise(rec):
            noise_groups.setdefault((rec.layer_path, rec.geometry_type), []).append(rec)
        else:
            kept.append(rec)

    noise_clusters: list[dict[str, Any]] = []
    for layer_path, geom_type in sorted(noise_groups.keys()):
        members = sorted(noise_groups[(layer_path, geom_type)], key=lambda r: r.rhino_object_guid)
        raw_id = f"noise|{layer_path}|{geom_type}|" + "|".join(r.rhino_object_guid for r in members)
        cid = "cls_noise_" + hashlib.sha256(raw_id.encode("utf-8")).hexdigest()[:10]
        noise_clusters.append(
            {
                "cluster_id": cid,
                "member_count": len(members),
                "object_ids": [r.rhino_object_guid for r in members],
                "layer_path": layer_path,
                "geometry_type": geom_type,
                "proposed_tags": {},
                "axes": {},
                "reason": "deterministic_non_3d_noise",
                "source": "deterministic_pre_filter",
            }
        )
    return kept, noise_clusters


def _quantize_dims(sh: ShapeMetrics | None, step_m: float = 0.02) -> tuple[int, int, int]:
    if sh is None or not sh.is_valid:
        return (0, 0, 0)
    dims = sorted(sh.extents)
    return tuple(int(round(d / step_m)) for d in dims)  # type: ignore[return-value]


def _effective_dims_m(rec: CanonicalSnapshotRecord) -> tuple[float, float, float] | None:
    if (
        rec.obb_extents is not None
        and len(rec.obb_extents) == 3
        and all(math.isfinite(float(x)) for x in rec.obb_extents)
        and max(rec.obb_extents) > 1e-6
    ):
        dims = sorted(max(0.0, float(x)) for x in rec.obb_extents)
        return (dims[0], dims[1], dims[2])
    sh = rec.shape
    if sh is not None and sh.is_valid:
        dims = sorted(sh.extents)
        return (dims[0], dims[1], dims[2])
    return None


def _quantize_dims_tuple(dims: tuple[float, float, float] | None, step_m: float = 0.02) -> tuple[int, int, int]:
    if dims is None:
        return (0, 0, 0)
    s = sorted(dims)
    return (int(round(s[0] / step_m)), int(round(s[1] / step_m)), int(round(s[2] / step_m)))


def _topology_bucket(rec: CanonicalSnapshotRecord) -> str:
    if rec.geometry_type == "InstanceReference":
        return "block"
    if rec.is_solid is True:
        return "solid"
    if rec.is_solid is False and rec.is_closed is False:
        return "open"
    return "unknown"


def _curved_bucket(rec: CanonicalSnapshotRecord) -> str:
    if rec.curved_face_ratio is None:
        return "unknown"
    if rec.curved_face_ratio >= 0.40:
        return "curved"
    if rec.curved_face_ratio > 0.05:
        return "mixed_curved"
    return "planar"


def _orientation_class(sh: ShapeMetrics | None) -> str:
    if sh is None or not sh.is_valid:
        return "unknown"
    dx, dy, dz = sh.extents
    if dz >= max(2.0 * max(dx, dy), 0.3):
        return "vertical"
    if dx >= max(2.0 * max(dy, dz), 0.3):
        return "horizontal_x"
    if dy >= max(2.0 * max(dx, dz), 0.3):
        return "horizontal_y"
    if min(dx, dy) >= 2.5 * max(dz, 0.01) and max(dx, dy) >= 0.3:
        return "planar"
    if max(dx, dy, dz) / max(min(dx, dy, dz), 0.02) >= 2.5 and dz >= 0.3 and max(dx, dy) >= 0.3:
        return "sloped_or_diagonal"
    return "compact"


def _orientation_class_v2(rec: CanonicalSnapshotRecord) -> str:
    dims = _effective_dims_m(rec)
    if dims is None:
        return "unknown"
    d_min, d_mid, d_max = dims
    if rec.obb_pitch_deg is not None and rec.obb_normal_pitch_deg is not None:
        pitch = float(rec.obb_pitch_deg)
        npitch = float(rec.obb_normal_pitch_deg)
        if d_max >= 2.0 * max(d_mid, 0.05) and d_max >= 0.25:
            if pitch <= 20.0:
                return "vertical"
            if pitch >= 70.0:
                return "horizontal"
            return "inclined"
        if d_mid >= 2.5 * max(d_min, 0.01) and d_max >= 0.25:
            if npitch <= 20.0:
                return "planar_horizontal"
            if npitch >= 70.0:
                return "planar_vertical"
            return "planar_sloped"
        return "compact"
    return _orientation_class(rec.shape)


def _is_slender_member(sh: ShapeMetrics | None) -> bool:
    if sh is None or not sh.is_valid:
        return False
    _, d_mid, d_max = sorted(sh.extents)
    return (d_max / max(d_mid, 0.02)) >= 3.0


def _is_slender_dims(dims: tuple[float, float, float] | None) -> bool:
    if dims is None:
        return False
    _, d_mid, d_max = dims
    return (d_max / max(d_mid, 0.02)) >= 3.0


_TOUCH_AREA_MIN_M2 = 1e-4


_EXACT_AUTHORITATIVE_CAPS = ("", "exact_brep", "partial_exact_brep")


def _member_contact_signature(
    rec: CanonicalSnapshotRecord,
    live: LiveSceneSnapshot,
    exact_adjacency_by_id: Mapping[str, Mapping[str, Any]] | None,
) -> tuple[str, bool]:
    adj = exact_adjacency_by_id.get(rec.rhino_object_guid) if exact_adjacency_by_id is not None else None
    source_cap = str(adj.get("source_capability") or "") if adj is not None else ""
    if adj is not None and source_cap in _EXACT_AUTHORITATIVE_CAPS:
        touch_edges = [
            e for e in (adj.get("edges") or ())
            if isinstance(e, Mapping) and float(e.get("shared_area_m2") or 0.0) >= _TOUCH_AREA_MIN_M2
        ]
        if touch_edges:
            touches_locked = any(
                str(e.get("target_id") or "") in live.locked_object_ids
                for e in touch_edges
            )
            return ("touch", touches_locked)
        # Only infer negative contact ("decoy" / "isolated") when the exact query was complete.
        if source_cap in ("", "exact_brep") and not bool(adj.get("capped")):
            if live.scene_neighbors.get(rec.rhino_object_guid):
                return ("decoy", False)
            return ("isolated", False)

    coarse = live.scene_neighbors.get(rec.rhino_object_guid, ())
    rel_hits = [
        n for n in coarse
        if str(n.get("relationship") or "") in ("adjacent", "supports", "intersects", "contains")
    ]
    if rel_hits:
        touches_locked = any(
            bool(n.get("neighbor_is_locked")) or (str(n.get("neighbor_id") or "") in live.locked_object_ids)
            for n in rel_hits
        )
        if touches_locked:
            return ("coarse_touch", True)
    return ("isolated", False)


def _summarize_cluster_exact_contact(
    members: Sequence[CanonicalSnapshotRecord],
    live: LiveSceneSnapshot,
    exact_adjacency_by_id: Mapping[str, Mapping[str, Any]] | None,
    rec_by_guid: Mapping[str, CanonicalSnapshotRecord],
) -> dict[str, Any]:
    touches_locked = False
    max_area = 0.0
    statuses: set[str] = set()
    target_roles: set[str] = set()
    locked_layers: set[str] = set()
    for m in members:
        sig, t_lock = _member_contact_signature(m, live, exact_adjacency_by_id)
        statuses.add(sig)
        if t_lock:
            touches_locked = True
        adj = exact_adjacency_by_id.get(m.rhino_object_guid) if exact_adjacency_by_id is not None else None
        if adj is not None:
            for e in adj.get("edges") or ():
                if not isinstance(e, Mapping):
                    continue
                area = float(e.get("shared_area_m2") or 0.0)
                if area < _TOUCH_AREA_MIN_M2:
                    continue
                max_area = max(max_area, area)
                tid = str(e.get("target_id") or "")
                t_rec = rec_by_guid.get(tid)
                if t_rec is not None:
                    role_label = t_rec.role or t_rec.layer_path
                    if role_label:
                        target_roles.add(role_label)
                    if tid in live.locked_object_ids and t_rec.layer_path:
                        locked_layers.add(t_rec.layer_path)
    if "touch" in statuses:
        status = "touch"
    elif "coarse_touch" in statuses:
        status = "coarse_touch"
    elif "decoy" in statuses:
        status = "decoy"
    else:
        status = "isolated"
    return {
        "status": status,
        "touches_locked_revit": touches_locked,
        "max_shared_area_m2": round(max_area, 6),
        "touching_target_roles": sorted(target_roles)[:4],
        "touching_locked_layers": sorted(locked_layers)[:4],
    }


def _select_connection_candidates(
    candidates: Sequence[CanonicalSnapshotRecord],
    live: LiveSceneSnapshot,
    *,
    max_probe: int = 64,
) -> list[str]:
    skip_types = {"InstanceReference", "Point", "PointSet", "Curve", "Mesh", "SubD"}
    contact_rels = {"adjacent", "supports", "intersects", "contains"}
    scored: list[tuple[int, int, str]] = []
    for rec in candidates:
        if rec.geometry_type in skip_types or rec.block_name:
            continue
        neighs = live.scene_neighbors.get(rec.rhino_object_guid, ())
        if not neighs:
            continue
        eff = _effective_dims_m(rec)
        # Match prompt scope: exact_contact only applies to compact elements (dims_m[2] <= 1.0 m).
        # Skipping giant multi-story Revit walls/slabs prevents cold-start OCCT bottlenecks on intake.
        is_compact = eff is not None and eff[2] <= 1.0
        if not is_compact:
            continue
        has_locked_close = any(
            (bool(n.get("neighbor_is_locked")) or str(n.get("neighbor_id") or "") in live.locked_object_ids)
            and (
                str(n.get("relationship") or "") in contact_rels
                or (n.get("dist_m") is not None and float(n["dist_m"]) <= 0.15)
            )
            for n in neighs
        )
        has_unlocked_close = any(
            str(n.get("relationship") or "") in contact_rels
            or (n.get("dist_m") is not None and float(n["dist_m"]) <= 0.15)
            for n in neighs
        )
        if has_locked_close:
            prio = 0
        elif has_unlocked_close:
            prio = 1
        else:
            continue
        scored.append((prio, -len(neighs), rec.rhino_object_guid))
    scored.sort()
    return [gid for _, _, gid in scored[: max(0, max_probe)]]


def _nearest_datum_name(sh: ShapeMetrics | None, datums: Mapping[str, float]) -> str | None:
    if sh is None or not sh.is_valid:
        return None
    base_z = sh.bbox_min[2]
    if not datums:
        return f"z{int(round(base_z / 2.0))}"
    best_name, best_dist = min(
        ((k, abs(base_z - v)) for k, v in datums.items()),
        key=lambda item: item[1],
    )
    return best_name if best_dist <= 3.0 else f"above_{best_name}"


def _tree_bfs_diameter(
    nodes: Sequence[int],
    adj: Mapping[int, list[tuple[int, float]]],
) -> tuple[list[int], list[float], float]:
    """Two-pass BFS diameter on an unweighted-cycle-free MST tree."""
    def _farthest(start: int) -> tuple[int, dict[int, tuple[int | None, float]], float]:
        dist: dict[int, float] = {start: 0.0}
        parent: dict[int, tuple[int | None, float]] = {start: (None, 0.0)}
        q: deque[int] = deque([start])
        far_node = start
        far_dist = 0.0
        while q:
            u = q.popleft()
            du = dist[u]
            if (du > far_dist + 1e-9) or (abs(du - far_dist) <= 1e-9 and u < far_node):
                far_dist = du
                far_node = u
            for v, w in sorted(adj.get(u, ()), key=lambda item: item[0]):
                if v not in dist:
                    dist[v] = du + w
                    parent[v] = (u, w)
                    q.append(v)
        return far_node, parent, far_dist

    u, _, _ = _farthest(nodes[0])
    v, parent, total_len = _farthest(u)
    path_nodes: list[int] = []
    edge_weights: list[float] = []
    cur: int | None = v
    while cur is not None:
        path_nodes.append(cur)
        p, w = parent[cur]
        if p is not None:
            edge_weights.append(w)
        cur = p
    path_nodes.reverse()
    edge_weights.reverse()
    return path_nodes, edge_weights, total_len


def _dims_section_compatible(a: CanonicalSnapshotRecord, b: CanonicalSnapshotRecord) -> bool:
    key_a = _block_cluster_key(a)
    key_b = _block_cluster_key(b)
    if key_a or key_b:
        if key_a != key_b:
            return False
        # Non-Revit exact blocks remain matched by raw block_name alone; Revit family-keyed blocks
        # also require compatible orientation and OBB dimensions so distinct assemblies never merge.
        if not (isinstance(key_a, tuple) and isinstance(key_b, tuple)):
            return True
    oa = _orientation_class_v2(a)
    ob = _orientation_class_v2(b)
    if oa != ob:
        if (
            a.obb_pitch_deg is not None
            and b.obb_pitch_deg is not None
            and a.obb_normal_pitch_deg is not None
            and b.obb_normal_pitch_deg is not None
        ):
            if (
                abs(a.obb_pitch_deg - b.obb_pitch_deg) > 25.0
                or abs(a.obb_normal_pitch_deg - b.obb_normal_pitch_deg) > 25.0
            ):
                return False
        else:
            return False
    da = _effective_dims_m(a)
    db = _effective_dims_m(b)
    if da is None or db is None:
        return True
    return (
        max(da[0], db[0]) <= 2.2 * max(min(da[0], db[0]), 0.02)
        and max(da[1], db[1]) <= 2.2 * max(min(da[1], db[1]), 0.02)
        and max(da[2], db[2]) <= 2.2 * max(min(da[2], db[2]), 0.05)
    )


def _merge_rhythmic_arrays(
    clusters: list[IntakeCluster],
    live: LiveSceneSnapshot,
    exact_adjacency_by_id: Mapping[str, Mapping[str, Any]] | None,
    rec_by_guid: Mapping[str, CanonicalSnapshotRecord],
) -> list[IntakeCluster]:
    """Merge spatially periodic whole clusters via member-level MST + 2-pass BFS diameter + gap segmentation."""
    if not clusters:
        return clusters

    sibling_cluster_groups: dict[tuple[Any, ...], list[int]] = {}
    for c_idx, c in enumerate(clusters):
        rep = c.representative
        skey = (
            rep.layer_path,
            rep.geometry_type,
            _block_cluster_key(rep),
            _topology_bucket(rep),
            _curved_bucket(rep),
            _member_contact_signature(rep, live, exact_adjacency_by_id),
        )
        sibling_cluster_groups.setdefault(skey, []).append(c_idx)

    merged_results: list[IntakeCluster] = []
    consumed_cluster_idxs: set[int] = set()
    annotated_clusters: dict[int, IntakeCluster] = {}

    for skey in sorted(sibling_cluster_groups.keys(), key=repr):
        c_idxs = sibling_cluster_groups[skey]
        member_entries: list[tuple[int, CanonicalSnapshotRecord, tuple[float, float, float]]] = []
        for c_idx in c_idxs:
            for m in clusters[c_idx].member_records:
                if m.shape is not None and m.shape.is_valid:
                    member_entries.append((c_idx, m, m.shape.centroid))

        if len(member_entries) < 3 or len(member_entries) > 256:
            continue

        member_entries.sort(key=lambda item: item[1].rhino_object_guid)
        n_mem = len(member_entries)
        pairs: list[tuple[float, int, int]] = []
        for ii in range(n_mem):
            _, ma, pa = member_entries[ii]
            for jj in range(ii + 1, n_mem):
                _, mb, pb = member_entries[jj]
                if not _dims_section_compatible(ma, mb):
                    continue
                dx = pa[0] - pb[0]
                dy = pa[1] - pb[1]
                dz = pa[2] - pb[2]
                d = math.sqrt(dx * dx + dy * dy + dz * dz)
                pairs.append((d, ii, jj))
        pairs.sort()

        parent_uf: list[int] = list(range(n_mem))

        def _find(x: int) -> int:
            while parent_uf[x] != x:
                parent_uf[x] = parent_uf[parent_uf[x]]
                x = parent_uf[x]
            return x

        mst_edges: list[tuple[int, int, float]] = []
        for d, u, v in pairs:
            ru, rv = _find(u), _find(v)
            if ru != rv:
                parent_uf[rv] = ru
                mst_edges.append((u, v, d))

        if len(mst_edges) < 2:
            continue

        comp_nodes_map: dict[int, list[int]] = {}
        for i in range(n_mem):
            comp_nodes_map.setdefault(_find(i), []).append(i)
        comp_edges_map: dict[int, list[tuple[int, int, float]]] = {}
        for u, v, d in mst_edges:
            comp_edges_map.setdefault(_find(u), []).append((u, v, d))

        for root in sorted(comp_nodes_map.keys()):
            nodes = sorted(comp_nodes_map[root])
            edges = comp_edges_map.get(root, [])
            if len(nodes) < 3 or len(edges) < 2:
                continue

            adj_full: dict[int, list[tuple[int, float]]] = {n: [] for n in nodes}
            for u, v, w in edges:
                adj_full[u].append((v, w))
                adj_full[v].append((u, w))

            _, diam_weights, _ = _tree_bfs_diameter(nodes, adj_full)
            pos_spacings = [w for w in diam_weights if w > 0.05]
            if len(pos_spacings) < 2:
                continue
            s_med = float(statistics.median(pos_spacings))
            if s_med <= 0.05:
                continue

            kept_edges = [(u, v, w) for (u, v, w) in edges if 0.05 < w <= 1.6 * s_med]
            if len(kept_edges) < 2:
                continue

            adj_seg: dict[int, list[tuple[int, float]]] = {n: [] for n in nodes}
            for u, v, w in kept_edges:
                adj_seg[u].append((v, w))
                adj_seg[v].append((u, w))

            visited: set[int] = set()
            for start in nodes:
                if start in visited:
                    continue
                sub_nodes: list[int] = []
                sub_edges: list[tuple[int, int, float]] = []
                q = deque([start])
                visited.add(start)
                while q:
                    cur = q.popleft()
                    sub_nodes.append(cur)
                    for nb, w in adj_seg[cur]:
                        if cur < nb:
                            sub_edges.append((cur, nb, w))
                        if nb not in visited:
                            visited.add(nb)
                            q.append(nb)

                if len(sub_nodes) < 3 or len(sub_edges) < 2:
                    continue

                spacings_sub = [w for _, _, w in sub_edges]
                mean_s = sum(spacings_sub) / len(spacings_sub)
                if mean_s <= 0.05:
                    continue
                std_s = statistics.pstdev(spacings_sub) if len(spacings_sub) >= 2 else 0.0
                cv_s = std_s / mean_s
                if cv_s > 0.18:
                    continue

                diam_nodes_sub, diam_weights_sub, diam_len_sub = _tree_bfs_diameter(sub_nodes, adj_seg)
                if len(diam_nodes_sub) < 3 or sum(1 for w in diam_weights_sub if w > 0.05) < 2:
                    continue

                sub_member_guids = {member_entries[idx][1].rhino_object_guid for idx in sub_nodes}
                contained_cluster_idxs = [
                    c_idx
                    for c_idx in c_idxs
                    if c_idx not in consumed_cluster_idxs
                    and c_idx not in annotated_clusters
                    and clusters[c_idx].member_records
                    and all(m.rhino_object_guid in sub_member_guids for m in clusters[c_idx].member_records)
                ]
                if not contained_cluster_idxs:
                    continue

                array_meta = {
                    "merged_clusters": len(contained_cluster_idxs),
                    "member_count": sum(len(clusters[c_idx].member_records) for c_idx in contained_cluster_idxs),
                    "median_spacing_m": round(float(statistics.median(spacings_sub)), 4),
                    "spacing_cv": round(cv_s, 4),
                    "diameter_count": len(diam_nodes_sub),
                    "diameter_length_m": round(diam_len_sub, 4),
                }

                if len(contained_cluster_idxs) == 1:
                    c0 = contained_cluster_idxs[0]
                    if len(clusters[c0].member_records) >= 3:
                        annotated_clusters[c0] = replace(clusters[c0], array_pattern=array_meta)
                    continue

                # Whole-cluster 100% containment merge
                all_members: list[CanonicalSnapshotRecord] = []
                for c_idx in contained_cluster_idxs:
                    consumed_cluster_idxs.add(c_idx)
                    all_members.extend(clusters[c_idx].member_records)
                all_members.sort(key=lambda r: r.rhino_object_guid)
                rep = all_members[0]
                raw_id = "array|" + "|".join(r.rhino_object_guid for r in all_members)
                cid = "cls_" + hashlib.sha256(raw_id.encode("utf-8")).hexdigest()[:10]
                neigh = tuple(
                    sorted(
                        {
                            str(n.get("neighbor_role") or "")
                            for m in all_members
                            for n in live.scene_neighbors.get(m.rhino_object_guid, ())
                            if n.get("neighbor_role")
                        }
                    )[:4]
                )
                z_bands = {
                    clusters[c_idx].z_band_datum
                    for c_idx in contained_cluster_idxs
                    if clusters[c_idx].z_band_datum is not None
                }
                merged_results.append(
                    IntakeCluster(
                        cluster_id=cid,
                        representative=rep,
                        member_records=tuple(all_members),
                        neighbor_roles=neigh,
                        z_band_datum=(
                            next(iter(sorted(z_bands)))
                            if len(z_bands) == 1
                            else ("multi_datum" if len(z_bands) > 1 else None)
                        ),
                        exact_contact=_summarize_cluster_exact_contact(
                            all_members, live, exact_adjacency_by_id, rec_by_guid
                        ),
                        array_pattern=array_meta,
                    )
                )

    for idx, c in enumerate(clusters):
        if idx not in consumed_cluster_idxs:
            merged_results.append(annotated_clusters.get(idx, c))
    return merged_results


def _layer_matches(
    layer_path: str,
    *,
    layer_filter: str | None = None,
    layer_prefix: str | None = None,
) -> bool:
    """Match layer exact full-path or leaf name (case-insensitive), plus optional prefix."""
    lp = layer_path.strip().lower()
    leaf = lp.split("::")[-1]
    if layer_filter is not None and layer_filter.strip():
        lf = layer_filter.strip().lower()
        if lp != lf and leaf != lf:
            return False
    if layer_prefix is not None and layer_prefix.strip():
        pref = layer_prefix.strip().lower()
        if not lp.startswith(pref) and not leaf.startswith(pref):
            return False
    return True


def _resolve_intake_confirmations(
    confirmations: Sequence[Any],
    clusters: Sequence[IntakeCluster],
) -> dict[str, Any]:
    """Validate and expand bulk intake confirmations (`cluster_id` | `layer` | `object_ids`)."""
    cluster_by_id = {c.cluster_id: c for c in clusters}
    member_to_cid: dict[str, str] = {}
    for c in clusters:
        for r in c.member_records:
            member_to_cid[r.rhino_object_guid] = c.cluster_id

    # Store rules with specificity: layer=1, cluster_id=2, object_ids=3
    rules_by_oid: dict[str, tuple[int, str, dict[str, str]]] = {}
    seen_layers: set[str] = set()
    seen_cids: set[str] = set()
    seen_oids: set[str] = set()

    def _apply_rule(oid: str, spec: int, action: str, tags: dict[str, str]) -> None:
        existing = rules_by_oid.get(oid)
        if existing is not None and spec == existing[0]:
            raise LiveBridgeError(
                "invalid_input",
                f"Duplicate/conflicting confirmation rules at the same specificity target object {oid!r}.",
                details={"object_id": oid},
            )
        if existing is None or spec > existing[0]:
            rules_by_oid[oid] = (spec, action, dict(tags))

    for raw_conf in confirmations:
        if not isinstance(raw_conf, Mapping):
            raise LiveBridgeError("invalid_input", "Each confirmation entry must be an object.")
        sel_cid = str(raw_conf.get("cluster_id") or "").strip() if raw_conf.get("cluster_id") is not None else ""
        sel_layer = str(raw_conf.get("layer") or "").strip() if raw_conf.get("layer") is not None else ""
        raw_oids = raw_conf.get("object_ids")
        has_oids = raw_oids is not None
        selectors_set = sum((bool(sel_cid), bool(sel_layer), has_oids))
        if selectors_set != 1:
            raise LiveBridgeError(
                "invalid_input",
                "Each confirmation must specify exactly one target selector: 'cluster_id', 'layer', or 'object_ids'.",
            )

        action = str(raw_conf.get("action") or "approve").strip().lower()
        if action not in ("approve", "override", "skip"):
            raise LiveBridgeError("invalid_input", f"Unsupported intake confirmation action {action!r}.")

        explicit_tags: dict[str, str] = {}
        for ax in ("subsystem", "role", "material_intent", "category"):
            val = raw_conf.get(ax)
            if val is not None and str(val).strip():
                explicit_tags[ax] = str(val).strip()

        if sel_cid:
            if sel_cid not in cluster_by_id:
                raise LiveBridgeError(
                    "stale_confirmation_target",
                    f"Confirmation references unknown/stale cluster_id {sel_cid!r}.",
                    details={"cluster_id": sel_cid},
                )
            if sel_cid in seen_cids:
                raise LiveBridgeError("invalid_input", f"Duplicate confirmation for cluster_id {sel_cid!r}.")
            seen_cids.add(sel_cid)
            for r in cluster_by_id[sel_cid].member_records:
                _apply_rule(r.rhino_object_guid, 2, action, explicit_tags)
        elif sel_layer:
            lkey = sel_layer.lower()
            if lkey in seen_layers:
                raise LiveBridgeError("invalid_input", f"Duplicate confirmation for layer {sel_layer!r}.")
            seen_layers.add(lkey)
            matched_clusters = [
                c for c in clusters if _layer_matches(c.representative.layer_path, layer_filter=sel_layer)
            ]
            if not matched_clusters:
                raise LiveBridgeError(
                    "stale_confirmation_target",
                    f"Confirmation references layer {sel_layer!r} with no matching clusters in scope.",
                    details={"layer": sel_layer},
                )
            for c in matched_clusters:
                for r in c.member_records:
                    _apply_rule(r.rhino_object_guid, 1, action, explicit_tags)
        else:
            if not isinstance(raw_oids, list) or not raw_oids:
                raise LiveBridgeError("invalid_input", "Confirmation 'object_ids' must be a non-empty array of GUIDs.")
            for raw_oid in raw_oids:
                oid = normalize_uuid_str(str(raw_oid or "")) or str(raw_oid or "").strip().lower()
                if not oid or oid not in member_to_cid:
                    raise LiveBridgeError(
                        "stale_confirmation_target",
                        f"Confirmation references unknown/out-of-scope object_id {raw_oid!r}.",
                        details={"object_id": raw_oid},
                    )
                if oid in seen_oids:
                    raise LiveBridgeError("invalid_input", f"Duplicate confirmation for object_id {oid!r}.")
                seen_oids.add(oid)
                _apply_rule(oid, 3, action, explicit_tags)

    per_object_rule: dict[str, tuple[str, dict[str, str]]] = {
        oid: (action, tags) for oid, (_spec, action, tags) in rules_by_oid.items()
    }
    fully_resolved_cids: set[str] = set()
    for c in clusters:
        all_resolved = True
        for r in c.member_records:
            rule = per_object_rule.get(r.rhino_object_guid)
            if rule is None:
                all_resolved = False
                break
            act, tags = rule
            if act == "skip":
                continue
            if act == "override" and tags.get("subsystem") and tags.get("role"):
                continue
            all_resolved = False
            break
        if all_resolved:
            fully_resolved_cids.add(c.cluster_id)

    return {
        "has_confirmations": bool(confirmations),
        "per_object_rule": per_object_rule,
        "fully_resolved_cluster_ids": fully_resolved_cids,
    }


def cluster_intake_objects_paginated(
    live: LiveSceneSnapshot,
    *,
    layer_filter: str | None = None,
    layer_prefix: str | None = None,
    target_ids: Sequence[str] | None = None,
    only_untagged: bool = True,
    max_clusters: int = 50,
    cluster_offset: int = 0,
    exact_adjacency_by_id: Mapping[str, Mapping[str, Any]] | None = None,
    exclude_object_ids: AbstractSet[str] | None = None,
) -> tuple[list[IntakeCluster], list[str], int, int]:
    """Deterministically group untagged unlocked objects into paginated clusters.

    Returns `(page, skipped_locked, deferred_clusters, total_clusters)`.
    """
    want_ids: set[str] | None = None
    skipped_locked: list[str] = []
    if target_ids:
        want_ids = {normalize_uuid_str(x) or x.lower() for x in target_ids if str(x).strip()}

    candidates: list[CanonicalSnapshotRecord] = []
    for rec in live.records:
        gid = rec.rhino_object_guid
        if gid in live.locked_object_ids:
            if want_ids is not None and gid in want_ids:
                skipped_locked.append(gid)
            continue
        if exclude_object_ids and gid in exclude_object_ids:
            continue
        if want_ids is not None:
            if gid not in want_ids:
                continue
        else:
            if not _layer_matches(
                rec.layer_path,
                layer_filter=layer_filter,
                layer_prefix=layer_prefix,
            ):
                continue
            if only_untagged and rec.role and rec.subsystem:
                continue
        candidates.append(rec)

    rec_by_guid = {r.rhino_object_guid: r for r in live.records}
    buckets: dict[tuple[Any, ...], list[CanonicalSnapshotRecord]] = {}
    for rec in candidates:
        z_band = _nearest_datum_name(rec.shape, live.revit_datums)
        topo_b = _topology_bucket(rec)
        curved_b = _curved_bucket(rec)
        block_key = _block_cluster_key(rec)
        is_revit_family = isinstance(block_key, tuple)
        eff_dims = _effective_dims_m(rec)
        contact_key = _member_contact_signature(rec, live, exact_adjacency_by_id)
        if rec.block_name and not is_revit_family:
            orient = "block"
            dim_key: tuple[Any, ...] = ("block", rec.block_name)
        else:
            orient = _orientation_class_v2(rec)
            if _is_slender_dims(eff_dims) and eff_dims is not None:
                d_min, d_mid, _ = eff_dims
                dim_key = ("slender", int(round(d_min / 0.02)), int(round(d_mid / 0.02)))
            else:
                dim_key = ("rigid", *_quantize_dims_tuple(eff_dims))
        # FL-002: Exclude mutable neighbor_role from cluster bucket key & cluster_id hash.
        key = (
            rec.layer_path,
            rec.geometry_type,
            block_key,
            topo_b,
            curved_b,
            orient,
            dim_key,
            z_band,
            contact_key,
        )
        buckets.setdefault(key, []).append(rec)

    clusters: list[IntakeCluster] = []
    for key in sorted(buckets.keys(), key=lambda k: repr(k)):
        raw_members = buckets[key]
        dim_mode = key[6][0] if key[6] else "rigid"
        if dim_mode == "slender" and len(raw_members) > 1:
            ordered_members = sorted(
                raw_members,
                key=lambda r: ((_effective_dims_m(r) or (0.0, 0.0, 0.0))[2], r.rhino_object_guid),
            )
            sub_groups: list[list[CanonicalSnapshotRecord]] = []
            cur_group: list[CanonicalSnapshotRecord] = []
            anchor_len = 0.0
            for m in ordered_members:
                eff_m = _effective_dims_m(m)
                m_len = eff_m[2] if eff_m is not None else 0.0
                if not cur_group:
                    cur_group = [m]
                    anchor_len = m_len
                elif m_len <= 2.2 * max(anchor_len, 0.02):
                    cur_group.append(m)
                else:
                    sub_groups.append(cur_group)
                    cur_group = [m]
                    anchor_len = m_len
            if cur_group:
                sub_groups.append(cur_group)
        else:
            sub_groups = [sorted(raw_members, key=lambda r: r.rhino_object_guid)]

        for members in sub_groups:
            members = sorted(members, key=lambda r: r.rhino_object_guid)
            rep = members[0]
            raw_id = "|".join([str(key), rep.rhino_object_guid])
            cid = "cls_" + hashlib.sha256(raw_id.encode("utf-8")).hexdigest()[:10]
            neigh = tuple(
                sorted(
                    {
                        str(n.get("neighbor_role") or "")
                        for m in members
                        for n in live.scene_neighbors.get(m.rhino_object_guid, ())
                        if n.get("neighbor_role")
                    }
                )[:4]
            )
            clusters.append(
                IntakeCluster(
                    cluster_id=cid,
                    representative=rep,
                    member_records=tuple(members),
                    neighbor_roles=neigh,
                    z_band_datum=str(key[7]) if key[7] is not None else None,
                    exact_contact=_summarize_cluster_exact_contact(
                        members, live, exact_adjacency_by_id, rec_by_guid
                    ),
                )
            )

    clusters = _merge_rhythmic_arrays(clusters, live, exact_adjacency_by_id, rec_by_guid)
    clusters.sort(key=lambda c: (-len(c.member_records), c.cluster_id))
    total_clusters = len(clusters)
    limit = max(1, min(250, int(max_clusters)))
    offset = max(0, int(cluster_offset))
    page = clusters[offset : offset + limit]
    deferred = max(0, total_clusters - (offset + len(page)))
    return page, sorted(skipped_locked), deferred, total_clusters


def cluster_intake_objects(
    live: LiveSceneSnapshot,
    *,
    layer_filter: str | None = None,
    target_ids: Sequence[str] | None = None,
    only_untagged: bool = True,
    max_clusters: int = 50,
    exact_adjacency_by_id: Mapping[str, Mapping[str, Any]] | None = None,
    exclude_object_ids: AbstractSet[str] | None = None,
) -> tuple[list[IntakeCluster], list[str], int]:
    """Deterministically group untagged unlocked objects into coherent Wave-2 clusters."""
    page, skipped_locked, deferred, _total = cluster_intake_objects_paginated(
        live,
        layer_filter=layer_filter,
        target_ids=target_ids,
        only_untagged=only_untagged,
        max_clusters=max_clusters,
        cluster_offset=0,
        exact_adjacency_by_id=exact_adjacency_by_id,
        exclude_object_ids=exclude_object_ids,
    )
    return page, skipped_locked, deferred


def _compute_array_yaw_span_deg(members: Sequence[CanonicalSnapshotRecord]) -> float | None:
    """Compute minimal angular spread (in degrees, mod 180) across member OBB yaw axes."""
    yaws = sorted(
        float(m.obb_yaw_deg) % 180.0
        for m in members
        if m.obb_yaw_deg is not None and math.isfinite(float(m.obb_yaw_deg))
    )
    if len(yaws) < 2:
        return None
    max_gap = max((yaws[i + 1] - yaws[i] for i in range(len(yaws) - 1)), default=0.0)
    wrap_gap = (yaws[0] + 180.0) - yaws[-1]
    max_gap = max(max_gap, wrap_gap)
    return round(max(0.0, 180.0 - max_gap), 1)


_COINCIDENT_TOL_M = 0.005
_COINCIDENT_CELL_M = 0.02
_DUPLICATE_CLUSTER_RATIO_MIN = 0.50


def _build_unlocked_spatial_index(
    live: LiveSceneSnapshot,
    *,
    cell_m: float = _COINCIDENT_CELL_M,
) -> dict[tuple[str, int, int, int], list[CanonicalSnapshotRecord]]:
    """Build O(N) spatial hash over unlocked live records with valid ShapeMetrics."""
    inv = 1.0 / max(cell_m, 1e-4)
    grid: dict[tuple[str, int, int, int], list[CanonicalSnapshotRecord]] = {}
    for rec in live.records:
        if rec.rhino_object_guid in live.locked_object_ids:
            continue
        sh = rec.shape
        if sh is None or not sh.is_valid:
            continue
        cx, cy, cz = sh.centroid
        key = (
            rec.geometry_type,
            int(math.floor(cx * inv)),
            int(math.floor(cy * inv)),
            int(math.floor(cz * inv)),
        )
        grid.setdefault(key, []).append(rec)
    return grid


def _compute_coincident_duplicate_stats(
    cluster: IntakeCluster,
    live: LiveSceneSnapshot,
    *,
    tol_m: float = _COINCIDENT_TOL_M,
    cell_m: float = _COINCIDENT_CELL_M,
    spatial_index: Mapping[tuple[str, int, int, int], Sequence[CanonicalSnapshotRecord]] | None = None,
) -> tuple[int, float]:
    """Detect CAD coincident duplicate geometry (centroid & bbox delta <= tol_m) in O(N)."""
    grid = spatial_index if spatial_index is not None else _build_unlocked_spatial_index(live, cell_m=cell_m)
    inv = 1.0 / max(cell_m, 1e-4)
    dup_count = 0
    for mem in cluster.member_records:
        if mem.rhino_object_guid in live.locked_object_ids:
            continue
        msh = mem.shape
        if msh is None or not msh.is_valid:
            continue
        mx, my, mz = msh.centroid
        gx = int(math.floor(mx * inv))
        gy = int(math.floor(my * inv))
        gz = int(math.floor(mz * inv))
        found_dup = False
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1):
                for dz in (-1, 0, 1):
                    bucket = grid.get((mem.geometry_type, gx + dx, gy + dy, gz + dz))
                    if not bucket:
                        continue
                    for cand in bucket:
                        if cand.rhino_object_guid == mem.rhino_object_guid:
                            continue
                        csh = cand.shape
                        if csh is None or not csh.is_valid:
                            continue
                        cx, cy, cz = csh.centroid
                        if math.sqrt((mx - cx) ** 2 + (my - cy) ** 2 + (mz - cz) ** 2) > tol_m:
                            continue
                        max_min_d = max(abs(a - b) for a, b in zip(msh.bbox_min, csh.bbox_min))
                        max_max_d = max(abs(a - b) for a, b in zip(msh.bbox_max, csh.bbox_max))
                        if max_min_d <= tol_m and max_max_d <= tol_m:
                            found_dup = True
                            break
                    if found_dup:
                        break
                if found_dup:
                    break
            if found_dup:
                break
        if found_dup:
            dup_count += 1
    ratio = round(dup_count / max(1, len(cluster.member_records)), 4)
    return dup_count, ratio


def _build_cluster_base_state(
    cluster: IntakeCluster,
    live: LiveSceneSnapshot,
    *,
    geo_features: Mapping[str, Any] | None = None,
    duplicate_stats: tuple[int, float] | None = None,
    taxonomy: ProjectTaxonomy | None = None,
) -> dict[str, Any]:
    rep = cluster.representative
    sh = rep.shape
    eff_dims = _effective_dims_m(rep)
    ext = [round(x, 4) for x in eff_dims] if eff_dims is not None else None
    cen = [round(x, 4) for x in sh.centroid] if (sh and sh.is_valid) else None
    z_offsets = (
        {k: round(sh.centroid[2] - v, 4) for k, v in sorted(live.revit_datums.items())}
        if (sh and sh.is_valid and live.revit_datums)
        else {}
    )
    node_meta = live.scene_node_meta.get(rep.rhino_object_guid, {})

    orient_cls = _orientation_class_v2(rep)
    slenderness_ratio: float | None = None
    extent_ratios: list[float] | None = None
    fill_ratio: float | None = None
    obb_vol = (
        float(geo_features["obb_volume_m3"])
        if geo_features and geo_features.get("obb_volume_m3") is not None
        else rep.obb_volume
    )
    true_vol = (
        float(geo_features["true_volume_m3"])
        if geo_features and geo_features.get("true_volume_m3") is not None
        else None
    )
    true_area = (
        float(geo_features["true_area_m2"])
        if geo_features and geo_features.get("true_area_m2") is not None
        else None
    )
    if eff_dims is not None:
        d_min, d_mid, d_max = eff_dims
        slenderness_ratio = round(d_max / max(d_mid, 0.02), 3)
        extent_ratios = [round(d_mid / max(d_min, 0.005), 3), round(d_max / max(d_mid, 0.005), 3)]

    if geo_features and geo_features.get("fill_ratio") is not None:
        fill_ratio = float(geo_features["fill_ratio"])
    elif rep.is_solid is True and sh is not None and sh.is_valid and sh.volume is not None and obb_vol and obb_vol > 1e-9:
        fill_ratio = round(min(1.05, float(sh.volume) / obb_vol), 4)
    elif rep.is_solid is None and sh is not None and sh.is_valid and sh.volume is not None and rep.obb_extents is None:
        # Legacy synthetic unit-test fallback when neither OBB nor topology exists
        dx, dy, dz = sh.extents
        bbox_vol = dx * dy * dz
        if bbox_vol > 1e-9:
            fill_ratio = round(float(sh.volume) / bbox_vol, 4)

    valid_lengths = [
        ed[2]
        for m in cluster.member_records
        if (ed := _effective_dims_m(m)) is not None
    ]
    member_length_range_m = (
        [round(min(valid_lengths), 4), round(max(valid_lengths), 4)]
        if valid_lengths
        else None
    )
    dup_count, dup_ratio = (
        duplicate_stats
        if duplicate_stats is not None
        else _compute_coincident_duplicate_stats(cluster, live)
    )
    is_block_instance = rep.geometry_type == "InstanceReference" or bool(rep.block_name)
    is_open_planar_shell = bool(
        not is_block_instance
        and rep.is_solid is False
        and rep.curved_face_ratio is not None
        and rep.curved_face_ratio == 0.0
    )
    is_non_3d_curve = rep.geometry_type in _GENERIC_NON_3D_TYPES
    is_non_3d_noise = is_non_3d_curve or rep.geometry_type in _DETERMINISTIC_NON_3D_TYPES
    is_reference_layer = _is_helper_layer(rep.layer_path)
    parsed_block = parse_revit_block_name(rep.block_name) if (is_block_instance and rep.block_name) else None
    is_periodic_array = bool(cluster.array_pattern)
    is_duplicate_cluster = bool(dup_ratio >= _DUPLICATE_CLUSTER_RATIO_MIN)
    is_uncapped_3d_shell = bool(
        not is_block_instance
        and rep.is_solid is False
        and rep.is_closed is False
        and rep.curved_face_ratio is not None
        and rep.curved_face_ratio == 0.0
        and eff_dims is not None
        and eff_dims[0] >= 0.05
    )
    is_isolated_flat_sheet = bool(
        not is_block_instance
        and rep.is_solid is False
        and rep.is_closed is False
        and eff_dims is not None
        and eff_dims[0] <= 0.01
        and not cluster.array_pattern
        and not cluster.neighbor_roles
        and (cluster.exact_contact is None or cluster.exact_contact.get("status") == "isolated")
    )

    state_obj: dict[str, Any] = {
        "cluster_id": cluster.cluster_id,
        "member_count": len(cluster.member_records),
        "layer_path": rep.layer_path,
        "geometry_type": rep.geometry_type,
        "block_name": rep.block_name or None,
        "is_block_instance": is_block_instance,
        "block_family": parsed_block.family if parsed_block is not None else None,
        "block_type": (parsed_block.type_name or None) if parsed_block is not None else None,
        "block_family_key": parsed_block.family_key if parsed_block is not None else None,
        "orientation_class": orient_cls,
        "obb_pitch_deg": round(rep.obb_pitch_deg, 2) if rep.obb_pitch_deg is not None else None,
        "obb_normal_pitch_deg": round(rep.obb_normal_pitch_deg, 2) if rep.obb_normal_pitch_deg is not None else None,
        "obb_yaw_deg": round(rep.obb_yaw_deg, 1) if rep.obb_yaw_deg is not None else None,
        "array_yaw_span_deg": _compute_array_yaw_span_deg(cluster.member_records),
        "is_solid": rep.is_solid,
        "is_closed": rep.is_closed,
        "curved_face_ratio": round(rep.curved_face_ratio, 4) if rep.curved_face_ratio is not None else None,
        "is_open_planar_shell": is_open_planar_shell,
        "is_non_3d_curve": is_non_3d_curve,
        "is_non_3d_noise": is_non_3d_noise,
        "is_reference_layer": is_reference_layer,
        "is_periodic_array": is_periodic_array,
        "is_uncapped_3d_shell": is_uncapped_3d_shell,
        "is_isolated_flat_sheet": is_isolated_flat_sheet,
        "is_duplicate_cluster": is_duplicate_cluster,
        "coincident_duplicate_count": dup_count,
        "coincident_duplicate_ratio": dup_ratio,
        "member_length_range_m": member_length_range_m,
        "slenderness_ratio": slenderness_ratio,
        "extent_ratios": extent_ratios,
        "fill_ratio": fill_ratio,
        "dims_m": ext,
        "obb_volume_m3": round(obb_vol, 5) if obb_vol is not None else None,
        "true_volume_m3": round(true_vol, 5) if true_vol is not None else None,
        "true_area_m2": round(true_area, 4) if true_area is not None else None,
        "centroid_m": cen,
        "bbox_min_m": [round(x, 4) for x in sh.bbox_min] if (sh and sh.is_valid) else None,
        "bbox_max_m": [round(x, 4) for x in sh.bbox_max] if (sh and sh.is_valid) else None,
        "area_m2": round(float(sh.area), 4) if (sh and sh.is_valid and sh.area is not None) else None,
        "volume_m3": round(float(true_vol if true_vol is not None else sh.volume), 5)
        if (true_vol is not None or (sh and sh.is_valid and sh.volume is not None))
        else None,
        "scene_shape_class": node_meta.get("shapeClass"),
        "is_vertical": node_meta.get("isVertical"),
        "is_horizontal": node_meta.get("isHorizontal"),
        "neighbor_roles": list(cluster.neighbor_roles),
        "exact_contact": cluster.exact_contact,
        "array_pattern": cluster.array_pattern,
        "z_band": cluster.z_band_datum,
        "revit_datum_offsets_m": z_offsets,
    }
    if taxonomy is not None:
        hint = taxonomy.resolve_layer_hint(rep.layer_path)
        if hint is not None:
            state_obj["layer_hint"] = hint
    return state_obj


def _trim_large_datums(state_obj: dict[str, Any]) -> dict[str, Any]:
    z_offsets = state_obj.get("revit_datum_offsets_m")
    if isinstance(z_offsets, Mapping) and len(z_offsets) > 8:
        if len(json.dumps(state_obj, separators=(",", ":")).encode("utf-8")) > 60_000:
            state_obj["revit_datum_offsets_m"] = dict(
                sorted(z_offsets.items(), key=lambda kv: abs(float(kv[1])))[:8]
            )
    return state_obj


def _render_cluster_three_view(cluster: IntakeCluster, live: LiveSceneSnapshot):
    rep = cluster.representative
    context_shapes = [
        r.shape
        for r in live.records[:80]
        if r.shape is not None and r.shape.is_valid and r.rhino_object_guid != rep.rhino_object_guid
    ]
    cand_shapes = [
        (f"M{idx + 2}", m.shape)
        for idx, m in enumerate(cluster.member_records[1:5])
        if m.shape is not None and m.shape.is_valid
    ]
    return render_three_view_diff_png(
        title=f"Intake {cluster.cluster_id} ({len(cluster.member_records)}x {rep.geometry_type})",
        target_shape=rep.shape,
        candidate_shapes=cand_shapes,
        context_shapes=context_shapes,
        revit_datums=live.revit_datums or None,
        target_label="T1",
    )


def _build_intake_state_and_questions(
    cluster: IntakeCluster,
    live: LiveSceneSnapshot,
    taxonomy: ProjectTaxonomy,
    *,
    render_images: bool,
    geo_features: Mapping[str, Any] | None = None,
) -> tuple[DecisionState, tuple[ChoiceQuestion, ...]]:
    """Backward-compatible single-state/4-question builder used by legacy unit tests."""
    state_obj = _trim_large_datums(
        _build_cluster_base_state(cluster, live, geo_features=geo_features)
    )
    img = _render_cluster_three_view(cluster, live) if render_images else None
    questions = (
        ChoiceQuestion(
            id="subsystem",
            instructions=(
                "Assign the architectural subsystem aligning with the element's geometric role, "
                "orientation_class, obb_pitch_deg, obb_yaw_deg, curved_face_ratio, array_pattern, "
                "exact_contact, is_solid, elevation, and neighbor context against the taxonomy criteria. "
                "Reserve UNCLASSIFIED for unclosed planar non-solid construction shells "
                "(is_solid=false with curved_face_ratio==0), 2D curves, or non-architectural helper geometry."
            ),
            options=taxonomy.subsystem_options,
            criteria=taxonomy.subsystems,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        ),
        ChoiceQuestion(
            id="role",
            instructions=(
                "Assign the BIM element role matching dims_m (true OBB extents), "
                "orientation_class + obb_pitch_deg (e.g. ~45 deg inclined vs 0 deg vertical vs 90 deg horizontal), "
                "is_solid/fill_ratio, curved_face_ratio, array_pattern, and exact_contact "
                "(status='touch' with max_shared_area_m2 > 0 vs 'decoy' with max_shared_area_m2 == 0). "
                "Return UNCLASSIFIED for unclosed planar non-solid construction shells "
                "(is_solid=false with curved_face_ratio==0) or trash that violates solid role criteria; "
                "open curved surfaces/SubDs (curved_face_ratio > 0 or SubD) may still match curved panel/soffit roles."
            ),
            options=taxonomy.role_options,
            criteria=taxonomy.roles,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        ),
        ChoiceQuestion(
            id="material_intent",
            instructions="Assign material_intent consistent with the project conventions and structural role.",
            options=taxonomy.material_options,
            criteria=taxonomy.material_intents,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        ),
        ChoiceQuestion(
            id="category",
            instructions="Assign high-level BIM category for Speckle / Revit schedules.",
            options=taxonomy.category_options,
            criteria=taxonomy.categories,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        ),
    )
    return DecisionState(state=state_obj, images=(img,) if img else (), state_id=cluster.cluster_id), questions


_STAGE1_KEYS = (
    "cluster_id",
    "member_count",
    "layer_path",
    "geometry_type",
    "block_name",
    "is_block_instance",
    "block_family",
    "block_type",
    "is_solid",
    "is_closed",
    "curved_face_ratio",
    "is_open_planar_shell",
    "is_non_3d_noise",
    "is_reference_layer",
    "is_periodic_array",
    "is_uncapped_3d_shell",
    "is_isolated_flat_sheet",
    "is_duplicate_cluster",
    "array_pattern",
    "neighbor_roles",
    "fill_ratio",
    "coincident_duplicate_ratio",
    "dims_m",
    "exact_contact",
)

_STAGE2_ROLE_KEYS = (
    "cluster_id",
    "member_count",
    "layer_path",
    "layer_hint",
    "geometry_type",
    "block_name",
    "is_block_instance",
    "block_family",
    "block_type",
    "orientation_class",
    "obb_pitch_deg",
    "obb_normal_pitch_deg",
    "obb_yaw_deg",
    "array_yaw_span_deg",
    "is_solid",
    "is_closed",
    "curved_face_ratio",
    "member_length_range_m",
    "slenderness_ratio",
    "extent_ratios",
    "fill_ratio",
    "dims_m",
    "true_volume_m3",
    "scene_shape_class",
    "is_vertical",
    "is_horizontal",
    "exact_contact",
    "array_pattern",
    "neighbor_roles",
    "z_band",
)


def _find_stage_answer(
    ctx: MicroDecisionItemContext,
    legacy_stage_id: str,
    question_id: str,
) -> tuple[DecisionAnswer | None, float | None]:
    """Lookup `(answer, entropy_bits)` explicitly by `question_id` (safe for multi-question stages)."""
    for st_id in (legacy_stage_id, "screen_and_role"):
        rec = ctx.stage_answers.get(st_id)
        if rec is not None and question_id in rec.answers:
            return rec.answers.get(question_id), rec.entropies_bits.get(question_id)
    return None, None

_STAGE3_SUBSYSTEM_KEYS = (
    "cluster_id",
    "member_count",
    "layer_path",
    "layer_hint",
    "geometry_type",
    "orientation_class",
    "obb_pitch_deg",
    "obb_yaw_deg",
    "array_yaw_span_deg",
    "curved_face_ratio",
    "dims_m",
    "centroid_m",
    "bbox_min_m",
    "bbox_max_m",
    "z_band",
    "revit_datum_offsets_m",
    "exact_contact",
    "array_pattern",
    "neighbor_roles",
)


def _project_state(base: Mapping[str, Any], keys: Sequence[str]) -> dict[str, Any]:
    return {k: base.get(k) for k in keys if k in base}


def _build_scene_zone_summary(
    target_ctx: MicroDecisionItemContext,
    all_contexts: Sequence[MicroDecisionItemContext],
    *,
    max_items: int = 12,
    max_bytes: int = 1500,
) -> list[dict[str, Any]]:
    """Build compact <1.5 KiB surviving-cluster spatial summary conditioned on Stage-2 roles."""
    target_cluster: IntakeCluster = target_ctx.payload["cluster"]
    t_sh = target_cluster.representative.shape
    t_valid = t_sh is not None and t_sh.is_valid
    tx, ty = (t_sh.centroid[0], t_sh.centroid[1]) if t_valid and t_sh is not None else (0.0, 0.0)

    candidates: list[tuple[float, str, dict[str, Any]]] = []
    for other in all_contexts:
        if other.halted or other.item_id == target_ctx.item_id:
            continue
        o_cluster: IntakeCluster = other.payload["cluster"]
        o_rep = o_cluster.representative
        o_sh = o_rep.shape
        if o_sh is not None and o_sh.is_valid:
            ox, oy = o_sh.centroid[0], o_sh.centroid[1]
            dist_xy = math.hypot(ox - tx, oy - ty) if t_valid else 0.0
            xy = [round(ox, 1), round(oy, 1)]
        else:
            dist_xy = float("inf") if t_valid else 0.0
            xy = None

        role_ans, _ = _find_stage_answer(other, "role", "role")
        role_sel = str(role_ans.selected) if (role_ans and role_ans.selected is not None) else "UNCLASSIFIED"
        role_p = round(float(role_ans.probability), 3) if role_ans else 0.0
        entry = {
            "id": o_cluster.cluster_id,
            "n": len(o_cluster.member_records),
            "role": role_sel,
            "p": role_p,
            "xy": xy,
            "z": o_cluster.z_band_datum,
            "yaw": round(o_rep.obb_yaw_deg, 1) if o_rep.obb_yaw_deg is not None else None,
            "dist_xy_m": round(dist_xy, 2) if math.isfinite(dist_xy) else None,
        }
        candidates.append((dist_xy, o_cluster.cluster_id, entry))

    candidates.sort(key=lambda item: (item[0], item[1]))
    trimmed = [entry for _, _, entry in candidates[: max(0, max_items)]]
    while trimmed and len(json.dumps(trimmed, separators=(",", ":")).encode("utf-8")) > max_bytes:
        trimmed.pop()
    return trimmed


def _build_intake_micro_stages(
    live: LiveSceneSnapshot,
    taxonomy: ProjectTaxonomy,
    *,
    include_images: bool,
    intake_tau_yes: float | None = None,
) -> tuple[MicroDecisionStage, ...]:
    """Build the atomic 4-stage intake Micro-Decision DAG (`is_architectural_element` -> `role` -> `subsystem` -> `metadata_fallback`)."""

    def _build_stage1(
        ctx: MicroDecisionItemContext,
        _all: Sequence[MicroDecisionItemContext],
    ) -> tuple[DecisionState, NoulQuestion]:
        cluster: IntakeCluster = ctx.payload["cluster"]
        base = ctx.payload["base_state"]
        # Pure geometry/topology/defect signals ONLY — never mix semantic layer_hint into Stage 1.
        st = _project_state(base, _STAGE1_KEYS)
        # Only attach axis-aligned 3-view PNG when native Tier-1 OBB is absent; axis-aligned AABBs
        # visually contradict rotated/inclined OBB geometry and degrade confidence.
        attach_three_view = include_images and cluster.representative.obb_extents is None
        img = _render_cluster_three_view(cluster, live) if attach_three_view else None
        noul_q = NoulQuestion(
            id="is_architectural_element",
            instructions=(
                "Is this cluster valid architectural or structural building geometry "
                "rather than CAD debris, modeling defects, or helper lines?"
            ),
            true_criteria=(
                "Valid building geometry: closed solid structural/envelope/interior/site elements; "
                "curved 3D architectural panels or SubDs (curved_face_ratio > 0 with dims_m[0] > 0.01); "
                "InstanceReference BIM/Revit blocks (is_block_instance=true — false or null is_solid, is_closed, "
                "curved_face_ratio, and fill_ratio are NORMAL for blocks because composite blocks may contain "
                "open panes or 2D swing curves alongside 3D solids); "
                "or flat planar glazing/louver sheets in a periodic array (is_periodic_array=true) "
                "or touching structural neighbor_roles."
            ),
            false_criteria=(
                "CAD modeling defects, non-3D annotations, or debris: 2D construction curves/points/helpers "
                "(is_non_3d_noise=true or is_reference_layer=true), majority-duplicated CAD clusters "
                "(is_duplicate_cluster=true), uncapped hollow planar 3D extrusions "
                "(is_uncapped_3d_shell=true, even if arrayed), or isolated floating flat construction patches "
                "(is_isolated_flat_sheet=true)."
            ),
        )
        return DecisionState(state=st, images=(img,) if img else (), state_id=ctx.item_id), noul_q

    def _on_stage1(
        ctx: MicroDecisionItemContext,
        answers: Mapping[str, DecisionAnswer],
        profile: ProviderCalibrationProfile,
    ) -> None:
        ans = answers.get("is_architectural_element")
        if ans is None:
            ctx.flags["stage1_gate"] = "borderline"
            return
        gate = evaluate_noul_gate(ans, profile, tau_yes=intake_tau_yes)
        ctx.flags["stage1_gate"] = gate
        if gate == "confident_no":
            ctx.halted = True
            ctx.halt_stage_id = "is_architectural_element"
            ctx.halt_reason = "stage1_non_architectural_short_circuit"

    def _build_stage2(
        ctx: MicroDecisionItemContext,
        _all: Sequence[MicroDecisionItemContext],
    ) -> tuple[DecisionState, ChoiceQuestion]:
        base = ctx.payload["base_state"]
        # Pure shape/orientation/block/advisory-layer_hint signals ONLY — zero CAD defect-flag clutter.
        st = _project_state(base, _STAGE2_ROLE_KEYS)
        role_q = ChoiceQuestion(
            id="role",
            instructions=(
                "Assign the BIM element role matching taxonomy.roles criteria using dims_m (true OBB extents), "
                "orientation_class + obb_pitch_deg (for slender/linear members: vertical <=20 deg, inclined 20..70 deg, "
                "horizontal >=70 deg; planar elements use obb_normal_pitch_deg), cross-section proportions, "
                "is_solid/fill_ratio, curved_face_ratio/geometry_type, array_pattern (periodic arrays/blades), "
                "block_family/block_type, and layer_path (plus layer_hint when present, advisory only — geometry "
                "governs on mixed layers). Use exact_contact ('touch' vs 'decoy') only for compact elements "
                "(dims_m[2] <= 1.0m); status=='isolated' on taller elements or periodic arrays is normal. "
                "Return UNCLASSIFIED when ambiguous."
            ),
            options=taxonomy.role_options,
            criteria=taxonomy.roles,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        )
        return DecisionState(state=st, images=(), state_id=ctx.item_id), role_q

    def _build_stage3(
        ctx: MicroDecisionItemContext,
        all_contexts: Sequence[MicroDecisionItemContext],
    ) -> tuple[DecisionState, ChoiceQuestion]:
        cluster: IntakeCluster = ctx.payload["cluster"]
        base = ctx.payload["base_state"]
        st = _project_state(base, _STAGE3_SUBSYSTEM_KEYS)
        role_ans, _ = _find_stage_answer(ctx, "role", "role")
        st["stage2_role"] = {
            "selected": role_ans.selected if role_ans else None,
            "probability": round(float(role_ans.probability), 4) if role_ans else 0.0,
            "margin": (
                round(float(role_ans.runner_up_margin), 4)
                if (role_ans and role_ans.runner_up_margin is not None)
                else None
            ),
        }
        st["scene_clusters_summary"] = _build_scene_zone_summary(ctx, all_contexts)
        st = _trim_large_datums(st)

        img = None
        if include_images:
            target_shapes = [
                m.shape for m in cluster.member_records if m.shape is not None and m.shape.is_valid
            ]
            other_summaries: list[tuple[str, Sequence[ShapeMetrics]]] = []
            for other in all_contexts:
                if other.halted or other.item_id == ctx.item_id:
                    continue
                oc: IntakeCluster = other.payload["cluster"]
                or_ans, _ = _find_stage_answer(other, "role", "role")
                lbl = str(or_ans.selected) if (or_ans and or_ans.selected) else "UNK"
                osh = [m.shape for m in oc.member_records if m.shape is not None and m.shape.is_valid]
                if osh:
                    other_summaries.append((lbl[:14], osh))
            img = render_plan_zone_highlight_png(
                title=f"Subsystem Plan {cluster.cluster_id} ({st['stage2_role'].get('selected') or 'UNK'})",
                target_shapes=target_shapes,
                cluster_summaries=other_summaries,
                target_label="T1",
            )

        q = ChoiceQuestion(
            id="subsystem",
            instructions=(
                "Assign the architectural subsystem matching taxonomy.subsystems criteria, conditioned on "
                "stage2_role, layer_path (plus layer_hint when present, advisory only), OBB orientation/proportions, "
                "curved_face_ratio, array_pattern, z_band, and surrounding scene_clusters_summary layout. "
                "Use exact_contact ('touch' vs 'decoy') only for compact connection/bracket roles; primary elements "
                "belong to their subsystem even when status is 'isolated'."
            ),
            options=taxonomy.subsystem_options,
            criteria=taxonomy.subsystems,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        )
        return DecisionState(state=st, images=(img,) if img else (), state_id=ctx.item_id), q

    def _build_stage4(
        ctx: MicroDecisionItemContext,
        _all: Sequence[MicroDecisionItemContext],
    ) -> tuple[DecisionState, Sequence[ChoiceQuestion]] | None:
        role_ans, _ = _find_stage_answer(ctx, "role", "role")
        selected_role = str(role_ans.selected) if (role_ans and role_ans.selected is not None) else ""
        if not selected_role or selected_role == "UNCLASSIFIED":
            return None

        defaults = taxonomy.role_defaults.get(selected_role, {})
        ctx.flags["role_defaults_used"] = dict(defaults)

        missing_qs: list[ChoiceQuestion] = []
        if not defaults.get("category"):
            missing_qs.append(
                ChoiceQuestion(
                    id="category",
                    instructions=(
                        "Assign high-level BIM category for Speckle / Revit schedules conditioned on "
                        "stage2_role and stage3_subsystem."
                    ),
                    options=taxonomy.category_options,
                    criteria=taxonomy.categories,
                    escape_options=("UNCLASSIFIED",),
                    require_escape=True,
                )
            )
        if not defaults.get("material_intent"):
            missing_qs.append(
                ChoiceQuestion(
                    id="material_intent",
                    instructions=(
                        "Assign material_intent consistent with project conventions, stage2_role, and stage3_subsystem. "
                        "Return UNCLASSIFIED when material intent cannot be inferred reliably."
                    ),
                    options=taxonomy.material_options,
                    criteria=taxonomy.material_intents,
                    escape_options=("UNCLASSIFIED",),
                    require_escape=True,
                )
            )
        if not missing_qs:
            return None

        base = ctx.payload["base_state"]
        sub_rec = ctx.stage_answers.get("subsystem")
        sub_ans = sub_rec.answer if sub_rec is not None else None
        st = {
            "cluster_id": base.get("cluster_id"),
            "layer_path": base.get("layer_path"),
            "geometry_type": base.get("geometry_type"),
            "dims_m": base.get("dims_m"),
            "curved_face_ratio": base.get("curved_face_ratio"),
            "stage2_role": selected_role,
            "stage3_subsystem": sub_ans.selected if sub_ans else None,
        }
        if "layer_hint" in base:
            st["layer_hint"] = base["layer_hint"]
        return DecisionState(state=st, images=(), state_id=ctx.item_id), tuple(missing_qs)

    return (
        MicroDecisionStage(
            stage_id="is_architectural_element",
            build_item=_build_stage1,
            on_answer=_on_stage1,
        ),
        MicroDecisionStage(stage_id="role", build_item=_build_stage2),
        MicroDecisionStage(stage_id="subsystem", build_item=_build_stage3),
        MicroDecisionStage(stage_id="metadata_fallback", build_item=_build_stage4),
    )


def _resolve_snapshot_path(
    *,
    snapshot_path: str | None,
    project_root: str | None,
    document_path: str | None,
) -> Path | None:
    if snapshot_path:
        p = Path(snapshot_path)
        anchor: Path | None = None
        if project_root:
            anchor = Path(project_root).resolve()
        elif document_path:
            dp = Path(document_path)
            doc_dir = dp.parent if dp.suffix else dp
            if doc_dir.exists():
                anchor = doc_dir.resolve()
        if anchor is None:
            raise SpecklePathError(
                "Explicit snapshot_path requires project_root or a saved document_path anchor."
            )
        return assert_contained_path(p, anchor)
    if project_root:
        anc = Path(project_root).resolve()
        return assert_contained_path(anc / ".rook" / "last_reconcile_snapshot.json", anc)
    if document_path:
        dp = Path(document_path)
        anc = dp.parent.resolve() if dp.suffix else dp.resolve()
        if anc.exists():
            return assert_contained_path(anc / ".rook" / "last_reconcile_snapshot.json", anc)
    return None


def _build_intake_mutations(
    cluster: IntakeCluster,
    tags: Mapping[str, str],
    *,
    identity_source: str,
    preserve_existing_tags: bool,
) -> list[TagMutationItem]:
    muts: list[TagMutationItem] = []
    for rec in cluster.member_records:
        writes: dict[str, str] = {}
        for k in ("subsystem", "role", "material_intent", "category"):
            val = str(tags.get(k) or "").strip()
            if not val or val == "UNCLASSIFIED":
                continue
            existing = rec.user_strings.get(k) or getattr(rec, k, "")
            if preserve_existing_tags and existing:
                continue
            writes[k] = val

        # Mint rook:canonical_id ONLY when missing/invalid; never overwrite rook:derived_from
        existing_cid = rec.user_strings.get(KEY_CANONICAL_ID)
        if not is_valid_canonical_uuid(existing_cid):
            writes[KEY_CANONICAL_ID] = mint_canonical_uuid()
            writes[KEY_IDENTITY_SOURCE] = identity_source
            writes[KEY_IDENTITY_EPOCH] = "1"
        elif not rec.user_strings.get(KEY_IDENTITY_SOURCE):
            writes[KEY_IDENTITY_SOURCE] = identity_source

        if writes:
            muts.append(TagMutationItem(object_id=rec.rhino_object_guid, user_strings=writes))
    return muts


async def run_classify_and_tag(
    call_rhino: CallRhinoAsync,
    arguments: Mapping[str, Any],
    *,
    provider: DecisionProvider | None = None,
    env: Mapping[str, str] | None = None,
) -> dict[str, Any]:
    """Execute `rook_classify_and_tag` workflow safely (`dry_run=True` default)."""
    dry_run = bool(arguments.get("dry_run", True))
    preserve_existing_tags = bool(arguments.get("preserve_existing_tags", True))
    include_unlisted = bool(arguments.get("include_unlisted", False))
    emit_gh2_handoff = bool(arguments.get("emit_gh2_handoff", False))
    apply_auto_only = bool(arguments.get("apply_auto_only", False))
    use_provider = bool(arguments.get("use_decision_provider", True))
    max_clusters = max(1, min(250, int(arguments.get("max_clusters", 50))))
    cluster_offset = max(0, int(arguments.get("cluster_offset", 0)))
    raw_init_baseline = arguments.get("initialize_baseline")
    initialize_baseline: bool | None = (
        None if raw_init_baseline is None else bool(raw_init_baseline)
    )
    raw_serial = arguments.get("document_serial_number")
    exp_serial = int(raw_serial) if raw_serial is not None else None
    exp_gen = str(arguments.get("expected_host_generation_id") or "") or None

    live = await capture_live_rhino_snapshot(
        call_rhino,
        expected_document_serial=exp_serial,
        expected_host_generation_id=exp_gen,
        include_unlisted=include_unlisted,
        include_scene_graph=True,
        include_revit_datums=True,
    )

    project_root = str(arguments.get("project_root") or "") or None
    conventions_path = str(arguments.get("conventions_path") or "") or None
    taxonomy = load_project_conventions(
        conventions_path=conventions_path,
        project_root=project_root,
        document_path=live.document_path,
    )

    layer_filter = str(arguments.get("layer") or "") or None
    layer_prefix = str(arguments.get("layer_prefix") or "") or None
    target_ids = arguments.get("ids")
    only_untagged = bool(arguments.get("only_untagged", True))

    want_ids_norm = (
        {normalize_uuid_str(x) or x.lower() for x in target_ids if str(x).strip()}
        if target_ids
        else None
    )
    probe_pool: list[CanonicalSnapshotRecord] = []
    for rec in live.records:
        gid = rec.rhino_object_guid
        if gid in live.locked_object_ids:
            continue
        if want_ids_norm is not None:
            if gid not in want_ids_norm:
                continue
        else:
            if not _layer_matches(
                rec.layer_path,
                layer_filter=layer_filter,
                layer_prefix=layer_prefix,
            ):
                continue
            if only_untagged and rec.role and rec.subsystem:
                continue
        probe_pool.append(rec)

    probe_pool, noise_clusters = partition_deterministic_noise(probe_pool)
    noise_object_ids = {
        oid for nc in noise_clusters for oid in (nc.get("object_ids") or ())
    }
    deterministic_noise_cluster_count = len(noise_clusters)
    deterministic_noise_object_count = len(noise_object_ids)

    exact_adj_by_id: dict[str, dict[str, Any]] = {}
    probe_ids = _select_connection_candidates(probe_pool, live, max_probe=64)
    if probe_ids:
        sem = asyncio.Semaphore(8)

        async def _probe_one(oid: str) -> tuple[str, dict[str, Any] | None]:
            async with sem:
                res = await fetch_exact_adjacency_async(
                    call_rhino,
                    oid,
                    unit_scale=live.unit_scale,
                    max_candidates=16,
                )
                return oid, res

        probe_results = await asyncio.gather(*(_probe_one(oid) for oid in probe_ids), return_exceptions=True)
        for item in probe_results:
            if isinstance(item, tuple) and item[1] is not None:
                exact_adj_by_id[item[0]] = item[1]

    clusters, skipped_locked, deferred_clusters, total_clusters = cluster_intake_objects_paginated(
        live,
        layer_filter=layer_filter,
        layer_prefix=layer_prefix,
        target_ids=target_ids,
        only_untagged=only_untagged,
        max_clusters=max_clusters,
        cluster_offset=cluster_offset,
        exact_adjacency_by_id=exact_adj_by_id if exact_adj_by_id else None,
        exclude_object_ids=noise_object_ids if noise_object_ids else None,
    )
    next_cluster_offset = (
        (cluster_offset + len(clusters)) if deferred_clusters > 0 else None
    )

    warnings = [*live.warnings, *taxonomy.warnings]
    idef_truncated_obb_count = sum(1 for r in live.records if r.obb_idef_truncated)
    idef_truncated_topology_count = sum(1 for r in live.records if r.topo_idef_truncated)
    if idef_truncated_topology_count > 0:
        warnings.append(
            f"Instance-definition traversal hit cap on {idef_truncated_topology_count} object(s) "
            f"(topology) and {idef_truncated_obb_count} object(s) (OBB); "
            "truncated topology fields were cleared to unknown."
        )
    elif idef_truncated_obb_count > 0:
        warnings.append(
            f"Instance-definition traversal hit cap on {idef_truncated_obb_count} object(s) (OBB); "
            "OBB values are sampled from a partial traversal."
        )
    if skipped_locked:
        warnings.append(
            f"Skipped {len(skipped_locked)} locked object(s); unlock them or their layer in Rhino to include them."
        )
    if not clusters:
        return {
            "success": True,
            "data": {
                "dry_run": dry_run,
                "message": (
                    f"Filtered {deterministic_noise_object_count} non-3D helper object(s) into "
                    f"{deterministic_noise_cluster_count} unclassified noise group(s); no architectural objects matched."
                    if deterministic_noise_object_count
                    else "No untagged unlocked objects matched the selection."
                ),
                "nextAction": "Check locked layers or widen your selection if you expected objects here.",
                "document_serial_number": live.document_serial_number,
                "host_generation_id": live.host_generation_id,
                "units": live.units,
                "conventions_source": taxonomy.source_path or taxonomy.source_name,
                "cluster_count": 0,
                "object_count": 0,
                "deterministic_noise_cluster_count": deterministic_noise_cluster_count,
                "deterministic_noise_object_count": deterministic_noise_object_count,
                "idef_truncated_obb_count": idef_truncated_obb_count,
                "idef_truncated_topology_count": idef_truncated_topology_count,
                "auto_tagged": [],
                "needs_confirmation": [],
                "unclassified": list(noise_clusters),
                "skipped_locked_ids": skipped_locked,
                "deferred_clusters": deferred_clusters,
                "total_clusters": total_clusters,
                "cluster_offset": cluster_offset,
                "next_cluster_offset": next_cluster_offset,
                "baseline_initialized": False,
                "warnings": warnings,
            },
        }

    # FL-003 & FL-009: Resolve & validate confirmations BEFORE constructing DecisionProvider.
    confirmations = arguments.get("confirmations") or []
    conf_plan = _resolve_intake_confirmations(confirmations, clusters)
    per_object_rule: dict[str, tuple[str, dict[str, str]]] = conf_plan["per_object_rule"]
    fully_resolved_cids: set[str] = conf_plan["fully_resolved_cluster_ids"]
    clusters_for_provider = (
        [c for c in clusters if c.cluster_id not in fully_resolved_cids]
        if not dry_run
        else list(clusters)
    )
    skipped_provider_due_to_override = bool(
        not dry_run and use_provider and not clusters_for_provider and fully_resolved_cids
    )

    # Resolve DecisionProvider lifecycle cleanly (always close locally constructed providers)
    owns_provider = False
    eff_provider = None
    if clusters_for_provider:
        eff_provider = provider
        if eff_provider is None and use_provider:
            eff_provider = create_decision_provider(env=env)
            owns_provider = eff_provider is not None

    if skipped_provider_due_to_override:
        provider_id = "skipped_overridden"
    else:
        provider_id = eff_provider.provider_id if eff_provider is not None else "unconfigured"
    prof = (
        eff_provider.calibration_profile
        if eff_provider is not None
        else get_calibration_profile("unconfigured")
    )
    use_imgs = bool(prof.include_images_default)

    auto_tagged: list[dict[str, Any]] = []
    needs_confirmation: list[dict[str, Any]] = []
    unclassified: list[dict[str, Any]] = list(noise_clusters)
    cluster_by_id = {c.cluster_id: c for c in clusters}
    proposed_tags_by_cluster: dict[str, dict[str, str]] = {}
    if prof.calibrated:
        if prof.intake_tau_auto is None:
            intake_tau_auto: float | None = max(0.82, round(float(prof.tau_auto) - 0.06, 4))
        else:
            valid_tau = _validate_threshold_override(prof.intake_tau_auto)
            if valid_tau is None:
                warnings.append(
                    f"Invalid intake_tau_auto={prof.intake_tau_auto!r} on profile {prof.provider_id!r}; "
                    "failing closed (1.01)."
                )
                intake_tau_auto = 1.01
            else:
                intake_tau_auto = valid_tau
        if prof.intake_delta_auto is None:
            intake_delta_auto: float | None = max(0.70, round(float(prof.delta_auto) - 0.10, 4))
        else:
            valid_delta = _validate_threshold_override(prof.intake_delta_auto)
            if valid_delta is None:
                warnings.append(
                    f"Invalid intake_delta_auto={prof.intake_delta_auto!r} on profile {prof.provider_id!r}; "
                    "failing closed (1.01)."
                )
                intake_delta_auto = 1.01
            else:
                intake_delta_auto = valid_delta
    else:
        intake_tau_auto = None
        intake_delta_auto = None

    total_wall_ms = 0.0
    total_latency_ms = 0.0
    total_in_tok = 0
    total_out_tok = 0
    degraded_calls = 0

    rep_ids = [
        c.representative.rhino_object_guid
        for c in clusters_for_provider
        if c.representative.geometry_type not in ("InstanceReference", "Point", "PointSet", "Curve")
        and not c.representative.block_name
    ][:50]
    geo_features_by_id: dict[str, dict[str, Any]] = {}
    if rep_ids:
        geo_features_by_id = await fetch_geometry_features_async(
            call_rhino,
            rep_ids,
            unit_scale=live.unit_scale,
            document_serial_number=live.document_serial_number,
            host_generation_id=live.host_generation_id,
            max_objects=50,
        )

    spatial_index = _build_unlocked_spatial_index(live) if clusters_for_provider else {}
    graph_items: list[tuple[str, dict[str, Any]]] = []
    minor_overlap_clusters = 0
    for c in clusters_for_provider:
        dup_stats = _compute_coincident_duplicate_stats(c, live, spatial_index=spatial_index)
        base_state = _build_cluster_base_state(
            c,
            live,
            geo_features=geo_features_by_id.get(c.representative.rhino_object_guid),
            duplicate_stats=dup_stats,
            taxonomy=taxonomy,
        )
        dup_ratio = float(base_state.get("coincident_duplicate_ratio") or 0.0)
        if 0.0 < dup_ratio < _DUPLICATE_CLUSTER_RATIO_MIN:
            minor_overlap_clusters += 1
        graph_items.append((c.cluster_id, {"cluster": c, "base_state": base_state}))
    if minor_overlap_clusters > 0:
        warnings.append(
            f"Minor coincident overlaps (<50%) detected in {minor_overlap_clusters} cluster(s); "
            "inspect before final cleanup if needed."
        )

    stage1_gate_counts: dict[str, int] = {"confident_yes": 0, "borderline": 0, "confident_no": 0}
    decision_telemetry: dict[str, Any] = {
        "total_wall_latency_ms": 0.0,
        "total_api_latency_ms": 0.0,
        "total_input_tokens": 0,
        "total_output_tokens": 0,
        "degraded_calls": 0,
        "stage1_gate_counts": stage1_gate_counts,
        "stages": [],
    }

    run_result = None
    try:
        if eff_provider is not None:
            stages = _build_intake_micro_stages(
                live,
                taxonomy,
                include_images=use_imgs,
                intake_tau_yes=intake_tau_auto,
            )
            runner = MicroDecisionGraphRunner()
            run_result = await asyncio.to_thread(runner.run, eff_provider, graph_items, stages)
    finally:
        if owns_provider and eff_provider is not None:
            eff_provider.close()

    if run_result is None:
        for cluster in clusters_for_provider:
            entry: dict[str, Any] = {
                "cluster_id": cluster.cluster_id,
                "member_count": len(cluster.member_records),
                "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                "layer_path": cluster.representative.layer_path,
                "geometry_type": cluster.representative.geometry_type,
                "proposed_tags": {},
                "reason": "decision_provider_unconfigured",
                "message": "No decision model is configured, so this group was routed for manual review.",
            }
            entry.update(_cluster_revit_telemetry(cluster))
            needs_confirmation.append(entry)
            proposed_tags_by_cluster[cluster.cluster_id] = {}
    else:
        total_wall_ms = float(run_result.total_wall_latency_ms)
        total_latency_ms = float(run_result.total_api_latency_ms)
        total_in_tok = int(run_result.total_input_tokens)
        total_out_tok = int(run_result.total_output_tokens)
        degraded_calls = int(run_result.degraded_calls)
        warnings.extend(run_result.warnings)

        for ctx in run_result.contexts:
            cluster = ctx.payload["cluster"]
            cid = cluster.cluster_id
            revit_tel = _cluster_revit_telemetry(cluster)
            s1_ans, s1_entropy = _find_stage_answer(ctx, "is_architectural_element", "is_architectural_element")
            stage1_gate = str(ctx.flags.get("stage1_gate") or "borderline")
            stage1_gate_counts[stage1_gate] = stage1_gate_counts.get(stage1_gate, 0) + 1

            scores: dict[str, dict[str, Any]] = {
                "is_architectural_element": {
                    "selected": s1_ans.selected if s1_ans else None,
                    "probability": round(float(s1_ans.probability), 4) if s1_ans else 0.0,
                    "margin": (
                        round(float(s1_ans.runner_up_margin), 4)
                        if (s1_ans and s1_ans.runner_up_margin is not None)
                        else None
                    ),
                    "entropy_bits": s1_entropy,
                    "gate": stage1_gate,
                    "calibrated": s1_ans.calibrated if s1_ans else False,
                    "source": "micro_decision",
                }
            }

            if ctx.halted:
                for ax in ("subsystem", "role", "material_intent", "category"):
                    scores[ax] = {
                        "selected": None,
                        "probability": 0.0,
                        "margin": None,
                        "entropy_bits": None,
                        "disposition": "unclassified",
                        "calibrated": False,
                        "source": "short_circuited",
                    }
                proposed_tags_by_cluster[cid] = {}
                halt_entry: dict[str, Any] = {
                    "cluster_id": cid,
                    "member_count": len(cluster.member_records),
                    "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                    "layer_path": cluster.representative.layer_path,
                    "geometry_type": cluster.representative.geometry_type,
                    "proposed_tags": {},
                    "axes": scores,
                    "reason": ctx.halt_reason or "stage1_non_architectural_short_circuit",
                }
                halt_entry.update(revit_tel)
                unclassified.append(halt_entry)
                continue

            dispositions: dict[str, str] = {}
            proposed: dict[str, str] = {}

            for st_key in ("role", "subsystem"):
                ans_found, ent_found = _find_stage_answer(ctx, st_key, st_key)
                ans = ans_found or DecisionAnswer(
                    question_id=st_key,
                    question_type="choice",
                    selected=None,
                    probability=0.0,
                    calibrated=False,
                )
                disp = evaluate_tagging_policy(
                    ans,
                    prof,
                    escape_options=("UNCLASSIFIED",),
                    tau_auto=intake_tau_auto,
                    delta_auto=intake_delta_auto,
                )
                dispositions[st_key] = disp
                if isinstance(ans.selected, str) and ans.selected != "UNCLASSIFIED":
                    proposed[st_key] = ans.selected
                scores[st_key] = {
                    "selected": ans.selected,
                    "probability": round(float(ans.probability), 4),
                    "margin": round(float(ans.runner_up_margin), 4) if ans.runner_up_margin is not None else None,
                    "entropy_bits": ent_found,
                    "disposition": disp,
                    "calibrated": ans.calibrated,
                    "source": "micro_decision",
                }

            role_defaults_used = ctx.flags.get("role_defaults_used") or {}
            s4_rec = ctx.stage_answers.get("metadata_fallback")
            for ax in ("category", "material_intent"):
                default_val = role_defaults_used.get(ax)
                if isinstance(default_val, str) and default_val:
                    dispositions[ax] = "tag_auto"
                    proposed[ax] = default_val
                    scores[ax] = {
                        "selected": default_val,
                        "probability": 1.0,
                        "margin": 1.0,
                        "entropy_bits": 0.0,
                        "disposition": "tag_auto",
                        "calibrated": True,
                        "source": "role_default",
                    }
                elif s4_rec is not None and ax in s4_rec.answers:
                    ans = s4_rec.answers[ax]
                    disp = evaluate_tagging_policy(
                        ans,
                        prof,
                        escape_options=("UNCLASSIFIED",),
                        tau_auto=intake_tau_auto,
                        delta_auto=intake_delta_auto,
                    )
                    dispositions[ax] = disp
                    if isinstance(ans.selected, str) and ans.selected != "UNCLASSIFIED":
                        proposed[ax] = ans.selected
                    scores[ax] = {
                        "selected": ans.selected,
                        "probability": round(float(ans.probability), 4),
                        "margin": round(float(ans.runner_up_margin), 4) if ans.runner_up_margin is not None else None,
                        "entropy_bits": s4_rec.entropies_bits.get(ax),
                        "disposition": disp,
                        "calibrated": ans.calibrated,
                        "source": "micro_decision",
                    }
                else:
                    dispositions[ax] = "unclassified"
                    scores[ax] = {
                        "selected": None,
                        "probability": 0.0,
                        "margin": None,
                        "entropy_bits": None,
                        "disposition": "unclassified",
                        "calibrated": False,
                        "source": "skipped",
                    }

            if (
                stage1_gate == "confident_yes"
                and dispositions["role"] == "tag_auto"
                and dispositions["subsystem"] == "tag_auto"
            ):
                # Never auto-stamp low-confidence fallback metadata (`category` / `material_intent`).
                for ax in ("category", "material_intent"):
                    if scores[ax]["source"] != "role_default" and dispositions[ax] != "tag_auto":
                        proposed.pop(ax, None)
                proposed_tags_by_cluster[cid] = dict(proposed)
                auto_entry: dict[str, Any] = {
                    "cluster_id": cid,
                    "member_count": len(cluster.member_records),
                    "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                    "layer_path": cluster.representative.layer_path,
                    "geometry_type": cluster.representative.geometry_type,
                    "proposed_tags": proposed,
                    "axes": scores,
                }
                auto_entry.update(revit_tel)
                auto_tagged.append(auto_entry)
            elif dispositions["role"] == "unclassified" and dispositions["subsystem"] == "unclassified":
                proposed_tags_by_cluster[cid] = dict(proposed)
                uncl_entry: dict[str, Any] = {
                    "cluster_id": cid,
                    "member_count": len(cluster.member_records),
                    "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                    "layer_path": cluster.representative.layer_path,
                    "geometry_type": cluster.representative.geometry_type,
                    "proposed_tags": proposed,
                    "axes": scores,
                }
                uncl_entry.update(revit_tel)
                unclassified.append(uncl_entry)
            else:
                reason = (
                    "uncalibrated_provider_requires_batch_approval"
                    if (eff_provider is not None and not eff_provider.calibrated)
                    else (
                        "stage1_borderline_requires_confirmation"
                        if stage1_gate == "borderline"
                        else "low_confidence_or_partial_axis"
                    )
                )
                proposed_tags_by_cluster[cid] = dict(proposed)
                conf_entry: dict[str, Any] = {
                    "cluster_id": cid,
                    "member_count": len(cluster.member_records),
                    "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                    "layer_path": cluster.representative.layer_path,
                    "geometry_type": cluster.representative.geometry_type,
                    "proposed_tags": proposed,
                    "axes": scores,
                    "reason": reason,
                }
                conf_entry.update(revit_tel)
                needs_confirmation.append(conf_entry)

        decision_telemetry = run_result.to_telemetry_dict()
        decision_telemetry["stage1_gate_counts"] = dict(stage1_gate_counts)

    # Process explicit human confirmations / overrides (per-object to support partial-cluster object_ids)
    approved_tags_by_object: dict[str, tuple[dict[str, str], str]] = {}
    auto_cids = {item["cluster_id"] for item in auto_tagged}
    for item in auto_tagged:
        cid = item["cluster_id"]
        for r in cluster_by_id[cid].member_records:
            approved_tags_by_object[r.rhino_object_guid] = (dict(item["proposed_tags"]), "decision_auto")
    remaining_confirmation: list[dict[str, Any]] = []
    pending_by_cid = {item["cluster_id"]: item for item in needs_confirmation}
    skipped_cluster_ids: list[str] = []

    if confirmations:
        for cid, cluster in cluster_by_id.items():
            members = cluster.member_records
            if not any(r.rhino_object_guid in per_object_rule for r in members):
                continue
            skipped_in_cluster = 0
            for r in members:
                oid = r.rhino_object_guid
                rule = per_object_rule.get(oid)
                if rule is None:
                    continue
                act, explicit_tags = rule
                if act == "skip":
                    approved_tags_by_object.pop(oid, None)
                    skipped_in_cluster += 1
                    continue
                merged_tags = dict(proposed_tags_by_cluster.get(cid) or {})
                merged_tags.update(explicit_tags)
                if not merged_tags.get("role") or not merged_tags.get("subsystem"):
                    raise LiveBridgeError(
                        "invalid_input",
                        f"Cluster {cid!r} confirmation requires both 'subsystem' and 'role'.",
                    )
                approved_tags_by_object[oid] = (merged_tags, "human_confirmed")
            if skipped_in_cluster == len(members):
                skipped_cluster_ids.append(cid)

        for cid, item in pending_by_cid.items():
            uncovered_oids = [
                oid for oid in item["object_ids"] if oid not in per_object_rule
            ]
            if not uncovered_oids:
                continue
            if len(uncovered_oids) == len(item["object_ids"]):
                remaining_confirmation.append(item)
            else:
                narrowed = dict(item)
                narrowed["object_ids"] = uncovered_oids
                narrowed["member_count"] = len(uncovered_oids)
                remaining_confirmation.append(narrowed)
    else:
        remaining_confirmation = list(needs_confirmation)

    batch_result: dict[str, Any] = {
        "committed_count": 0,
        "committed_object_ids": [],
        "skipped_locked_ids": list(skipped_locked),
        "chunks": 0,
    }
    baseline_initialized = False
    if not dry_run:
        if remaining_confirmation and not apply_auto_only:
            raise LiveBridgeError(
                "unresolved_confirmations_required",
                f"{len(remaining_confirmation)} group(s) still await confirmation before applying tags; submit confirmations or enable auto-only apply.",
                details={"remaining_cluster_ids": [c["cluster_id"] for c in remaining_confirmation]},
            )
        mutations: list[TagMutationItem] = []
        existing_us_map = {r.rhino_object_guid: r.user_strings for r in live.records}
        for c in clusters:
            grouped: dict[tuple[str, tuple[tuple[str, str], ...]], list[CanonicalSnapshotRecord]] = {}
            for r in c.member_records:
                entry_t = approved_tags_by_object.get(r.rhino_object_guid)
                if entry_t is None:
                    continue
                tags, id_src = entry_t
                gkey = (id_src, tuple(sorted(tags.items())))
                grouped.setdefault(gkey, []).append(r)
            for (id_src, tag_items), member_list in grouped.items():
                sub_cluster = replace(c, member_records=tuple(member_list))
                mutations.extend(
                    _build_intake_mutations(
                        sub_cluster,
                        dict(tag_items),
                        identity_source=id_src,
                        preserve_existing_tags=preserve_existing_tags,
                    )
                )
        batch_result = await apply_tag_mutations_async(
            call_rhino,
            document_serial_number=live.document_serial_number,
            mutations=mutations,
            locked_object_ids=live.locked_object_ids,
            existing_user_strings_by_id=existing_us_map,
            host_generation_id=live.host_generation_id,
            undo_description="Rook Classify And Tag Intake",
        )
        newly_skipped_locked = set(batch_result.get("skipped_locked_ids") or ()) - set(skipped_locked)
        if newly_skipped_locked:
            warnings.append(
                f"Skipped {len(newly_skipped_locked)} additional locked object(s) during tag write; unlock them or their layer in Rhino to apply changes."
            )
        batch_result["skipped_locked_ids"] = sorted(
            set(skipped_locked) | set(batch_result.get("skipped_locked_ids") or ())
        )

        # FL-004: Only auto-initialize baseline on complete unfiltered passes (or explicit initialize_baseline=True).
        snap_path = _resolve_snapshot_path(
            snapshot_path=str(arguments.get("snapshot_path") or "") or None,
            project_root=project_root,
            document_path=live.document_path,
        )
        is_unfiltered_full_pass = (
            layer_filter is None
            and layer_prefix is None
            and not target_ids
            and cluster_offset == 0
            and deferred_clusters == 0
        )
        should_init_baseline = (
            snap_path is not None
            and not snap_path.is_file()
            and not remaining_confirmation
            and not batch_result["skipped_locked_ids"]
            and (
                initialize_baseline is True
                or (initialize_baseline is None and is_unfiltered_full_pass)
            )
        )
        if should_init_baseline and snap_path is not None:
            committed_by_id = {m.object_id: m.user_strings for m in mutations}
            updated_recs: list[CanonicalSnapshotRecord] = []
            for rec in live.records:
                w = committed_by_id.get(rec.rhino_object_guid)
                if not w:
                    updated_recs.append(rec)
                    continue
                new_us = dict(rec.user_strings)
                new_us.update(w)
                updated_recs.append(
                    replace(
                        rec,
                        canonical_id=new_us.get(KEY_CANONICAL_ID, rec.canonical_id),
                        subsystem=new_us.get("subsystem", rec.subsystem),
                        role=new_us.get("role", rec.role),
                        category=new_us.get("category", rec.category),
                        material_intent=new_us.get("material_intent", rec.material_intent),
                        identity_source=new_us.get(KEY_IDENTITY_SOURCE, rec.identity_source),
                        identity_epoch=int(new_us[KEY_IDENTITY_EPOCH]) if KEY_IDENTITY_EPOCH in new_us else rec.identity_epoch,
                        user_strings=new_us,
                    )
                )
            save_local_snapshot(
                snap_path,
                updated_recs,
                epoch=1,
                document_serial=live.document_serial_number,
                host_generation_id=live.host_generation_id,
                snapshot_origin="intake_auto",
            )
            baseline_initialized = True

    gh2_handoff: dict[str, Any] | None = None
    if emit_gh2_handoff:
        tagged_ids = [
            r.rhino_object_guid
            for c in clusters
            for r in c.member_records
            if r.rhino_object_guid in approved_tags_by_object
        ]
        gh2_handoff = {
            "component_type": "Pear.MetaData",
            "metadata_keys": ["subsystem", "role", "material_intent", "category", KEY_CANONICAL_ID],
            "target_object_ids": tagged_ids,
            "note": "Read-only GH2 Pear.MetaData wrapper recipe; apply explicitly via gh2_create_script/gh2_edit if Rhino 9 parametric ownership is desired.",
        }

    obj_total = sum(len(c.member_records) for c in clusters)
    if dry_run:
        intake_message = (
            f"Preview grouped {obj_total} object(s) into {len(clusters)} cluster(s): "
            f"{len(auto_tagged)} ready automatically and {len(remaining_confirmation)} needing confirmation."
        )
        intake_next_action = (
            "Review the groups needing confirmation, then apply your choices with dry run turned off."
            if remaining_confirmation
            else "Run classification again with dry run turned off to write tags to Rhino objects."
        )
    else:
        intake_message = f"Applied classification tags to {batch_result['committed_count']} object(s) across {len(clusters)} cluster(s)."
        intake_next_action = "Proceed to pre-publish reconciliation or Grasshopper handoff."

    return {
        "success": True,
        "data": {
            "dry_run": dry_run,
            "message": intake_message,
            "nextAction": intake_next_action,
            "document_serial_number": live.document_serial_number,
            "host_generation_id": live.host_generation_id,
            "units": live.units,
            "conventions_source": taxonomy.source_path or taxonomy.source_name,
            "provider_id": provider_id,
            "calibrated": eff_provider.calibrated if eff_provider is not None else False,
            "degraded_calls": degraded_calls,
            "cluster_count": len(clusters),
            "object_count": sum(len(c.member_records) for c in clusters),
            "deterministic_noise_cluster_count": deterministic_noise_cluster_count,
            "deterministic_noise_object_count": deterministic_noise_object_count,
            "idef_truncated_obb_count": idef_truncated_obb_count,
            "idef_truncated_topology_count": idef_truncated_topology_count,
            "auto_tagged": auto_tagged,
            "needs_confirmation": remaining_confirmation,
            "unclassified": unclassified,
            "skipped_cluster_ids": skipped_cluster_ids,
            "skipped_locked_ids": batch_result["skipped_locked_ids"],
            "deferred_clusters": deferred_clusters,
            "total_clusters": total_clusters,
            "cluster_offset": cluster_offset,
            "next_cluster_offset": next_cluster_offset,
            "baseline_initialized": baseline_initialized,
            "committed_count": batch_result["committed_count"],
            "committed_object_ids": batch_result["committed_object_ids"],
            "api_latency_ms": round(total_latency_ms, 2),
            "wall_latency_ms": round(total_wall_ms, 2),
            "input_tokens": total_in_tok,
            "output_tokens": total_out_tok,
            "decision_telemetry": decision_telemetry,
            "gh2_handoff": gh2_handoff,
            "warnings": warnings,
        },
    }
