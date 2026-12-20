"""Headless CI tests for Rook 2.0 Milestone 2 (`rook.decisions` Pillar 2 seam)."""

from __future__ import annotations

import pytest

from rook.decisions import (
    DEFAULT_CALIBRATION_PROFILES,
    BoxQuestion,
    ChoiceQuestion,
    CorrespondenceEvalObservation,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionConfig,
    DecisionState,
    FallbackDecisionProvider,
    ImageAsset,
    NoulQuestion,
    ProviderCalibrationProfile,
    ScoreQuestion,
    compute_ece,
    compute_runner_up_margin,
    create_decision_provider,
    evaluate_correspondence_policy,
    evaluate_ring2_gates,
    evaluate_tagging_policy,
    get_calibration_profile,
    redact_secrets,
    select_dev_thresholds,
    sweep_thresholds,
    validate_base_url,
)


def test_models_validation_and_criteria() -> None:
    asset = ImageAsset(data=b"\x89PNG\r\n\x1a\n" + b"0" * 16, mime_type="image/png", label="diff")
    state = DecisionState(state={"z": 58.9, "a": 1}, images=(asset,), state_id="s1")
    assert state.canonical_json() == '{"a":1,"z":58.9}'

    with pytest.raises(ValueError, match="non-empty bytes"):
        ImageAsset(data=b"")
    with pytest.raises(ValueError, match="Unsupported"):
        ImageAsset(data=b"abc", mime_type="image/webp")  # type: ignore[arg-type]

    # ChoiceQuestion requires escape option by default
    with pytest.raises(ValueError, match="escape option"):
        ChoiceQuestion(id="q1", instructions="Pick match", options=("C1", "C2"))

    q = ChoiceQuestion(
        id="q1",
        instructions="Classify member",
        options=("OutriggerBracket", "SolarLouver", "UNCLASSIFIED"),
        criteria={
            "OutriggerBracket": "Short steel standoff bracket connecting facade chord to mullion.",
        },
    )
    crit = q.effective_criteria()
    assert crit["OutriggerBracket"].startswith("Short steel")
    assert crit["SolarLouver"] == "SolarLouver"

    with pytest.raises(ValueError, match="levels count"):
        ScoreQuestion(id="s1", instructions="Rate quality", levels=("OnlyOne",))

    assert NoulQuestion(id="n1", instructions="Are fasteners centered?").question_type == "noul"
    assert BoxQuestion(id="b1", instructions="Locate seam defect").question_type == "box"
    assert compute_runner_up_margin({"C1": 0.91, "C2": 0.06, "NEW_ELEMENT": 0.03}) == pytest.approx(0.85)
    assert compute_runner_up_margin({"C1": 0.91}) is None


def test_correspondence_policy_hard_uncalibrated_and_bay2_escape_guards() -> None:
    gem_prof = get_calibration_profile("gemini_decision")
    fb_prof = get_calibration_profile("structured_fallback")

    # 1. Calibrated high-confidence + high-margin -> decision_auto
    ans_good = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="C1",
        probability=0.98,
        runner_up_margin=0.95,
        distribution={"C1": 0.98, "NEW_ELEMENT": 0.02},
        calibrated=True,
        provider_id="gemini_decision",
        model_id="gemini-decision-2",
    )
    assert evaluate_correspondence_policy(ans_good, gem_prof) == "decision_auto"

    # 2. Uncalibrated provider MUST NEVER auto-merge even at 0.99 confidence
    ans_uncal_high = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="C1",
        probability=0.99,
        runner_up_margin=0.98,
        calibrated=False,
        provider_id="structured_fallback",
    )
    assert evaluate_correspondence_policy(ans_uncal_high, gem_prof) == "needs_confirmation"
    assert evaluate_correspondence_policy(ans_good, fb_prof) == "needs_confirmation"

    # 3. Missing runner_up_margin fails >= delta_auto closed
    ans_no_margin = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="C1",
        probability=0.98,
        runner_up_margin=None,
        calibrated=True,
    )
    assert evaluate_correspondence_policy(ans_no_margin, gem_prof) == "needs_confirmation"

    # 4. Astra P0-2: Bay 2 escape WITH overlapping field_note conflict MUST escalate, NOT clean_escape
    ans_escape = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="NEW_ELEMENT",
        probability=0.96,
        runner_up_margin=0.92,
        calibrated=True,
    )
    assert evaluate_correspondence_policy(ans_escape, gem_prof, has_field_note_conflict=False) == "clean_escape"
    assert (
        evaluate_correspondence_policy(
            ans_escape, gem_prof, has_field_note_conflict=True, is_topology_change=True
        )
        == "needs_confirmation"
    )

    # 5. Moderate confidence or error -> needs_confirmation
    ans_mid = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="C1",
        probability=0.72,
        runner_up_margin=0.45,
        calibrated=True,
    )
    assert evaluate_correspondence_policy(ans_mid, gem_prof) == "needs_confirmation"

    ans_low = DecisionAnswer(
        question_id="q1",
        question_type="choice",
        selected="C1",
        probability=0.30,
        runner_up_margin=0.05,
        calibrated=True,
    )
    assert evaluate_correspondence_policy(ans_low, gem_prof) == "clean_escape"


def test_tagging_policy_split_behavior() -> None:
    gem_prof = DEFAULT_CALIBRATION_PROFILES["gemini_decision"]
    fb_prof = DEFAULT_CALIBRATION_PROFILES["structured_fallback"]

    ans_tag = DecisionAnswer(
        question_id="role",
        question_type="choice",
        selected="VaultRib",
        probability=0.95,
        runner_up_margin=0.88,
        calibrated=True,
    )
    assert evaluate_tagging_policy(ans_tag, gem_prof) == "tag_auto"
    assert evaluate_tagging_policy(ans_tag, fb_prof) == "needs_confirmation"

    ans_unc = DecisionAnswer(
        question_id="role",
        question_type="choice",
        selected="UNCLASSIFIED",
        probability=0.92,
        runner_up_margin=0.80,
        calibrated=True,
    )
    assert evaluate_tagging_policy(ans_unc, gem_prof) == "unclassified"


def test_ece_dev_sweep_and_holdout_gates() -> None:
    assert compute_ece([0.9, 0.9], [True, True]) == pytest.approx(0.1)
    prof = get_calibration_profile("typesafe_jev")

    obs = [
        CorrespondenceEvalObservation(
            case_id="d_pos_1",
            split="dev",
            is_positive_routine=True,
            expected_option="C1",
            escape_options=("NEW_ELEMENT",),
            answer=DecisionAnswer("q", "choice", "C1", 0.89, 0.72, calibrated=True),
        ),
        CorrespondenceEvalObservation(
            case_id="d_trap_1",
            split="dev",
            is_positive_routine=False,
            expected_option="NEW_ELEMENT",
            escape_options=("NEW_ELEMENT",),
            answer=DecisionAnswer("q", "choice", "C1", 0.83, 0.41, calibrated=True),
        ),
        CorrespondenceEvalObservation(
            case_id="h_pos_1",
            split="holdout",
            is_positive_routine=True,
            expected_option="C1",
            escape_options=("NEW_ELEMENT",),
            answer=DecisionAnswer("q", "choice", "C1", 0.91, 0.75, calibrated=True),
        ),
        CorrespondenceEvalObservation(
            case_id="h_trap_1",
            split="holdout",
            is_positive_routine=False,
            expected_option="NEW_ELEMENT",
            escape_options=("NEW_ELEMENT",),
            answer=DecisionAnswer("q", "choice", "NEW_ELEMENT", 0.93, 0.88, calibrated=True),
        ),
    ]
    rows = sweep_thresholds(obs, prof)
    assert rows and rows[0].false_merge_count == 0
    tuned = select_dev_thresholds(obs, prof)
    holdout_gate = evaluate_ring2_gates(obs, tuned, split="holdout")
    assert holdout_gate.total_correspondence_cases == 2
    assert holdout_gate.false_merge_count == 0
    assert holdout_gate.routine_auto_accept_rate == 1.0
    assert holdout_gate.passed_all_gates is True


def test_config_url_redaction_and_fallback_wrapper() -> None:
    assert validate_base_url("https://generativelanguage.googleapis.com/") == "https://generativelanguage.googleapis.com"
    assert validate_base_url("http://127.0.0.1:8080") == "http://127.0.0.1:8080"
    with pytest.raises(ValueError, match="https://"):
        validate_base_url("http://generativelanguage.googleapis.com")
    with pytest.raises(ValueError, match="embedded"):
        validate_base_url("https://user:secret@generativelanguage.googleapis.com")

    redacted = redact_secrets(
        "POST https://x.example?key=MYSECRET123 Authorization: Bearer abcdef12345 AIzaSyA123456789012345678901",
        extra_secrets=("MYSECRET123",),
    )
    assert "MYSECRET123" not in redacted
    assert "abcdef12345" not in redacted
    assert "AIzaSyA" not in redacted

    # Empty env resolves cleanly to None (no AuthenticationError loop)
    cfg_empty = DecisionConfig.from_env({})
    assert cfg_empty.resolve_provider_chain({}) == (None, None)
    assert create_decision_provider(cfg_empty, env={}) is None

    # Fallback wrapper downgrades primary errors to calibrated=False with degraded_from
    class _ErrPrimary:
        provider_id = "gemini_decision"
        model_id = "gemini-decision-2"
        calibrated = True
        calibration_profile = get_calibration_profile("gemini_decision")

        def evaluate(self, state, questions):
            return DecisionBatchResult(
                answers={
                    q.id: DecisionAnswer(
                        question_id=q.id,
                        question_type=q.question_type,
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                        error="timeout",
                    )
                    for q in questions
                },
                provider_id="gemini_decision",
                model_id="gemini-decision-2",
                calibrated=False,
                warnings=("timeout",),
            )

        def evaluate_many(self, items, *, max_concurrency=4):
            return [self.evaluate(s, qs) for s, qs in items]

        def close(self):
            pass

        def __enter__(self):
            return self

        def __exit__(self, *args):
            pass

    class _OkFallback:
        provider_id = "structured_fallback"
        model_id = "gemini/gemini-2.5-flash-lite"
        calibrated = False
        calibration_profile = get_calibration_profile("structured_fallback")

        def evaluate(self, state, questions):
            return DecisionBatchResult(
                answers={
                    q.id: DecisionAnswer(
                        question_id=q.id,
                        question_type=q.question_type,
                        selected="C1",
                        probability=0.95,
                        calibrated=False,
                        provider_id="structured_fallback",
                        model_id="gemini/gemini-2.5-flash-lite",
                    )
                    for q in questions
                },
                provider_id="structured_fallback",
                model_id="gemini/gemini-2.5-flash-lite",
                calibrated=False,
            )

        def evaluate_many(self, items, *, max_concurrency=4):
            return [self.evaluate(s, qs) for s, qs in items]

        def close(self):
            pass

        def __enter__(self):
            return self

        def __exit__(self, *args):
            pass

    wrapped = FallbackDecisionProvider(_ErrPrimary(), _OkFallback())
    st = DecisionState(state={"k": 1})
    q = ChoiceQuestion(id="q1", instructions="Pick", options=("C1", "NEW_ELEMENT"))
    batch = wrapped.evaluate_many([(st, [q])])[0]
    assert batch.degraded_from == "gemini_decision"
    assert batch.calibrated is False
    assert batch.answers["q1"].calibrated is False


def test_gemini_decision_adapter_multi_question_score_and_security() -> None:
    import json
    import httpx
    from rook.decisions import GeminiDecisionProvider

    captured_requests: list[dict] = []
    call_count = 0

    def handler(request: httpx.Request) -> httpx.Response:
        nonlocal call_count
        call_count += 1
        assert request.headers["x-goog-api-key"] == "AIzaFakeSecretKey1234567890"
        captured_requests.append(json.loads(request.content.decode("utf-8")))
        if call_count == 1:
            return httpx.Response(429, text="rate limited for AIzaFakeSecretKey1234567890")
        return httpx.Response(
            200,
            json={
                "usageMetadata": {"promptTokenCount": 420, "candidatesTokenCount": 0},
                "answers": {
                    "role": {
                        "choice": "VaultRib",
                        "probabilities": {"VaultRib": 0.94, "CanopyPurlin": 0.04, "UNCLASSIFIED": 0.02},
                    },
                    "qa": {"score": 1.35, "confidence": 0.88},  # tests [0,1] clamp
                    "chk": {"noul": 0.91},
                    "bx": {"box": {"top": 0.1, "bottom": 0.8, "left": 0.2, "right": 0.9}, "confidence": 0.82},
                },
            },
        )

    transport = httpx.MockTransport(handler)
    prov = GeminiDecisionProvider(
        api_key="AIzaFakeSecretKey1234567890",
        max_retries=1,
        transport=transport,
    )
    assert prov._client.follow_redirects is False

    img = ImageAsset(data=b"\x89PNG\r\n\x1a\n" + b"1" * 16)
    st = DecisionState(state={"elem": "R1"}, images=(img,))
    qs = [
        ChoiceQuestion(
            id="role",
            instructions="Classify",
            options=("VaultRib", "CanopyPurlin", "UNCLASSIFIED"),
            criteria={"VaultRib": "Primary arched glulam rib supporting skylight purlins."},
        ),
        ScoreQuestion(id="qa", instructions="Alignment", levels=("Fail", "Fair", "Pass")),
        NoulQuestion(id="chk", instructions="Centered?"),
        BoxQuestion(id="bx", instructions="Locate seam"),
    ]
    res = prov.evaluate(st, qs)
    prov.close()

    assert call_count == 2
    assert len(captured_requests[-1]["questions"]) == 4
    assert captured_requests[-1]["questions"]["role"]["criteria"]["VaultRib"].startswith("Primary arched")
    assert res.calibrated is True
    assert res.input_tokens == 420
    assert res.answers["role"].selected == "VaultRib"
    assert res.answers["role"].runner_up_margin == pytest.approx(0.90)
    assert res.answers["qa"].normalized_score == pytest.approx(1.0)
    assert res.answers["qa"].level_index == pytest.approx(2.0)
    assert res.answers["qa"].selected == "Pass"
    assert res.answers["chk"].selected is True
    assert res.answers["bx"].selected == pytest.approx((0.1, 0.8, 0.2, 0.9))

    # 302 redirect MUST be refused cleanly without key leakage
    redir_transport = httpx.MockTransport(
        lambda r: httpx.Response(302, headers={"Location": "https://evil.example/?key=AIzaFakeSecretKey1234567890"})
    )
    with GeminiDecisionProvider(api_key="AIzaFakeSecretKey1234567890", max_retries=0, transport=redir_transport) as rp:
        r_err = rp.evaluate(st, [qs[0]])
        assert r_err.calibrated is False
        assert "redirect refused" in (r_err.answers["role"].error or "")
        assert "AIzaFakeSecretKey" not in (r_err.answers["role"].error or "")


def test_typesafe_jev_adapter_score_scale_image_gating_and_box_skip() -> None:
    import json
    import httpx
    from rook.decisions import TypeSafeJevProvider

    seen_headers: list[dict[str, str]] = []
    seen_bodies: list[dict] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen_headers.append({k.lower(): v for k, v in request.headers.items()})
        seen_bodies.append(json.loads(request.content.decode("utf-8")))
        return httpx.Response(
            200,
            json={
                "usage": {"input_tokens": 111, "output_tokens": 9},
                "answers": {
                    "match": {
                        "choice": "C1",
                        "probabilities": {"C1": 0.91, "NEW_ELEMENT": 0.09},
                    },
                    "qa": {"score": 3.0, "confidence": 0.84},  # 0..4 Jev index -> 0.75 normalized
                },
            },
        )

    img = ImageAsset(data=b"\x89PNG\r\n\x1a\n" + b"2" * 16)
    st = DecisionState(state={"target": "T1"}, images=(img,))
    qs = [
        ChoiceQuestion(id="match", instructions="Correspond?", options=("C1", "NEW_ELEMENT")),
        ScoreQuestion(id="qa", instructions="Score", levels=("0", "1", "2", "3", "4")),
        BoxQuestion(id="bx", instructions="Locate"),
    ]

    # Default include_images=False omits header & assets
    with TypeSafeJevProvider(api_key="ts_secret_1234", transport=httpx.MockTransport(handler)) as jev_txt:
        r_txt = jev_txt.evaluate(st, qs)
        assert "typesafe-danger-zone-images" not in seen_headers[-1]
        assert "assets" not in seen_bodies[-1]
        assert r_txt.answers["match"].selected == "C1"
        assert r_txt.answers["match"].runner_up_margin == pytest.approx(0.82)
        assert r_txt.answers["qa"].level_index == pytest.approx(3.0)
        assert r_txt.answers["qa"].normalized_score == pytest.approx(0.75)
        assert r_txt.answers["qa"].selected == "3"
        assert r_txt.answers["bx"].error == "unsupported_box_question"

    # Explicit include_images=True attaches header + assets
    with TypeSafeJevProvider(
        api_key="ts_secret_1234", include_images=True, transport=httpx.MockTransport(handler)
    ) as jev_img:
        jev_img.evaluate(st, qs[:2])
        assert seen_headers[-1].get("typesafe-danger-zone-images") == "true"
        assert "assets" in seen_bodies[-1]


def test_structured_fallback_and_factory_wiring() -> None:
    import json
    from rook.decisions import StructuredFallbackProvider

    def fake_completion(**kwargs):
        assert kwargs["temperature"] == 0.0
        return {
            "usage": {"prompt_tokens": 200, "completion_tokens": 25},
            "choices": [
                {
                    "message": {
                        "content": json.dumps(
                            {
                                "c1": {"selected": "C1", "confidence": 0.99},
                                "n1": {"selected": False, "probability_yes": 0.12},
                            }
                        )
                    }
                }
            ],
        }

    fb = StructuredFallbackProvider(
        model="gemini/gemini-2.5-flash-lite",
        api_key="AIzaFallback",
        completion_fn=fake_completion,
    )
    assert fb.calibrated is False
    st = DecisionState(state={"t": 1})
    res = fb.evaluate(
        st,
        [
            ChoiceQuestion(id="c1", instructions="Pick", options=("C1", "NEW_ELEMENT")),
            NoulQuestion(id="n1", instructions="Ok?"),
        ],
    )
    assert res.calibrated is False
    assert res.answers["c1"].calibrated is False
    assert res.answers["c1"].runner_up_margin is None
    assert res.answers["n1"].selected is False
    assert res.answers["n1"].probability == pytest.approx(0.88)

    # Factory creates FallbackDecisionProvider wrapping Gemini + StructuredFallback
    env = {
        "ROOK_DECISION_PROVIDER": "auto",
        "GEMINI_API_KEY": "AIzaEnvKey1234567890",
    }
    prov = create_decision_provider(env=env)
    assert prov is not None
    assert prov.provider_id == "gemini_decision"
    assert prov.calibrated is True
    prov.close()


def test_pillow_diff_renderer_planar_slats_and_missing_bbox() -> None:
    import io
    from PIL import Image
    from rook.decisions import render_three_view_diff_png
    from rook.reconcile.models import ShapeMetrics

    # Planar glazing panel (`dz == 0`) + thin close slats + Revit datum line
    target = ShapeMetrics(bbox_min=(10.0, 2.0, 62.5), bbox_max=(12.0, 4.0, 62.5))
    cands = [
        ("C1", ShapeMetrics(bbox_min=(10.0, 2.0, 62.5), bbox_max=(12.02, 4.0, 62.5))),
        ("C2", ShapeMetrics(bbox_min=(10.15, 2.0, 62.5), bbox_max=(12.17, 4.0, 62.5))),
    ]
    ctx = [ShapeMetrics(bbox_min=(8.0, 0.0, 58.9), bbox_max=(16.0, 8.0, 64.0))]
    asset = render_three_view_diff_png(
        title="Planar SkylightGlazing Diff",
        target_shape=target,
        candidate_shapes=cands,
        context_shapes=ctx,
        revit_datums={"Terrace": 58.9},
    )
    assert asset is not None
    assert asset.mime_type == "image/png"
    assert len(asset.data) > 200
    with Image.open(io.BytesIO(asset.data)) as im:
        assert im.size == (960, 480)

    # Missing/invalid bbox returns None cleanly
    assert render_three_view_diff_png(title="Missing", target_shape=None, candidate_shapes=[]) is None


def test_adjudicator_seam_guards_bay2_collision_and_immutability() -> None:
    import uuid
    from rook.decisions import adjudicate_unresolved_clusters
    from rook.reconcile import CanonicalSnapshotRecord, MatchCandidate, ShapeMetrics, reconcile_changes
    from rook.reconcile.models import ReconcileReport, UnresolvedCluster

    def uid(n: int) -> str:
        return str(uuid.UUID(int=n))

    unch_id = uid(100)
    b1_id = uid(201)
    b2_id = uid(202)
    b_bay2_a = uid(203)
    b_bay2_b = uid(204)
    b_removed_esc = uid(205)

    a1_id = uid(301)
    a_dup1 = uid(302)
    a_dup2 = uid(303)
    a_bay2 = uid(304)
    a_empty = uid(305)
    a_esc_only = uid(306)

    before_snap = [
        CanonicalSnapshotRecord(
            canonical_id=unch_id, rhino_object_guid=unch_id, role="VaultRib", subsystem="SW",
            shape=ShapeMetrics((0, 0, 59), (1, 1, 60)), user_strings={"rook:canonical_id": unch_id},
        ),
        CanonicalSnapshotRecord(
            canonical_id=b1_id, rhino_object_guid=b1_id, role="SolarLouver", subsystem="SE",
            shape=ShapeMetrics((30, 0, 60), (31, 1, 61)), field_note="Single clean note",
        ),
        CanonicalSnapshotRecord(
            canonical_id=b2_id, rhino_object_guid=b2_id, role="SolarLouver", subsystem="SE",
            shape=ShapeMetrics((32, 0, 60), (33, 1, 61)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=b_bay2_a, rhino_object_guid=b_bay2_a, role="CanopyPurlin", subsystem="SW",
            shape=ShapeMetrics((10, 2, 62), (14, 2.2, 62.2)), field_note="Confirm bearing plate width",
        ),
        CanonicalSnapshotRecord(
            canonical_id=b_bay2_b, rhino_object_guid=b_bay2_b, role="CanopyPurlin", subsystem="SW",
            shape=ShapeMetrics((10, 3, 62), (14, 3.2, 62.2)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=b_removed_esc, rhino_object_guid=b_removed_esc, role="VStrutSupport", subsystem="SW",
            shape=ShapeMetrics((20, 2, 59), (20.2, 2.2, 62)),
        ),
    ]
    after_snap = [
        CanonicalSnapshotRecord(
            canonical_id=unch_id, rhino_object_guid=unch_id, role="VaultRib", subsystem="SW",
            shape=ShapeMetrics((0, 0, 59), (1, 1, 60)), user_strings={"rook:canonical_id": unch_id},
        ),
        CanonicalSnapshotRecord(
            canonical_id=a1_id, rhino_object_guid=a1_id, role="SolarLouver", subsystem="SE",
            shape=ShapeMetrics((30, 0, 60), (31, 1, 61)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=a_dup1, rhino_object_guid=a_dup1, role="SolarLouver", subsystem="SE",
            shape=ShapeMetrics((32, 0, 60), (33, 1, 61)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=a_dup2, rhino_object_guid=a_dup2, role="SolarLouver", subsystem="SE",
            shape=ShapeMetrics((32.1, 0, 60), (33.1, 1, 61)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=a_bay2, rhino_object_guid=a_bay2, role="CanopyPurlin", subsystem="SW",
            shape=ShapeMetrics((10, 2.5, 62), (14, 2.7, 62.2)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=a_empty, rhino_object_guid=a_empty, role="UnknownNew", subsystem="Misc",
            shape=ShapeMetrics((50, 50, 59), (51, 51, 60)),
        ),
        CanonicalSnapshotRecord(
            canonical_id=a_esc_only, rhino_object_guid=a_esc_only, role="VStrutSupport", subsystem="SW",
            shape=ShapeMetrics((22, 2, 59), (22.3, 2.3, 62)),
        ),
    ]

    p1_report = reconcile_changes([before_snap[0]], [after_snap[0]], epoch=4)
    p1_report.unresolved = [
        UnresolvedCluster(
            after_uuids=(a1_id,),
            before_canonical_ids=(b1_id,),
            kind="ambiguous_shift",
            reason="test_routine_with_note",
            shortlist={a1_id: [MatchCandidate(b1_id, 0.25, 0.75, 0.8, 0.1, 0.1, "near")]},
        ),
        UnresolvedCluster(
            after_uuids=(a_dup1, a_dup2),
            before_canonical_ids=(b2_id,),
            kind="symmetric_cluster",
            reason="test_collision",
            shortlist={
                a_dup1: [MatchCandidate(b2_id, 0.20, 0.80, 0.7, 0.1, 0.1, "c1")],
                a_dup2: [MatchCandidate(b2_id, 0.22, 0.78, 0.7, 0.1, 0.1, "c1")],
            },
        ),
        UnresolvedCluster(
            after_uuids=(a_bay2,),
            before_canonical_ids=(b_bay2_a, b_bay2_b),
            kind="ambiguous_shift",
            reason="bay2_2to1",
            shortlist={
                a_bay2: [
                    MatchCandidate(b_bay2_a, 0.40, 0.60, 0.2, 0.4, 0.5, "p1"),
                    MatchCandidate(b_bay2_b, 0.41, 0.59, 0.2, 0.4, 0.5, "p2"),
                ]
            },
        ),
        UnresolvedCluster(
            after_uuids=(a_esc_only,),
            before_canonical_ids=(b_removed_esc,),
            kind="ambiguous_shift",
            reason="clean_escape_without_notes",
            shortlist={a_esc_only: [MatchCandidate(b_removed_esc, 0.44, 0.56, 0.0, 0.8, 0.5, "far")]},
        ),
        UnresolvedCluster(
            after_uuids=(a_empty,),
            before_canonical_ids=(),
            kind="ambiguous_shift",
            reason="empty_shortlist",
            shortlist={a_empty: []},
        ),
    ]
    orig_unresolved_len = len(p1_report.unresolved)

    provider_calls: list[str] = []

    class _FakeCalibratedProvider:
        provider_id = "gemini_decision"
        model_id = "gemini-decision-2"
        calibrated = True
        calibration_profile = get_calibration_profile("gemini_decision")

        def evaluate(self, state, questions):
            uid = str(state.state.get("after_uuid") or state.state_id.split("::")[0])
            provider_calls.append(uid)
            q = questions[0]
            if q.id == "is_continuation":
                assert len(state.images) == 0
                if uid in (a1_id, a_dup1, a_dup2):
                    sel = True
                    p = 0.97
                    dist = {"true": 0.97, "false": 0.03}
                else:
                    sel = False
                    p = 0.96
                    dist = {"true": 0.04, "false": 0.96}
                q_type = "noul"
            else:
                assert "C1" in q.options and "ESCALATE" in q.options and "NEW_ELEMENT" not in q.options
                assert len(state.images) == 1
                sel = "C1"
                p = 0.98
                dist = {"C1": 0.98, "ESCALATE": 0.02}
                q_type = "choice"
            return DecisionBatchResult(
                answers={
                    q.id: DecisionAnswer(
                        question_id=q.id,
                        question_type=q_type,
                        selected=sel,
                        probability=p,
                        runner_up_margin=0.94,
                        distribution=dist,
                        calibrated=True,
                        provider_id="gemini_decision",
                        model_id="gemini-decision-2",
                    )
                },
                provider_id="gemini_decision",
                model_id="gemini-decision-2",
                calibrated=True,
                api_latency_ms=12.0,
                input_tokens=100,
            )

        def evaluate_many(self, items, *, max_concurrency=4):
            return [self.evaluate(s, qs) for s, qs in items]

        def close(self):
            pass

        def __enter__(self):
            return self

        def __exit__(self, *args):
            pass

    adj = adjudicate_unresolved_clusters(
        p1_report,
        before_snap,
        after_snap,
        provider=_FakeCalibratedProvider(),
        epoch=5,
        mint_new_for_unmatched=True,
    )

    # 1. Input report stayed immutable & unchanged_ids stayed zero-write!
    assert len(p1_report.unresolved) == orig_unresolved_len
    assert adj.report.unchanged_ids == [unch_id]
    assert all(m.object_id != unch_id for m in adj.report.mutations)

    # 2. Empty shortlist (a_empty) NEVER called provider and minted new_mint cleanly
    assert a_empty not in provider_calls
    assert any(o.after_uuid == a_empty and o.identity_source == "new_mint" for o in adj.report.new_minted)

    # 3. Wave 7A (FL-013): 1:1 delete+recreate match where before has non-empty field_note and after is blank
    # MUST escalate to needs_confirmation (has_field_note_conflict=True) instead of silently auto-carrying.
    assert not any(o.after_uuid == a1_id for o in adj.auto_accepted)
    a1_prop = next(c for c in adj.confirmations if c.after_uuid == a1_id)
    assert a1_prop.has_field_note_conflict is True
    assert a1_prop.proposed_canonical_id == b1_id

    # 4. Global 1:1 collision downgrade: BOTH a_dup1 and a_dup2 downgraded to confirmation (neither owns b2_id!)
    assert not any(o.after_uuid in (a_dup1, a_dup2) for o in adj.auto_accepted)
    dup_props = [c for c in adj.confirmations if c.after_uuid in (a_dup1, a_dup2)]
    assert len(dup_props) == 2
    assert all("collision_downgrade" in c.reason for c in dup_props)

    # 5. Bay 2 escape with overlapping field_note escalated (not clean_escape!)
    bay2_prop = next(c for c in adj.confirmations if c.after_uuid == a_bay2)
    assert bay2_prop.has_field_note_conflict is True
    assert bay2_prop.reason == "escape_with_overlapping_field_note"

    # 6. Removed canonical IDs recomputed accurately: b_removed_esc is no longer hidden by resolved a_empty!
    assert b_removed_esc in adj.report.removed_canonical_ids


def test_ring2_nordic_fixture_integrity_and_pass3_shortlist_recall() -> None:
    import json
    import pathlib
    from rook.decisions import render_three_view_diff_png
    from rook.reconcile.bipartite_pass import resolve_bipartite_pass
    from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics

    fix_path = pathlib.Path(__file__).resolve().parent / "fixtures" / "ring2_nordic_eval_v1.json"
    data = json.loads(fix_path.read_text(encoding="utf-8"))
    cases = data["cases"]
    assert len(cases) == 80

    traps = [c for c in cases if c["family"] == "adversarial_trap"]
    routine = [c for c in cases if c["family"] == "routine_correspondence"]
    assert len(traps) == 25 and (len(traps) / len(cases)) >= 0.20
    assert len(routine) == 35
    assert any(c["split"] == "dev" for c in routine) and any(c["split"] == "holdout" for c in routine)
    assert any(c["split"] == "dev" for c in traps) and any(c["split"] == "holdout" for c in traps)

    # Verify real Milestone 1 resolve_bipartite_pass achieves >= 99% shortlist recall across 35 positive edits
    shortlist_hits = 0
    for c in routine:
        target = c["target"]
        b_snaps = {}
        true_cid = None
        for cand in c["candidates"]:
            el = cand["element"]
            if cand["is_true_match"]:
                true_cid = el["id"]
            b_snaps[el["id"]] = CanonicalSnapshotRecord(
                canonical_id=el["id"],
                rhino_object_guid=el["id"],
                geometry_type=el["geometry_type"],
                layer_path=f"{el['subsystem']}::{el['role']}",
                shape=ShapeMetrics(
                    bbox_min=tuple(el["bbox_min"]),
                    bbox_max=tuple(el["bbox_max"]),
                    area=el["area_m2"],
                    volume=el["volume_m3"],
                ),
                subsystem=el["subsystem"],
                role=el["role"],
                material_intent=el["material_intent"],
            )
        a_snap = CanonicalSnapshotRecord(
            canonical_id=target["id"],
            rhino_object_guid=target["id"],
            geometry_type=target["geometry_type"],
            layer_path=f"{target['subsystem']}::{target['role']}",
            shape=ShapeMetrics(
                bbox_min=tuple(target["bbox_min"]),
                bbox_max=tuple(target["bbox_max"]),
                area=target["area_m2"],
                volume=target["volume_m3"],
            ),
            subsystem=target["subsystem"],
            role=target["role"],
            material_intent=target["material_intent"],
        )
        p3 = resolve_bipartite_pass(b_snaps, {a_snap.rhino_object_guid: a_snap})
        recovered = (
            [mc.before_canonical_id for mc in p3.unresolved[0].shortlist.get(a_snap.rhino_object_guid, [])]
            if p3.unresolved
            else ([p3.outcomes[0].before_canonical_id] if p3.outcomes else [])
        )
        if true_cid in recovered:
            shortlist_hits += 1

        # Spot-render sample PNGs on dev/holdout boundary
        if c["case_id"] in ("R01", "R18"):
            img = render_three_view_diff_png(
                title=c["case_id"],
                target_shape=a_snap.shape,
                candidate_shapes=[(cand["label"], b_snaps[cand["element"]["id"]].shape) for cand in c["candidates"]],
            )
            assert img is not None and len(img.data) > 500

    assert (shortlist_hits / len(routine)) >= 0.99, f"Shortlist recall dropped: {shortlist_hits}/{len(routine)}"


def test_pairwise_delta_features_and_gemini_total_token_parsing() -> None:
    import httpx
    from rook.decisions import GeminiDecisionProvider, adjudicate_unresolved_clusters
    from rook.reconcile import CanonicalSnapshotRecord, MatchCandidate, ShapeMetrics
    from rook.reconcile.models import ReconcileReport, UnresolvedCluster

    # Verify total_input_tokens / total_output_tokens parsing on GeminiDecisionProvider
    seen_states: list[dict] = []

    def handler(req: httpx.Request) -> httpx.Response:
        import json as _j
        body = _j.loads(req.content.decode("utf-8"))
        q_id = next(iter(body["questions"].keys()))
        for part in body["input"]:
            if part["type"] == "text":
                seen_states.append(_j.loads(part["text"]))
        if q_id == "is_continuation":
            return httpx.Response(
                200,
                json={
                    "usage": {"total_tokens": 200, "total_input_tokens": 200, "total_output_tokens": 0},
                    "answers": {
                        "is_continuation": {
                            "noul": 0.97,
                        }
                    },
                },
            )
        return httpx.Response(
            200,
            json={
                "usage": {"total_tokens": 355, "total_input_tokens": 355, "total_output_tokens": 0},
                "answers": {
                    "correspondence": {
                        "choice": "C1",
                        "probabilities": {"C1": 0.99, "ESCALATE": 0.01},
                    }
                },
            },
        )

    b_rec = CanonicalSnapshotRecord(
        canonical_id="00000000-0000-0000-0000-000000000011",
        rhino_object_guid="00000000-0000-0000-0000-000000000011",
        role="VaultRib",
        subsystem="SW",
        shape=ShapeMetrics((0, 0, 59), (4, 1, 60), area=10.0, volume=2.0),
    )
    a_rec = CanonicalSnapshotRecord(
        canonical_id="00000000-0000-0000-0000-000000000022",
        rhino_object_guid="00000000-0000-0000-0000-000000000022",
        role="VaultRib",
        subsystem="SW",
        shape=ShapeMetrics((0.02, 0, 59), (3.95, 1, 60), area=9.8, volume=1.95),
    )
    rep = ReconcileReport(
        unresolved=[
            UnresolvedCluster(
                after_uuids=(a_rec.rhino_object_guid,),
                before_canonical_ids=(b_rec.canonical_id,),
                kind="ambiguous_shift",
                reason="test",
                shortlist={a_rec.rhino_object_guid: [MatchCandidate(b_rec.canonical_id, 0.2, 0.8, 0.9, 0.02, 0.03, "c")]},
            )
        ]
    )
    with GeminiDecisionProvider(api_key="AIzaTest", transport=httpx.MockTransport(handler)) as g:
        res = adjudicate_unresolved_clusters(rep, [b_rec], [a_rec], provider=g, render_images=False)
    assert res.total_input_tokens == 555
    assert res.total_output_tokens == 0
    assert seen_states and "centroid_dist_m" in seen_states[0]["candidates"][0]
    assert seen_states[0]["candidates"][0]["bboxes_overlap_3d"] is True
    assert seen_states[0]["candidates"][0]["vol_ratio"] is not None
    assert seen_states[0]["candidates"][0]["bbox_iou"] > 0.9


def test_ring2_eval_payloads_have_no_ground_truth_leakage() -> None:
    import importlib.util
    import json
    import pathlib

    script_path = pathlib.Path(__file__).resolve().parents[2] / "scripts" / "eval_ring2_decisions.py"
    fixture_path = pathlib.Path(__file__).resolve().parent / "fixtures" / "ring2_nordic_eval_v1.json"
    spec = importlib.util.spec_from_file_location("eval_ring2_decisions_mod", script_path)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)

    data = json.loads(fixture_path.read_text(encoding="utf-8"))
    forbidden = (
        "routine_correspondence",
        "adversarial_trap",
        "cold_start_flange_trim_rejoin",
        "symmetric_bay_jump",
        "neighbor_wrong_aspect",
        "bay2_2to1_field_note",
        "role_swap_",
    )
    for case in data["cases"]:
        st, _qs = mod.prepare_case_payload(case)
        canon = st.canonical_json()
        assert case["case_id"] not in st.state
        for tok in forbidden:
            assert tok not in canon, f"Leaked {tok!r} into {case['case_id']} payload"


def test_malformed_json_nan_null_fail_closed() -> None:
    import httpx
    import math
    from rook.decisions import GeminiDecisionProvider, StructuredFallbackProvider
    from rook.decisions._adapter_utils import parse_system1_answer

    # 1. HTTP 200 HTML / non-dict root must fail closed without crashing evaluate_many
    def html_handler(_req: httpx.Request) -> httpx.Response:
        return httpx.Response(200, text="<html>502 Bad Gateway disguised as 200</html>")

    def list_handler(_req: httpx.Request) -> httpx.Response:
        return httpx.Response(200, json=["unexpected_root_array"])

    q = ChoiceQuestion(id="q", instructions="Pick", options=("C1", "NEW_ELEMENT"))
    st = DecisionState(state={"x": 1})
    for h in (html_handler, list_handler):
        with GeminiDecisionProvider(api_key="AIzaTest", transport=httpx.MockTransport(h)) as g:
            res = g.evaluate_many([(st, (q,))])[0]
        assert res.calibrated is False
        assert res.answers["q"].selected is None
        assert res.answers["q"].error is not None

    # 2. Null / NaN in parsed answers and StructuredFallback never become 1.0 or raise
    noul_bad = parse_system1_answer(
        NoulQuestion(id="n", instructions="Aligned?"),
        {"noul": None},
        provider_id="gemini_decision",
        model_id="gemini-decision-2",
        score_scale_is_unit=True,
        latency_ms=1.0,
        input_tokens=0,
        output_tokens=0,
    )
    assert noul_bad.calibrated is False and noul_bad.error == "invalid_noul"

    box_nan = parse_system1_answer(
        BoxQuestion(id="b", instructions="Box?"),
        {"box": {"top": float("nan"), "bottom": 0.5, "left": 0.1, "right": 0.9}},
        provider_id="gemini_decision",
        model_id="gemini-decision-2",
        score_scale_is_unit=True,
        latency_ms=1.0,
        input_tokens=0,
        output_tokens=0,
    )
    assert box_nan.calibrated is False and box_nan.error == "invalid_box"

    fb = StructuredFallbackProvider(
        model="openai/gpt-4o-mini",
        api_key="sk-test",
        completion_fn=lambda **_kw: {
            "choices": [{"message": {"content": '{"q":{"selected":"C1","confidence":null}}'}}],
            "usage": {"prompt_tokens": 10, "completion_tokens": 5},
        },
    )
    fb_res = fb.evaluate(st, (q,))
    assert fb_res.calibrated is False
    assert math.isfinite(fb_res.answers["q"].probability) and fb_res.answers["q"].probability == 0.5

    ece = compute_ece([float("nan"), 0.9], [False, True])
    assert math.isfinite(ece) and 0.0 <= ece <= 1.0

    # 3. Unexpected exception inside primary fails closed in FallbackDecisionProvider
    class _BoomPrimary:
        provider_id = "gemini_decision"
        model_id = "gemini-decision-2"
        calibrated = True
        calibration_profile = get_calibration_profile("gemini_decision")

        def evaluate(self, state, questions):
            raise RuntimeError("boom AIzaSecretKey1234567890123")

        def close(self):
            pass

    wrapped = FallbackDecisionProvider(_BoomPrimary(), None)
    boom_res = wrapped.evaluate(st, (q,))
    assert boom_res.calibrated is False
    assert boom_res.degraded_from == "gemini_decision"
    assert "AIzaSecretKey" not in (boom_res.answers["q"].error or "")


def test_config_secret_repr_and_byok_fallback_matching() -> None:
    cfg = DecisionConfig(
        preference="structured_fallback",
        gemini_api_key="AIzaSuperSecret1234567890123",
        typesafe_api_key="ts_super_secret_key_9999",
        fallback_model="openai/gpt-4o-mini",
        fallback_api_key="sk-supersecretkey1234567890",
    )
    rep = repr(cfg)
    assert "AIzaSuperSecret" not in rep
    assert "ts_super_secret" not in rep
    assert "sk-supersecret" not in rep
    assert cfg.resolve_provider_chain({}) == ("structured_fallback", None)

    # Mismatched provider key in env must NOT pass as usable OpenAI fallback auth
    mismatch_cfg = DecisionConfig(preference="structured_fallback", fallback_model="openai/gpt-4o-mini")
    assert mismatch_cfg.resolve_provider_chain({"GEMINI_API_KEY": "AIzaOnlyGemini12345678901"}) == (None, None)

    # Matching OPENAI_API_KEY populates fallback_api_key and clamps invalid timeout
    oai_cfg = DecisionConfig.from_env({"OPENAI_API_KEY": "sk-oai1234567890123456", "ROOK_DECISION_TIMEOUT_S": "-5"})
    assert oai_cfg.fallback_model == "openai/gpt-4o-mini"
    assert oai_cfg.fallback_api_key == "sk-oai1234567890123456"
    assert oai_cfg.timeout_seconds == 0.5
    assert oai_cfg.resolve_provider_chain({"OPENAI_API_KEY": "sk-oai1234567890123456"}) == (
        "structured_fallback",
        None,
    )


def test_adjudicator_order_independent_consumed_ids_and_balanced_topo() -> None:
    from rook.decisions import adjudicate_unresolved_clusters, render_three_view_diff_png
    from rook.reconcile import CanonicalSnapshotRecord, MatchCandidate, ShapeMetrics
    from rook.reconcile.models import ReconcileReport, UnresolvedCluster

    b1 = CanonicalSnapshotRecord("cid-b1", "cid-b1", role="VaultRib", shape=ShapeMetrics((0, 0, 0), (1, 1, 1)))
    b2 = CanonicalSnapshotRecord("cid-b2", "cid-b2", role="VaultRib", shape=ShapeMetrics((5, 0, 0), (6, 1, 1)))
    a1 = CanonicalSnapshotRecord("uid-a1", "uid-a1", role="VaultRib", shape=ShapeMetrics((0.1, 0, 0), (1.1, 1, 1)))
    a2 = CanonicalSnapshotRecord("uid-a2", "uid-a2", role="VaultRib", shape=ShapeMetrics((5.0, 0, 0), (6.0, 1, 1)))

    # Balanced 2:2 cluster where a1 comes first (needs_confirmation) and a2 auto-merges -> cid-b2
    rep = ReconcileReport(
        unresolved=[
            UnresolvedCluster(
                after_uuids=(a1.rhino_object_guid, a2.rhino_object_guid),
                before_canonical_ids=(b1.canonical_id, b2.canonical_id),
                kind="symmetric_cluster",
                reason="symmetric_2x2",
                shortlist={
                    a1.rhino_object_guid: [MatchCandidate(b1.canonical_id, 0.5, 0.5, 0.5, 0.1, 0.1, "s")],
                    a2.rhino_object_guid: [MatchCandidate(b2.canonical_id, 0.9, 0.9, 0.9, 0.0, 0.0, "s")],
                },
            )
        ]
    )

    class _OrderedProvider:
        provider_id = "gemini_decision"
        model_id = "gemini-decision-2"
        calibrated = True
        calibration_profile = get_calibration_profile("gemini_decision")

        def evaluate_many(self, items, *, max_concurrency=4):
            out = []
            for idx, (_st, qs) in enumerate(items):
                q = qs[0]
                if q.id == "is_continuation":
                    ans = DecisionAnswer(q.id, "noul", True, 0.97, 0.94, distribution={"true": 0.97, "false": 0.03}, calibrated=True, provider_id=self.provider_id)
                elif idx == 0:
                    ans = DecisionAnswer(q.id, "choice", "C1", 0.70, 0.20, calibrated=True, provider_id=self.provider_id)
                else:
                    ans = DecisionAnswer(q.id, "choice", "C1", 0.99, 0.96, calibrated=True, provider_id=self.provider_id)
                out.append(DecisionBatchResult({q.id: ans}, self.provider_id, self.model_id, True))
            return out

    res = adjudicate_unresolved_clusters(rep, [b1, b2], [a1, a2], provider=_OrderedProvider(), render_images=False)
    assert len(res.auto_accepted) == 1 and res.auto_accepted[0].before_canonical_id == b2.canonical_id
    assert len(res.report.unresolved) == 1
    # Crucial invariant: cid-b2 was auto-merged for a2 so it must NOT remain in a1's UnresolvedCluster
    assert res.report.unresolved[0].before_canonical_ids == (b1.canonical_id,)
    # Balanced 2:2 is not tagged as a cardinality-changing topology event
    assert res.confirmations[0].is_topology_change is False

    # Distant Revit datum must not distort diff renderer
    png = render_three_view_diff_png(
        title="Distant datum",
        target_shape=a1.shape,
        candidate_shapes=[("C1", b1.shape)],
        revit_datums={"Roof": 120.0, "Terrace": 0.5},
    )
    assert png is not None and len(png.data) > 500


def test_diff_renderer_skips_context_inside_panel_border_margin() -> None:
    from rook.decisions import render_three_view_diff_png
    from rook.reconcile import ShapeMetrics

    # Reproduce Wave 1 dense-scene regression: context shapes sitting inside the 2px
    # panel margin used to pass `cx1 < px0` and invert `x1 < x0` when clamped inward.
    focus = ShapeMetrics((0.0, 0.0, 0.0), (1.0, 1.0, 1.0))
    context = [
        ShapeMetrics((x * 0.05, y * 0.05, z * 0.05), (x * 0.05 + 0.01, y * 0.05 + 0.01, z * 0.05 + 0.01))
        for x in (-40, -20, -10, -5, -4, -3, -2, 20, 21, 22, 23, 24, 25, 30, 60)
        for y in (-20, -4, -3, -2, 20, 23, 24, 25, 40)
        for z in (-10, 0, 24, 40)
    ]
    png = render_three_view_diff_png(
        title="Border Margin Contexts",
        target_shape=focus,
        candidate_shapes=[],
        context_shapes=context,
    )
    assert png is not None and len(png.data) > 500


def test_wave5a_noul_criteria_wire_formats_thread_pool_and_concurrency() -> None:
    import json
    from concurrent.futures import ThreadPoolExecutor
    import httpx
    from rook.decisions import StructuredFallbackProvider
    from rook.decisions._adapter_utils import ThreadLocalHttpClientPool, build_questions_wire_payload
    from rook.decisions.provider import DEFAULT_MAX_CONCURRENCY

    assert DEFAULT_MAX_CONCURRENCY == 8

    # Validation rejects blank criteria strings
    with pytest.raises(ValueError):
        NoulQuestion(id="q", instructions="Ok?", true_criteria="   ")
    with pytest.raises(ValueError):
        NoulQuestion(id="q", instructions="Ok?", false_criteria="")

    q_full = NoulQuestion(id="arch", instructions="Valid?", true_criteria="Solid", false_criteria="Debris")
    q_half = NoulQuestion(id="half", instructions="Half?", true_criteria="Yes rule")
    q_plain = NoulQuestion(id="plain", instructions="Plain?")

    ts_wire = build_questions_wire_payload([q_full, q_half, q_plain], noul_criteria_format="typesafe")
    assert ts_wire["arch"]["criteria"] == {"true": "Solid", "false": "Debris"}
    assert ts_wire["half"]["criteria"] == {"true": "Yes rule"}
    assert "criteria" not in ts_wire["plain"]

    gm_wire = build_questions_wire_payload([q_full, q_half, q_plain], noul_criteria_format="gemini")
    assert gm_wire["arch"]["criteria"] == {"true_description": "Solid", "false_description": "Debris"}
    assert gm_wire["half"]["criteria"] == {"true_description": "Yes rule"}
    assert "criteria" not in gm_wire["plain"]

    with pytest.raises(ValueError, match="Unsupported noul_criteria_format"):
        build_questions_wire_payload([q_full], noul_criteria_format="unknown")  # type: ignore[arg-type]

    # StructuredFallbackProvider emits criteria in prompt and honors max_concurrency
    seen_prompt: list[str] = []

    def fake_completion(**kwargs):
        seen_prompt.append(kwargs["messages"][0]["content"][0]["text"])
        return {
            "choices": [{"message": {"content": json.dumps({"arch": {"selected": True, "probability_yes": 0.9}})}}],
        }

    fb = StructuredFallbackProvider(
        model="gemini/gemini-2.5-flash-lite",
        api_key="AIzaFallback",
        max_concurrency=6,
        completion_fn=fake_completion,
    )
    assert fb.max_concurrency == 6
    fb.evaluate(DecisionState(state={"x": 1}), [q_full])
    assert '"criteria":{"false":"Debris","true":"Solid"}' in seen_prompt[0]

    # ThreadLocalHttpClientPool: bounded concurrent lease + cross-call reuse when transport=None
    import threading

    pool = ThreadLocalHttpClientPool(timeout_seconds=5.0, max_concurrency=8, transport=None)
    barrier = threading.Barrier(2, timeout=2.0)

    def _borrow_both(_idx: int) -> int:
        with pool.lease() as c:
            barrier.wait()
            return id(c)

    with ThreadPoolExecutor(max_workers=2) as ex:
        c_ids = list(ex.map(_borrow_both, range(2)))
    assert len(set(c_ids)) == 2
    assert len(pool._clients) == 2
    # Next sequential lease reuses an idle client instead of leaking a 3rd client
    with pool.lease() as reused:
        assert id(reused) in set(c_ids)
    assert len(pool._clients) == 2
    tracked = list(pool._clients)
    pool.close()
    assert all(c.is_closed for c in tracked)
    with pytest.raises(RuntimeError, match="closed"):
        pool.get()

    # End-to-end provider wire format assertions via MockTransport
    from rook.decisions import GeminiDecisionProvider, TypeSafeJevProvider

    ts_seen: list[dict] = []
    gm_seen: list[dict] = []

    def _ts_handler(req: httpx.Request) -> httpx.Response:
        ts_seen.append(json.loads(req.content.decode("utf-8")))
        return httpx.Response(200, json={"answers": {"arch": {"noul": 0.9}}, "usage": {"input_tokens": 5, "output_tokens": 1}})

    def _gm_handler(req: httpx.Request) -> httpx.Response:
        gm_seen.append(json.loads(req.content.decode("utf-8")))
        return httpx.Response(200, json={"answers": {"arch": {"noul": 0.9}}, "usage": {"input_tokens": 5, "output_tokens": 1}})

    with TypeSafeJevProvider(api_key="ts-key", transport=httpx.MockTransport(_ts_handler)) as ts_p:
        ts_p.evaluate(DecisionState(state={"x": 1}), [q_full])
    with GeminiDecisionProvider(api_key="gm-key", transport=httpx.MockTransport(_gm_handler)) as gm_p:
        gm_p.evaluate(DecisionState(state={"x": 1}), [q_full])
    assert ts_seen[0]["questions"]["arch"]["criteria"] == {"true": "Solid", "false": "Debris"}
    assert gm_seen[0]["questions"]["arch"]["criteria"] == {"true_description": "Solid", "false_description": "Debris"}

    # Custom MockTransport shares one client instance
    mock_transport = httpx.MockTransport(lambda req: httpx.Response(200, json={}))
    shared_pool = ThreadLocalHttpClientPool(timeout_seconds=5.0, max_concurrency=4, transport=mock_transport)
    with ThreadPoolExecutor(max_workers=2) as ex:
        s_ids = list(ex.map(lambda _: id(shared_pool.get()), range(2)))
    assert len(set(s_ids)) == 1
    shared_pool.close()

    # ROOK_DECISION_MAX_CONCURRENCY propagates through create_decision_provider -> FallbackDecisionProvider
    prov = create_decision_provider(
        env={
            "ROOK_DECISION_PROVIDER": "auto",
            "GEMINI_API_KEY": "AIzaEnvKey1234567890",
            "ROOK_DECISION_MAX_CONCURRENCY": "6",
        }
    )
    assert prov is not None
    assert prov.max_concurrency == 6
    prov.close()


def test_wave6a_decoupled_intake_calibration_and_fail_closed_validation() -> None:
    from rook.decisions import (
        DEFAULT_CALIBRATION_PROFILES,
        DecisionAnswer,
        GeminiDecisionProvider,
        ProviderCalibrationProfile,
        TypeSafeJevProvider,
        evaluate_tagging_policy,
        get_calibration_profile,
    )

    # Optional trailing defaults stay None for custom profiles
    custom = ProviderCalibrationProfile(
        provider_id="custom",
        model_id="m",
        calibrated=True,
        tau_auto=0.90,
        tau_review=0.50,
        delta_auto=0.80,
    )
    assert custom.intake_tau_auto is None
    assert custom.intake_delta_auto is None

    # Correspondence thresholds stay untouched while intake thresholds are decoupled
    jev = DEFAULT_CALIBRATION_PROFILES["typesafe_jev"]
    gem = DEFAULT_CALIBRATION_PROFILES["gemini_decision"]
    fb = DEFAULT_CALIBRATION_PROFILES["structured_fallback"]
    unk = get_calibration_profile("does_not_exist")
    assert (jev.tau_auto, jev.delta_auto, jev.intake_tau_auto, jev.intake_delta_auto) == (0.95, 0.80, 0.85, 0.70)
    assert (gem.tau_auto, gem.delta_auto, gem.intake_tau_auto, gem.intake_delta_auto) == (0.88, 0.80, 0.82, 0.70)
    assert (fb.intake_tau_auto, fb.intake_delta_auto) == (1.01, 1.01)
    assert (unk.intake_tau_auto, unk.intake_delta_auto) == (1.01, 1.01)

    # Real provider constructors preserve intake_tau_auto/intake_delta_auto through default_profile_with_override
    with TypeSafeJevProvider(api_key="ts-k") as ts_p:
        assert ts_p.calibration_profile.intake_tau_auto == 0.85
        assert ts_p.calibration_profile.intake_delta_auto == 0.70
        assert ts_p.calibration_profile.tau_auto == 0.95
    with GeminiDecisionProvider(api_key="gm-k") as gm_p:
        assert gm_p.calibration_profile.intake_tau_auto == 0.82
        assert gm_p.calibration_profile.intake_delta_auto == 0.70
        assert gm_p.calibration_profile.tau_auto == 0.88

    # evaluate_tagging_policy fails closed on invalid overrides
    good_ans = DecisionAnswer(
        question_id="role",
        question_type="choice",
        selected="Column",
        probability=0.99,
        runner_up_margin=0.98,
        calibrated=True,
    )
    assert evaluate_tagging_policy(good_ans, gem, tau_auto=0.82, delta_auto=0.70) == "tag_auto"
    for bad in (False, True, 0.0, -0.1, 1.01, float("nan"), float("inf"), "0.5"):
        assert evaluate_tagging_policy(good_ans, gem, tau_auto=bad, delta_auto=0.70) == "needs_confirmation"  # type: ignore[arg-type]
        assert evaluate_tagging_policy(good_ans, gem, tau_auto=0.82, delta_auto=bad) == "needs_confirmation"  # type: ignore[arg-type]


