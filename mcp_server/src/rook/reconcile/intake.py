"""Pillar 3 messy single-layer intake workflow (`rook_classify_and_tag`)."""

from __future__ import annotations

import hashlib
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping, Sequence

from rook.decisions import (
    ChoiceQuestion,
    DecisionAnswer,
    DecisionProvider,
    DecisionState,
    create_decision_provider,
    evaluate_tagging_policy,
    get_calibration_profile,
    render_three_view_diff_png,
)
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
)
from .models import CanonicalSnapshotRecord, ShapeMetrics, TagMutationItem


@dataclass(frozen=True, slots=True)
class IntakeCluster:
    cluster_id: str
    representative: CanonicalSnapshotRecord
    member_records: tuple[CanonicalSnapshotRecord, ...]
    neighbor_roles: tuple[str, ...]
    z_band_datum: str | None


def _quantize_dims(sh: ShapeMetrics | None, step_m: float = 0.02) -> tuple[int, int, int]:
    if sh is None or not sh.is_valid:
        return (0, 0, 0)
    dims = sorted(sh.extents)
    return tuple(int(round(d / step_m)) for d in dims)  # type: ignore[return-value]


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


def _is_slender_member(sh: ShapeMetrics | None) -> bool:
    if sh is None or not sh.is_valid:
        return False
    _, d_mid, d_max = sorted(sh.extents)
    return (d_max / max(d_mid, 0.02)) >= 3.0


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


def cluster_intake_objects(
    live: LiveSceneSnapshot,
    *,
    layer_filter: str | None = None,
    target_ids: Sequence[str] | None = None,
    only_untagged: bool = True,
    max_clusters: int = 50,
) -> tuple[list[IntakeCluster], list[str], int]:
    """Deterministically group untagged unlocked objects into coherent clusters."""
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
        if want_ids is not None:
            if gid not in want_ids:
                continue
        else:
            if layer_filter and layer_filter.strip().lower() not in rec.layer_path.lower():
                continue
            if only_untagged and rec.role and rec.subsystem:
                continue
        candidates.append(rec)

    buckets: dict[tuple[Any, ...], list[CanonicalSnapshotRecord]] = {}
    for rec in candidates:
        neighbors = tuple(
            sorted(
                str(n.get("neighbor_role") or "")
                for n in live.scene_neighbors.get(rec.rhino_object_guid, ())
                if n.get("neighbor_role")
            )[:2]
        )
        z_band = _nearest_datum_name(rec.shape, live.revit_datums)
        orient = "block" if rec.block_name else _orientation_class(rec.shape)
        if rec.block_name:
            dim_key: tuple[Any, ...] = ("block", rec.block_name)
        elif _is_slender_member(rec.shape) and rec.shape is not None and rec.shape.is_valid:
            d_min, d_mid, _ = sorted(rec.shape.extents)
            dim_key = ("slender", int(round(d_min / 0.02)), int(round(d_mid / 0.02)))
        else:
            dim_key = ("rigid", *_quantize_dims(rec.shape))
        key = (
            rec.layer_path,
            rec.geometry_type,
            rec.block_name,
            orient,
            dim_key,
            z_band,
            neighbors,
        )
        buckets.setdefault(key, []).append(rec)

    clusters: list[IntakeCluster] = []
    for key in sorted(buckets.keys(), key=lambda k: repr(k)):
        raw_members = buckets[key]
        dim_mode = key[4][0] if key[4] else "rigid"
        if dim_mode == "slender" and len(raw_members) > 1:
            ordered_members = sorted(
                raw_members,
                key=lambda r: (sorted(r.shape.extents)[2] if (r.shape and r.shape.is_valid) else 0.0, r.rhino_object_guid),
            )
            sub_groups: list[list[CanonicalSnapshotRecord]] = []
            cur_group: list[CanonicalSnapshotRecord] = []
            anchor_len = 0.0
            for m in ordered_members:
                m_len = sorted(m.shape.extents)[2] if (m.shape and m.shape.is_valid) else 0.0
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
                    z_band_datum=str(key[5]) if key[5] is not None else None,
                )
            )

    clusters.sort(key=lambda c: (-len(c.member_records), c.cluster_id))
    deferred = max(0, len(clusters) - max(1, max_clusters))
    return clusters[: max(1, max_clusters)], sorted(skipped_locked), deferred


def _build_intake_state_and_questions(
    cluster: IntakeCluster,
    live: LiveSceneSnapshot,
    taxonomy: ProjectTaxonomy,
    *,
    render_images: bool,
) -> tuple[DecisionState, tuple[ChoiceQuestion, ...]]:
    rep = cluster.representative
    sh = rep.shape
    ext = [round(x, 4) for x in sh.extents] if (sh and sh.is_valid) else None
    cen = [round(x, 4) for x in sh.centroid] if (sh and sh.is_valid) else None
    z_offsets = (
        {k: round(sh.centroid[2] - v, 4) for k, v in sorted(live.revit_datums.items())}
        if (sh and sh.is_valid and live.revit_datums)
        else {}
    )
    node_meta = live.scene_node_meta.get(rep.rhino_object_guid, {})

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
    img = (
        render_three_view_diff_png(
            title=f"Intake {cluster.cluster_id} ({len(cluster.member_records)}x {rep.geometry_type})",
            target_shape=sh,
            candidate_shapes=cand_shapes,
            context_shapes=context_shapes,
            revit_datums=live.revit_datums or None,
            target_label="T1",
        )
        if render_images
        else None
    )

    orient_cls = _orientation_class(sh)
    slenderness_ratio: float | None = None
    extent_ratios: list[float] | None = None
    fill_ratio: float | None = None
    if sh and sh.is_valid:
        d_min, d_mid, d_max = sorted(sh.extents)
        slenderness_ratio = round(d_max / max(d_mid, 0.02), 3)
        extent_ratios = [round(d_mid / max(d_min, 0.005), 3), round(d_max / max(d_mid, 0.005), 3)]
        dx, dy, dz = sh.extents
        bbox_vol = dx * dy * dz
        if sh.volume is not None and bbox_vol > 1e-9:
            fill_ratio = round(float(sh.volume) / bbox_vol, 4)

    valid_lengths = [
        max(m.shape.extents)
        for m in cluster.member_records
        if m.shape is not None and m.shape.is_valid
    ]
    member_length_range_m = (
        [round(min(valid_lengths), 4), round(max(valid_lengths), 4)]
        if valid_lengths
        else None
    )

    state_obj: dict[str, Any] = {
        "cluster_id": cluster.cluster_id,
        "member_count": len(cluster.member_records),
        "layer_path": rep.layer_path,
        "geometry_type": rep.geometry_type,
        "block_name": rep.block_name or None,
        "orientation_class": orient_cls,
        "member_length_range_m": member_length_range_m,
        "slenderness_ratio": slenderness_ratio,
        "extent_ratios": extent_ratios,
        "fill_ratio": fill_ratio,
        "dims_m": ext,
        "centroid_m": cen,
        "bbox_min_m": [round(x, 4) for x in sh.bbox_min] if (sh and sh.is_valid) else None,
        "bbox_max_m": [round(x, 4) for x in sh.bbox_max] if (sh and sh.is_valid) else None,
        "area_m2": round(float(sh.area), 4) if (sh and sh.is_valid and sh.area is not None) else None,
        "volume_m3": round(float(sh.volume), 5) if (sh and sh.is_valid and sh.volume is not None) else None,
        "scene_shape_class": node_meta.get("shapeClass"),
        "is_vertical": node_meta.get("isVertical"),
        "is_horizontal": node_meta.get("isHorizontal"),
        "neighbor_roles": list(cluster.neighbor_roles),
        "z_band": cluster.z_band_datum,
        "revit_datum_offsets_m": z_offsets,
    }
    questions = (
        ChoiceQuestion(
            id="subsystem",
            instructions="Assign the architectural subsystem for this element cluster using geometry, elevation, and neighbor context.",
            options=taxonomy.subsystem_options,
            criteria=taxonomy.subsystems,
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        ),
        ChoiceQuestion(
            id="role",
            instructions="Assign the BIM element role matching dims_m, orientation, and convention criteria.",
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
    max_clusters = max(1, min(100, int(arguments.get("max_clusters", 50))))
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

    clusters, skipped_locked, deferred_clusters = cluster_intake_objects(
        live,
        layer_filter=str(arguments.get("layer") or "") or None,
        target_ids=arguments.get("ids"),
        only_untagged=bool(arguments.get("only_untagged", True)),
        max_clusters=max_clusters,
    )

    warnings = [*live.warnings, *taxonomy.warnings]
    if skipped_locked:
        warnings.append(
            f"Skipped {len(skipped_locked)} locked object(s); unlock them or their layer in Rhino to include them."
        )
    if not clusters:
        return {
            "success": True,
            "data": {
                "dry_run": dry_run,
                "message": "No untagged unlocked objects matched the selection.",
                "nextAction": "Check locked layers or widen your selection if you expected objects here.",
                "document_serial_number": live.document_serial_number,
                "host_generation_id": live.host_generation_id,
                "units": live.units,
                "conventions_source": taxonomy.source_path or taxonomy.source_name,
                "cluster_count": 0,
                "object_count": 0,
                "auto_tagged": [],
                "needs_confirmation": [],
                "unclassified": [],
                "skipped_locked_ids": skipped_locked,
                "deferred_clusters": deferred_clusters,
                "warnings": warnings,
            },
        }

    # Resolve DecisionProvider lifecycle cleanly (always close locally constructed providers)
    owns_provider = False
    eff_provider = provider
    if eff_provider is None and use_provider:
        eff_provider = create_decision_provider(env=env)
        owns_provider = eff_provider is not None

    provider_id = eff_provider.provider_id if eff_provider is not None else "unconfigured"
    prof = (
        eff_provider.calibration_profile
        if eff_provider is not None
        else get_calibration_profile("unconfigured")
    )
    use_imgs = bool(prof.include_images_default)

    auto_tagged: list[dict[str, Any]] = []
    needs_confirmation: list[dict[str, Any]] = []
    unclassified: list[dict[str, Any]] = []
    cluster_by_id = {c.cluster_id: c for c in clusters}
    proposed_tags_by_cluster: dict[str, dict[str, str]] = {}

    total_latency_ms = 0.0
    total_in_tok = 0
    total_out_tok = 0
    degraded_calls = 0

    try:
        batch_inputs = [
            _build_intake_state_and_questions(c, live, taxonomy, render_images=use_imgs)
            for c in clusters
        ]
        if eff_provider is not None:
            results = eff_provider.evaluate_many(batch_inputs)
        else:
            results = []
    finally:
        if owns_provider and eff_provider is not None:
            eff_provider.close()

    for idx, cluster in enumerate(clusters):
        if not results:
            needs_confirmation.append(
                {
                    "cluster_id": cluster.cluster_id,
                    "member_count": len(cluster.member_records),
                    "object_ids": [r.rhino_object_guid for r in cluster.member_records],
                    "layer_path": cluster.representative.layer_path,
                    "geometry_type": cluster.representative.geometry_type,
                    "proposed_tags": {},
                    "reason": "decision_provider_unconfigured",
                    "message": "No decision model is configured, so this group was routed for manual review.",
                }
            )
            proposed_tags_by_cluster[cluster.cluster_id] = {}
            continue

        b_res = results[idx]
        total_latency_ms += float(b_res.api_latency_ms)
        total_in_tok += int(b_res.input_tokens)
        total_out_tok += int(b_res.output_tokens)
        if b_res.degraded_from:
            degraded_calls += 1
        warnings.extend(b_res.warnings)

        axes = ("subsystem", "role", "material_intent", "category")
        dispositions: dict[str, str] = {}
        proposed: dict[str, str] = {}
        scores: dict[str, dict[str, Any]] = {}
        for ax in axes:
            ans = b_res.answers.get(ax) or DecisionAnswer(
                question_id=ax, question_type="choice", selected=None, probability=0.0, calibrated=False
            )
            disp = evaluate_tagging_policy(ans, prof, escape_options=("UNCLASSIFIED",))
            dispositions[ax] = disp
            if isinstance(ans.selected, str) and ans.selected != "UNCLASSIFIED":
                proposed[ax] = ans.selected
            scores[ax] = {
                "selected": ans.selected,
                "probability": round(float(ans.probability), 4),
                "margin": round(float(ans.runner_up_margin), 4) if ans.runner_up_margin is not None else None,
                "disposition": disp,
                "calibrated": ans.calibrated,
            }

        proposed_tags_by_cluster[cluster.cluster_id] = proposed
        req_disps = [dispositions[a] for a in ("subsystem", "role", "material_intent")]
        item_summary = {
            "cluster_id": cluster.cluster_id,
            "member_count": len(cluster.member_records),
            "object_ids": [r.rhino_object_guid for r in cluster.member_records],
            "layer_path": cluster.representative.layer_path,
            "geometry_type": cluster.representative.geometry_type,
            "proposed_tags": proposed,
            "axes": scores,
        }
        if all(d == "tag_auto" for d in req_disps):
            auto_tagged.append(item_summary)
        elif all(d == "unclassified" for d in req_disps):
            unclassified.append(item_summary)
        else:
            item_summary["reason"] = (
                "uncalibrated_provider_requires_batch_approval"
                if (eff_provider is not None and not eff_provider.calibrated)
                else "low_confidence_or_partial_axis"
            )
            needs_confirmation.append(item_summary)

    # Process explicit human confirmations / overrides
    confirmations = arguments.get("confirmations") or []
    approved_tags_by_cluster: dict[str, tuple[dict[str, str], str]] = {
        item["cluster_id"]: (dict(item["proposed_tags"]), "decision_auto")
        for item in auto_tagged
    }
    remaining_confirmation: list[dict[str, Any]] = []
    pending_by_cid = {item["cluster_id"]: item for item in needs_confirmation}
    skipped_cluster_ids: list[str] = []

    if confirmations:
        seen_cids: set[str] = set()
        for raw_conf in confirmations:
            if not isinstance(raw_conf, Mapping):
                raise LiveBridgeError("invalid_input", "Each confirmation entry must be an object.")
            cid = str(raw_conf.get("cluster_id") or "").strip()
            if cid not in cluster_by_id:
                raise LiveBridgeError(
                    "stale_confirmation_target",
                    f"Confirmation references unknown/stale cluster_id {cid!r}.",
                    details={"cluster_id": cid},
                )
            if cid in seen_cids:
                raise LiveBridgeError("invalid_input", f"Duplicate confirmation for cluster_id {cid!r}.")
            seen_cids.add(cid)

            action = str(raw_conf.get("action") or "approve").strip().lower()
            if action == "skip":
                approved_tags_by_cluster.pop(cid, None)
                skipped_cluster_ids.append(cid)
                continue
            if action not in ("approve", "override"):
                raise LiveBridgeError("invalid_input", f"Unsupported intake confirmation action {action!r}.")

            merged_tags = dict(proposed_tags_by_cluster.get(cid) or {})
            for ax in ("subsystem", "role", "material_intent", "category"):
                if raw_conf.get(ax):
                    merged_tags[ax] = str(raw_conf[ax]).strip()
            if not merged_tags.get("role") or not merged_tags.get("subsystem"):
                raise LiveBridgeError(
                    "invalid_input",
                    f"Cluster {cid!r} confirmation requires both 'subsystem' and 'role'.",
                )
            approved_tags_by_cluster[cid] = (merged_tags, "human_confirmed")

        for cid, item in pending_by_cid.items():
            if cid not in seen_cids:
                remaining_confirmation.append(item)
    else:
        remaining_confirmation = list(needs_confirmation)

    batch_result: dict[str, Any] = {
        "committed_count": 0,
        "committed_object_ids": [],
        "skipped_locked_ids": list(skipped_locked),
        "chunks": 0,
    }
    if not dry_run:
        if remaining_confirmation and not apply_auto_only:
            raise LiveBridgeError(
                "unresolved_confirmations_required",
                f"{len(remaining_confirmation)} group(s) still await confirmation before applying tags; submit confirmations or enable auto-only apply.",
                details={"remaining_cluster_ids": [c["cluster_id"] for c in remaining_confirmation]},
            )
        mutations: list[TagMutationItem] = []
        existing_us_map = {r.rhino_object_guid: r.user_strings for r in live.records}
        for cid, (tags, id_src) in approved_tags_by_cluster.items():
            mutations.extend(
                _build_intake_mutations(
                    cluster_by_id[cid],
                    tags,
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

        # Initialize local baseline if absent & nothing locked/remaining
        snap_path = _resolve_snapshot_path(
            snapshot_path=str(arguments.get("snapshot_path") or "") or None,
            project_root=project_root,
            document_path=live.document_path,
        )
        if snap_path is not None and not snap_path.is_file() and not remaining_confirmation and not batch_result["skipped_locked_ids"]:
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
                    CanonicalSnapshotRecord(
                        canonical_id=new_us.get(KEY_CANONICAL_ID, rec.canonical_id),
                        rhino_object_guid=rec.rhino_object_guid,
                        geometry_type=rec.geometry_type,
                        layer_path=rec.layer_path,
                        shape=rec.shape,
                        subsystem=new_us.get("subsystem", rec.subsystem),
                        role=new_us.get("role", rec.role),
                        category=new_us.get("category", rec.category),
                        material_intent=new_us.get("material_intent", rec.material_intent),
                        clearance_rule=rec.clearance_rule,
                        design_option=rec.design_option,
                        field_note=rec.field_note,
                        identity_source=new_us.get(KEY_IDENTITY_SOURCE, rec.identity_source),
                        identity_epoch=int(new_us[KEY_IDENTITY_EPOCH]) if KEY_IDENTITY_EPOCH in new_us else rec.identity_epoch,
                        derived_from=rec.derived_from,
                        bake_object_guid=rec.bake_object_guid,
                        user_strings=new_us,
                        block_name=rec.block_name,
                    )
                )
            save_local_snapshot(
                snap_path,
                updated_recs,
                epoch=1,
                document_serial=live.document_serial_number,
                host_generation_id=live.host_generation_id,
            )

    gh2_handoff: dict[str, Any] | None = None
    if emit_gh2_handoff:
        tagged_ids = [
            r.rhino_object_guid
            for cid in approved_tags_by_cluster
            for r in cluster_by_id[cid].member_records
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
            "auto_tagged": auto_tagged,
            "needs_confirmation": remaining_confirmation,
            "unclassified": unclassified,
            "skipped_cluster_ids": skipped_cluster_ids,
            "skipped_locked_ids": batch_result["skipped_locked_ids"],
            "deferred_clusters": deferred_clusters,
            "committed_count": batch_result["committed_count"],
            "committed_object_ids": batch_result["committed_object_ids"],
            "api_latency_ms": round(total_latency_ms, 2),
            "input_tokens": total_in_tok,
            "output_tokens": total_out_tok,
            "gh2_handoff": gh2_handoff,
            "warnings": warnings,
        },
    }
