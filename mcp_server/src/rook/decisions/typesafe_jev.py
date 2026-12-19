"""TypeSafe System One (`jev-latest`) calibrated System 1 adapter."""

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
    BoxQuestion,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
    ProviderCalibrationProfile,
)
from .provider import (
    DEFAULT_MAX_CONCURRENCY,
    DEFAULT_MAX_RETRIES,
    DEFAULT_TIMEOUT_S,
    DEFAULT_TYPESAFE_JEV_BASE_URL,
    run_bounded_batch,
    validate_base_url,
)


class TypeSafeJevProvider:
    """Native adapter for TypeSafe Jev (`/v1/systemone`)."""

    provider_id = "typesafe_jev"

    def __init__(
        self,
        *,
        api_key: str,
        model: str = "jev-latest",
        base_url: str = DEFAULT_TYPESAFE_JEV_BASE_URL,
        include_images: bool | None = None,
        timeout_seconds: float = DEFAULT_TIMEOUT_S,
        max_retries: int = DEFAULT_MAX_RETRIES,
        max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
        transport: httpx.BaseTransport | None = None,
    ) -> None:
        if not api_key or not api_key.strip():
            raise ValueError("TypeSafeJevProvider requires a non-empty api_key.")
        self._api_key = api_key.strip()
        self._model = model.strip() or "jev-latest"
        self._base_url = validate_base_url(base_url)
        self._max_retries = max_retries
        self._profile = default_profile_with_override(
            self.provider_id,
            model_id=self._model,
            include_images=include_images,
        )
        self._max_concurrency = max(1, min(16, int(max_concurrency)))
        self._include_images = self._profile.include_images_default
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

        # Separate BoxQuestions gracefully: Jev currently supports Choice/Score/Noul cleanly.
        supported_qs = [q for q in questions if not isinstance(q, BoxQuestion)]
        unsupported_box_qs = [q for q in questions if isinstance(q, BoxQuestion)]

        parsed: dict[str, DecisionAnswer] = {}
        for bq in unsupported_box_qs:
            parsed[bq.id] = DecisionAnswer(
                question_id=bq.id,
                question_type="box",
                selected=None,
                probability=0.0,
                calibrated=False,
                provider_id=self.provider_id,
                model_id=self._model,
                error="unsupported_box_question",
            )

        if not supported_qs:
            return DecisionBatchResult(
                answers=parsed,
                provider_id=self.provider_id,
                model_id=self._model,
                calibrated=False,
                warnings=("BoxQuestion is unsupported by typesafe_jev",),
            )

        state_obj = dict(state.state)
        assets_obj: dict[str, Any] = {}
        headers = {
            "Authorization": f"Bearer {self._api_key}",
            "Content-Type": "application/json",
        }
        if self._include_images and state.images:
            headers["TypeSafe-Danger-Zone-Images"] = "true"
            image_refs: dict[str, str] = {}
            for idx, img in enumerate(state.images):
                key = img.label if img.label not in assets_obj else f"{img.label}_{idx}"
                fmt = "jpeg" if img.mime_type == "image/jpeg" else "png"
                assets_obj[key] = {
                    "type": "image",
                    "data_base64": encode_image_base64(img.data),
                    "format": fmt,
                }
                image_refs[key] = key
            if len(state.images) == 1:
                state_obj["orthographic_diff_image"] = next(iter(image_refs.keys()))
            else:
                state_obj["visual_assets"] = image_refs

        payload: dict[str, Any] = {
            "model": self._model,
            "state": state_obj,
            "questions": build_questions_wire_payload(supported_qs, noul_criteria_format="typesafe"),
        }
        if assets_obj:
            payload["assets"] = assets_obj

        with self._client_pool.lease() as client:
            raw, latency_ms, _status, err = post_json_with_retry(
                client,
                f"{self._base_url}/v1/systemone",
                headers=headers,
                payload=payload,
                max_retries=self._max_retries,
                secrets_to_redact=(self._api_key,),
            )
        if raw is None:
            fb = error_batch_result(
                supported_qs,
                provider_id=self.provider_id,
                model_id=self._model,
                latency_ms=latency_ms,
                error=err or "typesafe_jev_request_failed",
            )
            parsed.update(fb.answers)
            return DecisionBatchResult(
                answers=parsed,
                provider_id=self.provider_id,
                model_id=self._model,
                calibrated=False,
                api_latency_ms=latency_ms,
                warnings=fb.warnings,
            )

        raw_usage = raw.get("usage")
        usage = raw_usage if isinstance(raw_usage, Mapping) else {}
        in_tok = int(usage.get("input_tokens") or usage.get("prompt_tokens") or 0)
        out_tok = int(usage.get("output_tokens") or usage.get("completion_tokens") or 0)
        raw_answers_obj = raw.get("answers")
        raw_answers = raw_answers_obj if isinstance(raw_answers_obj, Mapping) else {}

        any_error = bool(unsupported_box_qs)
        first_ok = True
        for q in supported_qs:
            ans = parse_system1_answer(
                q,
                raw_answers.get(q.id),
                provider_id=self.provider_id,
                model_id=self._model,
                score_scale_is_unit=False,  # Jev returns [0, N-1] score index
                latency_ms=latency_ms,
                input_tokens=in_tok if first_ok else 0,
                output_tokens=out_tok if first_ok else 0,
            )
            first_ok = False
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
            warnings=("BoxQuestion skipped as unsupported", ) if unsupported_box_qs else (),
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

    def __enter__(self) -> TypeSafeJevProvider:
        return self

    def __exit__(self, exc_type: object, exc: object, tb: object) -> None:
        self.close()
