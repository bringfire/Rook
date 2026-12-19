"""DecisionProvider protocol, BYOK config, TLS/URL validation, redaction, and fallback."""

from __future__ import annotations

import math
import os
import re
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from typing import Callable, Mapping, Protocol, Sequence, TypeVar
from urllib.parse import urlparse

from .calibration import build_answer_with_uncalibrated_guard, get_calibration_profile
from .models import (
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
    ProviderCalibrationProfile,
)

DEFAULT_GEMINI_DECISION_BASE_URL = "https://generativelanguage.googleapis.com"
DEFAULT_TYPESAFE_JEV_BASE_URL = "https://api.typesafe.ai"
DEFAULT_TIMEOUT_S = 15.0
DEFAULT_MAX_RETRIES = 1
DEFAULT_MAX_CONCURRENCY = 8

ProviderPreference = str  # "auto" | "gemini_decision" | "typesafe_jev" | "structured_fallback" | "disabled"

_SECRET_PATTERNS = (
    re.compile(r"(?i)(Bearer\s+)[A-Za-z0-9._\-+/=]{6,}"),
    re.compile(r"(?i)(x-goog-api-key['\"]?\s*[:=]\s*['\"]?)[A-Za-z0-9_\-]{6,}"),
    re.compile(r"(?i)([?&](?:key|api_key|token|access_token)=)[^&\s]+"),
    re.compile(r"\bAIza[0-9A-Za-z\-_]{20,}\b"),
    re.compile(r"\bsk-[A-Za-z0-9_\-]{16,}\b"),
)

_FALLBACK_KEY_ENV_NAMES = (
    "ROOK_DECISION_FALLBACK_API_KEY",
    "GEMINI_API_KEY",
    "GOOGLE_API_KEY",
    "OPENAI_API_KEY",
    "ANTHROPIC_API_KEY",
    "OPENROUTER_API_KEY",
)


def validate_base_url(url: str) -> str:
    """Validate provider API endpoint: HTTPS required (localhost HTTP allowed for tests), zero embedded creds."""
    raw = (url or "").strip().rstrip("/")
    parsed = urlparse(raw)
    if not parsed.scheme or not parsed.netloc or not parsed.hostname:
        raise ValueError(f"Invalid provider base URL: {raw!r}")
    if parsed.username is not None or parsed.password is not None:
        raise ValueError("Provider base URL must not contain embedded user:pass credentials.")
    host_l = parsed.hostname.lower()
    if parsed.scheme == "https":
        return raw
    if parsed.scheme == "http" and host_l in ("127.0.0.1", "localhost", "::1"):
        return raw
    raise ValueError(
        f"Provider base URL must use https:// (or localhost http:// for tests), got scheme {parsed.scheme!r}."
    )


def redact_secrets(text: str, extra_secrets: Sequence[str] = ()) -> str:
    """Strip Bearer tokens, API keys, and query credentials before logging or error emission."""
    out = str(text or "")
    for secret in extra_secrets:
        if secret and len(secret) >= 4:
            out = out.replace(secret, "[REDACTED]")
    for pat in _SECRET_PATTERNS:
        if pat.groups:
            out = pat.sub(r"\1[REDACTED]", out)
        else:
            out = pat.sub("[REDACTED]", out)
    return out


class DecisionProvider(Protocol):
    """Typed boundary between deterministic geometry code and System 1 decision models."""

    @property
    def provider_id(self) -> str: ...

    @property
    def model_id(self) -> str: ...

    @property
    def calibrated(self) -> bool: ...

    @property
    def calibration_profile(self) -> ProviderCalibrationProfile: ...

    def evaluate(
        self,
        state: DecisionState,
        questions: Sequence[DecisionQuestion],
    ) -> DecisionBatchResult: ...

    def evaluate_many(
        self,
        items: Sequence[tuple[DecisionState, Sequence[DecisionQuestion]]],
        *,
        max_concurrency: int | None = None,
    ) -> list[DecisionBatchResult]: ...

    def close(self) -> None: ...

    def __enter__(self) -> DecisionProvider: ...

    def __exit__(self, exc_type: object, exc: object, tb: object) -> None: ...


T = TypeVar("T")
R = TypeVar("R")


def run_bounded_batch(
    fn: Callable[[T], R],
    items: Sequence[T],
    *,
    max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
) -> list[R]:
    """Run synchronous provider calls over bounded workers while preserving order."""
    if not items:
        return []
    workers = max(1, min(int(max_concurrency), len(items)))
    if workers == 1:
        return [fn(item) for item in items]
    with ThreadPoolExecutor(max_workers=workers) as pool:
        return list(pool.map(fn, items))


def _matching_fallback_env_keys(fallback_model: str) -> tuple[str, ...]:
    model_l = fallback_model.strip().lower()
    if model_l.startswith("gemini/"):
        return ("ROOK_DECISION_FALLBACK_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY", "ROOK_GEMINI_DECISION_API_KEY")
    if model_l.startswith("openai/"):
        return ("ROOK_DECISION_FALLBACK_API_KEY", "OPENAI_API_KEY")
    if model_l.startswith("anthropic/"):
        return ("ROOK_DECISION_FALLBACK_API_KEY", "ANTHROPIC_API_KEY")
    if model_l.startswith("openrouter/"):
        return ("ROOK_DECISION_FALLBACK_API_KEY", "OPENROUTER_API_KEY")
    return _FALLBACK_KEY_ENV_NAMES


def _resolve_fallback_api_key(
    fallback_model: str | None,
    explicit_key: str,
    env: Mapping[str, str],
) -> str:
    if explicit_key and explicit_key.strip():
        return explicit_key.strip()
    if not fallback_model or not fallback_model.strip():
        return ""
    for env_name in _matching_fallback_env_keys(fallback_model):
        val = (env.get(env_name) or "").strip()
        if val:
            return val
    return ""


def _has_usable_fallback_auth(
    fallback_model: str | None,
    env: Mapping[str, str],
    *,
    explicit_api_key: str = "",
) -> bool:
    """Return True only when fallback model + matching credentials/Vertex auth exist."""
    if not fallback_model or not fallback_model.strip():
        return False
    model_l = fallback_model.strip().lower()
    if model_l.startswith(("ollama/", "lm_studio/")):
        return True
    if model_l.startswith("vertex_ai/"):
        try:
            from rook.providers.vertex_auth import apply_vertex_litellm_arguments

            apply_vertex_litellm_arguments(fallback_model.strip(), {})
            return True
        except Exception:
            return False
    if explicit_api_key and explicit_api_key.strip():
        return True
    return bool(_resolve_fallback_api_key(fallback_model, "", env))


@dataclass(frozen=True, slots=True)
class DecisionConfig:
    """BYOK decision provider resolution and resilience configuration."""

    preference: str = "auto"
    gemini_api_key: str = field(default="", repr=False)
    gemini_base_url: str = DEFAULT_GEMINI_DECISION_BASE_URL
    typesafe_api_key: str = field(default="", repr=False)
    typesafe_base_url: str = DEFAULT_TYPESAFE_JEV_BASE_URL
    typesafe_include_images: bool | None = None
    fallback_model: str = ""
    fallback_api_key: str = field(default="", repr=False)
    timeout_seconds: float = DEFAULT_TIMEOUT_S
    max_retries: int = DEFAULT_MAX_RETRIES
    max_concurrency: int = DEFAULT_MAX_CONCURRENCY

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> DecisionConfig:
        src = os.environ if env is None else env
        pref = (src.get("ROOK_DECISION_PROVIDER") or "auto").strip().lower()
        if pref not in (
            "auto",
            "gemini_decision",
            "typesafe_jev",
            "structured_fallback",
            "disabled",
        ):
            raise ValueError(f"Unsupported ROOK_DECISION_PROVIDER={pref!r}.")

        gemini_key = (
            src.get("ROOK_GEMINI_DECISION_API_KEY")
            or src.get("GEMINI_API_KEY")
            or src.get("GOOGLE_API_KEY")
            or ""
        ).strip()
        gemini_base = validate_base_url(
            src.get("ROOK_GEMINI_DECISION_BASE_URL") or DEFAULT_GEMINI_DECISION_BASE_URL
        )

        typesafe_key = (
            src.get("ROOK_TYPESAFE_API_KEY")
            or src.get("TYPESAFE_API_KEY")
            or ""
        ).strip()
        typesafe_base = validate_base_url(
            src.get("ROOK_TYPESAFE_BASE_URL") or DEFAULT_TYPESAFE_JEV_BASE_URL
        )

        raw_img = (src.get("ROOK_TYPESAFE_INCLUDE_IMAGES") or "").strip().lower()
        include_imgs: bool | None = None
        if raw_img in ("1", "true", "yes"):
            include_imgs = True
        elif raw_img in ("0", "false", "no"):
            include_imgs = False

        fallback_model = (src.get("ROOK_DECISION_FALLBACK_MODEL") or "").strip()
        if not fallback_model:
            if (src.get("GEMINI_API_KEY") or src.get("GOOGLE_API_KEY") or "").strip():
                fallback_model = "gemini/gemini-3.5-flash-lite"
            elif (src.get("OPENAI_API_KEY") or "").strip():
                fallback_model = "openai/gpt-4o-mini"
            elif (src.get("ANTHROPIC_API_KEY") or "").strip():
                fallback_model = "anthropic/claude-3-5-haiku-latest"
            elif (src.get("OPENROUTER_API_KEY") or "").strip():
                fallback_model = "openrouter/google/gemini-2.5-flash-lite"
        fallback_key = _resolve_fallback_api_key(
            fallback_model,
            (src.get("ROOK_DECISION_FALLBACK_API_KEY") or ""),
            src,
        )

        raw_timeout = src.get("ROOK_DECISION_TIMEOUT_S")
        try:
            timeout_s = float(raw_timeout) if (raw_timeout is not None and str(raw_timeout).strip()) else DEFAULT_TIMEOUT_S
        except (TypeError, ValueError):
            timeout_s = DEFAULT_TIMEOUT_S
        if not math.isfinite(timeout_s):
            timeout_s = DEFAULT_TIMEOUT_S
        timeout_s = max(0.5, min(120.0, timeout_s))

        raw_retries = src.get("ROOK_DECISION_MAX_RETRIES")
        try:
            max_retries = int(raw_retries) if (raw_retries is not None and str(raw_retries).strip()) else DEFAULT_MAX_RETRIES
        except (TypeError, ValueError):
            max_retries = DEFAULT_MAX_RETRIES
        max_retries = max(0, min(2, max_retries))

        raw_conc = src.get("ROOK_DECISION_MAX_CONCURRENCY")
        try:
            max_conc = int(raw_conc) if (raw_conc is not None and str(raw_conc).strip()) else DEFAULT_MAX_CONCURRENCY
        except (TypeError, ValueError):
            max_conc = DEFAULT_MAX_CONCURRENCY
        max_conc = max(1, min(16, max_conc))

        return cls(
            preference=pref,
            gemini_api_key=gemini_key,
            gemini_base_url=gemini_base,
            typesafe_api_key=typesafe_key,
            typesafe_base_url=typesafe_base,
            typesafe_include_images=include_imgs,
            fallback_model=fallback_model,
            fallback_api_key=fallback_key,
            timeout_seconds=timeout_s,
            max_retries=max_retries,
            max_concurrency=max_conc,
        )

    def resolve_provider_chain(self, env: Mapping[str, str] | None = None) -> tuple[str | None, str | None]:
        """Resolve `(primary_id, fallback_id)` safely without emitting unconfigured failures."""
        src = os.environ if env is None else env
        if self.preference == "disabled":
            return (None, None)

        has_fb = _has_usable_fallback_auth(
            self.fallback_model,
            src,
            explicit_api_key=self.fallback_api_key,
        )
        fb_id = "structured_fallback" if has_fb else None

        if self.preference == "gemini_decision":
            return ("gemini_decision", fb_id) if self.gemini_api_key else (None, None)
        if self.preference == "typesafe_jev":
            return ("typesafe_jev", fb_id) if self.typesafe_api_key else (None, None)
        if self.preference == "structured_fallback":
            return ("structured_fallback", None) if has_fb else (None, None)

        # preference == "auto"
        if self.gemini_api_key:
            return ("gemini_decision", fb_id)
        if self.typesafe_api_key:
            return ("typesafe_jev", fb_id)
        if has_fb:
            return ("structured_fallback", None)
        return (None, None)


class FallbackDecisionProvider:
    """Fail-closed wrapper delegating from calibrated primary to uncalibrated fallback on error."""

    def __init__(
        self,
        primary: DecisionProvider,
        fallback: DecisionProvider | None = None,
    ) -> None:
        self._primary = primary
        self._fallback = fallback

    @property
    def provider_id(self) -> str:
        return self._primary.provider_id

    @property
    def model_id(self) -> str:
        return self._primary.model_id

    @property
    def calibrated(self) -> bool:
        return self._primary.calibrated

    @property
    def calibration_profile(self) -> ProviderCalibrationProfile:
        return self._primary.calibration_profile

    @property
    def max_concurrency(self) -> int:
        raw = getattr(self._primary, "max_concurrency", None)
        return max(1, int(raw)) if raw is not None else DEFAULT_MAX_CONCURRENCY

    def evaluate(
        self,
        state: DecisionState,
        questions: Sequence[DecisionQuestion],
    ) -> DecisionBatchResult:
        try:
            res = self._primary.evaluate(state, questions)
        except Exception as exc:
            err_msg = redact_secrets(
                f"{type(exc).__name__}: {exc}",
                [s for s in (getattr(self._primary, "_api_key", ""),) if s],
            )
            res = DecisionBatchResult(
                answers={
                    q.id: DecisionAnswer(
                        question_id=q.id,
                        question_type=q.question_type,
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id=self._primary.provider_id,
                        model_id=self._primary.model_id,
                        error=err_msg,
                    )
                    for q in questions
                },
                provider_id=self._primary.provider_id,
                model_id=self._primary.model_id,
                calibrated=False,
                warnings=(err_msg,),
            )

        all_errored = bool(questions) and (
            not res.answers or all(a.error is not None for a in res.answers.values())
        )
        if not all_errored:
            return res

        if self._fallback is None:
            # Fail closed directly: mark uncalibrated on degraded primary errors
            downgraded = {
                qid: build_answer_with_uncalibrated_guard(ans, degraded_from=self._primary.provider_id)
                for qid, ans in res.answers.items()
            }
            return DecisionBatchResult(
                answers=downgraded,
                provider_id=res.provider_id,
                model_id=res.model_id,
                calibrated=False,
                api_latency_ms=res.api_latency_ms,
                input_tokens=res.input_tokens,
                output_tokens=res.output_tokens,
                degraded_from=self._primary.provider_id,
                warnings=res.warnings,
            )

        try:
            fb_res = self._fallback.evaluate(state, questions)
        except Exception as fb_exc:
            fb_err = redact_secrets(
                f"{type(fb_exc).__name__}: {fb_exc}",
                [s for s in (getattr(self._fallback, "_api_key", ""),) if s],
            )
            fb_res = DecisionBatchResult(
                answers={
                    q.id: DecisionAnswer(
                        question_id=q.id,
                        question_type=q.question_type,
                        selected=None,
                        probability=0.0,
                        calibrated=False,
                        provider_id=self._fallback.provider_id,
                        model_id=self._fallback.model_id,
                        error=fb_err,
                    )
                    for q in questions
                },
                provider_id=self._fallback.provider_id,
                model_id=self._fallback.model_id,
                calibrated=False,
                warnings=(fb_err,),
            )
        downgraded_fb = {
            qid: build_answer_with_uncalibrated_guard(ans, degraded_from=self._primary.provider_id)
            for qid, ans in fb_res.answers.items()
        }
        return DecisionBatchResult(
            answers=downgraded_fb,
            provider_id=fb_res.provider_id,
            model_id=fb_res.model_id,
            calibrated=False,
            api_latency_ms=res.api_latency_ms + fb_res.api_latency_ms,
            input_tokens=res.input_tokens + fb_res.input_tokens,
            output_tokens=res.output_tokens + fb_res.output_tokens,
            degraded_from=self._primary.provider_id,
            warnings=tuple([*res.warnings, *fb_res.warnings, f"Degraded from {self._primary.provider_id} to {fb_res.provider_id}"]),
        )

    def evaluate_many(
        self,
        items: Sequence[tuple[DecisionState, Sequence[DecisionQuestion]]],
        *,
        max_concurrency: int | None = None,
    ) -> list[DecisionBatchResult]:
        eff_conc = self.max_concurrency if max_concurrency is None else max(1, int(max_concurrency))
        return run_bounded_batch(
            lambda pair: self.evaluate(pair[0], pair[1]),
            items,
            max_concurrency=eff_conc,
        )

    def close(self) -> None:
        self._primary.close()
        if self._fallback is not None:
            self._fallback.close()

    def __enter__(self) -> FallbackDecisionProvider:
        return self

    def __exit__(self, exc_type: object, exc: object, tb: object) -> None:
        self.close()


def _build_single_provider(
    provider_id: str,
    cfg: DecisionConfig,
    *,
    gemini_transport: object | None = None,
    typesafe_transport: object | None = None,
) -> DecisionProvider:
    if provider_id == "gemini_decision":
        from .gemini_decision import GeminiDecisionProvider

        return GeminiDecisionProvider(
            api_key=cfg.gemini_api_key,
            base_url=cfg.gemini_base_url,
            timeout_seconds=cfg.timeout_seconds,
            max_retries=cfg.max_retries,
            max_concurrency=cfg.max_concurrency,
            transport=gemini_transport,  # type: ignore[arg-type]
        )
    if provider_id == "typesafe_jev":
        from .typesafe_jev import TypeSafeJevProvider

        return TypeSafeJevProvider(
            api_key=cfg.typesafe_api_key,
            base_url=cfg.typesafe_base_url,
            include_images=cfg.typesafe_include_images,
            timeout_seconds=cfg.timeout_seconds,
            max_retries=cfg.max_retries,
            max_concurrency=cfg.max_concurrency,
            transport=typesafe_transport,  # type: ignore[arg-type]
        )
    if provider_id == "structured_fallback":
        from .structured_fallback import StructuredFallbackProvider

        return StructuredFallbackProvider(
            model=cfg.fallback_model,
            api_key=cfg.fallback_api_key,
            timeout_seconds=cfg.timeout_seconds,
            max_concurrency=cfg.max_concurrency,
        )
    raise ValueError(f"Unsupported provider_id: {provider_id!r}")


def create_decision_provider(
    config: DecisionConfig | None = None,
    *,
    env: Mapping[str, str] | None = None,
    wrap_fallback: bool = True,
    gemini_transport: object | None = None,
    typesafe_transport: object | None = None,
) -> DecisionProvider | None:
    """Instantiate configured BYOK decision provider (or None if disabled/unconfigured)."""
    cfg = config or DecisionConfig.from_env(env)
    primary_id, fallback_id = cfg.resolve_provider_chain(env)
    if primary_id is None:
        return None
    primary = _build_single_provider(
        primary_id,
        cfg,
        gemini_transport=gemini_transport,
        typesafe_transport=typesafe_transport,
    )
    if not wrap_fallback or primary_id == "structured_fallback":
        return primary
    fallback = (
        _build_single_provider(fallback_id, cfg)
        if fallback_id is not None
        else None
    )
    return FallbackDecisionProvider(primary, fallback)
