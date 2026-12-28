"""Pillar 3 pre-publish reconciliation workflow & 3-bucket Receipt (`rook_reconcile_changes`)."""

from __future__ import annotations

from dataclasses import replace
from pathlib import Path
from typing import Any, Mapping, Sequence

from rook.decisions import DecisionProvider, adjudicate_unresolved_clusters, create_decision_provider
from rook.speckle.impl import _bind_account_and_storage, load_cached_bundle_manifest
from rook.speckle.paths import assert_contained_path, get_speckle_data_root

from .baseline import load_before_snapshot, save_local_snapshot
from .constants import (
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    is_valid_canonical_uuid,
    mint_canonical_uuid,
    normalize_uuid_str,
    parse_derived_from,
)
from .engine import _build_mutation_for_outcome, reconcile_changes
from .intake import _resolve_snapshot_path
from .lineage_pass import claimed_before_ids
from .live_bridge import (
    CallRhinoAsync,
    LiveBridgeError,
    apply_tag_mutations_async,
    capture_live_rhino_snapshot,
    fetch_lineage_frames,
)
from .models import CanonicalSnapshotRecord, MatchOutcome, ShapeMetrics, TagMutationItem
from .review import (
    build_coordination_status,
    build_review_items,
    build_review_session,
    counts_by_risk_tier,
    render_review_diff_pngs,
    resolve_review_session_path,
    save_review_session,
)


async def _resolve_parquet_baseline_args(
    arguments: Mapping[str, Any],
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
) -> tuple[dict[str, Any] | None, Path | None]:
    raw_bundle_dir = arguments.get("speckle_bundle_dir")
    if isinstance(raw_bundle_dir, str) and raw_bundle_dir.strip():
        root = get_speckle_data_root(data_root)
        cand = Path(raw_bundle_dir.strip())
        # Allow explicit test data_root containment or standard speckle data_root containment
        contained = assert_contained_path(cand, root)
        manifest_path = assert_contained_path(contained / "manifest.json", contained)
        if manifest_path.is_file():
            from rook.speckle.paths import read_json_file

            return dict(read_json_file(manifest_path, contained)), contained
        raise LiveBridgeError(
            "incomplete_bundle",
            "The selected Speckle cache bundle is incomplete because its manifest file is missing. Re-download the Speckle model version first.",
        )

    project_id = str(arguments.get("project_id") or "").strip()
    model_id = str(arguments.get("model_id") or "").strip()
    version_id = str(arguments.get("version_id") or "").strip()
    if project_id and model_id and version_id:
        _acct, storage, _client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            allow_online_user_lookup=False,
            bind_client_storage=False,
        )
        manifest = load_cached_bundle_manifest(
            storage, project_id=project_id, model_id=model_id, version_id=version_id
        )
        if manifest is not None:
            bundle_dir = assert_contained_path(
                storage.bundle_cache_dir(project_id, model_id, version_id),
                storage.speckle_root,
            )
            return manifest, bundle_dir
    return None, None


def _apply_committed_mutations_to_records(
    records: Sequence[CanonicalSnapshotRecord],
    mutations: Sequence[TagMutationItem],
    *,
    excluded_object_ids: set[str] | frozenset[str] = frozenset(),
) -> list[CanonicalSnapshotRecord]:
    """Project committed mutations onto in-memory records cleanly before saving checkpoint."""
    mut_by_oid: dict[str, TagMutationItem] = {}
    for mut in mutations:
        oid = normalize_uuid_str(mut.object_id) or mut.object_id.lower()
        if oid in excluded_object_ids:
            continue
        mut_by_oid[oid] = mut

    updated: list[CanonicalSnapshotRecord] = []
    for rec in records:
        mut = mut_by_oid.get(rec.rhino_object_guid)
        if mut is None:
            updated.append(rec)
            continue
        us = dict(rec.user_strings)
        for dk in mut.delete_keys:
            us.pop(dk, None)
        us.update(mut.user_strings)

        cid = normalize_uuid_str(us.get(KEY_CANONICAL_ID)) or rec.canonical_id
        epoch_val = rec.identity_epoch
        if KEY_IDENTITY_EPOCH in us and str(us[KEY_IDENTITY_EPOCH]).strip().isdigit():
            epoch_val = int(str(us[KEY_IDENTITY_EPOCH]).strip())

        field_note: str | None = rec.field_note
        if KEY_FIELD_NOTE in mut.delete_keys:
            field_note = None
        if KEY_FIELD_NOTE in mut.user_strings:
            field_note = mut.user_strings[KEY_FIELD_NOTE]

        derived = (
            parse_derived_from(us[KEY_DERIVED_FROM])
            if KEY_DERIVED_FROM in us
            else rec.derived_from
        )

        updated.append(
            replace(
                rec,
                canonical_id=cid,
                subsystem=us.get("subsystem", rec.subsystem),
                role=us.get("role", rec.role),
                category=us.get("category", rec.category),
                material_intent=us.get("material_intent", rec.material_intent),
                clearance_rule=us.get("clearance_rule", rec.clearance_rule),
                design_option=us.get("design_option", rec.design_option),
                field_note=field_note,
                identity_source=us.get(KEY_IDENTITY_SOURCE, rec.identity_source),
                identity_epoch=epoch_val,
                derived_from=derived,
                user_strings=us,
            )
        )
    return updated


_LOOSE_BBOX_METHODS = ("loose_block", "loose_fallback")
_TIGHT_BBOX_METHODS = ("tight_geometry", "tight_object")
_MOVED_TOLERANCE_M = 0.001


def _bbox_change(before: CanonicalSnapshotRecord, after: CanonicalSnapshotRecord) -> str:
    """Whether a changed box means a changed object: "none", "moved" or "unverified".

    A loose box covers the untrimmed surfaces behind an object, a tight one only
    what is visible, so an untouched object has a different box once it is read
    the other way. The loose box still holds the tight one; if it does not, the
    object has changed.

    A baseline without a method can hold either kind: untrimmed surfaces, a tight
    box, or an exported mesh that lies inside the surface. So it only shows a
    change if neither box holds the other.
    """
    a, b = before.shape, after.shape
    if a is None or b is None or not a.is_valid or not b.is_valid:
        return "none"
    delta = max(
        abs(y - x) for p, q in ((a.bbox_min, b.bbox_min), (a.bbox_max, b.bbox_max)) for x, y in zip(p, q)
    )
    if delta <= _MOVED_TOLERANCE_M:
        return "none"

    def holds(outer: ShapeMetrics, inner: ShapeMetrics) -> bool:
        return all(
            outer.bbox_min[i] - _MOVED_TOLERANCE_M <= inner.bbox_min[i]
            and inner.bbox_max[i] <= outer.bbox_max[i] + _MOVED_TOLERANCE_M
            for i in range(3)
        )

    if not before.bbox_method or not after.bbox_method:
        return "unverified" if holds(a, b) or holds(b, a) else "moved"
    for methods in (_LOOSE_BBOX_METHODS, _TIGHT_BBOX_METHODS):
        if before.bbox_method in methods and after.bbox_method in methods:
            return "moved"
    if before.bbox_method in _LOOSE_BBOX_METHODS and after.bbox_method in _TIGHT_BBOX_METHODS:
        held = holds(a, b)
    elif before.bbox_method in _TIGHT_BBOX_METHODS and after.bbox_method in _LOOSE_BBOX_METHODS:
        held = holds(b, a)
    else:  # incomplete, or a method this version does not know
        return "unverified"
    return "unverified" if held else "moved"


async def run_reconcile_changes(
    call_rhino: CallRhinoAsync,
    arguments: Mapping[str, Any],
    *,
    provider: DecisionProvider | None = None,
    env: Mapping[str, str] | None = None,
    data_root: Path | None = None,
    userdata_dir: Path | None = None,
) -> dict[str, Any]:
    """Execute `rook_reconcile_changes` workflow with strict custody and 1-click confirmations."""
    dry_run = bool(arguments.get("dry_run", True))
    initialize_baseline = bool(arguments.get("initialize_baseline", False))
    apply_auto_only = bool(arguments.get("apply_auto_only", False))
    use_provider = bool(arguments.get("use_decision_provider", True))
    include_unlisted = bool(arguments.get("include_unlisted", False))
    project_root = str(arguments.get("project_root") or "") or None
    snapshot_path_arg = str(arguments.get("snapshot_path") or "") or None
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

    snap_path = _resolve_snapshot_path(
        snapshot_path=snapshot_path_arg,
        project_root=project_root,
        document_path=live.document_path,
    )
    parquet_manifest, bundle_dir = await _resolve_parquet_baseline_args(
        arguments,
        env=env,
        userdata_dir=userdata_dir,
        data_root=data_root,
    )
    before_records, baseline_source = load_before_snapshot(
        parquet_manifest=parquet_manifest,
        bundle_dir=bundle_dir,
        local_snapshot_path=snap_path,
        fallback_units="m",
    )

    snap_meta: dict[str, Any] = {}
    if snap_path is not None and snap_path.is_file():
        from .baseline import load_local_snapshot

        _, snap_meta = load_local_snapshot(snap_path)

    next_epoch = int(snap_meta.get("epoch") or 0) + 1
    warnings = list(live.warnings)

    # Cold start when no baseline exists yet (or explicitly replacing an intake_auto epoch-1 snapshot)
    can_replace_intake_snap = (
        baseline_source == "local_snapshot"
        and int(snap_meta.get("epoch") or 0) <= 1
        and (
            snap_meta.get("snapshotOrigin") == "intake_auto"
            or snap_meta.get("lastLineageSeq") is None
        )
    )
    if (baseline_source == "none") or (not dry_run and initialize_baseline and can_replace_intake_snap):
        if not initialize_baseline or dry_run:
            return {
                "success": True,
                "data": {
                    "status": "baseline_missing",
                    "dry_run": dry_run,
                    "baseline_source": "none",
                    "document_serial_number": live.document_serial_number,
                    "host_generation_id": live.host_generation_id,
                    "object_count": len(live.records),
                    "needs_confirmation_count": 0,
                    "ready_for_publish": False,
                    "message": (
                        "No Speckle cache or local baseline exists for this Rhino model yet. "
                        "Nothing was written because dry run preview mode is on."
                        if dry_run
                        else "No Speckle cache or local baseline exists for this Rhino model yet."
                    ),
                    "nextAction": (
                        "Initialize a new local baseline (with dry run turned off) to assign tracking IDs to the current objects."
                    ),
                    "warnings": warnings,
                    "coordination_status": build_coordination_status(
                        live,
                        baseline_source="none",
                        epoch=None,
                        ready_for_publish=False,
                    ),
                },
            }

        skip_locked_on_init = bool(arguments.get("skip_locked_on_init", False))
        skipped_on_init_count = 0
        init_muts: list[TagMutationItem] = []
        for rec in live.records:
            if skip_locked_on_init and rec.rhino_object_guid in live.locked_object_ids:
                skipped_on_init_count += 1
                continue
            if is_valid_canonical_uuid(rec.user_strings.get(KEY_CANONICAL_ID)):
                continue
            init_muts.append(
                TagMutationItem(
                    object_id=rec.rhino_object_guid,
                    user_strings={
                        KEY_CANONICAL_ID: rec.canonical_id if is_valid_canonical_uuid(rec.canonical_id) else mint_canonical_uuid(),
                        KEY_IDENTITY_SOURCE: "new_mint",
                        KEY_IDENTITY_EPOCH: "1",
                    },
                )
            )
        if skipped_on_init_count:
            warnings.append(
                f"Skipped {skipped_on_init_count} locked object(s) during baseline initialization."
            )
        existing_us = {r.rhino_object_guid: r.user_strings for r in live.records}
        batch_res = await apply_tag_mutations_async(
            call_rhino,
            document_serial_number=live.document_serial_number,
            mutations=init_muts,
            locked_object_ids=live.locked_object_ids,
            existing_user_strings_by_id=existing_us,
            host_generation_id=live.host_generation_id,
            undo_description="Rook Initialize Reconcile Baseline",
        )
        skipped_locked = set(batch_res["skipped_locked_ids"])
        updated_recs = _apply_committed_mutations_to_records(
            live.records, init_muts, excluded_object_ids=skipped_locked
        )
        finalized = len(skipped_locked) == 0
        if finalized and snap_path is not None:
            _, latest_seq = await fetch_lineage_frames(
                call_rhino,
                document_serial_number=live.document_serial_number,
                unit_scale=live.unit_scale,
                since_seq=0,
            )
            save_local_snapshot(
                snap_path,
                updated_recs,
                epoch=1,
                document_serial=live.document_serial_number,
                host_generation_id=live.host_generation_id,
                last_lineage_seq=latest_seq,
                snapshot_origin="reconcile_baseline",
            )
        elif skipped_locked:
            warnings.append(f"Baseline not finalized: {len(skipped_locked)} object(s) were locked.")
        return {
            "success": True,
            "data": {
                "status": "baseline_initialized" if finalized else "baseline_partial_locked",
                "dry_run": False,
                "baseline_source": "initialized",
                "epoch": 1,
                "document_serial_number": live.document_serial_number,
                "host_generation_id": live.host_generation_id,
                "committed_count": batch_res["committed_count"],
                "skipped_locked_ids": batch_res["skipped_locked_ids"],
                "finalize_snapshot": finalized,
                "speckle_handoff": {
                    "ready_for_publish": finalized,
                    "ids": [r.rhino_object_guid for r in updated_recs],
                    "document_serial_number": live.document_serial_number,
                    "expected_host_generation_id": live.host_generation_id,
                    "canonical_id_bindings": {r.rhino_object_guid: r.canonical_id for r in updated_recs},
                },
                "warnings": warnings,
                "coordination_status": build_coordination_status(
                    live,
                    baseline_source="initialized",
                    epoch=1,
                    ready_for_publish=finalized,
                ),
            },
        }

    # Fetch session lineage only when document serial & host generation match prior checkpoint
    since_seq = 0
    if (
        snap_meta.get("documentSerialNumber") == live.document_serial_number
        and snap_meta.get("hostGenerationId") == live.host_generation_id
        and isinstance(snap_meta.get("lastLineageSeq"), int)
    ):
        since_seq = max(0, int(snap_meta["lastLineageSeq"]) - 2)

    frames, latest_seq = await fetch_lineage_frames(
        call_rhino,
        document_serial_number=live.document_serial_number,
        unit_scale=live.unit_scale,
        since_seq=since_seq,
        include_reverted=True,
    )

    p1_report = reconcile_changes(
        before_records,
        live.records,
        frames,
        epoch=next_epoch,
        mint_new_for_unmatched=False,
    )

    owns_provider = False
    eff_provider = provider
    if eff_provider is None and use_provider and p1_report.unresolved:
        eff_provider = create_decision_provider(env=env)
        owns_provider = eff_provider is not None

    try:
        use_images = bool(eff_provider.calibration_profile.include_images_default) if eff_provider is not None else False
        adj = adjudicate_unresolved_clusters(
            p1_report,
            before_records,
            live.records,
            provider=eff_provider,
            render_images=use_images,
            revit_datums=live.revit_datums,
            lineage_frames=frames,
            epoch=next_epoch,
            mint_new_for_unmatched=False,
        )
    finally:
        if owns_provider and eff_provider is not None:
            eff_provider.close()

    warnings.extend(adj.warnings)
    report = adj.report
    before_by_cid = {r.canonical_id: r for r in before_records}
    after_by_uid = {r.rhino_object_guid: r for r in live.records}

    # Validate & apply explicit 1-click confirmations
    raw_confs = arguments.get("confirmations") or []
    prop_by_uid = {p.after_uuid: p for p in adj.confirmations}
    already_claimed_before = (
        claimed_before_ids(report.matched)
        | claimed_before_ids(report.copy_minted)
    )
    new_claimed_before: set[str] = set()
    resolved_confirmations: list[dict[str, Any]] = []
    human_outcomes: list[MatchOutcome] = []
    human_new_mint_uids: list[str] = []
    skipped_confirm_uids: set[str] = set()
    confirmed_uids: set[str] = set()

    if raw_confs:
        seen_uids: set[str] = set()
        for raw_c in raw_confs:
            if not isinstance(raw_c, Mapping):
                raise LiveBridgeError("invalid_input", "Each confirmation must be an object.")
            uid = normalize_uuid_str(str(raw_c.get("after_uuid") or ""))
            if not uid or uid not in prop_by_uid:
                raise LiveBridgeError(
                    "stale_confirmation_target",
                    f"Confirmation target {raw_c.get('after_uuid')!r} is missing or no longer unresolved.",
                    details={"after_uuid": raw_c.get("after_uuid")},
                )
            if uid in seen_uids:
                raise LiveBridgeError("invalid_input", f"Duplicate confirmation for after_uuid {uid}.")
            seen_uids.add(uid)
            prop = prop_by_uid[uid]
            action = str(raw_c.get("action") or "").strip().lower()
            allow_arb = bool(raw_c.get("allow_arbitrary_before", False))

            if action == "skip":
                skipped_confirm_uids.add(uid)
                continue
            if action == "new_element":
                confirmed_uids.add(uid)
                human_new_mint_uids.append(uid)
                resolved_confirmations.append({"after_uuid": uid, "action": "new_element"})
                continue
            if action != "match":
                raise LiveBridgeError("invalid_input", f"Unsupported confirmation action {action!r}.")

            bcid = normalize_uuid_str(str(raw_c.get("before_canonical_id") or ""))
            if not bcid or bcid not in before_by_cid:
                raise LiveBridgeError(
                    "invalid_input",
                    f"Confirmation before_canonical_id {raw_c.get('before_canonical_id')!r} not in before_snapshot.",
                )
            if not allow_arb and prop.candidate_canonical_ids and bcid not in prop.candidate_canonical_ids:
                raise LiveBridgeError(
                    "invalid_input",
                    f"before_canonical_id {bcid} is outside candidate shortlist for {uid}; pass allow_arbitrary_before=true to override.",
                )
            if bcid in already_claimed_before or bcid in new_claimed_before:
                raise LiveBridgeError(
                    "confirmation_collision",
                    f"before_canonical_id {bcid} is already claimed (global 1:1 invariant).",
                    details={"before_canonical_id": bcid, "after_uuid": uid},
                )
            if prop.has_field_note_conflict and not isinstance(raw_c.get("carry_field_note"), bool):
                raise LiveBridgeError(
                    "field_note_choice_required",
                    f"Proposal for {uid} has a field_note conflict; explicit boolean 'carry_field_note' is required.",
                    details={"after_uuid": uid},
                )

            carry_fn = raw_c.get("carry_field_note")
            b_rec = before_by_cid[bcid]
            a_rec = after_by_uid[uid]
            carried_note: str | None = None
            stripped_note = False
            if carry_fn is True and b_rec.field_note:
                carried_note = b_rec.field_note
            elif carry_fn is False and a_rec.field_note:
                stripped_note = True
            elif carry_fn is None and b_rec.field_note and not a_rec.field_note:
                carried_note = b_rec.field_note

            new_claimed_before.add(bcid)
            confirmed_uids.add(uid)
            outcome = MatchOutcome(
                after_uuid=uid,
                before_canonical_id=bcid,
                canonical_id=bcid,
                identity_source="human_confirmed",
                derived_from=b_rec.derived_from,
                carried_field_note=carried_note,
                stripped_field_note=stripped_note,
                reason="human_confirmation_1click",
            )
            human_outcomes.append(outcome)
            report.matched.append(outcome)
            report.counts_by_source["human_confirmed"] = report.counts_by_source.get("human_confirmed", 0) + 1
            mut = _build_mutation_for_outcome(
                a_rec,
                outcome,
                epoch_str=str(next_epoch),
                strip_field_note=stripped_note,
            )
            if mut is not None:
                report.mutations.append(mut)
            resolved_confirmations.append({"after_uuid": uid, "action": "match", "before_canonical_id": bcid})

    # Collect clean_escapes + human new_element creations as explicit new_mint outcomes
    all_new_uids = sorted(set(adj.clean_escapes) | set(human_new_mint_uids))
    for uid in all_new_uids:
        a_rec = after_by_uid.get(uid)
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
                if uid in human_new_mint_uids
                else adj.clean_escape_reasons.get(uid, "decision_clean_escape_new_mint")
            ),
        )
        report.new_minted.append(new_out)
        report.counts_by_source["new_mint"] = report.counts_by_source.get("new_mint", 0) + 1
        mut = _build_mutation_for_outcome(a_rec, new_out, epoch_str=str(next_epoch))
        if mut is not None:
            report.mutations.append(mut)

    # Rebuild remaining pending confirmation proposals & unresolved clusters
    remaining_proposals = [p for p in adj.confirmations if p.after_uuid not in confirmed_uids]
    consumed_all_before = already_claimed_before | new_claimed_before
    remaining_unresolved = [
        uc
        for uc in report.unresolved
        if any(uid not in confirmed_uids for uid in uc.after_uuids)
    ]
    unresolved_before_pool = {
        cid
        for uc in remaining_unresolved
        for cid in uc.before_canonical_ids
        if cid not in consumed_all_before
    }
    report.removed_canonical_ids = sorted(
        cid
        for cid in before_by_cid
        if cid not in consumed_all_before and cid not in unresolved_before_pool
    )

    # Format 3-bucket receipt + Edge Case #3 risk-tiered review items
    review_items = build_review_items(
        remaining_proposals,
        before_by_cid=before_by_cid,
        after_by_uid=after_by_uid,
        live=live,
    )
    review_session_meta: dict[str, Any] | None = None
    coordination_status = build_coordination_status(
        live,
        baseline_source=baseline_source,
        epoch=next_epoch,
        ready_for_publish=False,
    )

    if dry_run and review_items:
        resolved_rev = resolve_review_session_path(
            project_root=project_root,
            snapshot_path=snap_path,
            document_path=live.document_path,
        )
        if resolved_rev is not None:
            rev_path, rev_anchor = resolved_rev
            session_obj = build_review_session(
                live=live,
                items=review_items,
                report=report,
                before_by_cid=before_by_cid,
                after_by_uid=after_by_uid,
                already_claimed_before=(already_claimed_before | new_claimed_before),
                clean_escape_uids=adj.clean_escapes,
                clean_escape_reasons=adj.clean_escape_reasons,
                baseline_source=baseline_source,
                snapshot_path=snap_path,
                next_epoch=next_epoch,
                latest_lineage_seq=latest_seq,
                coordination_status=coordination_status,
                provider_id=(eff_provider.provider_id if eff_provider is not None else "unconfigured"),
                calibrated=(eff_provider.calibrated if eff_provider is not None else False),
                speckle_args=arguments,
            )
            diff_warnings = render_review_diff_pngs(
                anchor_root=rev_anchor,
                session_id=session_obj["session_id"],
                items=review_items,
                before_by_cid=before_by_cid,
                after_by_uid=after_by_uid,
                revit_datums=live.revit_datums,
            )
            warnings.extend(diff_warnings)
            save_review_session(rev_path, session_obj, rev_anchor)
            review_session_meta = {
                "session_id": session_obj["session_id"],
                "review_path": str(rev_path),
                "counts_by_risk_tier": counts_by_risk_tier(review_items, pending_only=True),
                "next_pending_item_id": review_items[0]["item_id"],
            }
        else:
            warnings.append(
                "No persistent review session file (.rook/reconcile_review.json) could be saved because no project_root or saved Rhino document path is available."
            )

    review_by_uid = {i["after_uuid"]: i for i in review_items}
    needs_confirmation_receipt: list[dict[str, Any]] = []
    for p in remaining_proposals:
        a_rec = after_by_uid.get(p.after_uuid)
        ri = review_by_uid.get(p.after_uuid) or {}
        cand_infos = []
        for c_idx, cid in enumerate(p.candidate_canonical_ids):
            b = before_by_cid.get(cid)
            cand_infos.append(
                {
                    "label": f"C{c_idx + 1}",
                    "canonical_id": cid,
                    "role": b.role if b else "",
                    "subsystem": b.subsystem if b else "",
                    "has_field_note": bool(b and b.field_note),
                    "field_note_preview": b.field_note[:120] if (b and b.field_note) else None,
                }
            )
        needs_confirmation_receipt.append(
            {
                "item_id": ri.get("item_id"),
                "proposal_id": p.after_uuid,
                "after_uuid": p.after_uuid,
                "risk_tier": ri.get("risk_tier"),
                "summary_line": ri.get("summary_line"),
                "why_needs_review": ri.get("why_needs_review"),
                "diff_image_path": ri.get("diff_image_path"),
                "after_summary": {
                    "role": a_rec.role if a_rec else "",
                    "subsystem": a_rec.subsystem if a_rec else "",
                    "layer_path": a_rec.layer_path if a_rec else "",
                    "geometry_type": a_rec.geometry_type if a_rec else "",
                    "dims_m": [round(x, 4) for x in a_rec.shape.extents] if (a_rec and a_rec.shape and a_rec.shape.is_valid) else None,
                },
                "candidates": cand_infos,
                "selected_option": p.selected_option,
                "proposed_canonical_id": p.proposed_canonical_id,
                "probability": round(float(p.probability), 4),
                "runner_up_margin": round(float(p.runner_up_margin), 4) if p.runner_up_margin is not None else None,
                "has_field_note_conflict": p.has_field_note_conflict,
                "is_topology_change": p.is_topology_change,
                "calibrated": p.calibrated,
                "provider_id": p.provider_id,
                "reason": p.reason,
                "skipped_by_user": p.after_uuid in skipped_confirm_uids,
            }
        )

    copy_dedup_alerts = [
        {
            "after_uuid": cm.after_uuid,
            "new_canonical_id": cm.canonical_id,
            "derived_from": list(cm.derived_from),
            "stripped_cloned_field_note": cm.stripped_field_note,
            "stripped_cloned_provenance": cm.stripped_provenance,
            "reason": cm.reason,
        }
        for cm in report.copy_minted
    ]

    # FL-016: Actionable compact details for matched non-exact_uuid pairs & moved exact_uuid objects
    _MAX_RECEIPT_DETAILS = 50
    matched_details_all: list[dict[str, Any]] = []
    moved_exact_all: list[dict[str, Any]] = []
    moved_unverified_all: list[dict[str, Any]] = []
    for o in report.matched:
        a_rec = after_by_uid.get(o.after_uuid)
        b_rec = before_by_cid.get(o.before_canonical_id) if o.before_canonical_id else None
        centroid_delta_m: float | None = None
        max_bbox_delta_mm: float | None = None
        if b_rec and a_rec and b_rec.shape and a_rec.shape and b_rec.shape.is_valid and a_rec.shape.is_valid:
            cb, ca = b_rec.shape.centroid, a_rec.shape.centroid
            centroid_delta_m = (
                (ca[0] - cb[0]) ** 2 + (ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2
            ) ** 0.5
            d_min = max(abs(a_rec.shape.bbox_min[i] - b_rec.shape.bbox_min[i]) for i in range(3))
            d_max = max(abs(a_rec.shape.bbox_max[i] - b_rec.shape.bbox_max[i]) for i in range(3))
            max_bbox_delta_mm = max(d_min, d_max) * 1000.0
        if o.identity_source == "exact_uuid":
            change = _bbox_change(b_rec, a_rec) if (b_rec and a_rec) else "none"
            if change == "unverified":
                moved_unverified_all.append(
                    {
                        "guid": o.after_uuid,
                        "canonical_id": o.canonical_id,
                        "layer_path": a_rec.layer_path if a_rec else "",
                        "baseline_bbox_method": (b_rec.bbox_method or None) if b_rec else None,
                        "bbox_method": (a_rec.bbox_method or None) if a_rec else None,
                        "max_bbox_delta_mm": round(max_bbox_delta_mm or 0.0, 2),
                    }
                )
            elif change == "moved":
                moved_exact_all.append(
                    {
                        "guid": o.after_uuid,
                        "canonical_id": o.canonical_id,
                        "layer_path": a_rec.layer_path if a_rec else "",
                        "role": a_rec.role if a_rec else "",
                        "centroid_delta_mm": round((centroid_delta_m or 0.0) * 1000.0, 2),
                        "max_bbox_delta_mm": round(max_bbox_delta_mm or 0.0, 2),
                    }
                )
        else:
            b_fn = b_rec.field_note if (b_rec and b_rec.field_note) else None
            a_fn = a_rec.field_note if (a_rec and a_rec.field_note) else None
            matched_details_all.append(
                {
                    "after_uuid": o.after_uuid,
                    "before_canonical_id": o.before_canonical_id,
                    "canonical_id": o.canonical_id,
                    "identity_source": o.identity_source,
                    "layer_path": a_rec.layer_path if a_rec else "",
                    "role": a_rec.role if a_rec else "",
                    "subsystem": a_rec.subsystem if a_rec else "",
                    "before_field_note_preview": b_fn[:120] if b_fn else None,
                    "after_field_note_preview": a_fn[:120] if a_fn else None,
                    "carried_field_note": o.carried_field_note,
                    "centroid_delta_m": round(centroid_delta_m, 4) if centroid_delta_m is not None else None,
                }
            )
    moved_exact_all.sort(key=lambda x: (-x["max_bbox_delta_mm"], x["guid"]))
    matched_details = matched_details_all[:_MAX_RECEIPT_DETAILS]
    moved_exact_uuid = moved_exact_all[:_MAX_RECEIPT_DETAILS]
    moved_unverified_all.sort(key=lambda x: (-x["max_bbox_delta_mm"], x["guid"]))
    if moved_unverified_all:
        if baseline_source == "speckle_parquet":
            advice = (
                "The Speckle bundle does not say how it measured them, and it is used before the saved snapshot, "
                "so committing this reconcile does not change that. To compare with a snapshot saved by a commit, "
                "leave out speckle_bundle_dir and version_id."
            )
        else:
            advice = "Committing this reconcile saves a new baseline that later runs can compare with."
        warnings.append(
            f"{len(moved_unverified_all)} object(s) have a different bounding box, but the baseline may have "
            "measured them in another way, so this does not show that they moved (moved_unverified lists them). "
            + advice
        )

    committed_count = 0
    committed_ids: list[str] = []
    skipped_locked: set[str] = set()
    finalized_snapshot = False

    if not dry_run:
        if remaining_proposals and not apply_auto_only:
            raise LiveBridgeError(
                "unresolved_confirmations_required",
                f"{len(remaining_proposals)} item(s) still require confirmation before committing changes; confirm or skip them, or enable auto-only apply.",
                details={"remaining_proposal_ids": [p["proposal_id"] for p in needs_confirmation_receipt]},
            )
        existing_us = {r.rhino_object_guid: r.user_strings for r in live.records}
        batch_res = await apply_tag_mutations_async(
            call_rhino,
            document_serial_number=live.document_serial_number,
            mutations=report.mutations,
            locked_object_ids=live.locked_object_ids,
            existing_user_strings_by_id=existing_us,
            host_generation_id=live.host_generation_id,
            undo_description="Rook Pre-Publish Reconcile Batch",
        )
        committed_count = int(batch_res["committed_count"])
        committed_ids = list(batch_res["committed_object_ids"])
        skipped_locked = set(batch_res["skipped_locked_ids"])

        # Astra Round 2 note: exclude locked-skipped mutations from checkpoint projection & keep finalize_snapshot=False
        updated_records = _apply_committed_mutations_to_records(
            live.records,
            report.mutations,
            excluded_object_ids=skipped_locked,
        )
        finalized_snapshot = len(remaining_proposals) == 0 and len(skipped_locked) == 0
        if finalized_snapshot and snap_path is not None:
            save_local_snapshot(
                snap_path,
                updated_records,
                epoch=next_epoch,
                document_serial=live.document_serial_number,
                host_generation_id=live.host_generation_id,
                last_lineage_seq=latest_seq,
                snapshot_origin="reconcile_baseline",
            )
        elif skipped_locked:
            warnings.append(
                f"Local snapshot checkpoint not finalized because {len(skipped_locked)} target object(s) were locked."
            )
        elif remaining_proposals:
            warnings.append(
                f"Local snapshot checkpoint not finalized because {len(remaining_proposals)} confirmation(s) remain pending."
            )
    else:
        # Preview canonical bindings without mutating live doc
        updated_records = _apply_committed_mutations_to_records(live.records, report.mutations)

    # Canonical bindings map for speckle_handoff (excludes locked skips / unresolved items if any)
    canonical_bindings = {r.rhino_object_guid: r.canonical_id for r in updated_records}
    ready_for_publish = len(remaining_proposals) == 0 and len(skipped_locked) == 0
    coordination_status["speckle"]["ready_for_publish"] = ready_for_publish

    if ready_for_publish and dry_run:
        receipt_message = (
            f"Preview complete: {len(report.matched)} matched, {len(report.new_minted)} new, "
            f"{len(report.removed_canonical_ids)} removed. Ready to apply."
        )
        receipt_next_action = "Run reconciliation again with dry run turned off to save tracking IDs and update the baseline."
    elif ready_for_publish:
        receipt_message = f"Reconciliation applied to {committed_count} object(s) and saved to epoch {next_epoch}."
        receipt_next_action = "Proceed with publishing or Grasshopper handoff."
    else:
        receipt_message = f"{len(remaining_proposals)} item(s) need confirmation before finalizing the baseline."
        receipt_next_action = "Review the items needing confirmation and submit your choices."

    return {
        "success": True,
        "data": {
            "status": "reconciled" if ready_for_publish else "needs_confirmation",
            "message": receipt_message,
            "nextAction": receipt_next_action,
            "dry_run": dry_run,
            "baseline_source": baseline_source,
            "epoch": next_epoch,
            "document_serial_number": live.document_serial_number,
            "host_generation_id": live.host_generation_id,
            "summary": {
                "unchanged_zero_write_count": len(report.unchanged_ids),
                "auto_reconciled_count": len(report.matched) + len(report.copy_minted),
                "needs_confirmation_count": len(needs_confirmation_receipt),
                "added_count": len(report.new_minted),
                "removed_count": len(report.removed_canonical_ids),
                "mutation_item_count": len(report.mutations),
                "committed_count": committed_count,
                "skipped_locked_count": len(skipped_locked),
                "finalize_snapshot": finalized_snapshot,
                "ready_for_publish": ready_for_publish,
                "provider_id": (eff_provider.provider_id if eff_provider is not None else "unconfigured"),
                "calibrated": (eff_provider.calibrated if eff_provider is not None else False),
                "degraded_calls": adj.degraded_calls,
                "api_latency_ms": round(adj.total_latency_ms, 2),
                "input_tokens": adj.total_input_tokens,
                "output_tokens": adj.total_output_tokens,
            },
            "auto_reconciled": {
                "counts_by_source": dict(report.counts_by_source),
                "copy_dedup_alerts": copy_dedup_alerts,
                "resolved_confirmations": resolved_confirmations,
                "matched_details": matched_details,
                "matched_details_total": len(matched_details_all),
                "moved_exact_uuid": moved_exact_uuid,
                "moved_exact_uuid_total": len(moved_exact_all),
                "moved_unverified": moved_unverified_all[:_MAX_RECEIPT_DETAILS],
                "moved_unverified_total": len(moved_unverified_all),
            },
            "needs_confirmation": needs_confirmation_receipt,
            "added_removed": {
                "new_elements": [
                    {"after_uuid": o.after_uuid, "canonical_id": o.canonical_id, "reason": o.reason}
                    for o in report.new_minted
                ],
                "removed_canonical_ids": list(report.removed_canonical_ids),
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
            "coordination_status": coordination_status,
            "review_session": review_session_meta,
            "warnings": warnings,
        },
    }
