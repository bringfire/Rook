"""Opt-in live Ring 2 Calibration Eval runner for Rook 2.0 Milestone 2 (`Pillar 2`).

Loads keys silently from process environment or `%TEMP%\\rook-phase0.env`, renders
960x480 3-view Pillow orthographic diff PNGs on the fly, fits thresholds strictly on
`split == 'dev'`, and enforces Spec s7.2 Go/No-Go gates strictly on `split == 'holdout'`.
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import statistics
import sys
import tempfile
import time
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
MCP_SRC = REPO_ROOT / "mcp_server" / "src"
if str(MCP_SRC) not in sys.path:
    sys.path.insert(0, str(MCP_SRC))

from rook.decisions import (  # noqa: E402
    ChoiceQuestion,
    CorrespondenceEvalObservation,
    DecisionConfig,
    DecisionProvider,
    DecisionQuestion,
    DecisionState,
    GeminiDecisionProvider,
    NoulQuestion,
    ProviderCalibrationProfile,
    ScoreQuestion,
    StructuredFallbackProvider,
    TypeSafeJevProvider,
    build_correspondence_features,
    evaluate_ring2_gates,
    render_three_view_diff_png,
    select_dev_thresholds,
)
from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics  # noqa: E402

DEFAULT_FIXTURE = REPO_ROOT / "mcp_server" / "tests" / "fixtures" / "ring2_nordic_eval_v1.json"


def _load_keys_silently() -> dict[str, str]:
    merged: dict[str, str] = {}
    env_file = pathlib.Path(os.environ.get("TEMP", tempfile.gettempdir())) / "rook-phase0.env"
    if env_file.is_file():
        for line in env_file.read_text(encoding="utf-8").splitlines():
            s = line.strip()
            if not s or s.startswith("#") or "=" not in s:
                continue
            k, v = s.split("=", 1)
            merged[k.strip()] = v.strip().strip('"').strip("'")
    for k, v in os.environ.items():
        if v:
            merged[k] = v
    return merged


def _shape_from_dict(el: dict[str, Any]) -> ShapeMetrics:
    return ShapeMetrics(
        bbox_min=tuple(float(x) for x in el["bbox_min"]),
        bbox_max=tuple(float(x) for x in el["bbox_max"]),
        area=float(el.get("area_m2") or 0.0),
        volume=float(el.get("volume_m3") or 0.0),
    )


def _snap_from_dict(el: dict[str, Any], *, field_note: str | None = None) -> CanonicalSnapshotRecord:
    return CanonicalSnapshotRecord(
        canonical_id=el["id"],
        rhino_object_guid=el["id"],
        geometry_type=el.get("geometry_type", "Brep"),
        layer_path=f"{el.get('subsystem', '')}::{el.get('role', '')}",
        shape=_shape_from_dict(el),
        subsystem=el.get("subsystem", ""),
        role=el.get("role", ""),
        material_intent=el.get("material_intent", ""),
        field_note=field_note,
    )


def prepare_case_payload(case: dict[str, Any]) -> tuple[DecisionState, tuple[DecisionQuestion, ...]]:
    """Build production-blind `DecisionState` + questions (zero ground-truth label leakage)."""
    fam = case["family"]
    if fam in ("routine_correspondence", "adversarial_trap"):
        target = case["target"]
        cand_shapes = [(c["label"], _shape_from_dict(c["element"])) for c in case["candidates"]]
        ctx_shapes = [_shape_from_dict(x) for x in case.get("context", [])]
        target_desc = target.get("role") or target.get("geometry_type") or "Element"
        cand_range = f"C1..C{len(cand_shapes)}" if len(cand_shapes) > 1 else "C1"
        img = render_three_view_diff_png(
            title=f"Target T1 ({target_desc}) vs {cand_range}",
            target_shape=_shape_from_dict(target),
            candidate_shapes=cand_shapes,
            context_shapes=ctx_shapes,
            revit_datums=case.get("revit_datums"),
            target_label="T1",
        )
        t_snap = _snap_from_dict(target)
        cand_entries = [
            (c["label"], _snap_from_dict(c["element"], field_note=c.get("field_note")), None)
            for c in case["candidates"]
        ]
        state_obj, q = build_correspondence_features(
            t_snap,
            cand_entries,
            revit_datums=case.get("revit_datums"),
            cluster_kind="symmetric_cluster" if len(cand_entries) > 1 else "ambiguous_shift",
            cluster_reason="bipartite_gate_refused",
            is_topology_change=bool(case.get("is_topology_change", False)),
        )
        return DecisionState(state=state_obj, images=(img,) if img else (), state_id=case["case_id"]), (q,)

    if fam == "intake_classification":
        el = case["element"]
        real_el = case["real_element_with_bbox"]
        ctx_shapes = [_shape_from_dict(x) for x in case.get("context", [])]
        img = render_three_view_diff_png(
            title="Unclassified Intake Geometry T1",
            target_shape=_shape_from_dict(real_el),
            candidate_shapes=[],
            context_shapes=ctx_shapes,
            revit_datums={"Terrace": 58.90},
            target_label="T1",
        )
        state_obj = {
            "element": el,
            "assembly_bounds_m": case["assembly_bounds"],
        }
        q_sub = ChoiceQuestion(
            id="subsystem",
            instructions="Assign the architectural subsystem owning element T1 using real coordinates and assembly_bounds_m.",
            options=tuple(case["subsystem_options"]),
            criteria=case["subsystem_criteria"],
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        )
        q_role = ChoiceQuestion(
            id="role",
            instructions="Classify element T1 into its exact BIM role based on dimensions, elevation, and convention criteria.",
            options=tuple(case["role_options"]),
            criteria=case["role_criteria"],
            escape_options=("UNCLASSIFIED",),
            require_escape=True,
        )
        return DecisionState(state=state_obj, images=(img,) if img else (), state_id=case["case_id"]), (q_sub, q_role)

    # qa_score_noul
    target = case["target"]
    ref = case["reference"]
    img = render_three_view_diff_png(
        title="QA Check (Ref C1 vs Target T1)",
        target_shape=_shape_from_dict(target),
        candidate_shapes=[("C1", _shape_from_dict(ref))],
        context_shapes=[_shape_from_dict(x) for x in case.get("context", [])],
        revit_datums=case.get("revit_datums"),
        target_label="T1",
    )
    state_obj = {
        "reference": {"centroid_m": ref["centroid"], "dims_m": ref["dims"], "bbox_min_m": ref["bbox_min"], "bbox_max_m": ref["bbox_max"]},
        "target": {"centroid_m": target["centroid"], "dims_m": target["dims"], "bbox_min_m": target["bbox_min"], "bbox_max_m": target["bbox_max"]},
    }
    q_noul = NoulQuestion(
        id="aligned",
        instructions="Is target T1 closely co-located and dimensionally aligned with reference element C1 (within normal trim tolerance)?",
    )
    q_score = ScoreQuestion(
        id="quality",
        instructions="Score geometric continuity & fit against reference C1 from CriticalDefect to Approved.",
        levels=tuple(case["score_levels"]),
    )
    return DecisionState(state=state_obj, images=(img,) if img else (), state_id=case["case_id"]), (q_noul, q_score)


_prepare_case_payload = prepare_case_payload


def _pct(vals: list[float], q: float) -> float:
    if not vals:
        return 0.0
    s = sorted(vals)
    idx = min(len(s) - 1, max(0, int(round((len(s) - 1) * q))))
    return round(s[idx], 1)


def _evaluate_provider(
    label: str,
    provider: DecisionProvider,
    cases: list[dict[str, Any]],
    prepared: list[tuple[DecisionState, tuple[DecisionQuestion, ...]]],
    *,
    max_concurrency: int,
) -> dict[str, Any]:
    # 1. Sequential latency probe on first 5 cases (matches Phase 0 comparability)
    seq_latencies: list[float] = []
    for st, qs in prepared[:5]:
        r = provider.evaluate(st, qs)
        seq_latencies.append(r.api_latency_ms)

    # 2. Bounded parallel eval across all 80 cases
    t0 = time.perf_counter()
    results = provider.evaluate_many(prepared, max_concurrency=max_concurrency)
    wall_ms = round((time.perf_counter() - t0) * 1000.0, 1)

    corr_obs: list[CorrespondenceEvalObservation] = []
    cls_role_ok = 0
    cls_sub_ok = 0
    cls_total = 0
    qa_noul_ok = 0
    qa_aligned_scores: list[float] = []
    qa_defect_scores: list[float] = []
    qa_total = 0

    call_latencies: list[float] = []
    total_in = 0
    total_out = 0
    errors = 0

    for case, b_res in zip(cases, results):
        call_latencies.append(b_res.api_latency_ms)
        total_in += b_res.input_tokens
        total_out += b_res.output_tokens
        if any(a.error for a in b_res.answers.values()):
            errors += 1

        fam = case["family"]
        if fam in ("routine_correspondence", "adversarial_trap"):
            ans = b_res.answers["correspondence"]
            corr_obs.append(
                CorrespondenceEvalObservation(
                    case_id=case["case_id"],
                    split=case["split"],
                    is_positive_routine=bool(case["is_positive_routine"]),
                    expected_option=case["expected_option"],
                    escape_options=tuple(case["escape_options"]),
                    answer=ans,
                    has_field_note_conflict=bool(case.get("has_field_note_conflict", False)),
                    is_topology_change=bool(case.get("is_topology_change", False)),
                    shortlist_hit=bool(case.get("shortlist_hit", True)),
                )
            )
        elif fam == "intake_classification":
            cls_total += 1
            r_ans = b_res.answers["role"]
            s_ans = b_res.answers["subsystem"]
            if r_ans.selected == case["expected_role"]:
                cls_role_ok += 1
            if s_ans.selected == case["expected_subsystem"]:
                cls_sub_ok += 1
        elif fam == "qa_score_noul":
            qa_total += 1
            n_ans = b_res.answers["aligned"]
            sc_ans = b_res.answers["quality"]
            if n_ans.selected is case["expected_aligned"]:
                qa_noul_ok += 1
            if sc_ans.normalized_score is not None:
                if case["expected_aligned"]:
                    qa_aligned_scores.append(sc_ans.normalized_score)
                else:
                    qa_defect_scores.append(sc_ans.normalized_score)

    base_prof = provider.calibration_profile
    dev_report_before = evaluate_ring2_gates(corr_obs, base_prof, split="dev")
    holdout_report_before = evaluate_ring2_gates(corr_obs, base_prof, split="holdout")

    tuned_prof = select_dev_thresholds(corr_obs, base_prof)
    dev_report_tuned = evaluate_ring2_gates(corr_obs, tuned_prof, split="dev")
    holdout_report_tuned = evaluate_ring2_gates(corr_obs, tuned_prof, split="holdout")

    # 2-fold stratified OOF sanity check (`dev` <-> `holdout` swapped)
    swapped_obs = [
        CorrespondenceEvalObservation(
            case_id=o.case_id,
            split=("dev" if o.split == "holdout" else "holdout"),
            is_positive_routine=o.is_positive_routine,
            expected_option=o.expected_option,
            escape_options=o.escape_options,
            answer=o.answer,
            has_field_note_conflict=o.has_field_note_conflict,
            is_topology_change=o.is_topology_change,
            shortlist_hit=o.shortlist_hit,
        )
        for o in corr_obs
    ]
    oof_prof = select_dev_thresholds(swapped_obs, base_prof)
    oof_eval = evaluate_ring2_gates(swapped_obs, oof_prof, split="holdout")

    def _rep_dict(rep: Any) -> dict[str, Any]:
        return {
            "tau_auto": rep.tau_auto,
            "tau_review": rep.tau_review,
            "delta_auto": rep.delta_auto,
            "cases": rep.total_correspondence_cases,
            "routine_auto_accept": rep.routine_auto_accept_rate,
            "false_merge_count": rep.false_merge_count,
            "false_merge_rate": rep.false_merge_rate,
            "trap_refusal_rate": rep.trap_refusal_rate,
            "shortlist_recall": rep.shortlist_recall,
            "ece": rep.ece,
            "passed_all_gates": rep.passed_all_gates,
        }

    return {
        "label": label,
        "provider_id": provider.provider_id,
        "model_id": provider.model_id,
        "calibrated": provider.calibrated,
        "include_images": provider.calibration_profile.include_images_default,
        "wall_time_ms": wall_ms,
        "seq_p50_ms": round(statistics.median(seq_latencies), 1) if seq_latencies else 0.0,
        "batch_call_p50_ms": _pct(call_latencies, 0.50),
        "batch_call_p95_ms": _pct(call_latencies, 0.95),
        "total_input_tokens": total_in,
        "total_output_tokens": total_out,
        "error_calls": errors,
        "dev_baseline": _rep_dict(dev_report_before),
        "holdout_baseline": _rep_dict(holdout_report_before),
        "dev_tuned": _rep_dict(dev_report_tuned),
        "holdout_tuned": _rep_dict(holdout_report_tuned),
        "two_fold_oof": _rep_dict(oof_eval),
        "classification": {
            "total": cls_total,
            "role_correct": cls_role_ok,
            "subsystem_correct": cls_sub_ok,
        },
        "qa_score_noul": {
            "total": qa_total,
            "noul_correct": qa_noul_ok,
            "mean_aligned_norm_score": round(statistics.mean(qa_aligned_scores), 3) if qa_aligned_scores else None,
            "mean_defect_norm_score": round(statistics.mean(qa_defect_scores), 3) if qa_defect_scores else None,
        },
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Rook 2.0 Ring 2 DecisionProvider Calibration Eval")
    parser.add_argument("--fixture", type=pathlib.Path, default=DEFAULT_FIXTURE)
    parser.add_argument("--providers", default="gemini_decision,typesafe_jev,structured_fallback")
    parser.add_argument("--jev-ab", action="store_true", help="Also run multimodal TypeSafe Jev A/B")
    parser.add_argument("--max-concurrency", type=int, default=4)
    parser.add_argument(
        "--report-out",
        type=pathlib.Path,
        default=pathlib.Path(tempfile.gettempdir()) / "rook_ring2_eval" / "ring2_calibration_report.md",
    )
    args = parser.parse_args()

    keys = _load_keys_silently()
    cfg = DecisionConfig.from_env(keys)
    data = json.loads(args.fixture.read_text(encoding="utf-8"))
    cases = data["cases"]

    t_render0 = time.perf_counter()
    prepared = [_prepare_case_payload(c) for c in cases]
    render_ms = round((time.perf_counter() - t_render0) * 1000.0, 1)
    print(f"Prepared {len(cases)} Ring 2 cases + Pillow diff PNGs in {render_ms} ms")

    requested = [p.strip() for p in args.providers.split(",") if p.strip()]
    runs: list[tuple[str, DecisionProvider]] = []
    if "gemini_decision" in requested and cfg.gemini_api_key:
        runs.append(
            (
                "gemini_decision",
                GeminiDecisionProvider(
                    api_key=cfg.gemini_api_key,
                    base_url=cfg.gemini_base_url,
                    max_concurrency=args.max_concurrency,
                ),
            )
        )
    if "typesafe_jev" in requested and cfg.typesafe_api_key:
        runs.append(
            (
                "typesafe_jev_text",
                TypeSafeJevProvider(
                    api_key=cfg.typesafe_api_key,
                    base_url=cfg.typesafe_base_url,
                    include_images=False,
                    max_concurrency=args.max_concurrency,
                ),
            )
        )
        if args.jev_ab:
            runs.append(
                (
                    "typesafe_jev_img",
                    TypeSafeJevProvider(
                        api_key=cfg.typesafe_api_key,
                        base_url=cfg.typesafe_base_url,
                        include_images=True,
                        max_concurrency=args.max_concurrency,
                    ),
                )
            )
    if "structured_fallback" in requested and cfg.fallback_model:
        fb_key = cfg.fallback_api_key or cfg.gemini_api_key
        if fb_key:
            runs.append(
                (
                    "structured_fallback",
                    StructuredFallbackProvider(model=cfg.fallback_model, api_key=fb_key),
                )
            )

    if not runs:
        print("No configured providers found in env or rook-phase0.env; aborting cleanly.")
        return 1

    summaries: list[dict[str, Any]] = []
    try:
        for label, prov in runs:
            print(f"Running Ring 2 eval for {label} (calibrated={prov.calibrated})...")
            s = _evaluate_provider(label, prov, cases, prepared, max_concurrency=args.max_concurrency)
            summaries.append(s)
            print(
                f"  Holdout Baseline: FM={s['holdout_baseline']['false_merge_rate']:.3%} "
                f"Auto={s['holdout_baseline']['routine_auto_accept']:.1%} "
                f"ECE={s['holdout_baseline']['ece']:.3f} Gates={s['holdout_baseline']['passed_all_gates']} | "
                f"Cls={s['classification']['role_correct']}/{s['classification']['total']}role "
                f"QA_Noul={s['qa_score_noul']['noul_correct']}/{s['qa_score_noul']['total']} "
                f"P50={s['batch_call_p50_ms']}ms Wall={s['wall_time_ms']}ms"
            )
    finally:
        for _lbl, prov in runs:
            prov.close()

    args.report_out.parent.mkdir(parents=True, exist_ok=True)
    json_out = args.report_out.with_suffix(".json")
    json_out.write_text(json.dumps({"render_ms": render_ms, "summaries": summaries}, indent=2), encoding="utf-8")

    lines = [
        "# Rook 2.0 — Ring 2 Out-of-Sample Calibration Eval Report",
        "",
        f"**Dataset:** `{args.fixture.name}` (`{len(cases)}` cases; `render_ms={render_ms}` ms)",
        "",
        "| Run | Calibrated | Holdout FM Rate | Holdout Auto-Accept | Tuned `(tau, delta)` (from `dev`) | Tuned Holdout FM / Auto | ECE | Cls Role / Subsys | Noul QA / Score Align vs Defect | P50 / P95 (ms) | Wall (80 calls) | Out Tokens |",
        "|---|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for s in summaries:
        hb = s["holdout_baseline"]
        ht = s["holdout_tuned"]
        cl = s["classification"]
        qa = s["qa_score_noul"]
        lines.append(
            f"| `{s['label']}` | `{s['calibrated']}` | {hb['false_merge_rate']:.2%} | {hb['routine_auto_accept']:.1%} | "
            f"`({ht['tau_auto']}, {ht['delta_auto']})` | {ht['false_merge_rate']:.2%} / {ht['routine_auto_accept']:.1%} ({ht['passed_all_gates']}) | "
            f"{ht['ece']:.3f} | {cl['role_correct']}/{cl['total']} / {cl['subsystem_correct']}/{cl['total']} | "
            f"{qa['noul_correct']}/{qa['total']} (`{qa['mean_aligned_norm_score']}` vs `{qa['mean_defect_norm_score']}`) | "
            f"{s['batch_call_p50_ms']} / {s['batch_call_p95_ms']} | {s['wall_time_ms']} ms | {s['total_output_tokens']} |"
        )
    args.report_out.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"Wrote Markdown report: {args.report_out}")
    print(f"Wrote JSON report:     {json_out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
