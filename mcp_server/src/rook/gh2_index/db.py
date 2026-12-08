"""SQLite schema and connection helpers for the offline GH2 project index."""
from __future__ import annotations

import sqlite3
from pathlib import Path

_SCHEMA_SQL = """
CREATE TABLE IF NOT EXISTS inspection_cache (
    content_sha256 TEXT NOT NULL,
    contract_revision TEXT NOT NULL,
    status TEXT NOT NULL,
    inspection_json TEXT,
    refusal_code TEXT,
    refusal_cause TEXT,
    cached_at TEXT NOT NULL,
    PRIMARY KEY (content_sha256, contract_revision)
);

CREATE TABLE IF NOT EXISTS scans (
    scan_id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL,
    project_root TEXT NOT NULL,
    scanned_at TEXT NOT NULL,
    machine TEXT NOT NULL,
    contract_revision TEXT NOT NULL,
    version_namespace TEXT NOT NULL,
    version_namespace_source TEXT NOT NULL,
    total_files_found INTEGER NOT NULL,
    total_files_indexed INTEGER NOT NULL,
    unlisted_count INTEGER NOT NULL,
    unlisted_by_reason_json TEXT NOT NULL,
    trusted_roots_status TEXT NOT NULL,
    trusted_roots_json TEXT NOT NULL,
    walk_errors_count INTEGER,
    walk_errors_json TEXT,
    walk_errors_recorded INTEGER
);

CREATE TABLE IF NOT EXISTS scan_files (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    real_path TEXT NOT NULL,
    canonical_key TEXT NOT NULL,
    status TEXT NOT NULL,
    file_size INTEGER,
    mtime_ns INTEGER,
    content_sha256 TEXT,
    version_id TEXT,
    schema_version TEXT,
    refusal_code TEXT,
    refusal_cause TEXT,
    error_kind TEXT,
    error_message TEXT,
    cache_hit INTEGER NOT NULL,
    inspection_json TEXT,
    PRIMARY KEY (scan_id, rel_path)
);

CREATE TABLE IF NOT EXISTS scan_documents (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    doc_path TEXT NOT NULL,
    objects_count INTEGER NOT NULL,
    reference_count INTEGER NOT NULL,
    shared_inner INTEGER NOT NULL,
    PRIMARY KEY (scan_id, rel_path, doc_path)
);

CREATE TABLE IF NOT EXISTS declared_shouts (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    doc_path TEXT NOT NULL,
    obj_index INTEGER NOT NULL,
    type_id TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    user_name TEXT,
    fallback_name TEXT,
    cluster_boundary INTEGER,
    stream_backup INTEGER,
    stream_data INTEGER,
    stream_path TEXT,
    PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
);

CREATE TABLE IF NOT EXISTS declared_listens (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    doc_path TEXT NOT NULL,
    obj_index INTEGER NOT NULL,
    type_id TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    active_slot INTEGER,
    user_name TEXT,
    fallback_name TEXT,
    cluster_boundary INTEGER,
    PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
);

CREATE TABLE IF NOT EXISTS declared_listen_slots (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    doc_path TEXT NOT NULL,
    obj_index INTEGER NOT NULL,
    slot_index INTEGER NOT NULL,
    is_active INTEGER NOT NULL,
    relative_form_json TEXT,
    absolute_form_json TEXT,
    materialized_relative TEXT,
    materialized_absolute TEXT,
    project_contained INTEGER,
    project_reason TEXT,
    trusted_contained INTEGER,
    trusted_reason TEXT,
    PRIMARY KEY (scan_id, rel_path, doc_path, obj_index, slot_index)
);

CREATE TABLE IF NOT EXISTS declared_other_io (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    rel_path TEXT NOT NULL,
    doc_path TEXT NOT NULL,
    obj_index INTEGER NOT NULL,
    kind TEXT NOT NULL,
    type_id TEXT NOT NULL,
    payload_json TEXT NOT NULL,
    PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
);

CREATE TABLE IF NOT EXISTS predicted_links (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    source_rel_path TEXT NOT NULL,
    source_doc TEXT NOT NULL,
    source_index INTEGER NOT NULL,
    listener_name TEXT,
    active_slot INTEGER,
    basis TEXT NOT NULL,
    target_raw_path TEXT,
    target_rel_path TEXT,
    target_canonical_key TEXT,
    target_in_project INTEGER NOT NULL,
    target_exists INTEGER NOT NULL,
    target_trusted_contained INTEGER,
    target_trusted_reason TEXT,
    match_status TEXT NOT NULL,
    match_count INTEGER NOT NULL,
    matched_shouts_json TEXT NOT NULL,
    witness TEXT NOT NULL,
    PRIMARY KEY (scan_id, source_rel_path, source_doc, source_index)
);

CREATE TABLE IF NOT EXISTS observed_links (
    scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
    source_rel_path TEXT NOT NULL,
    source_doc TEXT NOT NULL,
    source_index INTEGER NOT NULL,
    observed_path TEXT,
    note TEXT,
    PRIMARY KEY (scan_id, source_rel_path, source_doc, source_index)
);

CREATE INDEX IF NOT EXISTS idx_predicted_target_key ON predicted_links(scan_id, target_canonical_key);
CREATE INDEX IF NOT EXISTS idx_scan_files_sha ON scan_files(scan_id, content_sha256);
CREATE INDEX IF NOT EXISTS idx_shouts_rel ON declared_shouts(scan_id, rel_path);
"""


def open_db(db_path: Path) -> sqlite3.Connection:
    """Open per-project SQLite database, recover/migrate atomically, and ensure schema tables exist."""
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(str(db_path), isolation_level=None)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA foreign_keys = OFF")
    conn.execute("BEGIN IMMEDIATE")
    try:
        _recover_interrupted_table(conn, "declared_listens", "declared_listens__migr")
        _recover_interrupted_table(conn, "predicted_links", "predicted_links__migr")
        for stmt in _split_sql_statements(_SCHEMA_SQL):
            conn.execute(stmt)
        _migrate_schema(conn)
        conn.execute("COMMIT")
    except Exception:
        try:
            conn.execute("ROLLBACK")
        except sqlite3.Error:
            pass
        conn.close()
        raise
    conn.isolation_level = ""
    conn.execute("PRAGMA foreign_keys = ON")
    return conn


def _split_sql_statements(sql_script: str) -> list[str]:
    return [part.strip() for part in sql_script.split(";") if part.strip()]


def _table_exists(conn: sqlite3.Connection, table_name: str) -> bool:
    row = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?",
        (table_name,),
    ).fetchone()
    return row is not None


_MIGR_PK_COLS: dict[str, tuple[str, ...]] = {
    "declared_listens": ("scan_id", "rel_path", "doc_path", "obj_index"),
    "predicted_links": ("scan_id", "source_rel_path", "source_doc", "source_index"),
}


def _recover_interrupted_table(conn: sqlite3.Connection, base_name: str, migr_name: str) -> None:
    if not _table_exists(conn, migr_name):
        return
    if not _table_exists(conn, base_name):
        conn.execute(f"ALTER TABLE {migr_name} RENAME TO {base_name}")
        return
    base_count = int(conn.execute(f"SELECT COUNT(*) FROM {base_name}").fetchone()[0])
    migr_count = int(conn.execute(f"SELECT COUNT(*) FROM {migr_name}").fetchone()[0])
    if migr_count == 0:
        conn.execute(f"DROP TABLE {migr_name}")
        return
    if base_count == 0:
        conn.execute(f"DROP TABLE {base_name}")
        conn.execute(f"ALTER TABLE {migr_name} RENAME TO {base_name}")
        return

    base_info = conn.execute(f"PRAGMA table_info({base_name})").fetchall()
    migr_info = conn.execute(f"PRAGMA table_info({migr_name})").fetchall()
    base_cols = [str(r["name"]) for r in base_info]
    migr_cols = [str(r["name"]) for r in migr_info]
    if base_cols != migr_cols:
        raise RuntimeError(
            f"Interrupted migration schema mismatch between {base_name} and {migr_name}; refusing to drop either table."
        )

    pk_cols = _MIGR_PK_COLS[base_name]
    non_pk_cols = [c for c in base_cols if c not in pk_cols]
    pk_join = " AND ".join(f"b.{c} = m.{c}" for c in pk_cols)
    if non_pk_cols:
        diff_cond = " OR ".join(f"b.{c} IS NOT m.{c}" for c in non_pk_cols)
        conflict_count = int(
            conn.execute(f"SELECT COUNT(*) FROM {base_name} b JOIN {migr_name} m ON {pk_join} WHERE {diff_cond}").fetchone()[0]
        )
        if conflict_count > 0:
            raise RuntimeError(
                f"Interrupted migration conflict between {base_name} and {migr_name}: "
                f"{conflict_count} primary key(s) have differing rows; refusing to drop {migr_name}."
            )

    base_notnull = {str(r["name"]): int(r["notnull"]) for r in base_info}
    migr_notnull = {str(r["name"]): int(r["notnull"]) for r in migr_info}
    if base_notnull.get("active_slot", 0) == 1 and migr_notnull.get("active_slot", 0) == 0:
        conn.execute(f"INSERT OR IGNORE INTO {migr_name} SELECT * FROM {base_name}")
        missing = int(
            conn.execute(
                f"SELECT COUNT(*) FROM {base_name} b WHERE NOT EXISTS (SELECT 1 FROM {migr_name} m WHERE {pk_join})"
            ).fetchone()[0]
        )
        if missing > 0:
            raise RuntimeError(f"Failed to preserve {missing} row(s) from {base_name} during interrupted migration recovery.")
        conn.execute(f"DROP TABLE {base_name}")
        conn.execute(f"ALTER TABLE {migr_name} RENAME TO {base_name}")
        return

    conn.execute(f"INSERT OR IGNORE INTO {base_name} SELECT * FROM {migr_name}")
    missing = int(
        conn.execute(
            f"SELECT COUNT(*) FROM {migr_name} m WHERE NOT EXISTS (SELECT 1 FROM {base_name} b WHERE {pk_join})"
        ).fetchone()[0]
    )
    if missing > 0:
        raise RuntimeError(f"Failed to preserve {missing} row(s) from {migr_name} during interrupted migration recovery.")
    conn.execute(f"DROP TABLE {migr_name}")


def _migrate_schema(conn: sqlite3.Connection) -> None:
    """Apply backwards-compatible migrations inside an active exclusive SQLite transaction."""
    scan_cols = {row["name"] for row in conn.execute("PRAGMA table_info(scans)").fetchall()}
    if "walk_errors_count" not in scan_cols:
        conn.execute("ALTER TABLE scans ADD COLUMN walk_errors_count INTEGER")
    if "walk_errors_json" not in scan_cols:
        conn.execute("ALTER TABLE scans ADD COLUMN walk_errors_json TEXT")
    if "walk_errors_recorded" not in scan_cols:
        conn.execute("ALTER TABLE scans ADD COLUMN walk_errors_recorded INTEGER")
        conn.execute("UPDATE scans SET walk_errors_recorded = 1 WHERE walk_errors_count > 0 AND walk_errors_recorded IS NULL")

    listen_cols = {row["name"]: int(row["notnull"]) for row in conn.execute("PRAGMA table_info(declared_listens)").fetchall()}
    pred_cols = {row["name"]: int(row["notnull"]) for row in conn.execute("PRAGMA table_info(predicted_links)").fetchall()}
    if listen_cols.get("active_slot", 0) == 1:
        for stmt in _split_sql_statements(
            """
            CREATE TABLE declared_listens__migr (
                scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
                rel_path TEXT NOT NULL,
                doc_path TEXT NOT NULL,
                obj_index INTEGER NOT NULL,
                type_id TEXT NOT NULL,
                instance_id TEXT NOT NULL,
                active_slot INTEGER,
                user_name TEXT,
                fallback_name TEXT,
                cluster_boundary INTEGER,
                PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
            );
            INSERT INTO declared_listens__migr SELECT * FROM declared_listens;
            DROP TABLE declared_listens;
            ALTER TABLE declared_listens__migr RENAME TO declared_listens;
            """
        ):
            conn.execute(stmt)

    if pred_cols.get("active_slot", 0) == 1:
        for stmt in _split_sql_statements(
            """
            CREATE TABLE predicted_links__migr (
                scan_id TEXT NOT NULL REFERENCES scans(scan_id) ON DELETE CASCADE,
                source_rel_path TEXT NOT NULL,
                source_doc TEXT NOT NULL,
                source_index INTEGER NOT NULL,
                listener_name TEXT,
                active_slot INTEGER,
                basis TEXT NOT NULL,
                target_raw_path TEXT,
                target_rel_path TEXT,
                target_canonical_key TEXT,
                target_in_project INTEGER NOT NULL,
                target_exists INTEGER NOT NULL,
                target_trusted_contained INTEGER,
                target_trusted_reason TEXT,
                match_status TEXT NOT NULL,
                match_count INTEGER NOT NULL,
                matched_shouts_json TEXT NOT NULL,
                witness TEXT NOT NULL,
                PRIMARY KEY (scan_id, source_rel_path, source_doc, source_index)
            );
            INSERT INTO predicted_links__migr SELECT * FROM predicted_links;
            DROP TABLE predicted_links;
            ALTER TABLE predicted_links__migr RENAME TO predicted_links;
            CREATE INDEX IF NOT EXISTS idx_predicted_target_key ON predicted_links(scan_id, target_canonical_key);
            """
        ):
            conn.execute(stmt)
