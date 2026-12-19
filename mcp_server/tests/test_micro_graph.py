"""Headless unit tests for Wave 3 Composable Micro-Decision Architecture."""

from __future__ import annotations

import asyncio
import math
from pathlib import Path
from typing import Any

import pytest

from rook.decisions import (
    ChoiceQuestion,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionState,
    MicroDecisionGraphRunner,
    MicroDecisionStage,
    NoulQuestion,
    compute_shannon_entropy,
    evaluate_noul_gate,
    extract_noul_p_yes,
    get_calibration_profile,
    render_plan_zone_highlight_png,
)
from rook.reconcile import (
    LiveBridgeError,
    ShapeMetrics,
    load_project_conventions,
    run_classify_and_tag,
)
from rook.reconcile.conventions import _minimal_yaml_fallback, _normalize_role_defaults


class _StubProvider:
    """Minimal mock implementing `DecisionProvider` for DAG & intake tests."""

    def __init__(
        self,
        *,
        provider_id: str = "gemini_decision",
        model_id: str = "gemini-decision-2",
        calibrated: bool = True,
        batch_fn: Any = None,
    ) -> None:
        self.provider_id = provider_id
        self.model_id = model_id
        self.calibrated = calibrated
        self._profile = get_calibration_profile(provider_id)
        if not calibrated:
            self._profile = get_calibration_profile("structured_fallback")
        self._batch_fn = batch_fn
        self.calls: list[list[tuple[DecisionState, Any]]] = []

    @property
    def calibration_profile(self):
        return self._profile

    def evaluate_many(self, items, *, max_concurrency: int = 4):
        items_list = list(items)
        self.calls.append(items_list)
        if self._batch_fn is not None:
            return self._batch_fn(items_list, len(self.calls) - 1)
        raise RuntimeError("No batch_fn configured")

    def close(self) -> None:
        pass


def test_compute_shannon_entropy_cases() -> None:
    assert compute_shannon_entropy(None) is None
    assert compute_shannon_entropy({}) is None
    assert compute_shannon_entropy({"a": 0.0, "b": 0.0}) is None
    assert compute_shannon_entropy({"a": float("nan"), "b": -1.0}) is None
    assert compute_shannon_entropy({"a": 1.0, "b": 0.0}) == pytest.approx(0.0, abs=1e-6)
    assert compute_shannon_entropy({"a": 0.5, "b": 0.5}) == pytest.approx(1.0, abs=1e-6)
    assert compute_shannon_entropy({"a": 0.25, "b": 0.25, "c": 0.25, "d": 0.25}) == pytest.approx(2.0, abs=1e-6)
    # Normalization check when unnormalized weights exist
    assert compute_shannon_entropy({"a": 2.0, "b": 2.0}) == pytest.approx(1.0, abs=1e-6)


def test_extract_noul_p_yes_and_evaluate_noul_gate_fail_closed_precedence() -> None:
    gem_prof = get_calibration_profile("gemini_decision")  # tau_auto=0.88, tau_review=0.55
    jev_prof = get_calibration_profile("typesafe_jev")     # tau_auto=0.95, tau_review=0.50
    fb_prof = get_calibration_profile("structured_fallback")

    # 1. Invalid / error / NaN / bool distribution checks fail closed
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", None, 0.9, error="boom")) is None
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", True, 0.9, distribution={"true": float("nan")})) is None
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", True, 0.9, distribution={"true": True})) is None  # type: ignore[dict-item]
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", "true", 0.9)) is None
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", False, 0.85)) == pytest.approx(0.15)
    assert extract_noul_p_yes(DecisionAnswer("q", "noul", True, 0.91)) == pytest.approx(0.91)

    nan_ans = DecisionAnswer("q", "noul", True, 0.0, distribution={"true": float("nan")}, calibrated=True)
    assert evaluate_noul_gate(nan_ans, gem_prof) == "borderline"

    # 2. Uncalibrated provider or uncalibrated answer MUST stay borderline
    uncal_no = DecisionAnswer("q", "noul", False, 0.99, distribution={"true": 0.01, "false": 0.99}, calibrated=False)
    assert evaluate_noul_gate(uncal_no, gem_prof) == "borderline"
    cal_yes = DecisionAnswer("q", "noul", True, 0.99, distribution={"true": 0.99, "false": 0.01}, calibrated=True)
    assert evaluate_noul_gate(cal_yes, fb_prof) == "borderline"

    # 3. Calibrated confident_yes, borderline, confident_no (eff_tau_no = max(tau_review, 0.75))
    assert evaluate_noul_gate(cal_yes, gem_prof) == "confident_yes"
    mid_coin = DecisionAnswer("q", "noul", False, 0.56, distribution={"true": 0.44, "false": 0.56}, calibrated=True)
    assert evaluate_noul_gate(mid_coin, gem_prof) == "borderline"
    assert evaluate_noul_gate(mid_coin, jev_prof) == "borderline"

    exact_tie = DecisionAnswer("q", "noul", True, 0.50, distribution={"true": 0.50, "false": 0.50}, calibrated=True)
    assert evaluate_noul_gate(exact_tie, jev_prof) == "borderline"

    clear_no = DecisionAnswer("q", "noul", False, 0.82, distribution={"true": 0.18, "false": 0.82}, calibrated=True)
    assert evaluate_noul_gate(clear_no, gem_prof) == "confident_no"
    assert evaluate_noul_gate(clear_no, jev_prof) == "confident_no"


def test_micro_decision_graph_runner_batching_short_circuit_and_fail_closed() -> None:
    prof = get_calibration_profile("gemini_decision")

    def batch_fn(items, stage_call_idx):
        results = []
        for st, qs in items:
            q_ids = [q.id for q in qs]
            if q_ids == ["keep_q"]:
                is_keep = st.state["id"] != "item_drop"
                p_yes = 0.95 if is_keep else 0.10
                results.append(
                    DecisionBatchResult(
                        answers={
                            "keep_q": DecisionAnswer(
                                "keep_q",
                                "noul",
                                is_keep,
                                p_yes if is_keep else 1.0 - p_yes,
                                runner_up_margin=abs(2 * p_yes - 1.0),
                                distribution={"true": p_yes, "false": 1.0 - p_yes},
                                calibrated=True,
                                provider_id="gemini_decision",
                            )
                        },
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                        calibrated=True,
                        api_latency_ms=10.0,
                        input_tokens=50,
                        output_tokens=10,
                    )
                )
            elif q_ids == ["ctx_q"]:
                # Intentionally omit item_missing's answer to verify fail-closed synthesis
                ans_map = {}
                if st.state["id"] != "item_missing":
                    ans_map["ctx_q"] = DecisionAnswer(
                        "ctx_q",
                        "choice",
                        "A",
                        0.90,
                        0.80,
                        distribution={"A": 0.90, "UNCLASSIFIED": 0.10},
                        calibrated=True,
                        provider_id="gemini_decision",
                    )
                results.append(
                    DecisionBatchResult(
                        answers=ans_map,
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                        calibrated=True,
                        api_latency_ms=20.0,
                        input_tokens=80,
                        output_tokens=15,
                    )
                )
        return results

    prov = _StubProvider(batch_fn=batch_fn)
    seen_surviving_in_stage2: list[list[str]] = []

    def build_s1(ctx, _all):
        return DecisionState({"id": ctx.item_id}, state_id=ctx.item_id), NoulQuestion("keep_q", "Keep?")

    def on_s1(ctx, answers, profile):
        if evaluate_noul_gate(answers["keep_q"], profile) == "confident_no":
            ctx.halted = True
            ctx.halt_stage_id = "s1"
            ctx.halt_reason = "dropped"

    def build_s2(ctx, all_ctxs):
        seen_surviving_in_stage2.append([c.item_id for c in all_ctxs if not c.halted])
        return DecisionState({"id": ctx.item_id}, state_id=ctx.item_id), ChoiceQuestion(
            "ctx_q", "Pick", ("A", "UNCLASSIFIED")
        )

    res = MicroDecisionGraphRunner().run(
        prov,
        [("item_keep", {}), ("item_drop", {}), ("item_missing", {})],
        [
            MicroDecisionStage("s1", build_s1, on_answer=on_s1),
            MicroDecisionStage("s2", build_s2),
        ],
    )

    assert len(prov.calls) == 2
    assert len(prov.calls[0]) == 3
    assert len(prov.calls[1]) == 2  # item_drop was halted cleanly in stage 1
    assert seen_surviving_in_stage2 == [["item_keep", "item_missing"], ["item_keep", "item_missing"]]
    assert [c.item_id for c in res.contexts] == ["item_keep", "item_drop", "item_missing"]
    assert res.contexts[1].halted is True and res.contexts[1].halt_reason == "dropped"
    assert res.contexts[2].stage_answers["s2"].answer is not None
    assert res.contexts[2].stage_answers["s2"].answer.error == "missing_stage_answer:s2"
    assert res.stage_telemetry[0].items_halted == 1
    assert res.stage_telemetry[1].items_short_circuited == 1
    assert res.total_input_tokens == 310  # 3*50 + 2*80

    # Exception in provider.evaluate_many must fail closed without crashing
    class _ExplodingProvider(_StubProvider):
        def evaluate_many(self, items, *, max_concurrency: int = 4):
            raise RuntimeError("Bearer secret-token-12345 failure")

    err_res = MicroDecisionGraphRunner().run(
        _ExplodingProvider(),
        [("x", {})],
        [MicroDecisionStage("s1", build_s1)],
    )
    assert err_res.contexts[0].stage_answers["s1"].answer.error is not None
    assert "secret-token-12345" not in err_res.warnings[0]
    assert "[REDACTED]" in err_res.warnings[0]


def test_render_plan_zone_highlight_png_handles_null_degenerate_and_dense_plans() -> None:
    assert (
        render_plan_zone_highlight_png(
            title="Empty",
            target_shapes=[],
            cluster_summaries=[],
        )
        is None
    )
    assert (
        render_plan_zone_highlight_png(
            title="Invalid",
            target_shapes=[ShapeMetrics((1, 0, 0), (0, 0, 0))],  # is_valid False -> None
            cluster_summaries=[],
        )
        is None
    )
    # Degenerate zero-extent point bbox (is_valid True) clamps cleanly via MIN_WORLD_SPAN
    deg_img = render_plan_zone_highlight_png(
        title="Degenerate",
        target_shapes=[ShapeMetrics((0, 0, 0), (0, 0, 0))],
        cluster_summaries=[],
    )
    assert deg_img is not None and deg_img.data.startswith(b"\x89PNG\r\n\x1a\n")
    # Valid planar/coincident target + 20 clustered neighbor pills -> valid PNG with bounded size
    t_shape = ShapeMetrics((10.0, 10.0, 0.0), (10.05, 10.05, 3.0))
    neighbors = [
        (f"Column_{i}", [ShapeMetrics((10.0 + (i % 5) * 0.2, 10.0 + (i // 5) * 0.2, 0.0), (10.1 + (i % 5) * 0.2, 10.1 + (i // 5) * 0.2, 3.0))])
        for i in range(20)
    ]
    img = render_plan_zone_highlight_png(
        title="Dense Test",
        target_shapes=[t_shape],
        cluster_summaries=neighbors,
        target_label="T1",
    )
    assert img is not None
    assert img.label == "plan_zone_img"
    assert img.mime_type == "image/png"
    assert img.data.startswith(b"\x89PNG\r\n\x1a\n")


def test_conventions_role_defaults_pyyaml_fallback_and_inline_empty(tmp_path: Path, monkeypatch) -> None:
    yaml_text = """
schema_version: 1
name: "Wave3 Conv"
taxonomy:
  roles:
    PrimaryColumn: "Vertical column"
    UnknownIgnored: "Dummy"
  categories:
    StructuralColumns: "Columns"
  material_intents:
    Glulam_GL30c: "Spruce glulam"
  role_defaults:
    PrimaryColumn:
      category: StructuralColumns
      material_intent: Glulam_GL30c
    MysteryRole:
      category: BadCategory
"""
    parsed_fb, _ = _minimal_yaml_fallback(yaml_text)
    assert parsed_fb["taxonomy"]["role_defaults"]["PrimaryColumn"]["category"] == "StructuralColumns"

    # Also handle inline `{}` parsed as string by _minimal_yaml_fallback
    parsed_empty_inline, _ = _minimal_yaml_fallback("taxonomy:\n  role_defaults: {}\n")
    norm_empty, warn_empty = _normalize_role_defaults(parsed_empty_inline["taxonomy"]["role_defaults"], {}, {}, {})
    assert norm_empty == {} and warn_empty == []

    proj = tmp_path / "proj"
    (proj / ".rook").mkdir(parents=True)
    (proj / ".rook" / "conventions.yaml").write_text(yaml_text, encoding="utf-8")
    tax = load_project_conventions(project_root=str(proj))
    assert tax.role_defaults == {
        "PrimaryColumn": {"category": "StructuralColumns", "material_intent": "Glulam_GL30c"},
        "MysteryRole": {"category": "BadCategory"},
    }
    assert any("MysteryRole" in w for w in tax.warnings)
    assert any("BadCategory" in w for w in tax.warnings)

    # Default taxonomy backwards compatibility when role_defaults absent
    tax_default = load_project_conventions()
    assert tax_default.role_defaults == {}

    # Force PyYAML ImportError inside load_project_conventions -> identical role_defaults via fallback
    import builtins

    real_import = builtins.__import__

    def _block_yaml(name, *args, **kwargs):
        if name == "yaml":
            raise ImportError("blocked for fallback test")
        return real_import(name, *args, **kwargs)

    monkeypatch.setattr(builtins, "__import__", _block_yaml)
    tax_fb = load_project_conventions(project_root=str(proj))
    assert tax_fb.role_defaults == tax.role_defaults


def test_intake_three_stage_dag_short_circuit_borderline_auto_and_duplicates(tmp_path: Path) -> None:
    col1 = "11111111-1111-4111-8111-000000000001"
    dup1 = "22222222-2222-4222-8222-000000000001"
    dup2 = "22222222-2222-4222-8222-000000000002"
    rib1 = "33333333-3333-4333-8333-000000000001"

    conv_dir = tmp_path / ".rook"
    conv_dir.mkdir()
    (conv_dir / "conventions.yaml").write_text(
        """
schema_version: 1
name: "Wave3 DAG Test"
taxonomy:
  subsystems:
    PrimaryStructure: "Columns and primary beams"
    ArrivalCanopy: "Vault ribs"
  roles:
    Column: "Vertical column"
    VaultRib: "Curved canopy rib"
    ReferenceOrUtility: "Helper geometry"
  material_intents:
    Glulam_Timber: "Glulam"
    CastConcrete: "Concrete"
  categories:
    StructuralColumns: "Columns"
    StructuralFraming: "Framing"
  role_defaults:
    Column:
      category: StructuralColumns
      material_intent: Glulam_Timber
""",
        encoding="utf-8",
    )

    async def fake_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 21, "hostGenerationId": "g21", "units": "Meters", "name": "D.3dm", "path": ""}}
        if endpoint == "/objects":
            return {
                "success": True,
                "data": {
                    "totalCount": 4,
                    "objects": [
                        # Cluster col1: solid column (auto_tagged + role_defaults skips Stage 4)
                        {"id": col1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [0.4, 0.4, 4.0]}, "userStrings": {}},
                        # Cluster dup1/dup2: coincident duplicate boxes -> Stage 1 short-circuit to unclassified
                        {"id": dup1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [20, 20, 0], "max": [21, 21, 1]}, "userStrings": {}},
                        {"id": dup2, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [20.001, 20, 0], "max": [21.001, 21, 1]}, "userStrings": {}},
                        # Cluster rib1: borderline Stage 1 + NO role_defaults -> goes through Stage 4 fallback, stays needs_confirmation
                        {"id": rib1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [8, 0, 3], "max": [14, 0.3, 5]}, "userStrings": {}},
                    ],
                },
            }
        if endpoint == "/scene/graph":
            return {
                "success": True,
                "data": {
                    "nodes": [
                        {"id": col1, "topology": {"valid": True, "isSolid": True, "isClosed": True, "facePlanarityKnown": True, "curvedFaceRatio": 0.0}, "obb": {"valid": True, "extents": [0.4, 0.4, 4.0], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 0.64}},
                        {"id": dup1, "topology": {"valid": True, "isSolid": True, "isClosed": True, "facePlanarityKnown": True, "curvedFaceRatio": 0.0}, "obb": {"valid": True, "extents": [1.0, 1.0, 1.0], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 1.0}},
                        {"id": dup2, "topology": {"valid": True, "isSolid": True, "isClosed": True, "facePlanarityKnown": True, "curvedFaceRatio": 0.0}, "obb": {"valid": True, "extents": [1.0, 1.0, 1.0], "pitchDeg": 0.0, "normalPitchDeg": 90.0, "yawDeg": 0.0, "volume": 1.0}},
                        {"id": rib1, "topology": {"valid": True, "isSolid": False, "isClosed": False, "facePlanarityKnown": True, "curvedFaceRatio": 0.7}, "obb": {"valid": True, "extents": [0.3, 2.0, 6.0], "pitchDeg": 70.0, "normalPitchDeg": 20.0, "yawDeg": 0.0, "volume": 3.6}},
                    ],
                    "edges": [],
                },
            }
        if endpoint == "/scene/graph/geometry/features":
            return {"success": False, "data": {"errorCode": "unsupported"}}
        if endpoint == "/bim/document-catalog":
            return {"success": False, "data": {"errorCode": "not_rhino_inside"}}
        raise AssertionError(f"Unexpected {endpoint}")

    recorded_stages: list[tuple[str, str, int, Any]] = []

    def dag_batch_fn(items, _call_idx):
        out = []
        for st, qs in items:
            q_ids = [q.id for q in qs]
            recorded_stages.append((",".join(q_ids), st.state_id, len(st.images), st.state))
            if q_ids == ["is_architectural_element"]:
                # Atomic Stage 1: pure geometry/topology/defect signals, image-free when Tier-1 OBB exists
                assert len(st.images) == 0
                assert "layer_hint" not in st.state
                if st.state["coincident_duplicate_ratio"] == 1.0:
                    s1_ans = DecisionAnswer("is_architectural_element", "noul", False, 0.90, 0.80, distribution={"true": 0.10, "false": 0.90}, calibrated=True, provider_id="gemini_decision")
                elif "curved_face_ratio" in st.state and st.state["curved_face_ratio"] == 0.7:
                    s1_ans = DecisionAnswer("is_architectural_element", "noul", True, 0.70, 0.40, distribution={"true": 0.70, "false": 0.30}, calibrated=True, provider_id="gemini_decision")
                else:
                    s1_ans = DecisionAnswer("is_architectural_element", "noul", True, 0.96, 0.92, distribution={"true": 0.96, "false": 0.04}, calibrated=True, provider_id="gemini_decision")
                out.append(
                    DecisionBatchResult(
                        answers={"is_architectural_element": s1_ans},
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                        calibrated=True,
                    )
                )
            elif q_ids == ["role"]:
                # Atomic Stage 2: no defect-flag noise
                assert len(st.images) == 0
                assert "is_duplicate_cluster" not in st.state
                assert "is_isolated_flat_sheet" not in st.state
                assert "is_uncapped_3d_shell" not in st.state
                sel = "Column" if st.state["dims_m"][2] == 4.0 else "VaultRib"
                role_ans = DecisionAnswer("role", "choice", sel, 0.95, 0.90, distribution={sel: 0.95, "UNCLASSIFIED": 0.05}, calibrated=True, provider_id="gemini_decision")
                out.append(
                    DecisionBatchResult(
                        answers={"role": role_ans},
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                        calibrated=True,
                    )
                )
            elif q_ids == ["subsystem"]:
                assert len(st.images) == 1 and st.images[0].label == "plan_zone_img"
                assert "stage2_role" in st.state and "scene_clusters_summary" in st.state
                sel = "PrimaryStructure" if st.state["stage2_role"]["selected"] == "Column" else "ArrivalCanopy"
                ans = DecisionAnswer("subsystem", "choice", sel, 0.94, 0.88, distribution={sel: 0.94, "UNCLASSIFIED": 0.06}, calibrated=True, provider_id="gemini_decision")
                out.append(DecisionBatchResult(answers={"subsystem": ans}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
            else:
                # Stage 4 metadata fallback (runs ONLY on rib1 since col1 used role_defaults and dup halted!)
                assert len(items) == 1
                ans_map = {
                    "category": DecisionAnswer("category", "choice", "StructuralFraming", 0.92, 0.84, distribution={"StructuralFraming": 0.92, "UNCLASSIFIED": 0.08}, calibrated=True, provider_id="gemini_decision"),
                    "material_intent": DecisionAnswer("material_intent", "choice", "CastConcrete", 0.45, 0.10, distribution={"CastConcrete": 0.45, "Glulam_Timber": 0.35, "UNCLASSIFIED": 0.20}, calibrated=True, provider_id="gemini_decision"),
                }
                out.append(DecisionBatchResult(answers={q.id: ans_map[q.id] for q in qs}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
        return out

    res = asyncio.run(
        run_classify_and_tag(
            fake_rhino,
            {"dry_run": True, "project_root": str(tmp_path)},
            provider=_StubProvider(batch_fn=dag_batch_fn),
        )
    )["data"]

    assert len(res["auto_tagged"]) == 1
    assert col1 in res["auto_tagged"][0]["object_ids"]
    assert res["auto_tagged"][0]["proposed_tags"] == {
        "role": "Column",
        "subsystem": "PrimaryStructure",
        "category": "StructuralColumns",
        "material_intent": "Glulam_Timber",
    }
    assert res["auto_tagged"][0]["axes"]["category"]["source"] == "role_default"

    assert len(res["unclassified"]) == 1
    assert set(res["unclassified"][0]["object_ids"]) == {dup1, dup2}
    assert res["unclassified"][0]["reason"] == "stage1_non_architectural_short_circuit"

    assert len(res["needs_confirmation"]) == 1
    assert rib1 in res["needs_confirmation"][0]["object_ids"]
    assert res["needs_confirmation"][0]["reason"] == "stage1_borderline_requires_confirmation"

    tel = res["decision_telemetry"]
    assert tel["stage1_gate_counts"] == {"confident_yes": 1, "borderline": 1, "confident_no": 1}
    assert [s["stage_id"] for s in tel["stages"]] == ["is_architectural_element", "role", "subsystem", "metadata_fallback"]
    assert tel["stages"][0]["items_evaluated"] == 3 and tel["stages"][0]["items_halted"] == 1
    assert tel["stages"][1]["items_evaluated"] == 2 and tel["stages"][1]["items_short_circuited"] == 1
    assert tel["stages"][2]["items_evaluated"] == 2 and tel["stages"][2]["items_short_circuited"] == 1
    assert tel["stages"][3]["items_evaluated"] == 1  # col1 skipped via role_defaults!
    # Verify downstream lookup read "role" (string), NOT boolean is_architectural_element
    assert res["auto_tagged"][0]["axes"]["role"]["selected"] == "Column"
    assert res["needs_confirmation"][0]["axes"]["role"]["selected"] == "VaultRib"

    # Now test non-hallucination invariant: confident Stage 1 + auto role/subsystem, NO role_defaults, low-conf material -> still auto_tagged WITHOUT low-conf material_intent!
    (conv_dir / "conventions.yaml").write_text(
        """
schema_version: 1
name: "Wave3 No Defaults"
taxonomy:
  subsystems:
    PrimaryStructure: "Columns"
  roles:
    Column: "Vertical column"
  material_intents:
    Glulam_Timber: "Glulam"
  categories:
    StructuralColumns: "Columns"
""",
        encoding="utf-8",
    )

    def no_defaults_batch_fn(items, _idx):
        out = []
        for st, qs in items:
            q_ids = [q.id for q in qs]
            if q_ids == ["is_architectural_element"]:
                # single_col_rhino has no native Tier-1 OBB -> 3-view diff_img attached cleanly
                assert len(st.images) == 1 and st.images[0].label == "diff_img"
                s1_ans = DecisionAnswer("is_architectural_element", "noul", True, 0.96, 0.92, distribution={"true": 0.96, "false": 0.04}, calibrated=True, provider_id="gemini_decision")
                out.append(DecisionBatchResult(answers={"is_architectural_element": s1_ans}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
            elif q_ids == ["role"]:
                assert len(st.images) == 0
                role_ans = DecisionAnswer("role", "choice", "Column", 0.95, 0.90, distribution={"Column": 0.95, "UNCLASSIFIED": 0.05}, calibrated=True, provider_id="gemini_decision")
                out.append(DecisionBatchResult(answers={"role": role_ans}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
            elif q_ids == ["subsystem"]:
                ans = DecisionAnswer("subsystem", "choice", "PrimaryStructure", 0.95, 0.90, distribution={"PrimaryStructure": 0.95, "UNCLASSIFIED": 0.05}, calibrated=True, provider_id="gemini_decision")
                out.append(DecisionBatchResult(answers={"subsystem": ans}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
            else:
                ans_map = {
                    "category": DecisionAnswer("category", "choice", "StructuralColumns", 0.91, 0.82, distribution={"StructuralColumns": 0.91, "UNCLASSIFIED": 0.09}, calibrated=True, provider_id="gemini_decision"),
                    "material_intent": DecisionAnswer("material_intent", "choice", "Glulam_Timber", 0.45, 0.10, distribution={"Glulam_Timber": 0.45, "UNCLASSIFIED": 0.55}, calibrated=True, provider_id="gemini_decision"),
                }
                out.append(DecisionBatchResult(answers={q.id: ans_map[q.id] for q in qs}, provider_id="gemini_decision", model_id="gemini-decision-2", calibrated=True))
        return out

    async def single_col_rhino(endpoint: str, method: str = "GET", data: dict | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/objects":
            return {"success": True, "data": {"totalCount": 1, "objects": [{"id": col1, "type": "Brep", "layer": "Default", "mode": "normal", "layerLocked": False, "bbox": {"min": [0, 0, 0], "max": [0.4, 0.4, 4.0]}, "userStrings": {}}]}}
        if endpoint == "/scene/graph":
            return {"success": True, "data": {"nodes": [], "edges": []}}
        return await fake_rhino(endpoint, method=method, data=data)

    res_no_def = asyncio.run(
        run_classify_and_tag(
            single_col_rhino,
            {"dry_run": True, "project_root": str(tmp_path)},
            provider=_StubProvider(batch_fn=no_defaults_batch_fn),
        )
    )["data"]
    assert len(res_no_def["auto_tagged"]) == 1
    assert "material_intent" not in res_no_def["auto_tagged"][0]["proposed_tags"]
    assert res_no_def["auto_tagged"][0]["proposed_tags"] == {
        "role": "Column",
        "subsystem": "PrimaryStructure",
        "category": "StructuralColumns",
    }

    # Uncalibrated fallback MUST force needs_confirmation & refuse dry_run=False
    fb_prov = _StubProvider(provider_id="structured_fallback", calibrated=False, batch_fn=no_defaults_batch_fn)
    with pytest.raises(LiveBridgeError, match="await confirmation"):
        asyncio.run(run_classify_and_tag(single_col_rhino, {"dry_run": False, "project_root": str(tmp_path)}, provider=fb_prov))


def test_stage1_cad_integrity_flags_uncapped_3d_shell_and_isolated_flat_sheet() -> None:
    from rook.reconcile.intake import IntakeCluster, _build_cluster_base_state
    from rook.reconcile.live_bridge import LiveSceneSnapshot
    from rook.reconcile.models import CanonicalSnapshotRecord

    live = LiveSceneSnapshot(
        document_serial_number=1,
        host_generation_id="g",
        document_name="T.3dm",
        document_path="",
        units="Meters",
        unit_scale=1.0,
        records=(),
        locked_object_ids=frozenset(),
        scene_node_meta={},
        scene_neighbors={},
        revit_datums={},
        warnings=(),
    )

    # 1. Uncapped hollow planar 3D box in a grid array -> is_uncapped_3d_shell=True (NOT masked by periodic array!)
    open_box = CanonicalSnapshotRecord(
        "00000000-0000-4000-8000-000000000001",
        "00000000-0000-4000-8000-000000000001",
        "Extrusion",
        "Default",
        ShapeMetrics((0, 0, 0), (0.3, 0.3, 3.6)),
        obb_extents=(0.3, 0.3, 3.6),
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    cl_box = IntakeCluster(
        "cls_open_box",
        open_box,
        (open_box,),
        (),
        None,
        array_pattern={"member_count": 8, "median_spacing_m": 3.0},
    )
    st_box = _build_cluster_base_state(cl_box, live, duplicate_stats=(0, 0.0))
    assert st_box["is_uncapped_3d_shell"] is True
    assert st_box["is_isolated_flat_sheet"] is False

    # 2. Isolated floating flat planar patch (0.0 thickness, no array, no neighbors, isolated)
    flat_patch = CanonicalSnapshotRecord(
        "00000000-0000-4000-8000-000000000002",
        "00000000-0000-4000-8000-000000000002",
        "Brep",
        "Default",
        ShapeMetrics((0, 0, 0), (2.0, 1.5, 0.0)),
        obb_extents=(0.0, 1.5, 2.0),
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    cl_patch = IntakeCluster(
        "cls_patch",
        flat_patch,
        (flat_patch,),
        (),
        None,
        exact_contact={"status": "isolated"},
    )
    st_patch = _build_cluster_base_state(cl_patch, live, duplicate_stats=(0, 0.0))
    assert st_patch["is_uncapped_3d_shell"] is False
    assert st_patch["is_isolated_flat_sheet"] is True

    # 3a. Doubly-curved open NURBS facade panel (has 3D curvature depth 0.25m & curved_face_ratio > 0) -> both False
    curved_panel = CanonicalSnapshotRecord(
        "00000000-0000-4000-8000-000000000003",
        "00000000-0000-4000-8000-000000000003",
        "Brep",
        "Default",
        ShapeMetrics((0, 0, 0), (2.4, 2.4, 0.25)),
        obb_extents=(0.25, 2.4, 2.4),
        is_solid=False,
        is_closed=False,
        curved_face_ratio=1.0,
    )
    cl_curved = IntakeCluster("cls_curved", curved_panel, (curved_panel,), (), None)
    st_curved = _build_cluster_base_state(cl_curved, live, duplicate_stats=(0, 0.0))
    assert st_curved["is_uncapped_3d_shell"] is False
    assert st_curved["is_isolated_flat_sheet"] is False

    # 3b. Zero-thickness flat curtain panel inside a periodic array / touching wall -> both False
    glazing = CanonicalSnapshotRecord(
        "00000000-0000-4000-8000-000000000004",
        "00000000-0000-4000-8000-000000000004",
        "Brep",
        "Default",
        ShapeMetrics((0, 0, 0), (1.5, 0.0, 3.0)),
        obb_extents=(0.0, 1.5, 3.0),
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    cl_glazing = IntakeCluster(
        "cls_glazing",
        glazing,
        (glazing,),
        ("WallOrCore",),
        None,
        array_pattern={"member_count": 12, "median_spacing_m": 1.5},
    )
    st_glazing = _build_cluster_base_state(cl_glazing, live, duplicate_stats=(0, 0.0))
    assert st_glazing["is_uncapped_3d_shell"] is False
    assert st_glazing["is_isolated_flat_sheet"] is False


def test_evaluate_tagging_policy_multiclass_overrides_and_array_yaw_span() -> None:
    from rook.decisions import evaluate_tagging_policy
    from rook.reconcile.intake import IntakeCluster, _build_cluster_base_state
    from rook.reconcile.live_bridge import LiveSceneSnapshot
    from rook.reconcile.models import CanonicalSnapshotRecord

    gem = get_calibration_profile("gemini_decision")
    fb = get_calibration_profile("structured_fallback")

    cal_mid = DecisionAnswer("role", "choice", "PrimaryColumn", 0.85, 0.75, calibrated=True)
    cal_low = DecisionAnswer("role", "choice", "PrimaryColumn", 0.76, 0.66, calibrated=True)
    uncal_hi = DecisionAnswer("role", "choice", "PrimaryColumn", 0.99, 0.98, calibrated=False)

    assert evaluate_tagging_policy(cal_mid, gem) == "needs_confirmation"
    assert evaluate_tagging_policy(cal_mid, gem, tau_auto=0.82, delta_auto=0.70) == "tag_auto"
    assert evaluate_tagging_policy(cal_low, gem, tau_auto=0.82, delta_auto=0.70) == "needs_confirmation"
    assert evaluate_tagging_policy(uncal_hi, gem, tau_auto=0.82, delta_auto=0.70) == "needs_confirmation"
    assert evaluate_tagging_policy(cal_mid, fb, tau_auto=0.82, delta_auto=0.70) == "needs_confirmation"

    live = LiveSceneSnapshot(1, "g", "T.3dm", "", "Meters", 1.0, (), frozenset(), {}, {}, {}, ())

    def _rec(uid: str, yaw: float) -> CanonicalSnapshotRecord:
        return CanonicalSnapshotRecord(
            uid, uid, "Extrusion", "Default", ShapeMetrics((0, 0, 0), (0.3, 0.3, 3.0)), obb_yaw_deg=yaw
        )

    # Parallel 35 deg columns -> 0.0 deg span
    par = (_rec("00000000-0000-4000-8000-000000000011", 35.0), _rec("00000000-0000-4000-8000-000000000012", 35.0))
    st_par = _build_cluster_base_state(IntakeCluster("p", par[0], par, (), None), live, duplicate_stats=(0, 0.0))
    assert st_par["array_yaw_span_deg"] == 0.0

    # Arc louvers spanning 10..50 deg -> 40.0 deg span
    arc = tuple(_rec(f"00000000-0000-4000-8000-00000000002{i}", 10.0 + i * 20.0) for i in range(3))
    st_arc = _build_cluster_base_state(IntakeCluster("a", arc[0], arc, (), None), live, duplicate_stats=(0, 0.0))
    assert st_arc["array_yaw_span_deg"] == pytest.approx(40.0)

    # Semicircle wrap-around 175 deg -> 5 deg -> minimal span 10.0 deg (NOT 170 deg!)
    wrap = (_rec("00000000-0000-4000-8000-000000000031", 175.0), _rec("00000000-0000-4000-8000-000000000032", 5.0))
    st_wrap = _build_cluster_base_state(IntakeCluster("w", wrap[0], wrap, (), None), live, duplicate_stats=(0, 0.0))
    assert st_wrap["array_yaw_span_deg"] == pytest.approx(10.0)


def test_wave5a_noul_tau_yes_validation_and_stage_concurrency_inheritance() -> None:
    jev = get_calibration_profile("typesafe_jev")     # tau_auto=0.95
    gem = get_calibration_profile("gemini_decision")  # tau_auto=0.88
    fb = get_calibration_profile("structured_fallback")

    a_90 = DecisionAnswer("q", "noul", True, 0.90, distribution={"true": 0.90, "false": 0.10}, calibrated=True)
    a_82 = DecisionAnswer("q", "noul", True, 0.82, distribution={"true": 0.82, "false": 0.18}, calibrated=True)
    assert evaluate_noul_gate(a_90, jev) == "borderline"
    assert evaluate_noul_gate(a_90, jev, tau_yes=0.89) == "confident_yes"
    assert evaluate_noul_gate(a_82, gem) == "borderline"
    assert evaluate_noul_gate(a_82, gem, tau_yes=0.82) == "confident_yes"
    # Uncalibrated provider MUST stay borderline even with tau_yes override
    assert evaluate_noul_gate(a_90, fb, tau_yes=0.50) == "borderline"
    # Invalid overrides fail closed to borderline (never fail open)
    for bad in (False, True, 0.0, -0.5, 1.01, float("nan"), float("inf")):
        assert evaluate_noul_gate(a_90, jev, tau_yes=bad) == "borderline"  # type: ignore[arg-type]
        assert evaluate_noul_gate(a_90, jev, tau_no=bad) == "borderline"  # type: ignore[arg-type]

    seen_conc: list[int | None] = []

    class _ConcStub(_StubProvider):
        max_concurrency = 11

        def evaluate_many(self, items, *, max_concurrency: int | None = None):
            seen_conc.append(max_concurrency)
            return [
                DecisionBatchResult(
                    answers={q.id: DecisionAnswer(q.id, "noul", True, 0.95, calibrated=True) for q in qs},
                    provider_id="gemini_decision",
                    model_id="gemini-decision-2",
                    calibrated=True,
                )
                for _st, qs in items
            ]

    runner = MicroDecisionGraphRunner()
    runner.run(
        _ConcStub(),
        [("i1", {})],
        (
            MicroDecisionStage(
                stage_id="inherit",
                build_item=lambda ctx, _all: (DecisionState(state={"k": 1}), NoulQuestion("q", "ok?")),
            ),
            MicroDecisionStage(
                stage_id="override",
                max_concurrency=3,
                build_item=lambda ctx, _all: (DecisionState(state={"k": 2}), NoulQuestion("q", "ok?")),
            ),
        ),
    )
    assert seen_conc == [11, 3]


def test_wave6a_block_flags_duplicates_layer_hint_and_summary_caps(tmp_path) -> None:
    import asyncio
    import json
    from rook.decisions import MicroDecisionItemContext, ProviderCalibrationProfile
    from rook.reconcile.conventions import ProjectTaxonomy
    from rook.reconcile.intake import (
        IntakeCluster,
        _build_cluster_base_state,
        _build_intake_micro_stages,
        _build_scene_zone_summary,
        run_classify_and_tag,
    )
    from rook.reconcile.live_bridge import LiveSceneSnapshot
    from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics

    # 1. Thin InstanceReference block must NOT trigger is_isolated_flat_sheet or is_uncapped_3d_shell
    blk = CanonicalSnapshotRecord(
        canonical_id="00000000-0000-4000-8000-000000000101",
        rhino_object_guid="00000000-0000-4000-8000-000000000101",
        geometry_type="InstanceReference",
        layer_path="A4_OPENING",
        shape=ShapeMetrics((0.0, 0.0, 0.0), (0.005, 1.0, 2.1)),
        block_name="Door - Single-123456",
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    blk_thick = CanonicalSnapshotRecord(
        canonical_id="00000000-0000-4000-8000-000000000102",
        rhino_object_guid="00000000-0000-4000-8000-000000000102",
        geometry_type="InstanceReference",
        layer_path="A4_OPENING",
        shape=ShapeMetrics((0.0, 0.0, 0.0), (0.20, 1.0, 2.1)),
        block_name="Door - Thick-123457",
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    sheet = CanonicalSnapshotRecord(
        canonical_id="00000000-0000-4000-8000-000000000103",
        rhino_object_guid="00000000-0000-4000-8000-000000000103",
        geometry_type="Brep",
        layer_path="Default",
        shape=ShapeMetrics((0.0, 0.0, 0.0), (0.005, 1.0, 2.1)),
        is_solid=False,
        is_closed=False,
        curved_face_ratio=0.0,
    )
    live = LiveSceneSnapshot(1, "g", "W6A.3dm", "", "Meters", 1.0, records=[blk, blk_thick, sheet])
    tax = ProjectTaxonomy(
        source_path=None,
        source_name="t",
        units_hint="Meters",
        layer_hints={"a4_opening": {"meaning": "Door openings"}},
    )

    st_blk = _build_cluster_base_state(IntakeCluster("b1", blk, (blk,), (), None), live, duplicate_stats=(0, 0.05), taxonomy=tax)
    st_blk_thick = _build_cluster_base_state(IntakeCluster("b2", blk_thick, (blk_thick,), (), None), live, duplicate_stats=(0, 0.50), taxonomy=tax)
    st_sheet = _build_cluster_base_state(IntakeCluster("s1", sheet, (sheet,), (), None), live, duplicate_stats=(0, 1.0), taxonomy=tax)

    assert st_blk["is_isolated_flat_sheet"] is False
    assert st_blk["is_open_planar_shell"] is False
    assert st_blk_thick["is_uncapped_3d_shell"] is False
    assert st_sheet["is_isolated_flat_sheet"] is True
    assert st_blk["is_duplicate_cluster"] is False
    assert st_blk_thick["is_duplicate_cluster"] is True
    assert st_sheet["is_duplicate_cluster"] is True
    assert st_blk["layer_hint"] == {"meaning": "Door openings"}
    assert "layer_hint" not in st_sheet

    # 2. Atomic state isolation: Stage 1 omits layer_hint; Stage 2 includes layer_hint when matched & omits defect flags
    stages = _build_intake_micro_stages(live, tax, include_images=False, intake_tau_yes=0.85)
    assert [st.stage_id for st in stages] == ["is_architectural_element", "role", "subsystem", "metadata_fallback"]
    c_blk = MicroDecisionItemContext(item_id="b1", payload={"cluster": IntakeCluster("b1", blk, (blk,), (), None), "base_state": st_blk})
    c_sheet = MicroDecisionItemContext(item_id="s1", payload={"cluster": IntakeCluster("s1", sheet, (sheet,), (), None), "base_state": st_sheet})
    s1_blk, q1_blk = stages[0].build_item(c_blk, [c_blk, c_sheet])
    s2_blk, _q2_blk = stages[1].build_item(c_blk, [c_blk, c_sheet])
    s2_sheet, _q2_sheet = stages[1].build_item(c_sheet, [c_blk, c_sheet])
    assert "layer_hint" not in s1_blk.state
    assert s2_blk.state["layer_hint"] == {"meaning": "Door openings"}
    assert "layer_hint" not in s2_sheet.state
    for defect_key in ("is_duplicate_cluster", "is_isolated_flat_sheet", "is_uncapped_3d_shell", "coincident_duplicate_ratio"):
        assert defect_key not in s2_blk.state
    for pruned in ("block_family_key", "is_non_3d_curve", "coincident_duplicate_count", "obb_volume_m3", "true_area_m2"):
        assert pruned not in s1_blk.state
        assert pruned not in s2_blk.state
    assert "is_duplicate_cluster=true" in q1_blk.false_criteria
    assert "NORMAL for blocks" in q1_blk.true_criteria

    # 3. _build_scene_zone_summary defaults to max_items=12, max_bytes=1500
    many_ctxs = []
    for i in range(25):
        r = CanonicalSnapshotRecord(
            canonical_id=f"00000000-0000-4000-8000-{i:012d}",
            rhino_object_guid=f"00000000-0000-4000-8000-{i:012d}",
            geometry_type="Brep",
            layer_path="Default",
            shape=ShapeMetrics((float(i * 3), 0.0, 0.0), (float(i * 3 + 1), 1.0, 3.0)),
        )
        many_ctxs.append(MicroDecisionItemContext(item_id=f"c{i}", payload={"cluster": IntakeCluster(f"c{i}", r, (r,), (), None)}))
    summary = _build_scene_zone_summary(many_ctxs[0], many_ctxs)
    assert len(summary) <= 12
    assert len(json.dumps(summary, separators=(",", ":")).encode("utf-8")) <= 1500

    # 4. run_classify_and_tag emits minor-overlap advisory warning once & fails closed on bad intake_tau_auto
    class _IntakeOkStub(_StubProvider):
        def __init__(self, prof: ProviderCalibrationProfile) -> None:
            self._prof = prof

        @property
        def calibration_profile(self) -> ProviderCalibrationProfile:
            return self._prof

        @property
        def provider_id(self) -> str:
            return self._prof.provider_id

        @property
        def calibrated(self) -> bool:
            return self._prof.calibrated

        def evaluate(self, state, questions):
            ans = {}
            for q in questions:
                if q.question_type == "noul":
                    ans[q.id] = DecisionAnswer(q.id, "noul", True, 0.86, distribution={"true": 0.86, "false": 0.14}, calibrated=True)
                else:
                    opt = q.options[0]
                    ans[q.id] = DecisionAnswer(q.id, "choice", opt, 0.86, runner_up_margin=0.80, calibrated=True)
            return DecisionBatchResult(answers=ans, provider_id=self._prof.provider_id, model_id="m", calibrated=True)

        def evaluate_many(self, items, *, max_concurrency: int | None = None):
            return [self.evaluate(st, qs) for st, qs in items]

    # Build 5 identical-size columns where 2 overlap coincidentally (ratio = 2/5 = 0.40 < 0.50)
    async def _mock_minor_dup(endpoint: str, method: str = "GET", data: dict | None = None, **_kw):
        if endpoint == "/document":
            return {"success": True, "data": {"documentSerialNumber": 1, "hostGenerationId": "g", "name": "D.3dm", "path": "", "units": "Meters", "objectCount": 5}}
        if endpoint == "/objects":
            xs = [0.0, 0.0, 3.0, 6.0, 9.0]
            return {
                "success": True,
                "data": {
                    "objects": [
                        {"id": f"00000000-0000-4000-8000-00000000020{i}", "type": "Brep", "layer": "Default", "bbox": {"min": [x, 0.0, 0.0], "max": [x + 0.5, 0.5, 3.0]}, "userStrings": {}}
                        for i, x in enumerate(xs)
                    ],
                    "totalCount": 5,
                },
            }
        if endpoint == "/layers":
            return {"success": True, "data": {"layers": [{"name": "Default", "fullPath": "Default", "locked": False}]}}
        return {"success": True, "data": {}}

    bad_prof = ProviderCalibrationProfile("bad", "m", True, 0.90, 0.50, 0.80, intake_tau_auto=0.0)
    bad_delta_prof = ProviderCalibrationProfile("bad_d", "m", True, 0.90, 0.50, 0.80, intake_tau_auto=0.82, intake_delta_auto=0.0)
    none_prof = ProviderCalibrationProfile("none_tau", "m", True, 0.90, 0.50, 0.80, intake_tau_auto=None, intake_delta_auto=None)

    res_bad = asyncio.run(run_classify_and_tag(_mock_minor_dup, {"dry_run": True}, provider=_IntakeOkStub(bad_prof)))["data"]
    assert res_bad["auto_tagged"] == []  # invalid 0.0 forced fail-closed to 1.01
    assert any("Invalid intake_tau_auto" in w for w in res_bad["warnings"])
    res_bad_d = asyncio.run(run_classify_and_tag(_mock_minor_dup, {"dry_run": True}, provider=_IntakeOkStub(bad_delta_prof)))["data"]
    assert res_bad_d["auto_tagged"] == []  # invalid delta 0.0 forced fail-closed to 1.01
    assert any("Invalid intake_delta_auto" in w for w in res_bad_d["warnings"])
    res_none = asyncio.run(run_classify_and_tag(_mock_minor_dup, {"dry_run": True}, provider=_IntakeOkStub(none_prof)))["data"]
    assert res_none["degraded_calls"] == 0
    assert len(res_none["auto_tagged"]) == 1  # derived tau=0.84 accepts p=0.86
    minor_warns = [w for w in res_none["warnings"] if "Minor coincident overlaps (<50%)" in w]
    assert len(minor_warns) == 1

