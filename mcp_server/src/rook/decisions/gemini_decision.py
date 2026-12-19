"""Google Gemini Decision 2 (`v1beta/decisions`) calibrated System 1 adapter."""

from __future__ import annotations

from typing import Any, Mapping, Sequence

import httpx

from ._adapter_utils import (
    ThreadLocalHttpClientPool,
    build_questions_wire_payload,
    default_profile_with_override,
    encode_image_base64,
    error_batch_result,
    parse_system1_answer,
    post_json_with_retry,
)
from .models import (
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
    ProviderCalibrationProfile,
)
from .provider import (
    DEFAULT_GEMINI_DECISION_BASE_URL,
    DEFAULT_MAX_CONCURRENCY,
    DEFAULT_MAX_RETRIES,
    DEFAULT_TIMEOUT_S,
    run_bounded_batch,
    validate_base_url,
)


class GeminiDecisionProvider:
    """Native adapter for Google Gemini Decision 2 (`/v1beta/decisions`)."""

    provider_id = "gemini_decision"

    def __init__(
        self,
        *,
        api_key: str,
        model: str = "gemini-decision-2",
        base_url: str = DEFAULT_GEMINI_DECISION_BASE_URL,
        timeout_seconds: float = DEFAULT_TIMEOUT_S,
        max_retries: int = DEFAULT_MAX_RETRIES,
        max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
        transport: httpx.BaseTransport | None = None,
    ) -> None:
        if not api_key or not api_key.strip():
            raise ValueError("GeminiDecisionProvider requires a non-empty api_key.")
        self._api_key = api_key.strip()
        self._model = model.strip() or "gemini-decision-2"
        self._base_url = validate_base_url(base_url)
        self._max_retries = max_retries
        self._profile = default_profile_with_override(
            self.provider_id, model_id=self._model, include_images=True
        )
        self._max_concurrency = max(1, min(16, int(max_concurrency)))
        self._client_pool = ThreadLocalHttpClientPool(
            timeout_seconds=timeout_seconds,
            max_concurrency=self._max_concurrency,
            transport=transport,
        )

    @property
    def _client(self) -> httpx.Client:
        return self._client_pool.get()

    @property
    def max_concurrency(self) -> int:
        return self._max_concurrency

    @property
    def model_id(self) -> str:
        return self._model

    @property
    def calibrated(self) -> bool:
        return self._profile.calibrated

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
                calibrated=True,
            )

        input_blocks: list[dict[str, Any]] = []
        for img in state.images:
            input_blocks.append(
                {
                    "type": "image",
                    "mime_type": img.mime_type,
                    "data": encode_image_base64(img.data),
                }
            )
        input_blocks.append({"type": "text", "text": state.canonical_json()})

        payload = {
            "model": self._model,
            "input": input_blocks,
            "questions": build_questions_wire_payload(questions, noul_criteria_format="gemini"),
        }
        headers = {
            "x-goog-api-key": self._api_key,
            "Content-Type": "application/json",
        }
        with self._client_pool.lease() as client:
            raw, latency_ms, _status, err = post_json_with_retry(
                client,
                f"{self._base_url}/v1beta/decisions",
                headers=headers,
                payload=payload,
                max_retries=self._max_retries,
                secrets_to_redact=(self._api_key,),
            )
        if raw is None:
            return error_batch_result(
                questions,
                provider_id=self.provider_id,
                model_id=self._model,
                latency_ms=latency_ms,
                error=err or "gemini_decision_request_failed",
            )

        raw_usage = raw.get("usageMetadata") or raw.get("usage")
        usage = raw_usage if isinstance(raw_usage, Mapping) else {}
        in_tok = int(
            usage.get("total_input_tokens")
            or usage.get("promptTokenCount")
            or usage.get("input_tokens")
            or 0
        )
        out_tok = int(
            usage.get("total_output_tokens")
            or usage.get("candidatesTokenCount")
            or usage.get("output_tokens")
            or 0
        )
        raw_answers_obj = raw.get("answers")
        raw_answers = raw_answers_obj if isinstance(raw_answers_obj, Mapping) else {}

        parsed: dict[str, DecisionAnswer] = {}
        any_error = False
        for q in questions:
            ans = parse_system1_answer(
                q,
                raw_answers.get(q.id),
                provider_id=self.provider_id,
                model_id=self._model,
                score_scale_is_unit=True,
                latency_ms=latency_ms,
                input_tokens=in_tok if len(parsed) == 0 else 0,
                output_tokens=out_tok if len(parsed) == 0 else 0,
            )
            if ans.error is not None:
                any_error = True
            parsed[q.id] = ans

        return DecisionBatchResult(
            answers=parsed,
            provider_id=self.provider_id,
            model_id=self._model,
            calibrated=not any_error,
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
        self._client_pool.close()

    def __enter__(self) -> GeminiDecisionProvider:
        return self

    def __exit__(self, exc_type: object, exc: object, tb: object) -> None:
        self.close()
