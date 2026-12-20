"""Typed contracts for Rook 2.0 Pillar 2 (`DecisionProvider` seam)."""

from __future__ import annotations

import json
import math
from dataclasses import dataclass, field
from typing import Any, Literal, Mapping, Sequence, TypeAlias

from ..reconcile.models import MatchOutcome, ReconcileReport

MAX_IMAGE_BYTES = 2 * 1024 * 1024  # 2 MiB
MAX_STATE_BYTES = 64 * 1024  # 64 KiB
MAX_CHOICE_OPTIONS = 255
MIN_CHOICE_OPTIONS = 2
MIN_SCORE_LEVELS = 2
MAX_SCORE_LEVELS = 10


def safe_clamp01(val: Any, default: float = 0.0) -> float:
    """Safely convert a numeric value into finite `[0.0, 1.0]`, returning `default` on null/NaN/error."""
    if val is None or isinstance(val, bool):
        return default
    try:
        f = float(val)
    except (TypeError, ValueError):
        return default
    if not math.isfinite(f):
        return default
    return max(0.0, min(1.0, f))

DEFAULT_ESCAPE_OPTIONS: tuple[str, ...] = (
    "NEW_ELEMENT",
    "GENUINE_REMOVAL",
    "UNCLASSIFIED",
    "ESCALATE",
)

PolicyDisposition: TypeAlias = Literal[
    "decision_auto",
    "needs_confirmation",
    "clean_escape",
]
TaggingDisposition: TypeAlias = Literal[
    "tag_auto",
    "needs_confirmation",
    "unclassified",
]
NoulGateDisposition: TypeAlias = Literal[
    "confident_yes",
    "borderline",
    "confident_no",
]


@dataclass(frozen=True, slots=True)
class ImageAsset:
    """In-memory multimodal image payload attached to a `DecisionState`."""

    data: bytes
    mime_type: Literal["image/png", "image/jpeg"] = "image/png"
    label: str = "diff_img"

    def __post_init__(self) -> None:
        if not isinstance(self.data, (bytes, bytearray)) or len(self.data) == 0:
            raise ValueError("ImageAsset.data must be non-empty bytes.")
        if len(self.data) > MAX_IMAGE_BYTES:
            raise ValueError(
                f"ImageAsset.data exceeds {MAX_IMAGE_BYTES} byte limit ({len(self.data)} bytes)."
            )
        if self.mime_type not in ("image/png", "image/jpeg"):
            raise ValueError(
                f"Unsupported ImageAsset.mime_type {self.mime_type!r}; expected 'image/png' or 'image/jpeg'."
            )
        if not isinstance(self.label, str) or not self.label.strip():
            raise ValueError("ImageAsset.label must be a non-empty string.")


@dataclass(frozen=True, slots=True)
class DecisionState:
    """Structured real-coordinate geometry/BIM state + optional visual context."""

    state: Mapping[str, Any]
    images: tuple[ImageAsset, ...] = ()
    state_id: str = ""

    def __post_init__(self) -> None:
        if not isinstance(self.state, Mapping):
            raise ValueError("DecisionState.state must be a mapping.")
        try:
            serialized = json.dumps(
                dict(self.state), sort_keys=True, separators=(",", ":"), ensure_ascii=False
            )
        except TypeError as exc:
            raise ValueError(f"DecisionState.state must be JSON-serializable: {exc}") from exc
        if len(serialized.encode("utf-8")) > MAX_STATE_BYTES:
            raise ValueError(
                f"DecisionState serialized payload exceeds {MAX_STATE_BYTES} UTF-8 bytes."
            )
        if not isinstance(self.images, tuple):
            object.__setattr__(self, "images", tuple(self.images))
        for img in self.images:
            if not isinstance(img, ImageAsset):
                raise ValueError("DecisionState.images entries must be ImageAsset instances.")

    def canonical_json(self) -> str:
        """Return deterministic compact UTF-8 JSON representation of `state`."""
        return json.dumps(
            dict(self.state), sort_keys=True, separators=(",", ":"), ensure_ascii=False
        )


@dataclass(frozen=True, slots=True)
class ChoiceQuestion:
    """Closed multi-class choice question with mandatory escape validation by default."""

    id: str
    instructions: str
    options: tuple[str, ...]
    criteria: Mapping[str, str] | None = None
    escape_options: tuple[str, ...] = DEFAULT_ESCAPE_OPTIONS
    require_escape: bool = True

    def __post_init__(self) -> None:
        if not isinstance(self.id, str) or not self.id.strip():
            raise ValueError("Question.id must be a non-empty string.")
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("ChoiceQuestion.instructions must be non-empty.")
        opts = tuple(self.options)
        if len(opts) < MIN_CHOICE_OPTIONS or len(opts) > MAX_CHOICE_OPTIONS:
            raise ValueError(
                f"ChoiceQuestion.options count must be in [{MIN_CHOICE_OPTIONS}, {MAX_CHOICE_OPTIONS}]; got {len(opts)}."
            )
        if any(not isinstance(o, str) or not o.strip() for o in opts):
            raise ValueError("ChoiceQuestion.options must contain only non-empty strings.")
        if len(set(opts)) != len(opts):
            raise ValueError("ChoiceQuestion.options must be distinct.")
        object.__setattr__(self, "options", opts)
        object.__setattr__(self, "escape_options", tuple(self.escape_options))

        if self.require_escape:
            esc_set = set(self.escape_options)
            if not any(o in esc_set for o in opts):
                raise ValueError(
                    "ChoiceQuestion requires at least one escape option when require_escape=True."
                )

        if self.criteria is not None:
            for k, v in self.criteria.items():
                if k not in opts:
                    raise ValueError(f"ChoiceQuestion.criteria key {k!r} is not in options.")
                if not isinstance(v, str) or not v.strip():
                    raise ValueError(f"ChoiceQuestion.criteria[{k!r}] must be a non-empty string.")

    def effective_criteria(self) -> dict[str, str]:
        """Return `{option: description}` map honoring `.rook/conventions.yaml` descriptions."""
        if self.criteria is None:
            return {opt: opt for opt in self.options}
        return {opt: self.criteria.get(opt, opt) for opt in self.options}

    @property
    def question_type(self) -> Literal["choice"]:
        return "choice"


@dataclass(frozen=True, slots=True)
class ScoreQuestion:
    """Ordered rubric scoring question (`2..10` levels)."""

    id: str
    instructions: str
    levels: tuple[str, ...]

    def __post_init__(self) -> None:
        if not isinstance(self.id, str) or not self.id.strip():
            raise ValueError("Question.id must be a non-empty string.")
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("ScoreQuestion.instructions must be non-empty.")
        lvls = tuple(self.levels)
        if len(lvls) < MIN_SCORE_LEVELS or len(lvls) > MAX_SCORE_LEVELS:
            raise ValueError(
                f"ScoreQuestion.levels count must be in [{MIN_SCORE_LEVELS}, {MAX_SCORE_LEVELS}]; got {len(lvls)}."
            )
        if any(not isinstance(l, str) or not l.strip() for l in lvls):
            raise ValueError("ScoreQuestion.levels must contain only non-empty strings.")
        if len(set(lvls)) != len(lvls):
            raise ValueError("ScoreQuestion.levels must be distinct.")
        object.__setattr__(self, "levels", lvls)

    @property
    def question_type(self) -> Literal["score"]:
        return "score"


@dataclass(frozen=True, slots=True)
class NoulQuestion:
    """Calibrated boolean proposition question (`p in [0.0, 1.0]`)."""

    id: str
    instructions: str
    true_criteria: str | None = None
    false_criteria: str | None = None

    def __post_init__(self) -> None:
        if not isinstance(self.id, str) or not self.id.strip():
            raise ValueError("Question.id must be a non-empty string.")
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("NoulQuestion.instructions must be non-empty.")
        if self.true_criteria is not None:
            if not isinstance(self.true_criteria, str) or not self.true_criteria.strip():
                raise ValueError("NoulQuestion.true_criteria must be a non-empty string when provided.")
        if self.false_criteria is not None:
            if not isinstance(self.false_criteria, str) or not self.false_criteria.strip():
                raise ValueError("NoulQuestion.false_criteria must be a non-empty string when provided.")

    @property
    def question_type(self) -> Literal["noul"]:
        return "noul"


@dataclass(frozen=True, slots=True)
class BoxQuestion:
    """Normalized 2D viewport localization question (`[top, bottom, left, right] in [0, 1]`)."""

    id: str
    instructions: str
    asset_label: str | None = None

    def __post_init__(self) -> None:
        if not isinstance(self.id, str) or not self.id.strip():
            raise ValueError("Question.id must be a non-empty string.")
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("BoxQuestion.instructions must be non-empty.")

    @property
    def question_type(self) -> Literal["box"]:
        return "box"


DecisionQuestion: TypeAlias = ChoiceQuestion | ScoreQuestion | NoulQuestion | BoxQuestion


def compute_runner_up_margin(distribution: Mapping[str, float] | None) -> float | None:
    """Compute strict `p_top1 - p_top2` margin; returns None if fewer than 2 entries exist."""
    if not distribution or len(distribution) < 2:
        return None
    probs = sorted((float(v) for v in distribution.values() if math.isfinite(float(v))), reverse=True)
    if len(probs) < 2:
        return None
    return max(0.0, min(1.0, probs[0] - probs[1]))


@dataclass(frozen=True, slots=True)
class DecisionAnswer:
    """Evaluated output for a single `DecisionQuestion`."""

    question_id: str
    question_type: Literal["choice", "score", "noul", "box"]
    selected: Any
    probability: float
    runner_up_margin: float | None = None
    distribution: Mapping[str, float] | None = None
    normalized_score: float | None = None
    level_index: float | None = None
    calibrated: bool = False
    provider_id: str = ""
    model_id: str = ""
    api_latency_ms: float = 0.0
    input_tokens: int = 0
    output_tokens: int = 0
    error: str | None = None


@dataclass(frozen=True, slots=True)
class DecisionBatchResult:
    """Evaluated outputs for a single `(DecisionState, questions)` call."""

    answers: Mapping[str, DecisionAnswer]
    provider_id: str
    model_id: str
    calibrated: bool
    api_latency_ms: float = 0.0
    input_tokens: int = 0
    output_tokens: int = 0
    degraded_from: str | None = None
    warnings: tuple[str, ...] = ()


@dataclass(frozen=True, slots=True)
class ProviderCalibrationProfile:
    """Per-provider calibrated gating thresholds and multimodal defaults."""

    provider_id: str
    model_id: str
    calibrated: bool
    tau_auto: float
    tau_review: float
    delta_auto: float
    include_images_default: bool = True
    profile_version: str = "phase0-v1"
    intake_tau_auto: float | None = None
    intake_delta_auto: float | None = None


@dataclass(frozen=True, slots=True)
class ConfirmationProposal:
    """Human 1-click confirmation proposal emitted for unresolved/uncalibrated/conflict items."""

    after_uuid: str
    candidate_canonical_ids: tuple[str, ...]
    proposed_canonical_id: str | None
    selected_option: str | None
    probability: float
    runner_up_margin: float | None
    has_field_note_conflict: bool
    is_topology_change: bool
    reason: str
    calibrated: bool = False
    provider_id: str = ""
    render_png: bytes | None = None


@dataclass(slots=True)
class AdjudicatedReconcileResult:
    """Combined Pillar 1 + Pillar 2 reconciliation result with human-confirmable proposals."""

    report: ReconcileReport
    auto_accepted: list[MatchOutcome] = field(default_factory=list)
    confirmations: list[ConfirmationProposal] = field(default_factory=list)
    clean_escapes: list[str] = field(default_factory=list)
    clean_escape_reasons: dict[str, str] = field(default_factory=dict)
    degraded_calls: int = 0
    total_latency_ms: float = 0.0
    total_input_tokens: int = 0
    total_output_tokens: int = 0
    warnings: list[str] = field(default_factory=list)
    stage_telemetry: dict[str, Any] | None = None
