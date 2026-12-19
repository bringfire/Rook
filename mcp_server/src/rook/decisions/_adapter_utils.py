"""Shared hardened HTTP transport and answer normalization helpers for System 1 adapters."""

from __future__ import annotations

import base64
import contextlib
import math
import random
import threading
import time
from typing import Any, Iterator, Literal, Mapping, Sequence

import httpx

from .calibration import get_calibration_profile
from .models import (
    BoxQuestion,
    ChoiceQuestion,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
    NoulQuestion,
    ScoreQuestion,
    compute_runner_up_margin,
    safe_clamp01,
)
from .provider import DEFAULT_MAX_CONCURRENCY, DEFAULT_MAX_RETRIES, DEFAULT_TIMEOUT_S, redact_secrets


def build_hardened_http_client(
    *,
    timeout_seconds: float = DEFAULT_TIMEOUT_S,
    max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
    transport: httpx.BaseTransport | None = None,
) -> httpx.Client:
    """Create `httpx.Client` with redirects disabled, TLS verified, and bounded pool."""
    workers = max(1, int(max_concurrency))
    limits = httpx.Limits(
        max_connections=max(4, workers * 2),
        max_keepalive_connections=max(2, workers),
    )
    kwargs: dict[str, Any] = {
        "timeout": float(timeout_seconds),
        "verify": True,
        "trust_env": False,
        "follow_redirects": False,
        "limits": limits,
    }
    if transport is not None:
        kwargs["transport"] = transport
    return httpx.Client(**kwargs)


class ThreadLocalHttpClientPool:
    """Bounded keep-alive `httpx.Client` pool with cross-stage reuse and deterministic close.

    Production mode (`transport is None`) checks out one dedicated single-threaded keep-alive
    client per active call and returns it to an idle list, capping total clients to peak
    concurrency (avoiding leaks across per-stage `ThreadPoolExecutor` lifetimes).
    Custom `transport` mode (unit tests) shares a single `httpx.Client`.
    """

    def __init__(
        self,
        *,
        timeout_seconds: float = DEFAULT_TIMEOUT_S,
        max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
        transport: httpx.BaseTransport | None = None,
    ) -> None:
        self._timeout_seconds = float(timeout_seconds)
        self._max_concurrency = max(1, int(max_concurrency))
        self._transport = transport
        self._lock = threading.Lock()
        self._idle: list[httpx.Client] = []
        self._clients: list[httpx.Client] = []
        self._shared_client: httpx.Client | None = None
        self._closed = False
        if transport is not None:
            client = build_hardened_http_client(
                timeout_seconds=self._timeout_seconds,
                max_concurrency=self._max_concurrency,
                transport=transport,
            )
            self._shared_client = client
            self._clients.append(client)

    def _acquire(self) -> tuple[httpx.Client, bool]:
        with self._lock:
            if self._closed:
                raise RuntimeError("HTTP client pool is closed.")
            if self._shared_client is not None:
                return self._shared_client, False
            if self._idle:
                return self._idle.pop(), True
            client = build_hardened_http_client(
                timeout_seconds=self._timeout_seconds,
                max_concurrency=1,
                transport=None,
            )
            self._clients.append(client)
            return client, True

    def _release(self, client: httpx.Client, *, owned: bool) -> None:
        if not owned:
            return
        should_close = False
        with self._lock:
            if self._closed:
                should_close = True
            else:
                self._idle.append(client)
        if should_close:
            try:
                client.close()
            except Exception:
                pass

    @contextlib.contextmanager
    def lease(self) -> Iterator[httpx.Client]:
        client, owned = self._acquire()
        try:
            yield client
        finally:
            self._release(client, owned=owned)

    def get(self) -> httpx.Client:
        """Return a client for inspection (e.g. `provider._client.follow_redirects`)."""
        with self._lock:
            if self._closed:
                raise RuntimeError("HTTP client pool is closed.")
            if self._shared_client is not None:
                return self._shared_client
            if self._idle:
                return self._idle[-1]
            if self._clients:
                return self._clients[-1]
            client = build_hardened_http_client(
                timeout_seconds=self._timeout_seconds,
                max_concurrency=1,
                transport=None,
            )
            self._clients.append(client)
            self._idle.append(client)
            return client

    def close(self) -> None:
        with self._lock:
            if self._closed:
                return
            self._closed = True
            to_close = list(self._clients)
            self._clients.clear()
            self._idle.clear()
            self._shared_client = None
        for client in to_close:
            try:
                client.close()
            except Exception:
                pass


def post_json_with_retry(
    client: httpx.Client,
    url: str,
    *,
    headers: Mapping[str, str],
    payload: Mapping[str, Any],
    max_retries: int = DEFAULT_MAX_RETRIES,
    secrets_to_redact: Sequence[str] = (),
) -> tuple[dict[str, Any] | None, float, int | None, str | None]:
    """POST JSON with <= 1 bounded jittered retry on 429/5xx/network error; never follows redirects."""
    attempts = 1 + max(0, int(max_retries))
    t0 = time.perf_counter()
    last_err: str | None = None
    last_status: int | None = None

    for attempt in range(attempts):
        try:
            resp = client.post(url, headers=dict(headers), json=dict(payload))
            last_status = resp.status_code
            if 300 <= resp.status_code < 400:
                elapsed = round((time.perf_counter() - t0) * 1000.0, 2)
                return None, elapsed, resp.status_code, f"HTTP {resp.status_code} redirect refused (follow_redirects=False)"
            if resp.status_code == 200:
                elapsed = round((time.perf_counter() - t0) * 1000.0, 2)
                try:
                    data = resp.json()
                except ValueError as exc:
                    return (
                        None,
                        elapsed,
                        200,
                        redact_secrets(f"Invalid JSON on HTTP 200: {type(exc).__name__}", secrets_to_redact),
                    )
                if not isinstance(data, Mapping):
                    return (
                        None,
                        elapsed,
                        200,
                        f"Unexpected JSON root type on HTTP 200: {type(data).__name__}",
                    )
                return dict(data), elapsed, 200, None
            body_preview = redact_secrets(resp.text[:400], secrets_to_redact)
            last_err = f"HTTP {resp.status_code}: {body_preview}"
            retryable = resp.status_code == 429 or 500 <= resp.status_code <= 504
            if not retryable or attempt + 1 >= attempts:
                elapsed = round((time.perf_counter() - t0) * 1000.0, 2)
                return None, elapsed, resp.status_code, last_err
        except httpx.HTTPError as exc:
            last_err = redact_secrets(f"{type(exc).__name__}: {exc}", secrets_to_redact)
            if attempt + 1 >= attempts:
                elapsed = round((time.perf_counter() - t0) * 1000.0, 2)
                return None, elapsed, last_status, last_err
        time.sleep(random.uniform(0.05, 0.25))

    elapsed = round((time.perf_counter() - t0) * 1000.0, 2)
    return None, elapsed, last_status, last_err or "Unknown HTTP failure"


def build_questions_wire_payload(
    questions: Sequence[DecisionQuestion],
    *,
    noul_criteria_format: Literal["typesafe", "gemini"] = "typesafe",
) -> dict[str, Any]:
    """Serialize multi-question payload preserving `.rook/conventions.yaml` choice criteria and noul criteria."""
    if noul_criteria_format not in ("typesafe", "gemini"):
        raise ValueError(f"Unsupported noul_criteria_format: {noul_criteria_format!r}")
    out: dict[str, Any] = {}
    for q in questions:
        if isinstance(q, ChoiceQuestion):
            out[q.id] = {
                "type": "choice",
                "instructions": q.instructions,
                "criteria": q.effective_criteria(),
            }
        elif isinstance(q, ScoreQuestion):
            out[q.id] = {
                "type": "score",
                "instructions": q.instructions,
                "criteria": list(q.levels),
            }
        elif isinstance(q, NoulQuestion):
            entry: dict[str, Any] = {
                "type": "noul",
                "instructions": q.instructions,
            }
            t_key = "true" if noul_criteria_format == "typesafe" else "true_description"
            f_key = "false" if noul_criteria_format == "typesafe" else "false_description"
            criteria: dict[str, str] = {}
            if q.true_criteria is not None and q.true_criteria.strip():
                criteria[t_key] = q.true_criteria
            if q.false_criteria is not None and q.false_criteria.strip():
                criteria[f_key] = q.false_criteria
            if criteria:
                entry["criteria"] = criteria
            out[q.id] = entry
        elif isinstance(q, BoxQuestion):
            out[q.id] = {
                "type": "box",
                "instructions": q.instructions,
            }
    return out


def encode_image_base64(data: bytes) -> str:
    return base64.b64encode(data).decode("ascii")


def _strict_finite_clamp01(val: Any) -> float | None:
    if val is None or isinstance(val, bool):
        return None
    try:
        f = float(val)
    except (TypeError, ValueError):
        return None
    if not math.isfinite(f):
        return None
    return max(0.0, min(1.0, f))


def error_batch_result(
    questions: Sequence[DecisionQuestion],
    *,
    provider_id: str,
    model_id: str,
    latency_ms: float,
    error: str,
) -> DecisionBatchResult:
    answers = {
        q.id: DecisionAnswer(
            question_id=q.id,
            question_type=q.question_type,
            selected=None,
            probability=0.0,
            calibrated=False,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            error=error,
        )
        for q in questions
    }
    return DecisionBatchResult(
        answers=answers,
        provider_id=provider_id,
        model_id=model_id,
        calibrated=False,
        api_latency_ms=latency_ms,
        warnings=(error,),
    )


def parse_system1_answer(
    q: DecisionQuestion,
    raw_ans: Mapping[str, Any] | None,
    *,
    provider_id: str,
    model_id: str,
    score_scale_is_unit: bool,
    latency_ms: float,
    input_tokens: int,
    output_tokens: int,
) -> DecisionAnswer:
    """Parse Choice, Score, Noul, or Box response safely onto unified `DecisionAnswer`."""
    if not isinstance(raw_ans, Mapping):
        return DecisionAnswer(
            question_id=q.id,
            question_type=q.question_type,
            selected=None,
            probability=0.0,
            calibrated=False,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            error=f"missing_answer:{q.id}",
        )

    if isinstance(q, ChoiceQuestion):
        raw_probs = raw_ans.get("probabilities") or raw_ans.get("distribution")
        dist: dict[str, float] | None = None
        if isinstance(raw_probs, Mapping):
            dist = {
                str(k): safe_clamp01(v, 0.0)
                for k, v in raw_probs.items()
                if str(k) in q.options
            }
        sel = raw_ans.get("choice") or raw_ans.get("value") or raw_ans.get("selected")
        if not isinstance(sel, str) or sel not in q.options:
            return DecisionAnswer(
                question_id=q.id,
                question_type="choice",
                selected=None,
                probability=0.0,
                distribution=dist,
                calibrated=False,
                provider_id=provider_id,
                model_id=model_id,
                api_latency_ms=latency_ms,
                input_tokens=input_tokens,
                output_tokens=output_tokens,
                error="invalid_option",
            )
        p_sel = (
            dist[sel]
            if (dist and sel in dist)
            else safe_clamp01(raw_ans.get("probability", raw_ans.get("confidence", 0.0)), 0.0)
        )
        margin = compute_runner_up_margin(dist)
        return DecisionAnswer(
            question_id=q.id,
            question_type="choice",
            selected=sel,
            probability=p_sel,
            runner_up_margin=margin,
            distribution=dist,
            calibrated=True,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            input_tokens=input_tokens,
            output_tokens=output_tokens,
        )

    if isinstance(q, NoulQuestion):
        if "noul" in raw_ans:
            raw_noul = raw_ans.get("noul")
        elif "probability" in raw_ans:
            raw_noul = raw_ans.get("probability")
        elif "confidence" in raw_ans:
            raw_noul = raw_ans.get("confidence")
        else:
            raw_noul = None
        p_yes = _strict_finite_clamp01(raw_noul)
        if p_yes is None:
            return DecisionAnswer(
                question_id=q.id,
                question_type="noul",
                selected=None,
                probability=0.0,
                calibrated=False,
                provider_id=provider_id,
                model_id=model_id,
                api_latency_ms=latency_ms,
                input_tokens=input_tokens,
                output_tokens=output_tokens,
                error="invalid_noul",
            )
        sel = p_yes >= 0.5
        p_chosen = p_yes if sel else (1.0 - p_yes)
        dist = {"true": round(p_yes, 6), "false": round(1.0 - p_yes, 6)}
        return DecisionAnswer(
            question_id=q.id,
            question_type="noul",
            selected=sel,
            probability=p_chosen,
            runner_up_margin=compute_runner_up_margin(dist),
            distribution=dist,
            calibrated=True,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            input_tokens=input_tokens,
            output_tokens=output_tokens,
        )

    if isinstance(q, ScoreQuestion):
        n_levels = len(q.levels)
        max_idx = float(n_levels - 1)
        raw_score = raw_ans.get("score")
        if raw_score is None:
            raw_score = raw_ans.get("level_index", raw_ans.get("level", raw_ans.get("value")))

        norm_score: float | None = None
        lvl_idx: float | None = None
        sel_label: str | None = None

        if isinstance(raw_score, str) and raw_score in q.levels:
            sel_label = raw_score
            idx_int = q.levels.index(raw_score)
            lvl_idx = float(idx_int)
            norm_score = lvl_idx / max_idx if max_idx > 0 else 0.0
        elif not isinstance(raw_score, bool):
            try:
                num_val = float(raw_score)
            except (TypeError, ValueError):
                num_val = float("nan")
            if math.isfinite(num_val):
                if score_scale_is_unit:
                    norm_score = safe_clamp01(num_val, 0.0)
                    lvl_idx = max(0.0, min(max_idx, norm_score * max_idx))
                else:
                    lvl_idx = max(0.0, min(max_idx, num_val))
                    norm_score = safe_clamp01(lvl_idx / max_idx if max_idx > 0 else 0.0, 0.0)
                sel_label = q.levels[int(round(lvl_idx))]

        if sel_label is None or norm_score is None or lvl_idx is None:
            return DecisionAnswer(
                question_id=q.id,
                question_type="score",
                selected=None,
                probability=0.0,
                calibrated=False,
                provider_id=provider_id,
                model_id=model_id,
                api_latency_ms=latency_ms,
                error="invalid_score",
            )

        raw_probs = raw_ans.get("probabilities") or raw_ans.get("distribution")
        dist = (
            {str(k): safe_clamp01(v, 0.0) for k, v in raw_probs.items() if str(k) in q.levels}
            if isinstance(raw_probs, Mapping)
            else None
        )
        conf = safe_clamp01(raw_ans.get("confidence", norm_score), norm_score)
        return DecisionAnswer(
            question_id=q.id,
            question_type="score",
            selected=sel_label,
            probability=conf,
            runner_up_margin=compute_runner_up_margin(dist),
            distribution=dist,
            normalized_score=round(norm_score, 6),
            level_index=round(lvl_idx, 6),
            calibrated=True,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            input_tokens=input_tokens,
            output_tokens=output_tokens,
        )

    # BoxQuestion
    raw_box = raw_ans.get("box") or raw_ans.get("bbox")
    coords: tuple[float, float, float, float] | None = None
    if isinstance(raw_box, Mapping):
        vals = [
            _strict_finite_clamp01(raw_box.get(axis))
            for axis in ("top", "bottom", "left", "right")
        ]
        if all(v is not None for v in vals):
            coords = (vals[0], vals[1], vals[2], vals[3])  # type: ignore[assignment]
    elif isinstance(raw_box, Sequence) and not isinstance(raw_box, (str, bytes)) and len(raw_box) == 4:
        vals = [_strict_finite_clamp01(x) for x in raw_box]
        if all(v is not None for v in vals):
            coords = (vals[0], vals[1], vals[2], vals[3])  # type: ignore[assignment]

    if coords is None:
        return DecisionAnswer(
            question_id=q.id,
            question_type="box",
            selected=None,
            probability=0.0,
            calibrated=False,
            provider_id=provider_id,
            model_id=model_id,
            api_latency_ms=latency_ms,
            error="invalid_box",
        )
    conf = safe_clamp01(raw_ans.get("confidence", 0.5), 0.5)
    return DecisionAnswer(
        question_id=q.id,
        question_type="box",
        selected=coords,
        probability=conf,
        calibrated=True,
        provider_id=provider_id,
        model_id=model_id,
        api_latency_ms=latency_ms,
        input_tokens=input_tokens,
        output_tokens=output_tokens,
    )


def default_profile_with_override(
    provider_id: str,
    *,
    model_id: str | None = None,
    include_images: bool | None = None,
) -> Any:
    prof = get_calibration_profile(provider_id)
    if model_id is None and include_images is None:
        return prof
    return type(prof)(
        provider_id=prof.provider_id,
        model_id=model_id or prof.model_id,
        calibrated=prof.calibrated,
        tau_auto=prof.tau_auto,
        tau_review=prof.tau_review,
        delta_auto=prof.delta_auto,
        include_images_default=prof.include_images_default if include_images is None else bool(include_images),
        profile_version=prof.profile_version,
    )
