"""Bundled GH2 knowledge assets, authoritative user notes, and sidecar-free FTS5 SQLite index."""

from __future__ import annotations

import contextlib
import ctypes
import hashlib
import json
import os
import re
import sqlite3
import stat
import sys
import threading
import unicodedata
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator

from rook.gh2_index.contracts import load_contracts
from rook.gh2_index.storage import resolve_data_dir
from rook.runtime_paths import get_bundled_knowledge_root

from .models import (
    DB_FILENAME,
    DB_SCHEMA_VERSION,
    MAX_USER_NOTE_UTF8_BYTES,
    NOTE_SCHEMA_VERSION,
    SOURCE_PRIORITY,
    USER_NOTES_DIRNAME,
    VALID_RECORD_NOTE_TYPES,
    IndexSkip,
    InvalidNoteIdError,
    InvalidQueryError,
    KnowledgeRecord,
    NoteContainmentError,
    NoteSizeError,
    canonical_note_sha256,
    validate_note_id,
)
from .parsers import parse_ghz_file

_IN_PROCESS_LOCKS: dict[str, threading.Lock] = {}
_IN_PROCESS_LOCKS_GUARD = threading.Lock()

_DDL_SQL = """
CREATE TABLE IF NOT EXISTS index_meta (
    meta_key TEXT PRIMARY KEY,
    meta_value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS knowledge_items (
    item_id TEXT PRIMARY KEY,
    logical_note_id TEXT,
    source_kind TEXT NOT NULL,
    note_type TEXT NOT NULL,
    source_priority INTEGER NOT NULL,
    title TEXT NOT NULL,
    summary TEXT NOT NULL,
    context_text TEXT NOT NULL,
    errors_json TEXT NOT NULL,
    raw_json TEXT NOT NULL,
    content_sha256 TEXT,
    tags_text TEXT NOT NULL,
    tags_json TEXT NOT NULL DEFAULT '[]',
    updated_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS example_components (
    example_item_id TEXT NOT NULL REFERENCES knowledge_items(item_id) ON DELETE CASCADE,
    component_key TEXT NOT NULL,
    component_name TEXT NOT NULL,
    PRIMARY KEY (example_item_id, component_key, component_name)
);

CREATE TABLE IF NOT EXISTS index_skips (
    source_path TEXT PRIMARY KEY,
    source_kind TEXT NOT NULL,
    reason_code TEXT NOT NULL,
    detail TEXT NOT NULL
);

CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(
    item_id UNINDEXED,
    title,
    summary,
    context_text,
    tags_text,
    errors_text,
    component_search_text,
    raw_search_text,
    tokenize='unicode61'
);
"""

_TOKEN_RE = re.compile(r"[^\W_]+", re.UNICODE)


def _now_utc() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def extract_search_tokens(text: str) -> list[str]:
    """Extract lowercase unicode61-aligned alphanumeric tokens (diacritic-folded, splitting on punctuation/_)."""
    normalized = unicodedata.normalize("NFKD", text)
    folded = "".join(ch for ch in normalized if not unicodedata.combining(ch))
    return [tok.lower() for tok in _TOKEN_RE.findall(folded)]


def tokenize_query(query: str) -> list[str]:
    """Validate and extract searchable query tokens matching unicode61 whole-token semantics."""
    if not isinstance(query, str) or not query.strip():
        raise InvalidQueryError("query must be a non-empty string.")
    tokens = extract_search_tokens(query)
    if not tokens:
        raise InvalidQueryError("query contains no searchable alphanumeric tokens.")
    return tokens


def build_fts5_match_expression(tokens: list[str]) -> str:
    """Build a safe bound FTS5 MATCH expression with individually quoted literal tokens."""
    return " ".join(f'"{tok}"' for tok in tokens)


def resolve_bundled_gh2_knowledge_root() -> Path:
    """Locate bundled Rook-authored GH2 notes/examples across checkout and wheel installs."""
    primary = get_bundled_knowledge_root() / "gh2"
    if (primary / "manifest.json").is_file() and (primary / "notes").is_dir():
        return primary
    wheel_bundled = Path(__file__).resolve().parent / "_bundled"
    if (wheel_bundled / "manifest.json").is_file() and (wheel_bundled / "notes").is_dir():
        return wheel_bundled
    return primary


def resolve_knowledge_db_path(storage_root: str | os.PathLike[str] | None = None) -> Path:
    return resolve_data_dir(storage_root) / DB_FILENAME


def resolve_user_notes_dir(storage_root: str | os.PathLike[str] | None = None) -> Path:
    return resolve_data_dir(storage_root) / USER_NOTES_DIRNAME


def validate_user_notes_dir(
    data_dir: Path,
    *,
    create_if_missing: bool = False,
) -> Path | None:
    """Ensure `<data_dir>/gh2-user-notes` is real and contained inside resolved `data_dir`."""
    if not data_dir.exists() and not create_if_missing:
        return None
    if create_if_missing:
        data_dir.mkdir(parents=True, exist_ok=True)
    resolved_data = Path(os.path.realpath(data_dir))
    expected_notes = resolved_data / USER_NOTES_DIRNAME
    raw_notes = data_dir / USER_NOTES_DIRNAME

    try:
        st = os.lstat(raw_notes)
    except FileNotFoundError:
        if not create_if_missing:
            return None
        raw_notes.mkdir(parents=True, exist_ok=True)
        resolved_notes = Path(os.path.realpath(raw_notes))
        if resolved_notes != expected_notes or not resolved_notes.is_relative_to(resolved_data):
            raise NoteContainmentError("gh2-user-notes directory resolves outside data_dir.")
        return resolved_notes
    except OSError as exc:
        raise NoteContainmentError(f"Cannot inspect gh2-user-notes directory: {exc}") from exc

    reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    if not stat.S_ISDIR(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & reparse_flag):
        raise NoteContainmentError("gh2-user-notes exists but is not a real directory (junction/symlink/file refused).")
    resolved_notes = Path(os.path.realpath(raw_notes))
    if resolved_notes != expected_notes or not resolved_notes.is_relative_to(resolved_data):
        raise NoteContainmentError("gh2-user-notes resolves outside resolved data_dir.")
    return resolved_notes


@contextlib.contextmanager
def acquire_knowledge_write_lock(
    data_dir: Path,
    *,
    timeout_ms: int = 10_000,
) -> Iterator[None]:
    """Serialize all writes to `<data_dir>/gh2-user-notes` and `gh2-knowledge.sqlite3`."""
    resolved_key = os.path.realpath(data_dir).upper()
    with _IN_PROCESS_LOCKS_GUARD:
        thread_lock = _IN_PROCESS_LOCKS.get(resolved_key)
        if thread_lock is None:
            thread_lock = threading.Lock()
            _IN_PROCESS_LOCKS[resolved_key] = thread_lock

    acquired_thread = thread_lock.acquire(timeout=max(1.0, timeout_ms / 1000.0))
    if not acquired_thread:
        raise TimeoutError("Timed out waiting for GH2 knowledge writer thread lock.")

    handle = None
    try:
        if sys.platform == "win32":
            digest = hashlib.sha256(resolved_key.encode("utf-8")).hexdigest()[:16].upper()
            mutex_name = f"Local\\RookGh2Knowledge_{digest}"
            kernel32 = ctypes.windll.kernel32
            handle = kernel32.CreateMutexW(None, False, mutex_name)
            if not handle:
                raise OSError("Failed to create Windows named mutex for GH2 knowledge writer.")
            wait_res = kernel32.WaitForSingleObject(handle, max(0, int(timeout_ms)))
            if wait_res not in (0x00000000, 0x00000080):
                kernel32.CloseHandle(handle)
                handle = None
                raise TimeoutError("Timed out waiting for cross-process GH2 knowledge mutex.")
        yield
    finally:
        if handle is not None:
            kernel32 = ctypes.windll.kernel32
            try:
                kernel32.ReleaseMutex(handle)
            finally:
                kernel32.CloseHandle(handle)
        thread_lock.release()


def _record_from_note_json(payload: dict[str, Any], *, source_kind: str) -> KnowledgeRecord | None:
    if not isinstance(payload, dict):
        return None
    raw_note_id = payload.get("noteId")
    raw_note_type = payload.get("noteType")
    raw_title = payload.get("title")
    tiers = payload.get("tiers")
    if (
        not isinstance(raw_note_id, str)
        or not isinstance(raw_note_type, str)
        or not isinstance(raw_title, str)
        or not isinstance(tiers, dict)
    ):
        return None
    note_id = raw_note_id.strip()
    note_type = raw_note_type.strip()
    title = raw_title.strip()
    if not note_id or not note_type or not title:
        return None
    raw_quick = tiers.get("quick")
    if not isinstance(raw_quick, str):
        return None
    raw_context = tiers.get("context")
    if raw_context is not None and not isinstance(raw_context, str):
        return None
    quick = raw_quick.strip()
    context = (raw_context if raw_context is not None else quick).strip()
    raw_errs = tiers.get("errors")
    if raw_errs is None:
        raw_errs = []
    if not isinstance(raw_errs, list) or any(not isinstance(e, str) for e in raw_errs):
        return None
    errors = tuple(e.strip() for e in raw_errs if e.strip())
    raw_meta = tiers.get("raw")
    if raw_meta is None:
        raw_meta = {}
    if not isinstance(raw_meta, dict):
        return None
    raw_tags = payload.get("tags")
    if raw_tags is None:
        raw_tags = []
    if not isinstance(raw_tags, list) or any(not isinstance(t, str) for t in raw_tags):
        return None
    tags = tuple(t.strip() for t in raw_tags if t.strip())
    raw_pitfall = payload.get("gh1Pitfall")
    if raw_pitfall is not None and not isinstance(raw_pitfall, str):
        return None
    gh1_pitfall = (raw_pitfall or "").strip()
    if gh1_pitfall and f"GH1 pitfall: {gh1_pitfall}" not in context:
        context = f"{context}\n\nGH1 pitfall: {gh1_pitfall}".strip()
    raw_sha = payload.get("contentSha256")
    if raw_sha is not None and not isinstance(raw_sha, str):
        return None
    raw_updated = payload.get("updatedAtUtc")
    if raw_updated is not None and not isinstance(raw_updated, str):
        return None

    prefix = "user" if source_kind == "user_note" else "curated"
    raw_flat = json.dumps(raw_meta, ensure_ascii=False)
    return KnowledgeRecord(
        item_id=f"{prefix}:{note_id}",
        logical_note_id=note_id,
        source_kind=source_kind,
        note_type=note_type,
        source_priority=SOURCE_PRIORITY[source_kind],
        title=title,
        summary=quick or title,
        context_text=context or quick or title,
        errors=errors,
        raw=raw_meta,
        content_sha256=(raw_sha or "").strip() or canonical_note_sha256(payload),
        tags=tags,
        raw_search_text=raw_flat,
        updated_at_utc=raw_updated or "",
    )


def load_bundled_notes(bundled_root: Path | None = None) -> list[KnowledgeRecord]:
    """Read Rook-authored bundled notes under `knowledge/gh2/notes/` cleanly."""
    root = bundled_root or resolve_bundled_gh2_knowledge_root()
    notes_dir = root / "notes"
    if not notes_dir.is_dir():
        return []
    records: list[KnowledgeRecord] = []
    for path in sorted(notes_dir.rglob("*.json"), key=lambda p: p.as_posix().lower()):
        try:
            payload = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        rec = _record_from_note_json(payload, source_kind="curated_note")
        if rec is not None:
            records.append(rec)
    return records


def load_bundled_curriculum_ghz(bundled_root: Path | None = None) -> tuple[list[KnowledgeRecord], list[IndexSkip]]:
    """Extract topology summaries for bundled Rook-authored curriculum `.ghz` examples."""
    root = bundled_root or resolve_bundled_gh2_knowledge_root()
    ex_dir = root / "examples" / "curriculum"
    if not ex_dir.is_dir():
        return [], []
    table, limits, *_ = load_contracts()
    records: list[KnowledgeRecord] = []
    skips: list[IndexSkip] = []
    for ghz in sorted(ex_dir.glob("*.ghz"), key=lambda p: p.name.lower()):
        rec, skip = parse_ghz_file(ghz, table=table, limits=limits, source_kind="curriculum_ghz", note_type="example")
        if rec is not None:
            records.append(rec)
        elif skip is not None:
            skips.append(skip)
    return records, skips


def load_user_notes(data_dir: Path) -> list[KnowledgeRecord]:
    """Load authoritative user notes from `<data_dir>/gh2-user-notes/`, enforcing containment."""
    notes_dir = validate_user_notes_dir(data_dir, create_if_missing=False)
    if notes_dir is None:
        return []

    records: list[KnowledgeRecord] = []
    for item in sorted(notes_dir.glob("*.json"), key=lambda p: p.name.lower()):
        try:
            st = os.lstat(item)
        except OSError:
            continue
        reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
        if not stat.S_ISREG(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & reparse_flag):
            raise NoteContainmentError(f"Non-regular file/link inside gh2-user-notes: {item.name!r}")
        if Path(os.path.realpath(item)).parent != notes_dir:
            raise NoteContainmentError(f"User note resolves outside gh2-user-notes: {item.name!r}")
        try:
            stem_id = validate_note_id(item.stem)
            if stem_id != item.stem:
                continue
            fd = os.open(str(item), os.O_RDONLY | getattr(os, "O_BINARY", 0))
            try:
                fst = os.fstat(fd)
                if not stat.S_ISREG(fst.st_mode):
                    raise NoteContainmentError(f"Opened user note is not a regular file: {item.name!r}")
                if (st.st_dev and fst.st_dev and fst.st_dev != st.st_dev) or (st.st_ino and fst.st_ino and fst.st_ino != st.st_ino):
                    raise NoteContainmentError(f"User note identity changed during open: {item.name!r}")
                if fst.st_size > MAX_USER_NOTE_UTF8_BYTES:
                    continue
                with os.fdopen(fd, "rb") as fh:
                    fd = -1
                    raw_bytes = fh.read(MAX_USER_NOTE_UTF8_BYTES + 1)
            finally:
                if fd >= 0:
                    os.close(fd)
            if len(raw_bytes) > MAX_USER_NOTE_UTF8_BYTES:
                continue
            payload = json.loads(raw_bytes.decode("utf-8"))
        except (OSError, ValueError, InvalidNoteIdError):
            continue
        if not isinstance(payload, dict):
            continue
        if payload.get("noteType") not in VALID_RECORD_NOTE_TYPES:
            continue
        if not isinstance(payload.get("noteId"), str) or payload["noteId"] != item.stem:
            continue
        rec = _record_from_note_json(payload, source_kind="user_note")
        if rec is not None:
            records.append(rec)
    return records


def _connect_rw(db_path: Path) -> sqlite3.Connection:
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(str(db_path), timeout=5.0, isolation_level=None)
    conn.execute("PRAGMA journal_mode = DELETE;")
    conn.execute("PRAGMA foreign_keys = ON;")
    conn.execute("PRAGMA busy_timeout = 5000;")
    conn.executescript(_DDL_SQL)
    cols = {str(r[1]) for r in conn.execute("PRAGMA table_info(knowledge_items)").fetchall()}
    if "tags_json" not in cols:
        conn.execute("ALTER TABLE knowledge_items ADD COLUMN tags_json TEXT NOT NULL DEFAULT '[]';")
    return conn


def _connect_ro(db_path: Path) -> sqlite3.Connection:
    uri = db_path.resolve().as_uri() + "?mode=ro"
    conn = sqlite3.connect(uri, uri=True, timeout=5.0, isolation_level=None)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout = 5000;")
    return conn


def _delete_items_by_ids(conn: sqlite3.Connection, item_ids: list[str]) -> None:
    for i in range(0, len(item_ids), 200):
        chunk = item_ids[i : i + 200]
        placeholders = ",".join("?" for _ in chunk)
        conn.execute(f"DELETE FROM knowledge_fts WHERE item_id IN ({placeholders})", chunk)
        conn.execute(f"DELETE FROM example_components WHERE example_item_id IN ({placeholders})", chunk)
        conn.execute(f"DELETE FROM knowledge_items WHERE item_id IN ({placeholders})", chunk)


def _delete_source_kinds(conn: sqlite3.Connection, kinds: tuple[str, ...]) -> None:
    if not kinds:
        return
    placeholders = ",".join("?" for _ in kinds)
    rows = conn.execute(f"SELECT item_id FROM knowledge_items WHERE source_kind IN ({placeholders})", kinds).fetchall()
    ids = [r[0] for r in rows]
    _delete_items_by_ids(conn, ids)
    conn.execute(f"DELETE FROM index_skips WHERE source_kind IN ({placeholders})", kinds)


def _fts_norm(text: str) -> str:
    """Normalize text using extract_search_tokens so SQLite FTS5 matches fallback tokenization identically."""
    return " ".join(extract_search_tokens(text))


def _insert_record(conn: sqlite3.Connection, rec: KnowledgeRecord) -> None:
    errors_json = json.dumps(list(rec.errors), ensure_ascii=False)
    raw_json = json.dumps(rec.raw, ensure_ascii=False)
    tags_list = list(rec.tags)
    tags_text = " ".join(tags_list)
    tags_json = json.dumps(tags_list, ensure_ascii=False)
    errors_text = " ".join(rec.errors)

    conn.execute(
        """
        INSERT INTO knowledge_items (
            item_id, logical_note_id, source_kind, note_type, source_priority,
            title, summary, context_text, errors_json, raw_json,
            content_sha256, tags_text, tags_json, updated_at_utc
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        (
            rec.item_id,
            rec.logical_note_id,
            rec.source_kind,
            rec.note_type,
            rec.source_priority,
            rec.title,
            rec.summary,
            rec.context_text,
            errors_json,
            raw_json,
            rec.content_sha256,
            tags_text,
            tags_json,
            rec.updated_at_utc,
        ),
    )
    conn.execute(
        """
        INSERT INTO knowledge_fts (
            item_id, title, summary, context_text, tags_text,
            errors_text, component_search_text, raw_search_text
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?)
        """,
        (
            rec.item_id,
            _fts_norm(rec.title),
            _fts_norm(rec.summary),
            _fts_norm(rec.context_text),
            _fts_norm(tags_text),
            _fts_norm(errors_text),
            _fts_norm(rec.component_search_text),
            _fts_norm(rec.raw_search_text),
        ),
    )
    if rec.component_entries:
        conn.executemany(
            """
            INSERT OR IGNORE INTO example_components (
                example_item_id, component_key, component_name
            ) VALUES (?, ?, ?)
            """,
            [(rec.item_id, k, n) for k, n in rec.component_entries],
        )


def _read_meta(conn: sqlite3.Connection) -> dict[str, str]:
    rows = conn.execute("SELECT meta_key, meta_value FROM index_meta").fetchall()
    return {str(r[0]): str(r[1]) for r in rows}


def _set_meta(conn: sqlite3.Connection, updates: dict[str, str]) -> None:
    conn.executemany(
        "INSERT OR REPLACE INTO index_meta (meta_key, meta_value) VALUES (?, ?)",
        list(updates.items()),
    )


def _format_tier_content(
    *,
    tier: str,
    summary: str,
    context_text: str,
    errors: list[str],
    raw: dict[str, Any],
) -> Any:
    if tier == "quick":
        return summary
    if tier == "context":
        return context_text
    if tier == "errors":
        return {"summary": summary, "errors": errors}
    return {
        "summary": summary,
        "contextText": context_text,
        "errors": errors,
        "raw": raw,
    }


def _format_item_dict(rec: KnowledgeRecord, tier: str, score: float) -> dict[str, Any]:
    return {
        "itemId": rec.item_id,
        "noteType": rec.note_type,
        "sourceKind": rec.source_kind,
        "title": rec.title,
        "score": round(score, 6),
        "content": _format_tier_content(
            tier=tier,
            summary=rec.summary,
            context_text=rec.context_text,
            errors=list(rec.errors),
            raw=rec.raw,
        ),
        "tags": list(rec.tags),
    }


def _merge_fallback_records(
    bundled: list[KnowledgeRecord],
    user_notes: list[KnowledgeRecord],
) -> list[KnowledgeRecord]:
    """Shadow bundled notes by logical_note_id cleanly before matching or limiting."""
    user_note_ids = {r.logical_note_id for r in user_notes if r.logical_note_id}
    merged = [r for r in bundled if not (r.logical_note_id and r.logical_note_id in user_note_ids)]
    merged.extend(user_notes)
    return merged


def _record_matches_tokens(rec: KnowledgeRecord, query_tokens: list[str]) -> tuple[bool, float]:
    title_tokens = set(extract_search_tokens(rec.title))
    all_tokens = set(
        extract_search_tokens(
            " ".join(
                (
                    rec.title,
                    rec.summary,
                    rec.context_text,
                    " ".join(rec.tags),
                    " ".join(rec.errors),
                    rec.component_search_text,
                    rec.raw_search_text,
                )
            )
        )
    )
    if not all(tok in all_tokens for tok in query_tokens):
        return False, 0.0
    title_hits = sum(1 for tok in query_tokens if tok in title_tokens)
    score = float(title_hits * 3 + len(query_tokens))
    return True, score


def _search_in_memory(
    records: list[KnowledgeRecord],
    *,
    query_tokens: list[str],
    tier: str,
    types: tuple[str, ...] | None,
    source_kinds: tuple[str, ...] | None,
    limit: int,
) -> tuple[int, list[dict[str, Any]]]:
    matches: list[tuple[float, int, str, KnowledgeRecord]] = []
    for rec in records:
        if types and rec.note_type not in types:
            continue
        if source_kinds and rec.source_kind not in source_kinds:
            continue
        ok, score = _record_matches_tokens(rec, query_tokens)
        if ok:
            matches.append((score, rec.source_priority, rec.item_id, rec))

    matches.sort(key=lambda tup: (-tup[0], -tup[1], tup[2]))
    total_hits = len(matches)
    items = [_format_item_dict(rec, tier, score) for score, _prio, _id, rec in matches[:limit]]
    return total_hits, items


def _row_to_record(row: sqlite3.Row) -> KnowledgeRecord:
    try:
        errors = tuple(json.loads(row["errors_json"] or "[]"))
    except ValueError:
        errors = ()
    try:
        raw = json.loads(row["raw_json"] or "{}")
    except ValueError:
        raw = {}
    raw_tags_json = row["tags_json"] if "tags_json" in row.keys() else ""
    parsed_tags: list[str] = []
    if raw_tags_json:
        try:
            loaded_tags = json.loads(raw_tags_json)
            if isinstance(loaded_tags, list):
                parsed_tags = [str(t) for t in loaded_tags if str(t)]
        except ValueError:
            parsed_tags = []
    if parsed_tags:
        tags = tuple(parsed_tags)
    else:
        tags = tuple(t for t in str(row["tags_text"] or "").split() if t)
    return KnowledgeRecord(
        item_id=str(row["item_id"]),
        logical_note_id=row["logical_note_id"],
        source_kind=str(row["source_kind"]),
        note_type=str(row["note_type"]),
        source_priority=int(row["source_priority"]),
        title=str(row["title"]),
        summary=str(row["summary"]),
        context_text=str(row["context_text"]),
        errors=errors,
        raw=raw if isinstance(raw, dict) else {},
        content_sha256=row["content_sha256"],
        tags=tags,
        updated_at_utc=str(row["updated_at_utc"]),
    )


def query_knowledge(
    *,
    query: str,
    tier: str = "context",
    types: list[str] | None = None,
    source_kinds: list[str] | None = None,
    limit: int = 8,
    storage_root: str | os.PathLike[str] | None = None,
    bundled_root: Path | None = None,
) -> dict[str, Any]:
    """Read-only sidecar-free GH2 knowledge search across SQLite FTS5 or bundled fallback."""
    tokens = tokenize_query(query)
    type_filter = tuple(types) if types else None
    kind_filter = tuple(source_kinds) if source_kinds else None
    data_dir = resolve_data_dir(storage_root)
    db_path = data_dir / DB_FILENAME
    warnings: list[str] = []

    def _fallback_response(status: str, warning: str | None = None) -> dict[str, Any]:
        if warning:
            warnings.append(warning)
        bundled = load_bundled_notes(bundled_root)
        user_notes = load_user_notes(data_dir)
        merged = _merge_fallback_records(bundled, user_notes)
        total_hits, items = _search_in_memory(
            merged,
            query_tokens=tokens,
            tier=tier,
            types=type_filter,
            source_kinds=kind_filter,
            limit=limit,
        )
        return {
            "query": query,
            "tier": tier,
            "indexStatus": status,
            "bundledCorpusIndexed": False,
            "rhino9Indexed": False,
            "liveLibraryIndexed": False,
            "totalHits": total_hits,
            "items": items,
            "warnings": warnings,
        }

    if not db_path.exists():
        return _fallback_response("unbuilt", "Knowledge SQLite index not built yet; searched bundled/user notes. Run gh2_knowledge_index for Rhino 9 docs and examples.")

    try:
        conn = _connect_ro(db_path)
    except sqlite3.OperationalError as exc:
        msg = str(exc).lower()
        status = "busy_fallback" if "locked" in msg or "busy" in msg else "unavailable_hot_journal"
        return _fallback_response(status, f"Read-only SQLite fallback ({status}): {exc}")

    in_tx = False
    try:
        conn.execute("BEGIN")
        in_tx = True
        meta = _read_meta(conn)
        if not meta or "schema_version" not in meta:
            return _fallback_response("busy_fallback", "SQLite index exists without committed schema yet; serving bundled/user fallback.")

        bundled_ready = meta.get("bundled_corpus_indexed") == "true"
        rhino9_ready = any(
            meta.get(k) == "true"
            for k in ("rhino9_spec_indexed", "rhino9_term_indexed", "rhino9_topic_indexed", "rhino9_examples_indexed", "sdk_xml_indexed")
        )
        live_ready = meta.get("live_library_indexed") == "true"

        match_expr = build_fts5_match_expression(tokens)
        where_clauses = ["knowledge_fts MATCH ?"]
        params: list[Any] = [match_expr]
        if type_filter:
            where_clauses.append(f"ki.note_type IN ({','.join('?' for _ in type_filter)})")
            params.extend(type_filter)
        if kind_filter:
            where_clauses.append(f"ki.source_kind IN ({','.join('?' for _ in kind_filter)})")
            params.extend(kind_filter)
        where_sql = " AND ".join(where_clauses)

        if not bundled_ready:
            # First-use state: gh2_record_learning created DB before gh2_knowledge_index ran.
            # Query committed DB rows + merge bundled notes safely before sorting/limiting.
            rows = conn.execute(
                f"""
                SELECT ki.*, bm25(knowledge_fts, 0.0, 3.0, 2.0, 1.0, 2.0, 1.5, 2.5, 0.5) AS rank_score
                FROM knowledge_fts
                JOIN knowledge_items ki ON ki.item_id = knowledge_fts.item_id
                WHERE {where_sql}
                """,
                params,
            ).fetchall()
            db_records = [_row_to_record(r) for r in rows]
            db_user_note_ids = {r.logical_note_id for r in db_records if r.source_kind == "user_note" and r.logical_note_id}
            # Include all user_notes from DB (not just matched ones) to shadow matching bundled titles accurately
            all_user_rows = conn.execute(
                "SELECT logical_note_id FROM knowledge_items WHERE source_kind = 'user_note' AND logical_note_id IS NOT NULL"
            ).fetchall()
            shadowed_ids = db_user_note_ids | {str(r[0]) for r in all_user_rows}
            bundled = [
                r
                for r in load_bundled_notes(bundled_root)
                if not (r.logical_note_id and r.logical_note_id in shadowed_ids)
            ]
            _, bundled_hits = _search_in_memory(
                bundled,
                query_tokens=tokens,
                tier=tier,
                types=type_filter,
                source_kinds=kind_filter,
                limit=max(len(bundled), limit),
            )
            combined: list[tuple[float, int, str, dict[str, Any]]] = []
            for r in rows:
                rec = _row_to_record(r)
                # bm25() returns negative scores where lower (more negative) = better
                norm_score = float(-r["rank_score"])
                combined.append((norm_score, rec.source_priority, rec.item_id, _format_item_dict(rec, tier, norm_score)))
            for idx_hit in bundled_hits:
                src_prio = SOURCE_PRIORITY.get(idx_hit["sourceKind"], 400)
                combined.append((float(idx_hit["score"]), src_prio, idx_hit["itemId"], idx_hit))
            combined.sort(key=lambda tup: (-tup[0], -tup[1], tup[2]))
            warnings.append("Bundled corpus not indexed into SQLite yet; merged bundled notes cleanly. Run gh2_knowledge_index for full FTS corpus.")
            return {
                "query": query,
                "tier": tier,
                "indexStatus": "partial_user_only",
                "bundledCorpusIndexed": False,
                "rhino9Indexed": rhino9_ready,
                "liveLibraryIndexed": live_ready,
                "totalHits": len(combined),
                "items": [tup[3] for tup in combined[:limit]],
                "warnings": warnings,
            }

        total_hits = int(
            conn.execute(
                f"""
                SELECT COUNT(*)
                FROM knowledge_fts
                JOIN knowledge_items ki ON ki.item_id = knowledge_fts.item_id
                WHERE {where_sql}
                """,
                params,
            ).fetchone()[0]
        )
        rows = conn.execute(
            f"""
            SELECT ki.*, bm25(knowledge_fts, 0.0, 3.0, 2.0, 1.0, 2.0, 1.5, 2.5, 0.5) AS rank_score
            FROM knowledge_fts
            JOIN knowledge_items ki ON ki.item_id = knowledge_fts.item_id
            WHERE {where_sql}
            ORDER BY rank_score ASC, ki.source_priority DESC, ki.item_id ASC
            LIMIT ?
            """,
            [*params, limit],
        ).fetchall()
        items = [_format_item_dict(_row_to_record(r), tier, float(-r["rank_score"])) for r in rows]
        return {
            "query": query,
            "tier": tier,
            "indexStatus": "indexed",
            "bundledCorpusIndexed": True,
            "rhino9Indexed": rhino9_ready,
            "liveLibraryIndexed": live_ready,
            "totalHits": total_hits,
            "items": items,
            "warnings": warnings,
        }
    except sqlite3.OperationalError as exc:
        msg = str(exc).lower()
        if "no such table" in msg or "locked" in msg or "busy" in msg:
            status = "busy_fallback"
        else:
            status = "unavailable_hot_journal"
        return _fallback_response(status, f"Read-only SQLite fallback ({status}): {exc}")
    finally:
        if in_tx:
            with contextlib.suppress(sqlite3.Error):
                conn.execute("COMMIT")
        conn.close()


def read_existing_index_meta(storage_root: str | os.PathLike[str] | None = None) -> dict[str, str]:
    """Read existing index_meta safely using read-only URI when DB exists."""
    db_path = resolve_knowledge_db_path(storage_root)
    if not db_path.exists():
        return {}
    try:
        conn = _connect_ro(db_path)
        try:
            return _read_meta(conn)
        finally:
            conn.close()
    except sqlite3.Error:
        return {}


def _atomic_write_json(target: Path, payload: dict[str, Any]) -> None:
    encoded = json.dumps(payload, indent=2, ensure_ascii=False).encode("utf-8")
    if len(encoded) > MAX_USER_NOTE_UTF8_BYTES:
        raise NoteSizeError(f"Serialized note exceeds {MAX_USER_NOTE_UTF8_BYTES} UTF-8 bytes ({len(encoded)} bytes).")
    tmp_path = target.with_name(f".{target.name}.{os.getpid()}.{uuid.uuid4().hex[:12]}.tmp")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    created_tmp = False
    try:
        fd = os.open(str(tmp_path), flags, 0o600)
        created_tmp = True
        try:
            with os.fdopen(fd, "wb") as fh:
                fd = -1
                fh.write(encoded)
                fh.flush()
                os.fsync(fh.fileno())
        finally:
            if fd >= 0:
                os.close(fd)
        os.replace(tmp_path, target)
    except Exception:
        if created_tmp:
            with contextlib.suppress(OSError):
                tmp_path.unlink()
        raise


def record_user_note(
    *,
    note_id: str,
    note_type: str,
    title: str,
    summary: str,
    context: str | None = None,
    errors: list[str] | None = None,
    tags: list[str] | None = None,
    gh1_pitfall: str | None = None,
    raw: dict[str, Any] | None = None,
    storage_root: str | os.PathLike[str] | None = None,
    _test_before_sqlite_hook: Any = None,
) -> dict[str, Any]:
    """Atomically write authoritative `<note_id>.json` and sync SQLite under shared writer lock."""
    normalized_id = validate_note_id(note_id)
    data_dir = resolve_data_dir(storage_root)
    now = _now_utc()

    payload: dict[str, Any] = {
        "schemaVersion": NOTE_SCHEMA_VERSION,
        "noteId": normalized_id,
        "noteType": note_type,
        "title": title.strip(),
        "tags": list(tags or ()),
        "gh1Pitfall": (gh1_pitfall or "").strip(),
        "tiers": {
            "quick": summary.strip(),
            "context": (context if context is not None else summary).strip(),
            "errors": [str(e).strip() for e in (errors or ()) if str(e).strip()],
            "raw": raw if isinstance(raw, dict) else {},
        },
        "updatedAtUtc": now,
    }
    sha = canonical_note_sha256(payload)
    payload["contentSha256"] = sha
    # Validate UTF-8 payload size before touching disk
    pre_encoded = json.dumps(payload, indent=2, ensure_ascii=False).encode("utf-8")
    if len(pre_encoded) > MAX_USER_NOTE_UTF8_BYTES:
        raise NoteSizeError(f"Serialized note exceeds {MAX_USER_NOTE_UTF8_BYTES} UTF-8 bytes ({len(pre_encoded)} bytes).")

    data_dir.mkdir(parents=True, exist_ok=True)
    with acquire_knowledge_write_lock(data_dir):
        notes_dir = validate_user_notes_dir(data_dir, create_if_missing=True)
        assert notes_dir is not None
        note_path = notes_dir / f"{normalized_id}.json"
        if note_path.exists() or os.path.islink(note_path):
            st = os.lstat(note_path)
            reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
            if not stat.S_ISREG(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & reparse_flag) or Path(os.path.realpath(note_path)).parent != notes_dir:
                raise NoteContainmentError(f"Destination {note_path.name!r} is not a contained regular file.")

        _atomic_write_json(note_path, payload)

        rec = _record_from_note_json(payload, source_kind="user_note")
        assert rec is not None

        db_path = data_dir / DB_FILENAME
        try:
            if _test_before_sqlite_hook is not None:
                _test_before_sqlite_hook(note_path, payload)
            conn = _connect_rw(db_path)
            try:
                conn.execute("BEGIN IMMEDIATE")
                meta = _read_meta(conn)
                if "schema_version" not in meta:
                    _set_meta(
                        conn,
                        {
                            "schema_version": DB_SCHEMA_VERSION,
                            "bundled_corpus_indexed": "false",
                            "rhino9_spec_indexed": "false",
                            "rhino9_term_indexed": "false",
                            "rhino9_topic_indexed": "false",
                            "rhino9_examples_indexed": "false",
                            "sdk_xml_indexed": "false",
                            "live_library_indexed": "false",
                            "xml_sha256": "",
                            "live_library_plugin_hash": "",
                            "counts_json": "{}",
                        },
                    )
                # Remove prior copy of this user note AND any shadowed curated note with same logical_note_id
                existing_rows = conn.execute(
                    "SELECT item_id FROM knowledge_items WHERE item_id = ? OR logical_note_id = ?",
                    (rec.item_id, normalized_id),
                ).fetchall()
                if existing_rows:
                    _delete_items_by_ids(conn, [str(r[0]) for r in existing_rows])
                _insert_record(conn, rec)
                stored_counts = json.loads(meta.get("counts_json") or "{}") if meta else {}
                stored_counts["user_note"] = int(
                    conn.execute("SELECT COUNT(*) FROM knowledge_items WHERE source_kind = 'user_note'").fetchone()[0]
                )
                if meta.get("bundled_corpus_indexed") == "true" or "curated_note" in stored_counts:
                    stored_counts["curated_note"] = int(
                        conn.execute("SELECT COUNT(*) FROM knowledge_items WHERE source_kind = 'curated_note'").fetchone()[0]
                    )
                _set_meta(conn, {"counts_json": json.dumps(stored_counts, sort_keys=True), "indexed_at_utc": now})
                conn.execute("COMMIT")
            except Exception:
                with contextlib.suppress(sqlite3.Error):
                    conn.execute("ROLLBACK")
                raise
            finally:
                conn.close()
        except Exception as exc:
            return {
                "success": False,
                "data": {
                    "error": "index_sync_failed",
                    "noteId": normalized_id,
                    "notePath": str(note_path),
                    "contentSha256": sha,
                    "noteSaved": True,
                    "indexSynced": False,
                    "message": f"Authoritative note JSON saved, but SQLite sync failed: {exc}",
                    "recoveryHint": "Retry gh2_record_learning or run gh2_knowledge_index to resync SQLite from authoritative note JSON.",
                },
            }

    return {
        "success": True,
        "data": {
            "noteId": normalized_id,
            "notePath": str(note_path),
            "contentSha256": sha,
            "noteSaved": True,
            "indexSynced": True,
        },
    }


def commit_index_projection(
    *,
    storage_root: str | os.PathLike[str] | None,
    bundled_root: Path | None,
    rhino9_dir: Path | None,
    corpus_parsed: dict[str, Any] | None,
    include_examples: bool,
    include_sdk_xml: bool,
    include_live_library: bool,
    live_records: list[KnowledgeRecord] | None,
    live_plugin_hash: str | None,
    force_rebuild: bool,
    _test_before_lock_read_hook: Any = None,
) -> dict[str, Any]:
    """Commit parsed corpus + authoritative user notes into SQLite under the shared writer lock."""
    data_dir = resolve_data_dir(storage_root)
    data_dir.mkdir(parents=True, exist_ok=True)
    db_path = data_dir / DB_FILENAME
    now = _now_utc()

    bundled_notes = load_bundled_notes(bundled_root)
    curriculum_records, curriculum_skips = load_bundled_curriculum_ghz(bundled_root)

    if _test_before_lock_read_hook is not None:
        _test_before_lock_read_hook()

    active_corpus = dict(corpus_parsed) if corpus_parsed is not None else None

    for _attempt in range(2):
        need_outside_sdk_reparse: list[Path] | None = None
        with acquire_knowledge_write_lock(data_dir):
            user_notes = load_user_notes(data_dir)
            user_note_ids = {r.logical_note_id for r in user_notes if r.logical_note_id}
            filtered_bundled = [
                r for r in bundled_notes if not (r.logical_note_id and r.logical_note_id in user_note_ids)
            ]

            conn = _connect_rw(db_path)
            try:
                conn.execute("BEGIN IMMEDIATE")
                prev_meta = _read_meta(conn)
                prev_counts = json.loads(prev_meta.get("counts_json") or "{}") if prev_meta else {}

                if (
                    include_sdk_xml
                    and rhino9_dir is not None
                    and active_corpus is not None
                    and not active_corpus.get("sdk_reparsed")
                    and _attempt == 0
                ):
                    xml_files = list(active_corpus.get("xml_files") or ())
                    xml_sha = str(active_corpus.get("xml_sha256") or "")
                    if xml_files:
                        recorded_sdk = prev_counts.get("sdk_xml")
                        actual_sdk = int(
                            conn.execute(
                                "SELECT COUNT(*) FROM knowledge_items WHERE source_kind = 'sdk_xml'"
                            ).fetchone()[0]
                        )
                        prev_sdk_ok = (
                            prev_meta.get("sdk_xml_indexed") == "true"
                            and prev_meta.get("xml_sha256") == xml_sha
                            and isinstance(recorded_sdk, int)
                            and recorded_sdk >= 0
                            and actual_sdk == recorded_sdk
                        )
                        if not prev_sdk_ok:
                            conn.execute("ROLLBACK")
                            need_outside_sdk_reparse = xml_files

                if need_outside_sdk_reparse is None:
                    # 1. Core bundled + authoritative user notes (always refreshed together cleanly)
                    _delete_source_kinds(conn, ("curated_note", "user_note", "curriculum_ghz"))
                    for rec in [*filtered_bundled, *user_notes, *curriculum_records]:
                        _insert_record(conn, rec)
                    for skip in curriculum_skips:
                        conn.execute(
                            "INSERT OR REPLACE INTO index_skips (source_path, source_kind, reason_code, detail) VALUES (?, ?, ?, ?)",
                            (skip.source_path, skip.source_kind, skip.reason_code, skip.detail),
                        )

                    counts: dict[str, int] = dict(prev_counts)
                    counts["curated_note"] = len(filtered_bundled)
                    counts["user_note"] = len(user_notes)
                    counts["curriculum_ghz"] = len(curriculum_records)

                    meta_updates: dict[str, str] = {
                        "schema_version": DB_SCHEMA_VERSION,
                        "bundled_corpus_indexed": "true",
                        "indexed_at_utc": now,
                        "rhino9_gh2_dir": str(rhino9_dir) if rhino9_dir else "",
                    }

                    # 2. Local Rhino 9 corpus
                    all_skips: list[IndexSkip] = list(curriculum_skips)
                    if rhino9_dir is not None and active_corpus is not None:
                        _delete_source_kinds(conn, ("rhino9_spec", "rhino9_term", "rhino9_topic"))
                        for rec in active_corpus["records"]:
                            if rec.source_kind in ("rhino9_spec", "rhino9_term", "rhino9_topic"):
                                _insert_record(conn, rec)
                        for k in ("rhino9_spec", "rhino9_term", "rhino9_topic"):
                            counts[k] = int(active_corpus["counts"].get(k, 0))
                        docs_present = bool(active_corpus.get("docs_dir_present", True))
                        doc_flag = "true" if docs_present else "false"
                        meta_updates["rhino9_spec_indexed"] = doc_flag
                        meta_updates["rhino9_term_indexed"] = doc_flag
                        meta_updates["rhino9_topic_indexed"] = doc_flag

                        if include_examples:
                            _delete_source_kinds(conn, ("rhino9_example_ghz",))
                            for rec in active_corpus["records"]:
                                if rec.source_kind == "rhino9_example_ghz":
                                    _insert_record(conn, rec)
                            counts["rhino9_example_ghz"] = int(active_corpus["counts"].get("rhino9_example_ghz", 0))
                            examples_present = bool(active_corpus.get("examples_dir_present", docs_present))
                            meta_updates["rhino9_examples_indexed"] = "true" if examples_present else "false"
                        elif force_rebuild:
                            _delete_source_kinds(conn, ("rhino9_example_ghz",))
                            counts["rhino9_example_ghz"] = 0
                            meta_updates["rhino9_examples_indexed"] = "false"

                        if include_sdk_xml:
                            xml_files = list(active_corpus.get("xml_files") or ())
                            xml_sha = str(active_corpus.get("xml_sha256") or "")
                            if not xml_files:
                                _delete_source_kinds(conn, ("sdk_xml",))
                                counts["sdk_xml"] = 0
                                meta_updates["xml_sha256"] = ""
                                meta_updates["sdk_xml_indexed"] = "false"
                            elif active_corpus.get("sdk_reparsed"):
                                _delete_source_kinds(conn, ("sdk_xml",))
                                sdk_recs = [r for r in active_corpus["records"] if r.source_kind == "sdk_xml"]
                                sdk_skips = [s for s in active_corpus["skips"] if s.source_kind == "sdk_xml"]
                                for rec in sdk_recs:
                                    _insert_record(conn, rec)
                                counts["sdk_xml"] = len(sdk_recs)
                                sdk_ready = bool(sdk_recs) or not bool(sdk_skips)
                                meta_updates["xml_sha256"] = xml_sha if sdk_ready else ""
                                meta_updates["sdk_xml_indexed"] = "true" if sdk_ready else "false"
                            else:
                                meta_updates["xml_sha256"] = xml_sha
                                meta_updates["sdk_xml_indexed"] = "true"
                        elif force_rebuild:
                            _delete_source_kinds(conn, ("sdk_xml",))
                            counts["sdk_xml"] = 0
                            meta_updates["xml_sha256"] = ""
                            meta_updates["sdk_xml_indexed"] = "false"

                        for skip in active_corpus["skips"]:
                            conn.execute(
                                "INSERT OR REPLACE INTO index_skips (source_path, source_kind, reason_code, detail) VALUES (?, ?, ?, ?)",
                                (skip.source_path, skip.source_kind, skip.reason_code, skip.detail),
                            )
                            all_skips.append(skip)
                    elif force_rebuild:
                        _delete_source_kinds(conn, ("rhino9_spec", "rhino9_term", "rhino9_topic", "rhino9_example_ghz", "sdk_xml"))
                        for k in ("rhino9_spec", "rhino9_term", "rhino9_topic", "rhino9_example_ghz", "sdk_xml"):
                            counts[k] = 0
                        meta_updates.update(
                            {
                                "rhino9_spec_indexed": "false",
                                "rhino9_term_indexed": "false",
                                "rhino9_topic_indexed": "false",
                                "rhino9_examples_indexed": "false",
                                "sdk_xml_indexed": "false",
                                "xml_sha256": "",
                            }
                        )

                    # 3. Live library projection
                    if include_live_library and live_records is not None:
                        _delete_source_kinds(conn, ("live_library",))
                        for rec in live_records:
                            _insert_record(conn, rec)
                        counts["live_library"] = len(live_records)
                        meta_updates["live_library_indexed"] = "true"
                        meta_updates["live_library_plugin_hash"] = str(live_plugin_hash or "")
                    elif force_rebuild and not include_live_library:
                        _delete_source_kinds(conn, ("live_library",))
                        counts["live_library"] = 0
                        meta_updates["live_library_indexed"] = "false"
                        meta_updates["live_library_plugin_hash"] = ""

                    meta_updates["counts_json"] = json.dumps(counts, sort_keys=True)
                    _set_meta(conn, meta_updates)

                    skip_rows = conn.execute(
                        "SELECT source_path, source_kind, reason_code, detail FROM index_skips ORDER BY source_path"
                    ).fetchall()
                    conn.execute("COMMIT")
            except Exception:
                with contextlib.suppress(sqlite3.Error):
                    conn.execute("ROLLBACK")
                raise
            finally:
                conn.close()

        if need_outside_sdk_reparse is None:
            break

        # Release writer lock completely before reparsing SDK XML (Rev 4 lock-order requirement)
        from .parsers import parse_sdk_xml  # noqa: PLC0415

        sdk_records, sdk_skips, reparsed_sha = parse_sdk_xml(
            need_outside_sdk_reparse,
            root_dir=rhino9_dir,
            updated_at_utc=now,
        )
        assert active_corpus is not None
        active_corpus["records"] = [
            *[r for r in active_corpus["records"] if r.source_kind != "sdk_xml"],
            *sdk_records,
        ]
        active_corpus["skips"] = [
            *[s for s in active_corpus["skips"] if s.source_kind != "sdk_xml"],
            *sdk_skips,
        ]
        active_counts = dict(active_corpus.get("counts") or {})
        active_counts["sdk_xml"] = len(sdk_records)
        active_corpus["counts"] = active_counts
        active_corpus["xml_sha256"] = reparsed_sha
        active_corpus["sdk_reparsed"] = True

    return {
        "indexPath": str(db_path),
        "countsBySource": counts,
        "skippedCount": len(skip_rows),
        "skippedFiles": [
            {
                "sourcePath": str(r[0]),
                "sourceKind": str(r[1]),
                "reasonCode": str(r[2]),
                "detail": str(r[3]),
            }
            for r in skip_rows
        ],
    }
