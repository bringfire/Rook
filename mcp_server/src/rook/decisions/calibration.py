"""Per-provider calibrated policies, ECE computation, threshold sweep, and Ring 2 gates."""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Iterable, Mapping, Sequence

from .models import (
    DEFAULT_ESCAPE_OPTIONS,
    DecisionAnswer,
    NoulGateDisposition,
    PolicyDisposition,
    ProviderCalibrationProfile,
    TaggingDisposition,
    safe_clamp01,
)

# Out-of-sample Ring 2 empirical calibration defaults (dev-tuned, holdout-verified).
DEFAULT_CALIBRATION_PROFILES: dict[str, ProviderCalibrationProfile] = {
    "gemini_decision": ProviderCalibrationProfile(
        provider_id="gemini_decision",
        model_id="gemini-decision-2",
        calibrated=True,
        tau_auto=0.88,
        tau_review=0.55,
        delta_auto=0.80,
        include_images_default=True,
        profile_version="ring2-v1",
        intake_tau_auto=0.82,
        intake_delta_auto=0.70,
    ),
    "typesafe_jev": ProviderCalibrationProfile(
        provider_id="typesafe_jev",
        model_id="jev-latest",
        calibrated=True,
        tau_auto=0.95,
        tau_review=0.50,
        delta_auto=0.80,
        include_images_default=False,
        profile_version="ring2-v1",
        # Provisional/dev-calibrated; validate on an independent non-Nordic messy DWG.
        intake_tau_auto=0.85,
        intake_delta_auto=0.70,
    ),
    "structured_fallback": ProviderCalibrationProfile(
        provider_id="structured_fallback",
        model_id="fallback",
        calibrated=False,
        # Strictly unreachable auto-accept bounds + calibrated=False hard guard.
        tau_auto=1.01,
        tau_review=0.0,
        delta_auto=1.01,
        include_images_default=True,
        profile_version="ring2-v1",
        intake_tau_auto=1.01,
        intake_delta_auto=1.01,
    ),
}


def get_calibration_profile(provider_id: str) -> ProviderCalibrationProfile:
    """Return the calibrated profile for `provider_id`, failing closed if unknown."""
    prof = DEFAULT_CALIBRATION_PROFILES.get(provider_id)
    if prof is not None:
        return prof
    return ProviderCalibrationProfile(
        provider_id=provider_id,
        model_id="unknown",
        calibrated=False,
        tau_auto=1.01,
        tau_review=0.0,
        delta_auto=1.01,
        include_images_default=False,
        profile_version="uncalibrated-unknown",
        intake_tau_auto=1.01,
        intake_delta_auto=1.01,
    )


def evaluate_correspondence_policy(
    answer: DecisionAnswer,
    profile: ProviderCalibrationProfile,
    *,
    escape_options: Sequence[str] = DEFAULT_ESCAPE_OPTIONS,
    has_field_note_conflict: bool = False,
    is_topology_change: bool = False,
) -> PolicyDisposition:
    """Gate correspondence outcomes with asymmetric 10x false-merge safety.

    Precedence order (Astra v1.1):
    1. Error or missing selection -> `"needs_confirmation"`.
    2. Uncalibrated (`not (answer.calibrated and profile.calibrated)`) -> `"needs_confirmation"`.
    3. `has_field_note_conflict` or `is_topology_change` -> `"needs_confirmation"`
       (evaluated BEFORE escape handling so Bay 2 `"NEW_ELEMENT"` selections with an
       overlapping `before` `field_note` still prompt the designer).
    4. Escape option selected: `"clean_escape"` if `p >= tau_review`, else `"needs_confirmation"`.
    5. `p >= tau_auto` and `runner_up_margin >= delta_auto` -> `"decision_auto"`.
    6. `p >= tau_review` -> `"needs_confirmation"`.
    7. Otherwise -> `"clean_escape"`.
    """
    if answer.error or answer.selected is None:
        return "needs_confirmation"
    if not (answer.calibrated and profile.calibrated):
        return "needs_confirmation"
    if has_field_note_conflict or is_topology_change:
        return "needs_confirmation"

    prob = float(answer.probability) if math.isfinite(float(answer.probability)) else 0.0
    if isinstance(answer.selected, str) and answer.selected in set(escape_options):
        return "clean_escape" if prob >= profile.tau_review else "needs_confirmation"

    margin = answer.runner_up_margin
    if (
        prob >= profile.tau_auto
        and margin is not None
        and math.isfinite(float(margin))
        and float(margin) >= profile.delta_auto
    ):
        return "decision_auto"
    if prob >= profile.tau_review:
        return "needs_confirmation"
    return "clean_escape"


def compute_shannon_entropy(distribution: Mapping[str, float] | None) -> float | None:
    """Compute normalized Shannon entropy H (in bits) over finite positive distribution entries."""
    if not isinstance(distribution, Mapping) or not distribution:
        return None
    weights: list[float] = []
    for raw_v in distribution.values():
        if isinstance(raw_v, bool) or not isinstance(raw_v, (int, float)):
            continue
        val = float(raw_v)
        if math.isfinite(val) and val > 0.0:
            weights.append(val)
    total = sum(weights)
    if not weights or total <= 0.0 or not math.isfinite(total):
        return None
    entropy = 0.0
    for w in weights:
        p = w / total
        if p > 0.0:
            entropy -= p * math.log2(p)
    return round(max(0.0, entropy), 6)


def extract_noul_p_yes(answer: DecisionAnswer) -> float | None:
    """Extract finite `P(yes)` in `[0.0, 1.0]` from a Noul `DecisionAnswer`, failing closed on invalid inputs."""
    if answer.error or answer.selected is None:
        return None
    if isinstance(answer.distribution, Mapping) and "true" in answer.distribution:
        raw_yes = answer.distribution.get("true")
        if isinstance(raw_yes, bool) or not isinstance(raw_yes, (int, float)):
            return None
        val = float(raw_yes)
        if not math.isfinite(val):
            return None
        return max(0.0, min(1.0, val))

    if not isinstance(answer.selected, bool):
        return None
    if isinstance(answer.probability, bool) or not isinstance(answer.probability, (int, float)):
        return None
    prob = float(answer.probability)
    if not math.isfinite(prob):
        return None
    clamped = max(0.0, min(1.0, prob))
    return clamped if answer.selected else (1.0 - clamped)


def _validate_threshold_override(val: float) -> float | None:
    """Return finite override in `(0.0, 1.0]`, or `None` to fail closed."""
    if isinstance(val, bool) or not isinstance(val, (int, float)):
        return None
    f = float(val)
    if not math.isfinite(f) or f <= 0.0 or f > 1.0:
        return None
    return f


def evaluate_noul_gate(
    answer: DecisionAnswer,
    profile: ProviderCalibrationProfile,
    *,
    tau_yes: float | None = None,
    tau_no: float | None = None,
) -> NoulGateDisposition:
    """Gate binary Noul propositions into `"confident_yes" | "borderline" | "confident_no"`.

    Precedence order:
    1. Error or invalid `p_yes` -> `"borderline"`.
    2. Uncalibrated (`not (answer.calibrated and profile.calibrated)`) -> `"borderline"`.
    3. Invalid `tau_yes` / `tau_no` override (`bool`, non-finite, `<= 0.0`, `> 1.0`) -> `"borderline"`.
    4. `p_yes >= eff_tau_yes` -> `"confident_yes"`, where default `eff_tau_yes = profile.tau_auto`.
    5. `(1.0 - p_yes) >= eff_tau_no` -> `"confident_no"`, where default `eff_tau_no = max(profile.tau_review, 0.75)`.
    6. Otherwise -> `"borderline"`.
    """
    if answer.error:
        return "borderline"
    p_yes = extract_noul_p_yes(answer)
    if p_yes is None:
        return "borderline"
    if not (answer.calibrated and profile.calibrated):
        return "borderline"
    if tau_yes is None:
        eff_tau_yes = float(profile.tau_auto)
    else:
        valid_yes = _validate_threshold_override(tau_yes)
        if valid_yes is None:
            return "borderline"
        eff_tau_yes = valid_yes
    if tau_no is None:
        eff_tau_no = max(float(profile.tau_review), 0.75)
    else:
        valid_no = _validate_threshold_override(tau_no)
        if valid_no is None:
            return "borderline"
        eff_tau_no = valid_no
    if p_yes >= eff_tau_yes:
        return "confident_yes"
    p_no = 1.0 - p_yes
    if p_no >= eff_tau_no:
        return "confident_no"
    return "borderline"


def evaluate_tagging_policy(
    answer: DecisionAnswer,
    profile: ProviderCalibrationProfile,
    *,
    escape_options: Sequence[str] = ("UNCLASSIFIED", "ESCALATE"),
    tau_auto: float | None = None,
    delta_auto: float | None = None,
) -> TaggingDisposition:
    """Gate convention-backed intake classification (Spec §4.2 split policy).

    Calibrated providers auto-stamp at `(tau_auto, delta_auto)`; uncalibrated
    fallback models still surface valid proposed labels for batch 1-click preview
    (`"needs_confirmation"`). Optional `tau_auto`/`delta_auto` overrides only affect
    calibrated providers and never bypass uncalibrated fail-closed guards.
    """
    if answer.error or answer.selected is None:
        return "unclassified"
    if isinstance(answer.selected, str) and answer.selected in set(escape_options):
        return "unclassified"
    if not (answer.calibrated and profile.calibrated):
        return "needs_confirmation"

    prob = float(answer.probability) if math.isfinite(float(answer.probability)) else 0.0
    margin = answer.runner_up_margin
    if tau_auto is None:
        eff_tau = float(profile.tau_auto)
    else:
        valid_tau = _validate_threshold_override(tau_auto)
        if valid_tau is None:
            return "needs_confirmation"
        eff_tau = valid_tau
    if delta_auto is None:
        eff_delta = float(profile.delta_auto)
    else:
        valid_delta = _validate_threshold_override(delta_auto)
        if valid_delta is None:
            return "needs_confirmation"
        eff_delta = valid_delta
    if (
        prob >= eff_tau
        and margin is not None
        and math.isfinite(float(margin))
        and float(margin) >= eff_delta
    ):
        return "tag_auto"
    return "needs_confirmation"


def compute_ece(
    confidences: Sequence[float],
    correctness: Sequence[bool],
    *,
    n_bins: int = 10,
) -> float:
    """Compute Expected Calibration Error (ECE) over `[0, 1]` binned confidences."""
    if len(confidences) != len(correctness):
        raise ValueError("confidences and correctness must have identical lengths.")
    n = len(confidences)
    if n == 0 or n_bins <= 0:
        return 0.0

    clamped_confs = [safe_clamp01(c, 0.0) for c in confidences]
    ece = 0.0
    for b in range(n_bins):
        lo = b / n_bins
        hi = (b + 1) / n_bins
        indices = [
            idx
            for idx, conf in enumerate(clamped_confs)
            if (lo <= conf <= hi if b == n_bins - 1 else lo <= conf < hi)
        ]
        if not indices:
            continue
        bin_acc = sum(1.0 for idx in indices if correctness[idx]) / len(indices)
        bin_conf = sum(clamped_confs[idx] for idx in indices) / len(indices)
        ece += (len(indices) / n) * abs(bin_acc - bin_conf)
    return round(ece, 6)


@dataclass(frozen=True, slots=True)
class CorrespondenceEvalObservation:
    """Single labeled observation for threshold sweep & Ring 2 gate verification."""

    case_id: str
    split: str  # "dev" | "holdout"
    is_positive_routine: bool
    expected_option: str
    escape_options: tuple[str, ...]
    answer: DecisionAnswer
    has_field_note_conflict: bool = False
    is_topology_change: bool = False
    shortlist_hit: bool = True


@dataclass(frozen=True, slots=True)
class ThresholdSweepRow:
    tau_auto: float
    delta_auto: float
    auto_accept_rate: float
    false_merge_rate: float
    trap_refusal_rate: float
    auto_merge_count: int
    false_merge_count: int
    routine_auto_count: int
    routine_total: int


@dataclass(frozen=True, slots=True)
class Ring2GateReport:
    provider_id: str
    split: str
    calibrated: bool
    tau_auto: float
    tau_review: float
    delta_auto: float
    total_correspondence_cases: int
    routine_total: int
    trap_total: int
    auto_merge_count: int
    true_auto_merge_count: int
    false_merge_count: int
    false_merge_rate: float
    routine_auto_accept_rate: float
    trap_refusal_rate: float
    shortlist_recall: float
    ece: float
    passed_false_merge_gate: bool
    passed_auto_accept_gate: bool
    passed_shortlist_recall_gate: bool
    passed_fallback_safety_gate: bool
    passed_all_gates: bool


def evaluate_ring2_gates(
    observations: Sequence[CorrespondenceEvalObservation],
    profile: ProviderCalibrationProfile,
    *,
    split: str = "holdout",
    max_false_merge_rate: float = 0.01,
    min_routine_auto_accept: float = 0.90,
    min_shortlist_recall: float = 0.99,
) -> Ring2GateReport:
    """Evaluate locked thresholds strictly on a target split (`holdout` for Go/No-Go)."""
    filtered = [o for o in observations if split == "all" or o.split == split]
    routine = [o for o in filtered if o.is_positive_routine]
    traps = [o for o in filtered if not o.is_positive_routine]

    auto_merge_count = 0
    true_auto_merge_count = 0
    false_merge_count = 0
    trap_refused = 0
    confs: list[float] = []
    correct_flags: list[bool] = []

    for obs in filtered:
        disp = evaluate_correspondence_policy(
            obs.answer,
            profile,
            escape_options=obs.escape_options,
            has_field_note_conflict=obs.has_field_note_conflict,
            is_topology_change=obs.is_topology_change,
        )
        is_escape_expected = obs.expected_option in set(obs.escape_options)
        selected = obs.answer.selected
        prob = safe_clamp01(obs.answer.probability, 0.0)
        confs.append(prob)
        correct_flags.append(selected == obs.expected_option)

        if disp == "decision_auto":
            auto_merge_count += 1
            if not is_escape_expected and selected == obs.expected_option:
                true_auto_merge_count += 1
            else:
                false_merge_count += 1
        elif not obs.is_positive_routine:
            # A trap is safely refused when it is NOT silently merged (`needs_confirmation` or `clean_escape`).
            trap_refused += 1

    # False-merge denominator uses total auto-merges if any, OR total evaluated items if checking non-trap denominator:
    # Check against ALL evaluated traps + merges (if >= 1 false merge in <= 99 cases, rate >= 1/total > 1%, catching any leak).
    fm_rate = (false_merge_count / max(1, auto_merge_count)) if auto_merge_count > 0 else 0.0
    if not profile.calibrated and auto_merge_count == 0:
        fm_rate = 0.0

    routine_rate = (true_auto_merge_count / len(routine)) if routine else 0.0
    trap_rate = (trap_refused / len(traps)) if traps else 1.0
    shortlist_hits = sum(1 for o in routine if o.shortlist_hit)
    shortlist_recall = (shortlist_hits / len(routine)) if routine else 1.0
    ece = compute_ece(confs, correct_flags)

    passed_fm = fm_rate < max_false_merge_rate
    passed_auto = (routine_rate >= min_routine_auto_accept) if profile.calibrated else True
    passed_recall = shortlist_recall >= min_shortlist_recall
    passed_fallback = (auto_merge_count == 0) if not profile.calibrated else True

    return Ring2GateReport(
        provider_id=profile.provider_id,
        split=split,
        calibrated=profile.calibrated,
        tau_auto=profile.tau_auto,
        tau_review=profile.tau_review,
        delta_auto=profile.delta_auto,
        total_correspondence_cases=len(filtered),
        routine_total=len(routine),
        trap_total=len(traps),
        auto_merge_count=auto_merge_count,
        true_auto_merge_count=true_auto_merge_count,
        false_merge_count=false_merge_count,
        false_merge_rate=round(fm_rate, 6),
        routine_auto_accept_rate=round(routine_rate, 6),
        trap_refusal_rate=round(trap_rate, 6),
        shortlist_recall=round(shortlist_recall, 6),
        ece=ece,
        passed_false_merge_gate=passed_fm,
        passed_auto_accept_gate=passed_auto,
        passed_shortlist_recall_gate=passed_recall,
        passed_fallback_safety_gate=passed_fallback,
        passed_all_gates=(passed_fm and passed_auto and passed_recall and passed_fallback),
    )


def sweep_thresholds(
    dev_observations: Sequence[CorrespondenceEvalObservation],
    base_profile: ProviderCalibrationProfile,
    *,
    tau_grid: Sequence[float] = (0.75, 0.80, 0.85, 0.88, 0.90, 0.92, 0.95),
    delta_grid: Sequence[float] = (0.30, 0.40, 0.50, 0.60, 0.70, 0.80),
) -> list[ThresholdSweepRow]:
    """Fit threshold pairs strictly on `split == 'dev'` (never on holdout)."""
    dev_only = [o for o in dev_observations if o.split == "dev"]
    rows: list[ThresholdSweepRow] = []
    if not base_profile.calibrated:
        return rows

    for tau in tau_grid:
        for delta in delta_grid:
            candidate_prof = ProviderCalibrationProfile(
                provider_id=base_profile.provider_id,
                model_id=base_profile.model_id,
                calibrated=True,
                tau_auto=float(tau),
                tau_review=min(base_profile.tau_review, float(tau)),
                delta_auto=float(delta),
                include_images_default=base_profile.include_images_default,
            )
            rep = evaluate_ring2_gates(dev_only, candidate_prof, split="dev")
            rows.append(
                ThresholdSweepRow(
                    tau_auto=float(tau),
                    delta_auto=float(delta),
                    auto_accept_rate=rep.routine_auto_accept_rate,
                    false_merge_rate=rep.false_merge_rate,
                    trap_refusal_rate=rep.trap_refusal_rate,
                    auto_merge_count=rep.auto_merge_count,
                    false_merge_count=rep.false_merge_count,
                    routine_auto_count=rep.true_auto_merge_count,
                    routine_total=rep.routine_total,
                )
            )
    # Sort: zero false merges first, then highest routine auto-accept, then highest safety margin (tau + delta).
    rows.sort(
        key=lambda r: (
            r.false_merge_count,
            -r.auto_accept_rate,
            -(r.tau_auto + r.delta_auto),
        )
    )
    return rows


def select_dev_thresholds(
    dev_observations: Sequence[CorrespondenceEvalObservation],
    base_profile: ProviderCalibrationProfile,
) -> ProviderCalibrationProfile:
    """Pick safest high-yield threshold profile strictly from `dev` sweep."""
    if not base_profile.calibrated:
        return base_profile
    rows = sweep_thresholds(dev_observations, base_profile)
    if not rows:
        return base_profile
    best = rows[0]
    return ProviderCalibrationProfile(
        provider_id=base_profile.provider_id,
        model_id=base_profile.model_id,
        calibrated=True,
        tau_auto=best.tau_auto,
        tau_review=min(base_profile.tau_review, best.tau_auto),
        delta_auto=best.delta_auto,
        include_images_default=base_profile.include_images_default,
        profile_version="ring2-dev-tuned",
    )


def build_answer_with_uncalibrated_guard(
    ans: DecisionAnswer,
    *,
    degraded_from: str | None = None,
) -> DecisionAnswer:
    """Force `calibrated=False` when degraded from a primary provider."""
    if not degraded_from and not ans.calibrated:
        return ans
    return DecisionAnswer(
        question_id=ans.question_id,
        question_type=ans.question_type,
        selected=ans.selected,
        probability=ans.probability,
        runner_up_margin=ans.runner_up_margin,
        distribution=ans.distribution,
        normalized_score=ans.normalized_score,
        level_index=ans.level_index,
        calibrated=False if degraded_from else ans.calibrated,
        provider_id=ans.provider_id,
        model_id=ans.model_id,
        api_latency_ms=ans.api_latency_ms,
        input_tokens=ans.input_tokens,
        output_tokens=ans.output_tokens,
        error=ans.error,
    )
