"""Domain-agnostic composable Micro-Decision Graph runner & telemetry contracts."""

from __future__ import annotations

import time
from dataclasses import dataclass, field
from typing import Any, Callable, Mapping, Sequence

from .calibration import compute_shannon_entropy
from .models import DecisionAnswer, DecisionQuestion, DecisionState, ProviderCalibrationProfile
from .provider import DEFAULT_MAX_CONCURRENCY, DecisionProvider, redact_secrets


@dataclass(frozen=True, slots=True)
class StageAnswerRecord:
    """Evaluated answers and Shannon entropies for one item at one DAG stage."""

    stage_id: str
    answers: Mapping[str, DecisionAnswer]
    entropies_bits: Mapping[str, float | None]
    attached_image: bool = False

    @property
    def answer(self) -> DecisionAnswer | None:
        """Return the primary (sole/first) answer for single-question stages."""
        if not self.answers:
            return None
        return next(iter(self.answers.values()))

    @property
    def entropy_bits(self) -> float | None:
        """Return the primary (sole/first) Shannon entropy in bits."""
        if not self.entropies_bits:
            return None
        return next(iter(self.entropies_bits.values()))


@dataclass(frozen=True, slots=True)
class StageTelemetry:
    """Aggregated probability, margin, entropy, latency, and short-circuit telemetry for a stage."""

    stage_id: str
    question_ids: tuple[str, ...]
    items_evaluated: int
    items_short_circuited: int
    items_halted: int
    mean_p_top1: float | None
    min_p_top1: float | None
    mean_margin: float | None
    mean_entropy_bits: float | None
    wall_latency_ms: float
    api_latency_ms: float
    input_tokens: int
    output_tokens: int
    degraded_calls: int
    images_attached_count: int

    def to_dict(self) -> dict[str, Any]:
        return {
            "stage_id": self.stage_id,
            "question_ids": list(self.question_ids),
            "items_evaluated": self.items_evaluated,
            "items_short_circuited": self.items_short_circuited,
            "items_halted": self.items_halted,
            "mean_p_top1": self.mean_p_top1,
            "min_p_top1": self.min_p_top1,
            "mean_margin": self.mean_margin,
            "mean_entropy_bits": self.mean_entropy_bits,
            "wall_latency_ms": self.wall_latency_ms,
            "api_latency_ms": self.api_latency_ms,
            "input_tokens": self.input_tokens,
            "output_tokens": self.output_tokens,
            "degraded_calls": self.degraded_calls,
            "images_attached_count": self.images_attached_count,
        }


@dataclass(slots=True)
class MicroDecisionItemContext:
    """Mutable per-item execution state passed across stages of a MicroDecisionGraph."""

    item_id: str
    payload: Any
    stage_answers: dict[str, StageAnswerRecord] = field(default_factory=dict)
    halted: bool = False
    halt_stage_id: str | None = None
    halt_reason: str | None = None
    flags: dict[str, Any] = field(default_factory=dict)


BuildItemFn = Callable[
    [MicroDecisionItemContext, Sequence[MicroDecisionItemContext]],
    tuple[DecisionState, DecisionQuestion | Sequence[DecisionQuestion]] | None,
]
OnAnswerFn = Callable[
    [MicroDecisionItemContext, Mapping[str, DecisionAnswer], ProviderCalibrationProfile],
    None,
]


@dataclass(frozen=True, slots=True)
class MicroDecisionStage:
    """Single stage specification in a sequential-parallel Micro-Decision DAG."""

    stage_id: str
    build_item: BuildItemFn
    on_answer: OnAnswerFn | None = None
    max_concurrency: int | None = None


@dataclass(frozen=True, slots=True)
class MicroDecisionRunResult:
    """Ordered item contexts + per-stage telemetry emitted by `MicroDecisionGraphRunner`."""

    contexts: tuple[MicroDecisionItemContext, ...]
    stage_telemetry: tuple[StageTelemetry, ...]
    total_wall_latency_ms: float
    total_api_latency_ms: float
    total_input_tokens: int
    total_output_tokens: int
    degraded_calls: int
    warnings: tuple[str, ...]

    def to_telemetry_dict(self) -> dict[str, Any]:
        return {
            "total_wall_latency_ms": self.total_wall_latency_ms,
            "total_api_latency_ms": self.total_api_latency_ms,
            "total_input_tokens": self.total_input_tokens,
            "total_output_tokens": self.total_output_tokens,
            "degraded_calls": self.degraded_calls,
            "stages": [s.to_dict() for s in self.stage_telemetry],
        }


def _fail_closed_error_answer(
    q: DecisionQuestion,
    *,
    provider: DecisionProvider,
    error: str,
) -> DecisionAnswer:
    return DecisionAnswer(
        question_id=q.id,
        question_type=q.question_type,
        selected=None,
        probability=0.0,
        calibrated=False,
        provider_id=provider.provider_id,
        model_id=provider.model_id,
        error=error,
    )


def _normalize_questions(
    raw: DecisionQuestion | Sequence[DecisionQuestion],
) -> tuple[DecisionQuestion, ...]:
    if isinstance(raw, Sequence) and not isinstance(raw, (str, bytes)):
        return tuple(raw)
    return (raw,)  # type: ignore[return-value]


def _mean_or_none(vals: Sequence[float]) -> float | None:
    if not vals:
        return None
    return round(sum(vals) / len(vals), 4)


class MicroDecisionGraphRunner:
    """Executes sequential stages of batched micro-decisions with conditional short-circuiting."""

    def run(
        self,
        provider: DecisionProvider,
        items: Sequence[tuple[str, Any]],
        stages: Sequence[MicroDecisionStage],
    ) -> MicroDecisionRunResult:
        contexts = tuple(
            MicroDecisionItemContext(item_id=str(item_id), payload=payload)
            for item_id, payload in items
        )
        telemetry_list: list[StageTelemetry] = []
        warnings: list[str] = []
        seen_warnings: set[str] = set()

        t_run_start = time.perf_counter()
        total_api_ms = 0.0
        total_in_tok = 0
        total_out_tok = 0
        total_degraded = 0

        def _add_warning(msg: str) -> None:
            clean = str(msg or "").strip()
            if clean and clean not in seen_warnings:
                seen_warnings.add(clean)
                warnings.append(clean)

        for stage in stages:
            t_stage_start = time.perf_counter()
            short_circuited = 0
            halted_now = 0
            runnable: list[tuple[MicroDecisionItemContext, DecisionState, tuple[DecisionQuestion, ...]]] = []
            seen_qids: list[str] = []
            seen_qid_set: set[str] = set()

            for ctx in contexts:
                if ctx.halted:
                    short_circuited += 1
                    continue
                built = stage.build_item(ctx, contexts)
                if built is None:
                    continue
                st, raw_qs = built
                qs = _normalize_questions(raw_qs)
                if not qs:
                    continue
                for q in qs:
                    if q.id not in seen_qid_set:
                        seen_qid_set.add(q.id)
                        seen_qids.append(q.id)
                runnable.append((ctx, st, qs))

            p_vals: list[float] = []
            margin_vals: list[float] = []
            entropy_vals: list[float] = []
            stage_api_ms = 0.0
            stage_in_tok = 0
            stage_out_tok = 0
            stage_degraded = 0
            images_attached = sum(1 for _c, st, _qs in runnable if st.images)

            if runnable:
                batch_inputs: list[tuple[DecisionState, Sequence[DecisionQuestion]]] = [
                    (st, qs) for _c, st, qs in runnable
                ]
                results: list[Any] = []
                batch_error: str | None = None
                try:
                    raw_conc = getattr(provider, "max_concurrency", None)
                    eff_concurrency = (
                        stage.max_concurrency
                        if stage.max_concurrency is not None
                        else (int(raw_conc) if raw_conc is not None else DEFAULT_MAX_CONCURRENCY)
                    )
                    raw_results = provider.evaluate_many(
                        batch_inputs,
                        max_concurrency=max(1, eff_concurrency),
                    )
                    results = list(raw_results) if raw_results is not None else []
                except Exception as exc:
                    batch_error = f"stage_{stage.stage_id}_exception: {redact_secrets(str(exc))}"
                    _add_warning(batch_error)
                    stage_degraded += len(runnable)

                if batch_error is None and len(results) != len(runnable):
                    _add_warning(
                        f"stage_{stage.stage_id}_batch_length_mismatch: expected {len(runnable)}, got {len(results)}"
                    )
                    stage_degraded += max(1, abs(len(runnable) - len(results)))

                for idx, (ctx, st, qs) in enumerate(runnable):
                    ans_map: dict[str, DecisionAnswer] = {}
                    ent_map: dict[str, float | None] = {}

                    b_res = results[idx] if (batch_error is None and idx < len(results)) else None
                    if b_res is not None:
                        stage_api_ms += float(getattr(b_res, "api_latency_ms", 0.0) or 0.0)
                        stage_in_tok += int(getattr(b_res, "input_tokens", 0) or 0)
                        stage_out_tok += int(getattr(b_res, "output_tokens", 0) or 0)
                        if getattr(b_res, "degraded_from", None):
                            stage_degraded += 1
                        for w in getattr(b_res, "warnings", ()) or ():
                            _add_warning(str(w))

                    raw_answers = getattr(b_res, "answers", None) if b_res is not None else None
                    for q in qs:
                        ans = raw_answers.get(q.id) if isinstance(raw_answers, Mapping) else None
                        if not isinstance(ans, DecisionAnswer):
                            err_tag = batch_error or f"missing_stage_answer:{stage.stage_id}"
                            ans = _fail_closed_error_answer(q, provider=provider, error=err_tag)
                        ans_map[q.id] = ans
                        ent = compute_shannon_entropy(ans.distribution)
                        ent_map[q.id] = ent

                        if ans.error is None and ans.selected is not None:
                            p_vals.append(float(ans.probability))
                            if ans.runner_up_margin is not None:
                                margin_vals.append(float(ans.runner_up_margin))
                        if ent is not None:
                            entropy_vals.append(ent)

                    ctx.stage_answers[stage.stage_id] = StageAnswerRecord(
                        stage_id=stage.stage_id,
                        answers=ans_map,
                        entropies_bits=ent_map,
                        attached_image=bool(st.images),
                    )
                    if stage.on_answer is not None:
                        was_halted = ctx.halted
                        stage.on_answer(ctx, ans_map, provider.calibration_profile)
                        if not was_halted and ctx.halted:
                            halted_now += 1

            wall_ms = round((time.perf_counter() - t_stage_start) * 1000.0, 2)
            stage_api_ms_r = round(stage_api_ms, 2)
            total_api_ms += stage_api_ms
            total_in_tok += stage_in_tok
            total_out_tok += stage_out_tok
            total_degraded += stage_degraded

            telemetry_list.append(
                StageTelemetry(
                    stage_id=stage.stage_id,
                    question_ids=tuple(seen_qids),
                    items_evaluated=len(runnable),
                    items_short_circuited=short_circuited,
                    items_halted=halted_now,
                    mean_p_top1=_mean_or_none(p_vals),
                    min_p_top1=round(min(p_vals), 4) if p_vals else None,
                    mean_margin=_mean_or_none(margin_vals),
                    mean_entropy_bits=_mean_or_none(entropy_vals),
                    wall_latency_ms=wall_ms,
                    api_latency_ms=stage_api_ms_r,
                    input_tokens=stage_in_tok,
                    output_tokens=stage_out_tok,
                    degraded_calls=stage_degraded,
                    images_attached_count=images_attached,
                )
            )

        total_wall_ms = round((time.perf_counter() - t_run_start) * 1000.0, 2)
        return MicroDecisionRunResult(
            contexts=contexts,
            stage_telemetry=tuple(telemetry_list),
            total_wall_latency_ms=total_wall_ms,
            total_api_latency_ms=round(total_api_ms, 2),
            total_input_tokens=total_in_tok,
            total_output_tokens=total_out_tok,
            degraded_calls=total_degraded,
            warnings=tuple(warnings),
        )
