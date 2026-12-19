"""Uncalibrated LiteLLM BYOK structured-JSON fallback adapter (`calibrated=False`)."""

from __future__ import annotations

import json
import math
import time
from typing import Any, Callable, Mapping, Sequence

from rook.providers.vertex_auth import apply_vertex_litellm_arguments

from ._adapter_utils import default_profile_with_override, encode_image_base64, error_batch_result
from .models import (
    BoxQuestion,
    ChoiceQuestion,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
    NoulQuestion,
    ProviderCalibrationProfile,
    ScoreQuestion,
    safe_clamp01,
)
from .provider import DEFAULT_MAX_CONCURRENCY, DEFAULT_TIMEOUT_S, redact_secrets, run_bounded_batch


def _build_json_schema(questions: Sequence[DecisionQuestion]) -> dict[str, Any]:
    props: dict[str, Any] = {}
    req: list[str] = []
    for q in questions:
        req.append(q.id)
        if isinstance(q, ChoiceQuestion):
            props[q.id] = {
                "type": "object",
                "properties": {
                    "selected": {"type": "string", "enum": list(q.options)},
                    "confidence": {"type": "number"},
                },
                "required": ["selected", "confidence"],
                "additionalProperties": False,
            }
        elif isinstance(q, ScoreQuestion):
            props[q.id] = {
                "type": "object",
                "properties": {
                    "selected": {"type": "string", "enum": list(q.levels)},
                    "confidence": {"type": "number"},
                },
                "required": ["selected", "confidence"],
                "additionalProperties": False,
            }
        elif isinstance(q, NoulQuestion):
            props[q.id] = {
                "type": "object",
                "properties": {
                    "selected": {"type": "boolean"},
                    "probability_yes": {"type": "number"},
                },
                "required": ["selected", "probability_yes"],
                "additionalProperties": False,
            }
        elif isinstance(q, BoxQuestion):
            props[q.id] = {
                "type": "object",
                "properties": {
                    "top": {"type": "number"},
                    "bottom": {"type": "number"},
                    "left": {"type": "number"},
                    "right": {"type": "number"},
                    "confidence": {"type": "number"},
                },
                "required": ["top", "bottom", "left", "right", "confidence"],
                "additionalProperties": False,
            }
    return {
        "type": "object",
        "properties": props,
        "required": req,
        "additionalProperties": False,
    }


def _extract_content_text(response: Any) -> str:
    choices = response["choices"] if isinstance(response, Mapping) else response.choices
    first = choices[0]
    msg = first["message"] if isinstance(first, Mapping) else first.message
    content = msg["content"] if isinstance(msg, Mapping) else msg.content
    return str(content or "")


def _extract_usage_counts(response: Any) -> tuple[int, int]:
    usage = response.get("usage") if isinstance(response, Mapping) else getattr(response, "usage", None)
    if usage is None:
        return 0, 0
    if isinstance(usage, Mapping):
        return int(usage.get("prompt_tokens") or 0), int(usage.get("completion_tokens") or 0)
    return int(getattr(usage, "prompt_tokens", 0) or 0), int(getattr(usage, "completion_tokens", 0) or 0)


class StructuredFallbackProvider:
    """Uncalibrated BYOK fallback adapter via LiteLLM (`calibrated` is ALWAYS `False`)."""

    provider_id = "structured_fallback"

    def __init__(
        self,
        *,
        model: str,
        api_key: str = "",
        timeout_seconds: float = DEFAULT_TIMEOUT_S,
        max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
        completion_fn: Callable[..., Any] | None = None,
    ) -> None:
        if not model or not model.strip():
            raise ValueError("StructuredFallbackProvider requires a non-empty LiteLLM model name.")
        self._model = model.strip()
        self._api_key = api_key.strip()
        self._timeout = float(timeout_seconds)
        self._max_concurrency = max(1, min(16, int(max_concurrency)))
        self._completion_fn = completion_fn
        self._profile = default_profile_with_override(
            self.provider_id, model_id=self._model, include_images=True
        )

    @property
    def max_concurrency(self) -> int:
        return self._max_concurrency

    @property
    def model_id(self) -> str:
        return self._model

    @property
    def calibrated(self) -> bool:
        # Hard invariant: generative fallback MUST NEVER report calibrated=True.
        return False

    @property
    def calibration_profile(self) -> ProviderCalibrationProfile:
        return self._profile

    def evaluate(
        self,
        state: DecisionState,
        questions: Sequence[DecisionQuestion],
    ) -> DecisionBatchResult:
        if not questions:
            return DecisionBatchResult(
                answers={},
                provider_id=self.provider_id,
                model_id=self._model,
                calibrated=False,
            )

        q_desc = {}
        for q in questions:
            if isinstance(q, ChoiceQuestion):
                q_desc[q.id] = {
                    "type": "choice",
                    "instructions": q.instructions,
                    "options": list(q.options),
                    "criteria": q.effective_criteria(),
                }
            elif isinstance(q, ScoreQuestion):
                q_desc[q.id] = {
                    "type": "score",
                    "instructions": q.instructions,
                    "levels": list(q.levels),
                }
            elif isinstance(q, NoulQuestion):
                entry: dict[str, Any] = {"type": "noul", "instructions": q.instructions}
                criteria: dict[str, str] = {}
                if q.true_criteria is not None and q.true_criteria.strip():
                    criteria["true"] = q.true_criteria
                if q.false_criteria is not None and q.false_criteria.strip():
                    criteria["false"] = q.false_criteria
                if criteria:
                    entry["criteria"] = criteria
                q_desc[q.id] = entry
            else:
                q_desc[q.id] = {"type": q.question_type, "instructions": q.instructions}

        prompt_text = (
            "Evaluate the structured state and any attached images against each question. "
            "Return ONLY JSON matching the schema.\n"
            f"STATE: {state.canonical_json()}\n"
            f"QUESTIONS: {json.dumps(q_desc, sort_keys=True, separators=(',', ':'), ensure_ascii=False)}"
        )
        content: list[dict[str, Any]] = [{"type": "text", "text": prompt_text}]
        for img in state.images:
            b64 = encode_image_base64(img.data)
            content.append(
                {
                    "type": "image_url",
                    "image_url": {"url": f"data:{img.mime_type};base64,{b64}"},
                }
            )

        kwargs: dict[str, Any] = {
            "model": self._model,
            "messages": [{"role": "user", "content": content}],
            "temperature": 0.0,
            "timeout": self._timeout,
            "response_format": {
                "type": "json_schema",
                "json_schema": {
                    "name": "rook_decision_fallback",
                    "strict": True,
                    "schema": _build_json_schema(questions),
                },
            },
        }
        if self._api_key:
            kwargs["api_key"] = self._api_key

        t0 = time.perf_counter()
        try:
            kwargs = apply_vertex_litellm_arguments(self._model, kwargs)
            if self._completion_fn is not None:
                resp = self._completion_fn(**kwargs)
            else:
                import litellm

                resp = litellm.completion(**kwargs)
            latency_ms = round((time.perf_counter() - t0) * 1000.0, 2)
            raw_json = json.loads(_extract_content_text(resp))
            in_tok, out_tok = _extract_usage_counts(resp)
        except Exception as exc:
            latency_ms = round((time.perf_counter() - t0) * 1000.0, 2)
            safe_err = redact_secrets(f"{type(exc).__name__}: {exc}", (self._api_key,))
            return error_batch_result(
                questions,
                provider_id=self.provider_id,
                model_id=self._model,
                latency_ms=latency_ms,
                error=safe_err,
            )

        parsed: dict[str, DecisionAnswer] = {}
        first = True
        for q in questions:
            item = raw_json.get(q.id) if isinstance(raw_json, Mapping) else None
            toks = (in_tok, out_tok) if first else (0, 0)
            first = False
            if not isinstance(item, Mapping):
                parsed[q.id] = DecisionAnswer(
                    question_id=q.id,
                    question_type=q.question_type,
                    selected=None,
                    probability=0.0,
                    calibrated=False,
                    provider_id=self.provider_id,
                    model_id=self._model,
                    api_latency_ms=latency_ms,
                    error=f"missing_answer:{q.id}",
                )
                continue

            if isinstance(q, ChoiceQuestion):
                sel = item.get("selected")
                if not isinstance(sel, str) or sel not in q.options:
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="choice",
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        error="invalid_option",
                    )
                else:
                    conf = safe_clamp01(item.get("confidence"), 0.5)
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="choice",
                        selected=sel,
                        probability=conf,
                        runner_up_margin=None,  # Uncalibrated fallback has no true distribution
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        input_tokens=toks[0],
                        output_tokens=toks[1],
                    )
            elif isinstance(q, ScoreQuestion):
                sel = item.get("selected")
                if not isinstance(sel, str) or sel not in q.levels:
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="score",
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        error="invalid_score",
                    )
                else:
                    idx = q.levels.index(sel)
                    max_idx = max(1, len(q.levels) - 1)
                    conf = safe_clamp01(item.get("confidence"), 0.5)
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="score",
                        selected=sel,
                        probability=conf,
                        normalized_score=round(idx / max_idx, 6),
                        level_index=float(idx),
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        input_tokens=toks[0],
                        output_tokens=toks[1],
                    )
            elif isinstance(q, NoulQuestion):
                p_yes = safe_clamp01(item.get("probability_yes"), 0.5)
                raw_sel = item.get("selected")
                sel_b = raw_sel if isinstance(raw_sel, bool) else (p_yes >= 0.5)
                parsed[q.id] = DecisionAnswer(
                    question_id=q.id,
                    question_type="noul",
                    selected=sel_b,
                    probability=p_yes if sel_b else (1.0 - p_yes),
                    calibrated=False,
                    provider_id=self.provider_id,
                    model_id=self._model,
                    api_latency_ms=latency_ms,
                    input_tokens=toks[0],
                    output_tokens=toks[1],
                )
            elif isinstance(q, BoxQuestion):
                try:
                    raw_coords = [item["top"], item["bottom"], item["left"], item["right"]]
                    floats = [float(x) for x in raw_coords]
                    if not all(math.isfinite(x) for x in floats) or any(isinstance(x, bool) for x in raw_coords):
                        raise ValueError("non_finite_box_coord")
                    coords = tuple(max(0.0, min(1.0, x)) for x in floats)  # type: ignore[assignment]
                    conf = safe_clamp01(item.get("confidence"), 0.5)
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="box",
                        selected=coords,
                        probability=conf,
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        input_tokens=toks[0],
                        output_tokens=toks[1],
                    )
                except (KeyError, TypeError, ValueError):
                    parsed[q.id] = DecisionAnswer(
                        question_id=q.id,
                        question_type="box",
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id=self.provider_id,
                        model_id=self._model,
                        api_latency_ms=latency_ms,
                        error="invalid_box",
                    )

        return DecisionBatchResult(
            answers=parsed,
            provider_id=self.provider_id,
            model_id=self._model,
            calibrated=False,
            api_latency_ms=latency_ms,
            input_tokens=in_tok,
            output_tokens=out_tok,
        )

    def evaluate_many(
        self,
        items: Sequence[tuple[DecisionState, Sequence[DecisionQuestion]]],
        *,
        max_concurrency: int | None = None,
    ) -> list[DecisionBatchResult]:
        eff_conc = self._max_concurrency if max_concurrency is None else max(1, int(max_concurrency))
        return run_bounded_batch(
            lambda pair: self.evaluate(pair[0], pair[1]),
            items,
            max_concurrency=eff_conc,
        )

    def close(self) -> None:
        pass

    def __enter__(self) -> StructuredFallbackProvider:
        return self

    def __exit__(self, exc_type: object, exc: object, tb: object) -> None:
        self.close()
