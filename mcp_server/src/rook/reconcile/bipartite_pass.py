"""Pass 3: Class-scoped exact Hungarian bipartite matcher with symmetric shift guard."""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Mapping, Sequence

from .models import (
    CanonicalSnapshotRecord,
    MatchCandidate,
    MatchOutcome,
    ShapeMetrics,
    UnresolvedCluster,
)

DEFAULT_MAX_COST = 0.45
DEFAULT_MIN_MARGIN = 0.14
DEFAULT_SYMMETRY_MARGIN = 0.08
DEFAULT_MAX_SHAPE_LOG_RATIO = 1.10
DEFAULT_TOP_K = 5
DEFAULT_MAX_ZERO_IOU_AUTO_DIST_M = 2.0


def has_field_note_change(before_note: str | None, after_note: str | None) -> bool:
    """Return True when a non-empty baseline field_note would change or disappear."""
    b = (before_note or "").strip()
    a = (after_note or "").strip()
    return bool(b and b != a)


def _centroid_dist_m(before: CanonicalSnapshotRecord, after: CanonicalSnapshotRecord) -> float:
    """Return Euclidean centroid distance in meters, or math.inf when shape is unavailable."""
    if not (before.shape and after.shape and before.shape.is_valid and after.shape.is_valid):
        return math.inf
    cb = before.shape.centroid
    ca = after.shape.centroid
    return math.sqrt((ca[0] - cb[0]) ** 2 + (ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2)


@dataclass(slots=True)
class BipartitePassResult:
    outcomes: list[MatchOutcome]
    unresolved: list[UnresolvedCluster]
    consumed_before_cids: set[str]
    consumed_after_uuids: set[str]
    cutoff_after_uuids: set[str] = field(default_factory=set)


def min_weight_assignment(cost_matrix: Sequence[Sequence[float]]) -> list[tuple[int, int, float]]:
    """Exact polynomial-time O(n^3) Hungarian / Jonker-Volgenant min-weight matching in pure Python.

    Handles rectangular matrices (`rows <= cols` or `rows > cols`) by transposing internally when needed.
    Returns `(row_idx, col_idx, cost)` pairs for `min(n_rows, n_cols)` assigned pairs sorted by row.
    """
    n_rows = len(cost_matrix)
    if n_rows == 0:
        return []
    n_cols = len(cost_matrix[0])
    if n_cols == 0:
        return []

    transposed = n_rows > n_cols
    if transposed:
        mat = [[float(cost_matrix[r][c]) for r in range(n_rows)] for c in range(n_cols)]
        m_rows, m_cols = n_cols, n_rows
    else:
        mat = [[float(cost_matrix[r][c]) for c in range(n_cols)] for r in range(n_rows)]
        m_rows, m_cols = n_rows, n_cols

    inf = float("inf")
    u = [0.0] * (m_rows + 1)
    v = [0.0] * (m_cols + 1)
    p = [0] * (m_cols + 1)
    way = [0] * (m_cols + 1)

    for i in range(1, m_rows + 1):
        p[0] = i
        j0 = 0
        minv = [inf] * (m_cols + 1)
        used = [False] * (m_cols + 1)
        row_i = mat[i - 1]
        while True:
            used[j0] = True
            i0 = p[j0]
            delta = inf
            j1 = 0
            row_i0 = mat[i0 - 1]
            for j in range(1, m_cols + 1):
                if not used[j]:
                    cur = row_i0[j - 1] - u[i0] - v[j]
                    if cur < minv[j]:
                        minv[j] = cur
                        way[j] = j0
                    if minv[j] < delta:
                        delta = minv[j]
                        j1 = j
            for j in range(m_cols + 1):
                if used[j]:
                    u[p[j]] += delta
                    v[j] -= delta
                else:
                    minv[j] -= delta
            j0 = j1
            if p[j0] == 0:
                break
        while True:
            j1 = way[j0]
            p[j0] = p[j1]
            j0 = j1
            if j0 == 0:
                break

    pairs: list[tuple[int, int, float]] = []
    for j in range(1, m_cols + 1):
        if p[j] > 0:
            r_idx = p[j] - 1
            c_idx = j - 1
            if transposed:
                pairs.append((c_idx, r_idx, float(cost_matrix[c_idx][r_idx])))
            else:
                pairs.append((r_idx, c_idx, float(cost_matrix[r_idx][c_idx])))
    pairs.sort(key=lambda t: t[0])
    return pairs


def valid_obb_extents(ext: Any) -> tuple[float, float, float] | None:
    """Return finite non-negative OBB extents when at least one axis exceeds tolerance."""
    if isinstance(ext, (str, bytes, Mapping)) or not isinstance(ext, Sequence) or len(ext) != 3:
        return None
    vals: list[float] = []
    for raw in ext:
        if isinstance(raw, bool):
            return None
        try:
            f = float(raw)
        except (TypeError, ValueError):
            return None
        if not math.isfinite(f) or f < 0.0:
            return None
        vals.append(f)
    if max(vals) <= 1e-6:
        return None
    return (vals[0], vals[1], vals[2])


def _shape_log_ratio(
    a: ShapeMetrics | None,
    b: ShapeMetrics | None,
    *,
    a_obb_extents: Any = None,
    b_obb_extents: Any = None,
    a_obb_volume: float | None = None,
    b_obb_volume: float | None = None,
) -> float:
    va_obb = valid_obb_extents(a_obb_extents)
    vb_obb = valid_obb_extents(b_obb_extents)
    has_obb_ext = va_obb is not None and vb_obb is not None
    has_valid_shapes = a is not None and b is not None and a.is_valid and b.is_valid
    if not has_obb_ext and not has_valid_shapes:
        return 0.0

    ratios: list[float] = []
    vol_a = a_obb_volume if (a_obb_volume is not None and not isinstance(a_obb_volume, bool) and math.isfinite(a_obb_volume) and a_obb_volume > 1e-12) else None
    vol_b = b_obb_volume if (b_obb_volume is not None and not isinstance(b_obb_volume, bool) and math.isfinite(b_obb_volume) and b_obb_volume > 1e-12) else None
    if vol_a is not None and vol_b is not None:
        ratios.append(abs(math.log(vol_a / vol_b)))
    elif has_valid_shapes and a.volume and b.volume and a.volume > 1e-12 and b.volume > 1e-12:
        ratios.append(abs(math.log(a.volume / b.volume)))

    if has_valid_shapes and a.area and b.area and a.area > 1e-12 and b.area > 1e-12:
        ratios.append(abs(math.log(a.area / b.area)))

    if has_obb_ext:
        assert va_obb is not None and vb_obb is not None
        ext_a = sorted(max(x, 1e-6) for x in va_obb)
        ext_b = sorted(max(x, 1e-6) for x in vb_obb)
    else:
        assert a is not None and b is not None
        ext_a = sorted(max(x, 1e-6) for x in a.extents)
        ext_b = sorted(max(x, 1e-6) for x in b.extents)

    for ea, eb in zip(ext_a, ext_b):
        ratios.append(abs(math.log(ea / eb)))
    return sum(ratios) / len(ratios) if ratios else 0.0


def _record_shape_log_ratio(a_rec: CanonicalSnapshotRecord, b_rec: CanonicalSnapshotRecord) -> float:
    return _shape_log_ratio(
        a_rec.shape,
        b_rec.shape,
        a_obb_extents=a_rec.obb_extents,
        b_obb_extents=b_rec.obb_extents,
        a_obb_volume=a_rec.obb_volume,
        b_obb_volume=b_rec.obb_volume,
    )


def _assembly_diagonal(records: Sequence[CanonicalSnapshotRecord]) -> float:
    union: ShapeMetrics | None = None
    for r in records:
        if r.shape is not None and r.shape.is_valid:
            union = r.shape if union is None else union.union_with(r.shape)
    if union is None:
        return 1.0
    return max(union.diagonal, 1e-3)


def _ordinal_ranks(records: Sequence[CanonicalSnapshotRecord]) -> dict[str, float]:
    """Assign deterministic [0, 1] ordinal rank along dominant spatial axis (fallback id order)."""
    if len(records) <= 1:
        return {r.rhino_object_guid or r.canonical_id: 0.5 for r in records}

    union: ShapeMetrics | None = None
    for r in records:
        if r.shape and r.shape.is_valid:
            union = r.shape if union is None else union.union_with(r.shape)
    axis = 0
    if union is not None:
        ext = union.extents
        axis = max(range(3), key=lambda idx: ext[idx])

    def _sort_key(r: CanonicalSnapshotRecord) -> tuple[float, float, float, str]:
        if r.shape and r.shape.is_valid:
            c = r.shape.centroid
            return (c[axis], c[(axis + 1) % 3], c[(axis + 2) % 3], r.canonical_id)
        return (0.0, 0.0, 0.0, r.canonical_id)

    sorted_recs = sorted(records, key=_sort_key)
    denom = float(max(len(sorted_recs) - 1, 1))
    return {
        (r.rhino_object_guid or r.canonical_id): idx / denom
        for idx, r in enumerate(sorted_recs)
    }


def _pair_features(
    before: CanonicalSnapshotRecord,
    after: CanonicalSnapshotRecord,
    *,
    asm_diag: float,
    before_rank: float,
    after_rank: float,
) -> tuple[float, float, float, float]:
    """Return `(cost, bbox_iou, centroid_dist_norm, shape_log_ratio)`."""
    if before.shape and after.shape and before.shape.is_valid and after.shape.is_valid:
        cb = before.shape.centroid
        ca = after.shape.centroid
        dist = math.sqrt((ca[0] - cb[0]) ** 2 + (ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2)
        centroid_norm = min(1.5, dist / asm_diag)
        iou = before.shape.bbox_iou(after.shape)
        s_ratio = _record_shape_log_ratio(before, after)
    else:
        centroid_norm = 0.5
        iou = 0.0
        s_ratio = _record_shape_log_ratio(before, after)

    ord_diff = abs(after_rank - before_rank)
    cost = (
        0.42 * centroid_norm
        + 0.30 * (1.0 - iou)
        + 0.20 * min(1.5, s_ratio / 1.5)
        + 0.08 * ord_diff
    )
    return (cost, iou, centroid_norm, s_ratio)


def resolve_bipartite_pass(
    unmatched_before: Mapping[str, CanonicalSnapshotRecord],
    unmatched_after: Mapping[str, CanonicalSnapshotRecord],
    *,
    max_cost: float = DEFAULT_MAX_COST,
    min_margin: float = DEFAULT_MIN_MARGIN,
    symmetry_margin: float = DEFAULT_SYMMETRY_MARGIN,
    max_shape_log_ratio: float = DEFAULT_MAX_SHAPE_LOG_RATIO,
    top_k: int = DEFAULT_TOP_K,
) -> BipartitePassResult:
    """Class-scoped Hungarian correspondence matcher with strict ambiguity & symmetry guards."""
    if not unmatched_before or not unmatched_after:
        return BipartitePassResult([], [], set(), set())

    before_groups: dict[tuple[str, str, str], list[CanonicalSnapshotRecord]] = {}
    after_groups: dict[tuple[str, str, str], list[CanonicalSnapshotRecord]] = {}

    for rec in unmatched_before.values():
        before_groups.setdefault(rec.semantic_class_key, []).append(rec)
    for rec in unmatched_after.values():
        after_groups.setdefault(rec.semantic_class_key, []).append(rec)

    all_outcomes: list[MatchOutcome] = []
    all_unresolved: list[UnresolvedCluster] = []
    consumed_before: set[str] = set()
    consumed_after: set[str] = set()
    cutoff_after_uuids: set[str] = set()

    for cls_key in sorted(set(after_groups.keys()) & set(before_groups.keys())):
        b_list = sorted(before_groups[cls_key], key=lambda r: r.canonical_id)
        a_list = sorted(after_groups[cls_key], key=lambda r: r.rhino_object_guid or r.canonical_id)
        cls_unresolved_start = len(all_unresolved)

        asm_diag = _assembly_diagonal([*b_list, *a_list])
        b_ranks = _ordinal_ranks(b_list)
        a_ranks = _ordinal_ranks(a_list)

        n_b = len(b_list)
        n_a = len(a_list)
        cost_mat: list[list[float]] = [[1.0] * n_a for _ in range(n_b)]
        feats: dict[tuple[int, int], tuple[float, float, float, float]] = {}

        for bi, br in enumerate(b_list):
            b_key = br.rhino_object_guid or br.canonical_id
            for ai, ar in enumerate(a_list):
                a_key = ar.rhino_object_guid or ar.canonical_id
                f = _pair_features(
                    br,
                    ar,
                    asm_diag=asm_diag,
                    before_rank=b_ranks[b_key],
                    after_rank=a_ranks[a_key],
                )
                feats[(bi, ai)] = f
                cost_mat[bi][ai] = f[0]

        # Build candidate shortlist for every `after` item cleanly for Milestone 2 escalation
        shortlist_by_after_idx: dict[int, list[MatchCandidate]] = {}
        for ai, ar in enumerate(a_list):
            ranked = sorted(range(n_b), key=lambda bi: feats[(bi, ai)][0])[:top_k]
            cands: list[MatchCandidate] = []
            for bi in ranked:
                c, iou, cnorm, sratio = feats[(bi, ai)]
                cands.append(
                    MatchCandidate(
                        before_canonical_id=b_list[bi].canonical_id,
                        cost=round(c, 5),
                        score=round(max(0.0, 1.0 - min(1.0, c)), 5),
                        bbox_iou=round(iou, 5),
                        centroid_dist_norm=round(cnorm, 5),
                        shape_log_ratio=round(sratio, 5),
                        reason="class_bipartite",
                    )
                )
            shortlist_by_after_idx[ai] = cands

        # Connected-component symmetry guard: cluster plausible edges (`cost <= max_cost + min_margin`)
        plausible_threshold = max_cost + min_margin
        adj_b: dict[int, set[int]] = {bi: set() for bi in range(n_b)}
        adj_a: dict[int, set[int]] = {ai: set() for ai in range(n_a)}
        for bi in range(n_b):
            for ai in range(n_a):
                if cost_mat[bi][ai] <= plausible_threshold:
                    adj_b[bi].add(ai)
                    adj_a[ai].add(bi)

        visited_b: set[int] = set()
        visited_a: set[int] = set()

        for seed_b in range(n_b):
            if seed_b in visited_b or not adj_b[seed_b]:
                continue
            comp_b: list[int] = []
            comp_a: list[int] = []
            stack_b = [seed_b]
            visited_b.add(seed_b)
            while stack_b:
                bi = stack_b.pop()
                comp_b.append(bi)
                for ai in adj_b[bi]:
                    if ai not in visited_a:
                        visited_a.add(ai)
                        comp_a.append(ai)
                        for nb in adj_a[ai]:
                            if nb not in visited_b:
                                visited_b.add(nb)
                                stack_b.append(nb)

            comp_b.sort()
            comp_a.sort()
            sub_cost = [[cost_mat[bi][ai] for ai in comp_a] for bi in comp_b]
            assignment = min_weight_assignment(sub_cost)

            # Check component-level symmetry / cardinality mismatch (e.g. Bay 2 2-to-1)
            cardinality_mismatch = len(comp_b) != len(comp_a)
            component_has_symmetry_tie = False
            for r_sub, c_sub, _best in assignment:
                bi = comp_b[r_sub]
                ai = comp_a[c_sub]
                other_a = sorted(cost_mat[bi][c2] for c2 in comp_a if c2 != ai)
                other_b = sorted(cost_mat[b2][ai] for b2 in comp_b if b2 != bi)
                min_other = min(
                    [other_a[0]] if other_a else [1.0],
                )
                if other_b:
                    min_other = min(min_other, other_b[0])
                if (min_other - cost_mat[bi][ai]) < symmetry_margin and (len(comp_b) > 1 or len(comp_a) > 1):
                    component_has_symmetry_tie = True
                    break

            if cardinality_mismatch or component_has_symmetry_tie:
                cluster_shortlist = {
                    (a_list[ai].rhino_object_guid or a_list[ai].canonical_id): shortlist_by_after_idx[ai]
                    for ai in comp_a
                }
                all_unresolved.append(
                    UnresolvedCluster(
                        after_uuids=tuple(sorted(cluster_shortlist.keys())),
                        before_canonical_ids=tuple(b_list[bi].canonical_id for bi in comp_b),
                        kind="symmetric_cluster" if component_has_symmetry_tie else "ambiguous_shift",
                        reason=(
                            "cardinality_mismatch_escalated"
                            if cardinality_mismatch
                            else "near_symmetric_component_escalated"
                        ),
                        shortlist=cluster_shortlist,
                    )
                )
                continue

            # Evaluate each matched pair inside balanced component through all deterministic gates
            ambiguous_after: list[int] = []
            ambiguous_before: list[int] = []
            component_has_field_note_block = False
            for r_sub, c_sub, best_c in assignment:
                bi = comp_b[r_sub]
                ai = comp_a[c_sub]
                br = b_list[bi]
                ar = a_list[ai]
                c_val, iou_val, _cnorm, s_ratio = feats[(bi, ai)]
                dist_m = _centroid_dist_m(br, ar)
                row_others = sorted(cost_mat[bi][o] for o in range(n_a) if o != ai)
                col_others = sorted(cost_mat[o][ai] for o in range(n_b) if o != bi)
                runner_up = min(
                    row_others[0] if row_others else 1.0,
                    col_others[0] if col_others else 1.0,
                )
                margin = runner_up - c_val
                zero_iou_blocked = iou_val <= 0.0 and dist_m > DEFAULT_MAX_ZERO_IOU_AUTO_DIST_M
                field_note_blocked = has_field_note_change(br.field_note, ar.field_note)

                gate_ok = (
                    c_val <= max_cost
                    and margin >= min_margin
                    and s_ratio <= max_shape_log_ratio
                    and not zero_iou_blocked
                    and not field_note_blocked
                )
                if gate_ok:
                    after_uuid = ar.rhino_object_guid or ar.canonical_id
                    carried_fn = br.field_note if (br.field_note and not ar.field_note) else None
                    all_outcomes.append(
                        MatchOutcome(
                            after_uuid=after_uuid,
                            before_canonical_id=br.canonical_id,
                            canonical_id=br.canonical_id,
                            identity_source="bipartite_auto",
                            derived_from=br.derived_from,
                            carried_field_note=carried_fn,
                            reason="bipartite_auto_match",
                        )
                    )
                    consumed_before.add(br.canonical_id)
                    consumed_after.add(after_uuid)
                else:
                    if field_note_blocked:
                        component_has_field_note_block = True
                    ambiguous_before.append(bi)
                    ambiguous_after.append(ai)

            if ambiguous_after:
                cluster_shortlist = {
                    (a_list[ai].rhino_object_guid or a_list[ai].canonical_id): shortlist_by_after_idx[ai]
                    for ai in ambiguous_after
                }
                all_unresolved.append(
                    UnresolvedCluster(
                        after_uuids=tuple(sorted(cluster_shortlist.keys())),
                        before_canonical_ids=tuple(b_list[bi].canonical_id for bi in ambiguous_before),
                        kind="ambiguous_shift",
                        reason=(
                            "bipartite_field_note_escalated"
                            if component_has_field_note_block
                            else "bipartite_gate_refused"
                        ),
                        shortlist=cluster_shortlist,
                    )
                )

        # Any unmatched after record in a class that had before candidates outside plausible_threshold
        unresolved_after_cls = {
            uid for uc in all_unresolved[cls_unresolved_start:] for uid in uc.after_uuids
        }
        for ar in a_list:
            uid = ar.rhino_object_guid or ar.canonical_id
            if uid not in consumed_after and uid not in unresolved_after_cls:
                cutoff_after_uuids.add(uid)

    return BipartitePassResult(
        outcomes=all_outcomes,
        unresolved=all_unresolved,
        consumed_before_cids=consumed_before,
        consumed_after_uuids=consumed_after,
        cutoff_after_uuids=cutoff_after_uuids,
    )
