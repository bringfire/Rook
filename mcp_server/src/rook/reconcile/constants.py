"""Constants, UserStrings budgets, and canonical UUID helpers for Rook 2.0 Pillar 1."""

from __future__ import annotations

import json
import re
import uuid
from typing import Sequence

KEY_CANONICAL_ID = "rook:canonical_id"
KEY_DERIVED_FROM = "rook:derived_from"
KEY_IDENTITY_SOURCE = "rook:identity_source"
KEY_IDENTITY_EPOCH = "rook:identity_epoch"
KEY_FIELD_NOTE = "field_note"
KEY_GH2_PROVENANCE = "rook.provenance.v1"
KEY_GH2_BAKE_TIME = "rook:bake_time"

DOMAIN_SEMANTIC_KEYS = (
    "subsystem",
    "role",
    "material_intent",
    "category",
    "clearance_rule",
    "design_option",
    "field_note",
    "revit.level",
    "revit.documentKey",
    "revit.gridZone",
)

# Canonical Spec v1.1 Section 3.1 enum.
IDENTITY_SOURCES = frozenset(
    {
        "exact_uuid",
        "gh2_bake_slot",
        "command_lineage",
        "copy_mint",
        "bipartite_auto",
        "decision_auto",
        "human_confirmed",
        "new_mint",
    }
)

MAX_ROOK_KEYS = 32
MAX_VALUE_BYTES = 512
MAX_TOTAL_BYTES = 4096
MAX_DERIVED_FROM = 8
MAX_DERIVED_FROM_BYTES = 384
BATCH_CHUNK_SIZE = 500
MAX_LINEAGE_CHAIN_FRAMES = 5

_LOWER_RFC4122_RE = re.compile(
    r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"
)
_NIL_UUID = "00000000-0000-0000-0000-000000000000"


def is_valid_canonical_uuid(value: str | None) -> bool:
    """Return True if `value` is a strictly lowercase non-nil 36-char RFC-4122 UUID."""
    if not isinstance(value, str) or len(value) != 36 or value == _NIL_UUID:
        return False
    return bool(_LOWER_RFC4122_RE.match(value))


def normalize_uuid_str(value: str | None) -> str | None:
    """Normalize valid UUID string to lowercase hyphenated form, or return None."""
    if not isinstance(value, str):
        return None
    stripped = value.strip().lower()
    if not is_valid_canonical_uuid(stripped):
        try:
            parsed = str(uuid.UUID(stripped)).lower()
        except Exception:
            return None
        return parsed if parsed != _NIL_UUID else None
    return stripped


def mint_canonical_uuid() -> str:
    """Mint a strictly lowercase RFC-4122 UUIDv4 string."""
    return str(uuid.uuid4()).lower()


def parse_derived_from(raw: str | Sequence[str] | None) -> tuple[str, ...]:
    """Parse `rook:derived_from` JSON array or sequence into valid lowercase UUIDs."""
    if raw is None:
        return ()
    items: Sequence[object]
    if isinstance(raw, str):
        s = raw.strip()
        if not s:
            return ()
        try:
            decoded = json.loads(s)
        except Exception:
            return ()
        if not isinstance(decoded, list):
            return ()
        items = decoded
    else:
        items = raw

    out: list[str] = []
    seen: set[str] = set()
    for item in items:
        if isinstance(item, str):
            norm = normalize_uuid_str(item)
            if norm and norm not in seen:
                seen.add(norm)
                out.append(norm)
    return tuple(out[:MAX_DERIVED_FROM])


def encode_derived_from(
    parent_ids: Sequence[str],
    *,
    prior_derived: Sequence[str] = (),
) -> tuple[str, bool]:
    """Encode deterministic sorted `rook:derived_from` capped at <= 8 UUIDs and <= 384 UTF-8 bytes."""
    unique_valid: list[str] = []
    seen: set[str] = set()
    for pid in (*parent_ids, *prior_derived):
        norm = normalize_uuid_str(pid)
        if norm and norm not in seen:
            seen.add(norm)
            unique_valid.append(norm)
    unique_valid.sort()

    truncated = False
    if len(unique_valid) > MAX_DERIVED_FROM:
        unique_valid = unique_valid[:MAX_DERIVED_FROM]
        truncated = True

    while unique_valid:
        encoded = json.dumps(unique_valid, separators=(",", ":"))
        if len(encoded.encode("utf-8")) <= MAX_DERIVED_FROM_BYTES:
            return encoded, truncated
        unique_valid.pop()
        truncated = True

    return "[]", truncated
