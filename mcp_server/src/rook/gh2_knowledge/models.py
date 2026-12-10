"""Data models, constants, and validation helpers for Slice 4 GH2 knowledge."""

from __future__ import annotations

import hashlib
import json
import re
from dataclasses import dataclass, field
from typing import Any

KNOWLEDGE_SCHEMA_VERSION = "rook.gh2.knowledge/1"
NOTE_SCHEMA_VERSION = "rook.gh2.knowledge_note/1"
DB_SCHEMA_VERSION = "rook.gh2.knowledge_db/1"

DB_FILENAME = "gh2-knowledge.sqlite3"
USER_NOTES_DIRNAME = "gh2-user-notes"
MAX_USER_NOTE_UTF8_BYTES = 65_536

DEFAULT_RHINO9_GH2_DIR = r"C:\Program Files\Rhino 9\Plug-ins\Grasshopper2"

VALID_TIERS: tuple[str, ...] = ("quick", "context", "errors", "raw")
VALID_NOTE_TYPES: tuple[str, ...] = (
    "component",
    "recipe",
    "struggle",
    "topic",
    "term",
    "example",
    "sdk_type",
    "sdk_member",
)
VALID_RECORD_NOTE_TYPES: tuple[str, ...] = ("component", "recipe", "struggle", "topic")
VALID_SOURCE_KINDS: tuple[str, ...] = (
    "curated_note",
    "user_note",
    "curriculum_ghz",
    "rhino9_example_ghz",
    "rhino9_spec",
    "rhino9_term",
    "rhino9_topic",
    "sdk_xml",
    "live_library",
)

SOURCE_PRIORITY: dict[str, int] = {
    "user_note": 500,
    "curated_note": 400,
    "curriculum_ghz": 350,
    "live_library": 300,
    "rhino9_spec": 250,
    "rhino9_topic": 220,
    "rhino9_example_ghz": 200,
    "sdk_xml": 150,
    "rhino9_term": 100,
}

NOTE_ID_RE = re.compile(r"^[a-z0-9][a-z0-9_-]{1,79}$")
WINDOWS_RESERVED_BASENAMES: frozenset[str] = frozenset(
    {
        "con",
        "prn",
        "aux",
        "nul",
        *(f"com{i}" for i in range(1, 10)),
        *(f"lpt{i}" for i in range(1, 10)),
    }
)


class InvalidQueryError(ValueError):
    """Raised when a search query is blank or contains no searchable tokens."""


class InvalidNoteIdError(ValueError):
    """Raised when a user note ID fails format or Windows device-name rules."""


class NoteContainmentError(ValueError):
    """Raised when the user notes directory or file path violates containment."""


class NoteSizeError(ValueError):
    """Raised when serialized note JSON exceeds MAX_USER_NOTE_UTF8_BYTES."""


class CorpusRootError(ValueError):
    """Raised when a configured or caller-supplied corpus root fails validation."""

    def __init__(self, error_code: str, message: str) -> None:
        super().__init__(message)
        self.error_code = error_code
        self.message = message


def validate_note_id(note_id: str) -> str:
    """Validate canonical note_id slug and reject Windows reserved device basenames."""
    if not isinstance(note_id, str):
        raise InvalidNoteIdError("note_id must be a string.")
    normalized = note_id.strip()
    if not NOTE_ID_RE.fullmatch(normalized):
        raise InvalidNoteIdError(
            "note_id must be 2-80 lowercase characters matching ^[a-z0-9][a-z0-9_-]{1,79}$."
        )
    if normalized in WINDOWS_RESERVED_BASENAMES:
        raise InvalidNoteIdError(f"note_id {normalized!r} is a reserved Windows device name.")
    return normalized


def slugify_note_id(note_type: str, title: str) -> str:
    """Derive a deterministic safe note_id from note_type and title without lossy collisions."""
    cleaned_title = title.strip()
    lowered = cleaned_title.lower()
    ascii_slug = re.sub(r"[^a-z0-9]+", "_", lowered).strip("_")
    lossy = (not ascii_slug) or (ascii_slug != re.sub(r"\s+", "_", lowered))
    prefix = f"gh2_{note_type}"
    base = f"{prefix}_{ascii_slug}" if ascii_slug else prefix
    if lossy or len(base) > 68:
        digest = hashlib.sha256(f"{note_type}:{cleaned_title}".encode("utf-8")).hexdigest()[:8]
        base = f"{base[:59].rstrip('_-')}_{digest}"
    return validate_note_id(base)


def canonical_note_sha256(note_payload: dict[str, Any]) -> str:
    """Compute stable SHA-256 over a note's semantic content fields."""
    canonical = {
        "schemaVersion": note_payload.get("schemaVersion", NOTE_SCHEMA_VERSION),
        "noteId": note_payload.get("noteId"),
        "noteType": note_payload.get("noteType"),
        "title": note_payload.get("title"),
        "tags": note_payload.get("tags") or [],
        "gh1Pitfall": note_payload.get("gh1Pitfall") or "",
        "tiers": note_payload.get("tiers") or {},
        "updatedAtUtc": note_payload.get("updatedAtUtc") or "",
    }
    encoded = json.dumps(canonical, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    return hashlib.sha256(encoded).hexdigest()


@dataclass(frozen=True)
class KnowledgeRecord:
    """Normalized item indexed into SQLite or evaluated in bundled fallback."""

    item_id: str
    logical_note_id: str | None
    source_kind: str
    note_type: str
    source_priority: int
    title: str
    summary: str
    context_text: str
    errors: tuple[str, ...]
    raw: dict[str, Any]
    content_sha256: str | None
    tags: tuple[str, ...]
    component_entries: tuple[tuple[str, str], ...] = ()
    component_search_text: str = ""
    raw_search_text: str = ""
    updated_at_utc: str = ""


@dataclass(frozen=True)
class IndexSkip:
    """Audit record for an unindexed or refused file during corpus ingestion."""

    source_path: str
    source_kind: str
    reason_code: str
    detail: str
