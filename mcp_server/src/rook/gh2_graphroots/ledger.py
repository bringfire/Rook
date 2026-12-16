"""SQLite WAL provenance ledger and sidecar-safe read-only query API."""

from __future__ import annotations

import hashlib
import json
import os
import sqlite3
import sys
import time
import uuid
from pathlib import Path
from typing import Any, Mapping, Sequence

from rook.gh2_index.storage import resolve_data_dir

from .models import compute_artifact_id

PROVENANCE_DB_FILENAME = "provenance.sqlite3"
PENDING_RECEIPTS_DIRNAME = "pending-receipts"
PROVENANCE_SCHEMA_VERSION = "1"

_SCHEMA_DDL = """
CREATE TABLE IF NOT EXISTS schema_meta (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS graph_snapshots (
    doc_id TEXT NOT NULL,
    version_id TEXT NOT NULL,
    extraction_source TEXT NOT NULL,
    version_basis TEXT NOT NULL,
    file_path TEXT,
    file_sha256 TEXT,
    snapshot_json TEXT,
    created_utc TEXT NOT NULL,
    PRIMARY KEY (doc_id, version_id, extraction_source)
);

CREATE TABLE IF NOT EXISTS executions (
    execution_id TEXT PRIMARY KEY,
    operation_id TEXT,
    host_generation_id TEXT,
    doc_id TEXT NOT NULL,
    version_id TEXT NOT NULL,
    version_basis TEXT NOT NULL,
    extraction_source TEXT NOT NULL,
    source_file_path TEXT,
    source_file_sha256 TEXT,
    epoch INTEGER,
    solve_generation INTEGER,
    solve_id TEXT,
    solve_state TEXT,
    rhino_doc_serial INTEGER NOT NULL,
    rhino_undo_serial INTEGER,
    bake_key TEXT,
    update_mode TEXT NOT NULL,
    stamp_provenance INTEGER NOT NULL,
    inputs_digest_sha256 TEXT NOT NULL,
    inputs_json TEXT NOT NULL,
    rhino_refs_json TEXT NOT NULL,
    deleted_rhino_guids_json TEXT NOT NULL,
    target_param_ids_json TEXT NOT NULL DEFAULT '[]',
    preserved_artifact_ids_json TEXT NOT NULL DEFAULT '[]',
    preserved_rhino_guids_json TEXT NOT NULL DEFAULT '[]',
    warnings_json TEXT NOT NULL,
    stamp_warnings_json TEXT NOT NULL,
    baked_count INTEGER NOT NULL,
    replaced_count INTEGER NOT NULL,
    unchanged_count INTEGER NOT NULL DEFAULT 0,
    removed_count INTEGER NOT NULL,
    skipped_count INTEGER NOT NULL,
    created_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS baked_artifacts (
    artifact_id TEXT PRIMARY KEY,
    execution_id TEXT NOT NULL REFERENCES executions(execution_id) ON DELETE CASCADE,
    doc_id TEXT NOT NULL,
    version_id TEXT NOT NULL,
    rhino_doc_serial INTEGER NOT NULL,
    rhino_object_guid TEXT NOT NULL,
    source_object_id TEXT NOT NULL,
    source_param_id TEXT NOT NULL,
    bake_key TEXT,
    tree_path TEXT,
    leaf_index INTEGER,
    layer TEXT,
    name TEXT,
    geometry_type TEXT,
    output_geometry_sha256 TEXT,
    stamped_userstring INTEGER NOT NULL,
    stamp_error TEXT,
    stamp_utf8_bytes INTEGER,
    external_artifact_refs_json TEXT NOT NULL DEFAULT '[]',
    verified_by_execution_id TEXT,
    superseded_by_execution_id TEXT,
    deleted_by_execution_id TEXT,
    created_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_baked_artifacts_guid
    ON baked_artifacts(rhino_object_guid);

CREATE INDEX IF NOT EXISTS idx_baked_artifacts_exec
    ON baked_artifacts(execution_id);

CREATE INDEX IF NOT EXISTS idx_baked_artifacts_bakekey
    ON baked_artifacts(rhino_doc_serial, doc_id, source_param_id, bake_key);

CREATE INDEX IF NOT EXISTS idx_executions_doc_created
    ON executions(doc_id, created_utc DESC);
"""


def provenance_db_path(storage_root: str | os.PathLike[str] | None = None) -> Path:
    return resolve_data_dir(storage_root) / PROVENANCE_DB_FILENAME


def pending_receipts_dir(storage_root: str | os.PathLike[str] | None = None) -> Path:
    return resolve_data_dir(storage_root) / PENDING_RECEIPTS_DIRNAME


def pending_receipt_file_path(
    execution_id: str,
    storage_root: str | os.PathLike[str] | None = None,
) -> Path:
    norm = str(uuid.UUID(str(execution_id)))
    return pending_receipts_dir(storage_root) / f"{norm}.json"


def _is_busy_error(exc: sqlite3.OperationalError) -> bool:
    msg = str(exc).lower()
    return "locked" in msg or "busy" in msg


def _norm_guid(raw: Any) -> str:
    if not isinstance(raw, str) or not raw.strip():
        return ""
    try:
        return str(uuid.UUID(raw.strip()))
    except ValueError:
        return raw.strip().lower()


def _load_norm_guid_list(raw_json: str | None) -> list[str]:
    if not raw_json:
        return []
    try:
        parsed = json.loads(raw_json)
    except ValueError:
        return []
    if not isinstance(parsed, list):
        return []
    out: list[str] = []
    seen: set[str] = set()
    for item in parsed:
        ng = _norm_guid(item)
        if ng and ng not in seen:
            seen.add(ng)
            out.append(ng)
    return out


def _host_gen_compatible(hg_a: str | None, hg_b: str | None) -> bool:
    return (not hg_a) or (not hg_b) or (hg_a == hg_b)


def _table_columns(conn: sqlite3.Connection, table_name: str) -> set[str]:
    return {str(r[1]) for r in conn.execute(f"PRAGMA table_info({table_name})").fetchall()}


def _execution_row_to_dict(row: sqlite3.Row) -> dict[str, Any]:
    keys = set(row.keys())
    return {
        "executionId": row["execution_id"],
        "operationId": row["operation_id"],
        "hostGenerationId": row["host_generation_id"] if "host_generation_id" in keys else None,
        "gh2DocIdentity": row["doc_id"],
        "versionId": row["version_id"],
        "versionBasis": row["version_basis"],
        "extractionSource": row["extraction_source"],
        "sourceFilePath": row["source_file_path"],
        "sourceFileSha256": row["source_file_sha256"],
        "epoch": row["epoch"],
        "solveGeneration": row["solve_generation"],
        "solveId": row["solve_id"],
        "solveState": row["solve_state"],
        "rhinoDocSerial": row["rhino_doc_serial"],
        "rhinoUndoSerial": row["rhino_undo_serial"],
        "bakeKey": row["bake_key"],
        "updateMode": row["update_mode"],
        "stampProvenance": bool(row["stamp_provenance"]),
        "inputsDigestSha256": row["inputs_digest_sha256"],
        "inputs": json.loads(row["inputs_json"] or "[]"),
        "rhinoRefs": json.loads(row["rhino_refs_json"] or "[]"),
        "deletedRhinoGuids": json.loads(row["deleted_rhino_guids_json"] or "[]"),
        "targetParamIds": json.loads(row["target_param_ids_json"] or "[]") if "target_param_ids_json" in keys else [],
        "preservedArtifactIds": json.loads(row["preserved_artifact_ids_json"] or "[]") if "preserved_artifact_ids_json" in keys else [],
        "preservedRhinoGuids": json.loads(row["preserved_rhino_guids_json"] or "[]") if "preserved_rhino_guids_json" in keys else [],
        "warnings": json.loads(row["warnings_json"] or "[]"),
        "stampWarnings": json.loads(row["stamp_warnings_json"] or "[]"),
        "bakedCount": row["baked_count"],
        "replacedCount": row["replaced_count"],
        "unchangedCount": row["unchanged_count"] if "unchanged_count" in keys else 0,
        "removedCount": row["removed_count"],
        "skippedCount": row["skipped_count"],
        "createdUtc": row["created_utc"],
    }


def _artifact_row_to_dict(row: sqlite3.Row) -> dict[str, Any]:
    keys = set(row.keys())
    return {
        "artifactId": row["artifact_id"],
        "executionId": row["execution_id"],
        "gh2DocIdentity": row["doc_id"],
        "versionId": row["version_id"],
        "rhinoDocSerial": row["rhino_doc_serial"],
        "rhinoObjectGuid": row["rhino_object_guid"],
        "sourceObjectId": row["source_object_id"],
        "sourceParamId": row["source_param_id"],
        "bakeKey": row["bake_key"],
        "treePath": row["tree_path"],
        "leafIndex": row["leaf_index"],
        "layer": row["layer"],
        "name": row["name"],
        "geometryType": row["geometry_type"],
        "outputGeometrySha256": row["output_geometry_sha256"],
        "stampedUserString": bool(row["stamped_userstring"]),
        "stampError": row["stamp_error"],
        "stampUtf8Bytes": row["stamp_utf8_bytes"],
        "externalArtifactRefs": json.loads(row["external_artifact_refs_json"] or "[]"),
        "verifiedByExecutionId": row["verified_by_execution_id"] if "verified_by_execution_id" in keys else None,
        "supersededByExecutionId": row["superseded_by_execution_id"],
        "deletedByExecutionId": row["deleted_by_execution_id"],
        "createdUtc": row["created_utc"],
    }


def open_readonly_connection(
    storage_root: str | os.PathLike[str] | None = None,
    *,
    timeout_seconds: float = 5.0,
) -> sqlite3.Connection | None:
    """
    Sidecar-safe strict read-only SQLite opener:
    - Returns None without creating any directory/file when DB does not exist.
    - When clean (no -wal file), opens with '?mode=ro&immutable=1' -> zero sidecars ever created.
    - When active -wal exists, opens with '?mode=ro' so uncheckpointed WAL frames are readable.
    """
    db_path = provenance_db_path(storage_root)
    if not db_path.is_file():
        return None

    wal_path = Path(f"{db_path}-wal")
    resolved = db_path.resolve()
    if not wal_path.exists():
        uri = f"{resolved.as_uri()}?mode=ro&immutable=1"
        conn = sqlite3.connect(uri, uri=True)
    else:
        eff_timeout = max(0.05, float(timeout_seconds))
        uri = f"{resolved.as_uri()}?mode=ro"
        conn = sqlite3.connect(uri, uri=True, timeout=eff_timeout)
        conn.execute(f"PRAGMA busy_timeout = {max(1, int(eff_timeout * 1000))};")
    conn.row_factory = sqlite3.Row
    return conn


def ensure_writable_schema(conn: sqlite3.Connection, *, busy_timeout_ms: int = 5000) -> None:
    conn.execute("PRAGMA foreign_keys = ON;")
    conn.execute(f"PRAGMA busy_timeout = {max(0, int(busy_timeout_ms))};")
    conn.execute("PRAGMA journal_mode = WAL;")
    conn.executescript(_SCHEMA_DDL)
    exec_cols = _table_columns(conn, "executions")
    if "host_generation_id" not in exec_cols:
        conn.execute("ALTER TABLE executions ADD COLUMN host_generation_id TEXT;")
    if "unchanged_count" not in exec_cols:
        conn.execute("ALTER TABLE executions ADD COLUMN unchanged_count INTEGER NOT NULL DEFAULT 0;")
    if "target_param_ids_json" not in exec_cols:
        conn.execute("ALTER TABLE executions ADD COLUMN target_param_ids_json TEXT NOT NULL DEFAULT '[]';")
    if "preserved_artifact_ids_json" not in exec_cols:
        conn.execute("ALTER TABLE executions ADD COLUMN preserved_artifact_ids_json TEXT NOT NULL DEFAULT '[]';")
    if "preserved_rhino_guids_json" not in exec_cols:
        conn.execute("ALTER TABLE executions ADD COLUMN preserved_rhino_guids_json TEXT NOT NULL DEFAULT '[]';")

    art_cols = _table_columns(conn, "baked_artifacts")
    if "verified_by_execution_id" not in art_cols:
        conn.execute("ALTER TABLE baked_artifacts ADD COLUMN verified_by_execution_id TEXT;")

    conn.execute(
        "INSERT OR IGNORE INTO schema_meta(key, value) VALUES (?, ?)",
        ("schema_version", PROVENANCE_SCHEMA_VERSION),
    )


def _recompute_lifecycle_for_scopes(
    conn: sqlite3.Connection,
    *,
    rhino_doc_serial: int,
    host_gen_id: str | None,
    seed_scopes: set[tuple[str, str, str]],
    seed_aids: set[str],
    seed_guids: set[str],
) -> None:
    """
    Recompute verified_by_execution_id, superseded_by_execution_id, and deleted_by_execution_id
    chronologically inside BEGIN IMMEDIATE across all touched scopes/GUIDs/AIDs.
    Guarantees strict commutativity under any out-of-order replay or Rhino Undo re-adoption.
    """
    ex_rows = conn.execute(
        """
        SELECT execution_id, host_generation_id, doc_id, bake_key, update_mode, created_utc,
               deleted_rhino_guids_json, target_param_ids_json,
               preserved_artifact_ids_json, preserved_rhino_guids_json
        FROM executions
        WHERE rhino_doc_serial = ?
        ORDER BY created_utc ASC, execution_id ASC
        """,
        (rhino_doc_serial,),
    ).fetchall()
    if not ex_rows:
        return

    art_rows = conn.execute(
        """
        SELECT ba.artifact_id, ba.execution_id, ba.doc_id, ba.rhino_object_guid, ba.source_param_id,
               ba.bake_key, ba.verified_by_execution_id, ba.superseded_by_execution_id,
               ba.deleted_by_execution_id, ba.created_utc, e.host_generation_id AS creator_host_gen
        FROM baked_artifacts ba
        JOIN executions e ON e.execution_id = ba.execution_id
        WHERE ba.rhino_doc_serial = ?
        """,
        (rhino_doc_serial,),
    ).fetchall()

    compatible_execs: dict[str, dict[str, Any]] = {}
    for row in ex_rows:
        row_hg = row["host_generation_id"]
        if not _host_gen_compatible(row_hg, host_gen_id):
            continue
        eid = _norm_guid(row["execution_id"])
        if not eid:
            continue
        compatible_execs[eid] = {
            "execution_id": eid,
            "host_gen": row_hg,
            "doc_id": _norm_guid(row["doc_id"]),
            "bake_key": row["bake_key"],
            "update_mode": str(row["update_mode"] or "append").lower(),
            "created_utc": str(row["created_utc"] or ""),
            "order": (str(row["created_utc"] or ""), eid),
            "deleted_guids": set(_load_norm_guid_list(row["deleted_rhino_guids_json"])),
            "target_param_ids": set(_load_norm_guid_list(row["target_param_ids_json"])),
            "preserved_aids": set(_load_norm_guid_list(row["preserved_artifact_ids_json"])),
            "preserved_guids": set(_load_norm_guid_list(row["preserved_rhino_guids_json"])),
            "created_aids": set(),
            "eff_param_ids": set(_load_norm_guid_list(row["target_param_ids_json"])),
        }

    compatible_arts: dict[str, dict[str, Any]] = {}
    for row in art_rows:
        creator_eid = _norm_guid(row["execution_id"])
        if creator_eid not in compatible_execs:
            continue
        aid = _norm_guid(row["artifact_id"])
        if not aid:
            continue
        doc_norm = _norm_guid(row["doc_id"])
        param_norm = _norm_guid(row["source_param_id"])
        bk = row["bake_key"]
        guid_norm = _norm_guid(row["rhino_object_guid"])
        compatible_arts[aid] = {
            "artifact_id": aid,
            "execution_id": creator_eid,
            "creator_order": compatible_execs[creator_eid]["order"],
            "doc_id": doc_norm,
            "source_param_id": param_norm,
            "bake_key": bk,
            "scope": (doc_norm, param_norm, bk) if isinstance(bk, str) and bk else None,
            "rhino_object_guid": guid_norm,
            "orig_verified": _norm_guid(row["verified_by_execution_id"]) or None,
            "orig_superseded": _norm_guid(row["superseded_by_execution_id"]) or None,
            "orig_deleted": _norm_guid(row["deleted_by_execution_id"]) or None,
        }
        compatible_execs[creator_eid]["created_aids"].add(aid)
        if param_norm:
            compatible_execs[creator_eid]["eff_param_ids"].add(param_norm)

    # For legacy receipts without target_param_ids_json, infer param scope from preserved artifact rows too
    for ex in compatible_execs.values():
        if not ex["target_param_ids"] and ex["preserved_aids"]:
            for paid in ex["preserved_aids"]:
                part = compatible_arts.get(paid)
                if part and part["source_param_id"]:
                    ex["eff_param_ids"].add(part["source_param_id"])

    touched_scopes: set[tuple[str, str, str]] = set(seed_scopes)
    touched_aids: set[str] = set(seed_aids)
    touched_guids: set[str] = set(seed_guids)
    touched_exec_ids: set[str] = set()

    changed = True
    while changed:
        changed = False
        for aid, art in compatible_arts.items():
            matches_art = (
                aid in touched_aids
                or (art["rhino_object_guid"] and art["rhino_object_guid"] in touched_guids)
                or (art["scope"] is not None and art["scope"] in touched_scopes)
            )
            if matches_art:
                if aid not in touched_aids:
                    touched_aids.add(aid)
                    changed = True
                if art["rhino_object_guid"] and art["rhino_object_guid"] not in touched_guids:
                    touched_guids.add(art["rhino_object_guid"])
                    changed = True
                if art["scope"] is not None and art["scope"] not in touched_scopes:
                    touched_scopes.add(art["scope"])
                    changed = True

        for eid, ex in compatible_execs.items():
            ex_scopes: set[tuple[str, str, str]] = set()
            if ex["update_mode"] == "replace" and isinstance(ex["bake_key"], str) and ex["bake_key"]:
                ex_scopes = {(ex["doc_id"], pid, ex["bake_key"]) for pid in ex["eff_param_ids"] if pid}
            overlaps = (
                bool(ex_scopes & touched_scopes)
                or bool(ex["deleted_guids"] & touched_guids)
                or bool(ex["preserved_guids"] & touched_guids)
                or bool(ex["preserved_aids"] & touched_aids)
                or bool(ex["created_aids"] & touched_aids)
            )
            if overlaps and eid not in touched_exec_ids:
                touched_exec_ids.add(eid)
                touched_scopes.update(ex_scopes)
                touched_guids.update(ex["deleted_guids"])
                touched_guids.update(ex["preserved_guids"])
                touched_aids.update(ex["preserved_aids"])
                touched_aids.update(ex["created_aids"])
                changed = True

    if not touched_aids:
        return

    state: dict[str, dict[str, str | None]] = {
        aid: {"verified": None, "superseded": None, "deleted": None}
        for aid in touched_aids
        if aid in compatible_arts
    }

    ordered_touched_execs = sorted(
        (compatible_execs[eid] for eid in touched_exec_ids),
        key=lambda e: e["order"],
    )

    for ex in ordered_touched_execs:
        eid = ex["execution_id"]
        e_order = ex["order"]
        e_hg = ex["host_gen"]

        # Resolve preservedArtifactIds + preservedRhinoGuids chronologically at E's timestamp
        eff_preserved_aids = set(ex["preserved_aids"])
        if ex["preserved_guids"]:
            for g in ex["preserved_guids"]:
                best_art: dict[str, Any] | None = None
                for aid in state:
                    cand = compatible_arts[aid]
                    if cand["rhino_object_guid"] != g:
                        continue
                    if cand["creator_order"] >= e_order:
                        continue
                    if not _host_gen_compatible(e_hg, compatible_execs[cand["execution_id"]]["host_gen"]):
                        continue
                    if ex["doc_id"] and cand["doc_id"] != ex["doc_id"]:
                        continue
                    if isinstance(ex["bake_key"], str) and ex["bake_key"]:
                        if cand["bake_key"] != ex["bake_key"]:
                            continue
                        if ex["eff_param_ids"] and cand["source_param_id"] not in ex["eff_param_ids"]:
                            continue
                    if best_art is None or cand["creator_order"] > best_art["creator_order"]:
                        best_art = cand
                if best_art is not None:
                    eff_preserved_aids.add(best_art["artifact_id"])

        # Rule 1 (+ Undo re-adoption reset before any >= E superseder)
        for aid in eff_preserved_aids:
            st = state.get(aid)
            cand = compatible_arts.get(aid)
            if st is None or cand is None or cand["creator_order"] >= e_order:
                continue
            if not _host_gen_compatible(e_hg, compatible_execs[cand["execution_id"]]["host_gen"]):
                continue
            st["verified"] = eid
            st["superseded"] = None
            st["deleted"] = None

        # Rule 2a: Explicit deletedRhinoGuids (can cross bake_key / append boundaries)
        if ex["deleted_guids"]:
            for aid, st in state.items():
                if aid in eff_preserved_aids:
                    continue
                cand = compatible_arts[aid]
                if cand["creator_order"] >= e_order or cand["rhino_object_guid"] not in ex["deleted_guids"]:
                    continue
                if not _host_gen_compatible(e_hg, compatible_execs[cand["execution_id"]]["host_gen"]):
                    continue
                if st["deleted"] is None:
                    st["deleted"] = eid
                if st["superseded"] is None:
                    st["superseded"] = eid

        # Rule 2b: Replace-mode supersession on (doc_id, source_param_id, bake_key) excluding preserved items
        if ex["update_mode"] == "replace" and isinstance(ex["bake_key"], str) and ex["bake_key"] and ex["eff_param_ids"]:
            for aid, st in state.items():
                if aid in eff_preserved_aids:
                    continue
                cand = compatible_arts[aid]
                if cand["creator_order"] >= e_order:
                    continue
                if not _host_gen_compatible(e_hg, compatible_execs[cand["execution_id"]]["host_gen"]):
                    continue
                if (
                    cand["doc_id"] == ex["doc_id"]
                    and cand["bake_key"] == ex["bake_key"]
                    and cand["source_param_id"] in ex["eff_param_ids"]
                ):
                    if st["superseded"] is None:
                        st["superseded"] = eid

    updates: list[tuple[str | None, str | None, str | None, str]] = []
    for aid, st in state.items():
        orig = compatible_arts[aid]
        if (
            st["verified"] != orig["orig_verified"]
            or st["superseded"] != orig["orig_superseded"]
            or st["deleted"] != orig["orig_deleted"]
        ):
            updates.append((st["verified"], st["superseded"], st["deleted"], aid))

    if updates:
        conn.executemany(
            """
            UPDATE baked_artifacts
            SET verified_by_execution_id = ?,
                superseded_by_execution_id = ?,
                deleted_by_execution_id = ?
            WHERE artifact_id = ?
            """,
            updates,
        )


def record_execution_receipt(
    receipt: dict[str, Any],
    *,
    storage_root: str | os.PathLike[str] | None = None,
    busy_timeout_ms: int = 5000,
) -> dict[str, Any]:
    """
    Commit snapshot meta + execution + all baked_artifacts + supersession updates in ONE atomic BEGIN IMMEDIATE tx.
    Returns ledgerStatus: 'recorded' | 'already_recorded' | 'retryable_busy'.
    """
    if not isinstance(receipt, dict):
        raise ValueError("ExecutionReceipt must be a JSON object.")

    exec_id = _norm_guid(receipt.get("executionId"))
    if not exec_id:
        raise ValueError("ExecutionReceipt requires valid 'executionId'.")

    doc_id = _norm_guid(receipt.get("gh2DocIdentity"))
    version_id = _norm_guid(receipt.get("versionId"))
    version_basis = str(receipt.get("versionBasis") or "canonical_live_graph")
    extraction_source = str(receipt.get("extractionSource") or "live_rhino9")
    source_file_path = receipt.get("sourceFilePath")
    source_file_sha256 = receipt.get("sourceFileSha256")
    rhino_doc_serial = int(receipt.get("rhinoDocSerial") or 0)
    bake_key = receipt.get("bakeKey")
    update_mode = str(receipt.get("updateMode") or "append").lower()
    created_utc = str(receipt.get("createdUtc") or "")

    artifacts = receipt.get("bakedArtifacts") or []
    deleted_guids = [_norm_guid(g) for g in (receipt.get("deletedRhinoGuids") or []) if _norm_guid(g)]
    preserved_aids = [_norm_guid(a) for a in (receipt.get("preservedArtifactIds") or []) if _norm_guid(a)]
    preserved_guids = [_norm_guid(g) for g in (receipt.get("preservedRhinoGuids") or []) if _norm_guid(g)]
    raw_target_params = [_norm_guid(p) for p in (receipt.get("targetParamIds") or []) if _norm_guid(p)]
    for art in artifacts:
        if isinstance(art, dict):
            sp = _norm_guid(art.get("sourceParamId"))
            if sp and sp not in raw_target_params:
                raw_target_params.append(sp)
    unchanged_count = int(receipt.get("unchangedCount") or 0)

    db_path = provenance_db_path(storage_root)
    db_path.parent.mkdir(parents=True, exist_ok=True)

    conn: sqlite3.Connection | None = None
    try:
        conn = sqlite3.connect(
            str(db_path),
            timeout=max(0.0, busy_timeout_ms / 1000.0),
            isolation_level=None,
        )
        conn.row_factory = sqlite3.Row
        ensure_writable_schema(conn, busy_timeout_ms=busy_timeout_ms)
        conn.execute("BEGIN IMMEDIATE")

        existing = conn.execute(
            "SELECT execution_id FROM executions WHERE execution_id = ?",
            (exec_id,),
        ).fetchone()
        if existing is not None:
            conn.execute("COMMIT")
            return {"ledgerStatus": "already_recorded", "executionId": exec_id}

        conn.execute(
            """
            INSERT INTO graph_snapshots (
                doc_id, version_id, extraction_source, version_basis,
                file_path, file_sha256, snapshot_json, created_utc
            ) VALUES (?, ?, ?, ?, ?, ?, NULL, ?)
            ON CONFLICT(doc_id, version_id, extraction_source) DO UPDATE SET
                version_basis = excluded.version_basis,
                file_path = COALESCE(excluded.file_path, graph_snapshots.file_path),
                file_sha256 = COALESCE(excluded.file_sha256, graph_snapshots.file_sha256)
            """,
            (doc_id, version_id, extraction_source, version_basis, source_file_path, source_file_sha256, created_utc),
        )

        conn.execute(
            """
            INSERT INTO executions (
                execution_id, operation_id, host_generation_id, doc_id, version_id, version_basis, extraction_source,
                source_file_path, source_file_sha256, epoch, solve_generation, solve_id, solve_state,
                rhino_doc_serial, rhino_undo_serial, bake_key, update_mode, stamp_provenance,
                inputs_digest_sha256, inputs_json, rhino_refs_json, deleted_rhino_guids_json,
                target_param_ids_json, preserved_artifact_ids_json, preserved_rhino_guids_json,
                warnings_json, stamp_warnings_json, baked_count, replaced_count, unchanged_count,
                removed_count, skipped_count, created_utc
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            (
                exec_id,
                receipt.get("operationId"),
                receipt.get("hostGenerationId"),
                doc_id,
                version_id,
                version_basis,
                extraction_source,
                source_file_path,
                source_file_sha256,
                receipt.get("epoch"),
                receipt.get("solveGeneration"),
                receipt.get("solveId"),
                receipt.get("solveState"),
                rhino_doc_serial,
                receipt.get("rhinoUndoSerial"),
                bake_key,
                update_mode,
                1 if receipt.get("stampProvenance", True) else 0,
                str(receipt.get("inputsDigestSha256") or ""),
                json.dumps(receipt.get("inputs") or [], separators=(",", ":"), ensure_ascii=False),
                json.dumps(receipt.get("rhinoRefs") or [], separators=(",", ":"), ensure_ascii=False),
                json.dumps(deleted_guids, separators=(",", ":"), ensure_ascii=False),
                json.dumps(raw_target_params, separators=(",", ":"), ensure_ascii=False),
                json.dumps(preserved_aids, separators=(",", ":"), ensure_ascii=False),
                json.dumps(preserved_guids, separators=(",", ":"), ensure_ascii=False),
                json.dumps(receipt.get("warnings") or [], separators=(",", ":"), ensure_ascii=False),
                json.dumps(receipt.get("stampWarnings") or [], separators=(",", ":"), ensure_ascii=False),
                int(receipt.get("bakedCount") or 0),
                int(receipt.get("replacedCount") or 0),
                unchanged_count,
                int(receipt.get("removedCount") or 0),
                int(receipt.get("skippedCount") or 0),
                created_utc,
            ),
        )

        host_gen_id_raw = receipt.get("hostGenerationId")
        host_gen_id = str(host_gen_id_raw) if isinstance(host_gen_id_raw, str) and host_gen_id_raw else None

        incoming_aids: set[str] = set()
        incoming_guids: set[str] = set(deleted_guids) | set(preserved_guids)
        seed_scopes: set[tuple[str, str, str]] = set()
        if update_mode == "replace" and isinstance(bake_key, str) and bake_key:
            for pid in raw_target_params:
                if pid:
                    seed_scopes.add((doc_id, pid, bake_key))

        for art in artifacts:
            if not isinstance(art, dict):
                continue
            r_guid = _norm_guid(art.get("rhinoObjectGuid"))
            aid = _norm_guid(art.get("artifactId")) or (compute_artifact_id(exec_id, r_guid) if r_guid else "")
            if not aid or not r_guid:
                continue
            src_obj_id = _norm_guid(art.get("sourceObjectId"))
            src_param_id = _norm_guid(art.get("sourceParamId"))
            art_bake_key = art.get("bakeKey") if art.get("bakeKey") is not None else bake_key
            incoming_aids.add(aid)
            incoming_guids.add(r_guid)
            if isinstance(art_bake_key, str) and art_bake_key and src_param_id:
                seed_scopes.add((doc_id, src_param_id, art_bake_key))

            tree_path = art.get("treePath")
            leaf_idx = art.get("leafIndex")
            conn.execute(
                """
                INSERT INTO baked_artifacts (
                    artifact_id, execution_id, doc_id, version_id, rhino_doc_serial,
                    rhino_object_guid, source_object_id, source_param_id, bake_key,
                    tree_path, leaf_index, layer, name, geometry_type,
                    output_geometry_sha256, stamped_userstring, stamp_error, stamp_utf8_bytes,
                    external_artifact_refs_json, verified_by_execution_id,
                    superseded_by_execution_id, deleted_by_execution_id, created_utc
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, NULL, NULL, NULL, ?)
                """,
                (
                    aid,
                    exec_id,
                    doc_id,
                    version_id,
                    rhino_doc_serial,
                    r_guid,
                    src_obj_id,
                    src_param_id,
                    art_bake_key,
                    tree_path if isinstance(tree_path, str) else None,
                    int(leaf_idx) if isinstance(leaf_idx, int) and not isinstance(leaf_idx, bool) else None,
                    art.get("layer"),
                    art.get("name"),
                    art.get("geometryType"),
                    art.get("outputGeometrySha256"),
                    1 if art.get("stampedUserString") else 0,
                    art.get("stampError"),
                    art.get("stampUtf8Bytes"),
                    json.dumps(art.get("externalArtifactRefs") or [], separators=(",", ":"), ensure_ascii=False),
                    created_utc,
                ),
            )

        _recompute_lifecycle_for_scopes(
            conn,
            rhino_doc_serial=rhino_doc_serial,
            host_gen_id=host_gen_id,
            seed_scopes=seed_scopes,
            seed_aids=incoming_aids | set(preserved_aids),
            seed_guids=incoming_guids,
        )

        conn.execute("COMMIT")
        return {
            "ledgerStatus": "recorded",
            "executionId": exec_id,
            "artifactCount": len(artifacts),
        }
    except sqlite3.OperationalError as exc:
        if conn is not None and conn.in_transaction:
            try:
                conn.execute("ROLLBACK")
            except sqlite3.Error:
                pass
        if _is_busy_error(exc):
            return {
                "ledgerStatus": "retryable_busy",
                "executionId": exec_id,
                "error": str(exc),
            }
        raise
    finally:
        if conn is not None:
            conn.close()


def lookup_artifact(
    *,
    artifact_id: str | None = None,
    rhino_object_guid: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[dict[str, Any] | None, dict[str, Any] | None, bool]:
    """Read-only lookup returning (artifact_dict, execution_dict, db_exists)."""
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return None, None, False
    try:
        row: sqlite3.Row | None = None
        if artifact_id:
            aid_norm = _norm_guid(artifact_id)
            row = conn.execute(
                "SELECT * FROM baked_artifacts WHERE artifact_id = ?",
                (aid_norm,),
            ).fetchone()
        if row is None and rhino_object_guid:
            guid_norm = _norm_guid(rhino_object_guid)
            row = conn.execute(
                """
                SELECT * FROM baked_artifacts
                WHERE rhino_object_guid = ?
                ORDER BY created_utc DESC, rowid DESC
                LIMIT 1
                """,
                (guid_norm,),
            ).fetchone()
        if row is None:
            return None, None, True
        ex_row = conn.execute(
            "SELECT * FROM executions WHERE execution_id = ?",
            (row["execution_id"],),
        ).fetchone()
        return _artifact_row_to_dict(row), (_execution_row_to_dict(ex_row) if ex_row is not None else None), True
    finally:
        conn.close()


def lookup_artifact_ownership(
    *,
    artifact_id: str,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[dict[str, Any] | None, dict[str, Any] | None, bool]:
    """Read-only exact-AID identity lookup resilient to unrelated corrupt JSON columns."""
    aid_norm = _norm_guid(artifact_id)
    if not aid_norm:
        return None, None, False
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return None, None, False
    try:
        row = conn.execute(
            """
            SELECT artifact_id, execution_id, doc_id, version_id,
                   rhino_doc_serial, rhino_object_guid, source_object_id, source_param_id, bake_key
            FROM baked_artifacts
            WHERE artifact_id = ?
            """,
            (aid_norm,),
        ).fetchone()
        if row is None:
            return None, None, True
        art_ident = {
            "artifactId": row["artifact_id"],
            "executionId": row["execution_id"],
            "gh2DocIdentity": row["doc_id"],
            "versionId": row["version_id"],
            "rhinoDocSerial": row["rhino_doc_serial"],
            "rhinoObjectGuid": row["rhino_object_guid"],
            "sourceObjectId": row["source_object_id"],
            "sourceParamId": row["source_param_id"],
            "bakeKey": row["bake_key"],
        }
        ex_row = conn.execute(
            """
            SELECT execution_id, operation_id, doc_id, version_id, version_basis,
                   extraction_source, source_file_path, source_file_sha256,
                   bake_key, inputs_digest_sha256
            FROM executions
            WHERE execution_id = ?
            """,
            (row["execution_id"],),
        ).fetchone()
        exec_ident = (
            {
                "executionId": ex_row["execution_id"],
                "operationId": ex_row["operation_id"],
                "gh2DocIdentity": ex_row["doc_id"],
                "versionId": ex_row["version_id"],
                "versionBasis": ex_row["version_basis"],
                "extractionSource": ex_row["extraction_source"],
                "sourceFilePath": ex_row["source_file_path"],
                "sourceFileSha256": ex_row["source_file_sha256"],
                "bakeKey": ex_row["bake_key"],
                "inputsDigestSha256": ex_row["inputs_digest_sha256"],
            }
            if ex_row is not None
            else None
        )
        return art_ident, exec_ident, True
    finally:
        conn.close()


def lookup_artifacts_ownership_batch(
    *,
    artifact_ids: Sequence[str],
    storage_root: str | os.PathLike[str] | None = None,
    timeout_seconds: float = 5.0,
) -> tuple[dict[str, dict[str, Any]], dict[str, dict[str, Any]], bool]:
    """Read-only batched exact-AID identity lookup over one SQLite connection."""
    norm_ids = list(dict.fromkeys(aid for aid in (_norm_guid(raw) for raw in artifact_ids) if aid))
    conn = open_readonly_connection(storage_root, timeout_seconds=timeout_seconds)
    if conn is None:
        return {}, {}, False
    try:
        art_cols = _table_columns(conn, "baked_artifacts")
        verified_select = ", verified_by_execution_id" if "verified_by_execution_id" in art_cols else ""
        artifacts_by_aid: dict[str, dict[str, Any]] = {}
        exec_ids: list[str] = []
        seen_eids: set[str] = set()
        chunk_size = 500
        for idx in range(0, len(norm_ids), chunk_size):
            chunk = norm_ids[idx : idx + chunk_size]
            placeholders = ",".join("?" for _ in chunk)
            rows = conn.execute(
                f"""
                SELECT artifact_id, execution_id, doc_id, version_id,
                       rhino_doc_serial, rhino_object_guid, source_object_id, source_param_id, bake_key{verified_select}
                FROM baked_artifacts
                WHERE artifact_id IN ({placeholders})
                """,
                chunk,
            ).fetchall()
            for row in rows:
                aid = str(row["artifact_id"] or "")
                eid = str(row["execution_id"] or "")
                r_keys = set(row.keys())
                artifacts_by_aid[aid] = {
                    "artifactId": aid,
                    "executionId": eid,
                    "gh2DocIdentity": row["doc_id"],
                    "versionId": row["version_id"],
                    "rhinoDocSerial": row["rhino_doc_serial"],
                    "rhinoObjectGuid": row["rhino_object_guid"],
                    "sourceObjectId": row["source_object_id"],
                    "sourceParamId": row["source_param_id"],
                    "bakeKey": row["bake_key"],
                    "verifiedByExecutionId": row["verified_by_execution_id"] if "verified_by_execution_id" in r_keys else None,
                }
                if eid and eid not in seen_eids:
                    seen_eids.add(eid)
                    exec_ids.append(eid)

        executions_by_eid: dict[str, dict[str, Any]] = {}
        for idx in range(0, len(exec_ids), chunk_size):
            chunk = exec_ids[idx : idx + chunk_size]
            placeholders = ",".join("?" for _ in chunk)
            ex_rows = conn.execute(
                f"""
                SELECT execution_id, operation_id, doc_id, version_id, version_basis,
                       extraction_source, source_file_path, source_file_sha256,
                       bake_key, inputs_digest_sha256
                FROM executions
                WHERE execution_id IN ({placeholders})
                """,
                chunk,
            ).fetchall()
            for ex_row in ex_rows:
                eid = str(ex_row["execution_id"] or "")
                executions_by_eid[eid] = {
                    "executionId": eid,
                    "operationId": ex_row["operation_id"],
                    "gh2DocIdentity": ex_row["doc_id"],
                    "versionId": ex_row["version_id"],
                    "versionBasis": ex_row["version_basis"],
                    "extractionSource": ex_row["extraction_source"],
                    "sourceFilePath": ex_row["source_file_path"],
                    "sourceFileSha256": ex_row["source_file_sha256"],
                    "bakeKey": ex_row["bake_key"],
                    "inputsDigestSha256": ex_row["inputs_digest_sha256"],
                }

        return artifacts_by_aid, executions_by_eid, True
    finally:
        conn.close()


def lookup_execution_record(
    execution_id: str,
    *,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[dict[str, Any] | None, bool]:
    """Read-only lookup returning (execution_dict, db_exists)."""
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return None, False
    try:
        exec_norm = _norm_guid(execution_id)
        if not exec_norm:
            return None, True
        ex_row = conn.execute(
            "SELECT * FROM executions WHERE execution_id = ?",
            (exec_norm,),
        ).fetchone()
        return (_execution_row_to_dict(ex_row) if ex_row is not None else None), True
    finally:
        conn.close()


def lookup_execution_order_map(
    execution_ids: Sequence[str],
    *,
    storage_root: str | os.PathLike[str] | None = None,
) -> dict[str, tuple[str, str, str | None]]:
    """Read-only lookup mapping execution_id -> (created_utc, execution_id, host_generation_id)."""
    norm_ids = list(dict.fromkeys(eid for eid in (_norm_guid(raw) for raw in execution_ids) if eid))
    if not norm_ids:
        return {}
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return {}
    try:
        ex_cols = _table_columns(conn, "executions")
        hg_select = ", host_generation_id" if "host_generation_id" in ex_cols else ""
        out: dict[str, tuple[str, str, str | None]] = {}
        chunk_size = 500
        for idx in range(0, len(norm_ids), chunk_size):
            chunk = norm_ids[idx : idx + chunk_size]
            placeholders = ",".join("?" for _ in chunk)
            rows = conn.execute(
                f"SELECT execution_id, created_utc{hg_select} FROM executions WHERE execution_id IN ({placeholders})",
                chunk,
            ).fetchall()
            for r in rows:
                eid = _norm_guid(r["execution_id"])
                r_keys = set(r.keys())
                hg = r["host_generation_id"] if "host_generation_id" in r_keys else None
                out[eid] = (str(r["created_utc"] or ""), eid, hg)
        return out
    finally:
        conn.close()


def lookup_execution(
    execution_id: str,
    *,
    include_preserved: bool = False,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[dict[str, Any] | None, list[dict[str, Any]], bool]:
    """Read-only lookup returning (execution_dict, artifacts_list, db_exists)."""
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return None, [], False
    try:
        exec_norm = _norm_guid(execution_id)
        ex_row = conn.execute(
            "SELECT * FROM executions WHERE execution_id = ?",
            (exec_norm,),
        ).fetchone()
        if ex_row is None:
            return None, [], True
        art_rows = conn.execute(
            "SELECT * FROM baked_artifacts WHERE execution_id = ? ORDER BY rowid ASC",
            (exec_norm,),
        ).fetchall()
        ex_dict = _execution_row_to_dict(ex_row)
        artifacts = [_artifact_row_to_dict(r) for r in art_rows]

        if include_preserved:
            seen_aids = {a["artifactId"] for a in artifacts if a.get("artifactId")}
            pres_aids = [_norm_guid(a) for a in (ex_dict.get("preservedArtifactIds") or []) if _norm_guid(a)]
            missing_aids = [aid for aid in pres_aids if aid not in seen_aids]
            for idx in range(0, len(missing_aids), 500):
                chunk = missing_aids[idx : idx + 500]
                placeholders = ",".join("?" for _ in chunk)
                prows = conn.execute(
                    f"SELECT * FROM baked_artifacts WHERE artifact_id IN ({placeholders})",
                    chunk,
                ).fetchall()
                for pr in prows:
                    pdict = _artifact_row_to_dict(pr)
                    if pdict["artifactId"] not in seen_aids:
                        seen_aids.add(pdict["artifactId"])
                        artifacts.append(pdict)

            pres_guids = [_norm_guid(g) for g in (ex_dict.get("preservedRhinoGuids") or []) if _norm_guid(g)]
            if pres_guids:
                ex_created = str(ex_dict.get("createdUtc") or "")
                ex_hg = ex_dict.get("hostGenerationId")
                ex_doc = _norm_guid(ex_dict.get("gh2DocIdentity"))
                ex_bk = ex_dict.get("bakeKey")
                ex_pids = {_norm_guid(p) for p in (ex_dict.get("targetParamIds") or []) if _norm_guid(p)}
                ex_serial = int(ex_dict.get("rhinoDocSerial") or 0)
                ex_cols = _table_columns(conn, "executions")
                hg_join_select = ", e.host_generation_id AS creator_host_gen" if "host_generation_id" in ex_cols else ""
                for g in pres_guids:
                    g_rows = conn.execute(
                        f"""
                        SELECT ba.*, e.created_utc AS ex_created_utc{hg_join_select}
                        FROM baked_artifacts ba
                        JOIN executions e ON e.execution_id = ba.execution_id
                        WHERE ba.rhino_doc_serial = ?
                          AND ba.rhino_object_guid = ?
                          AND (e.created_utc < ? OR (e.created_utc = ? AND e.execution_id < ?))
                        ORDER BY e.created_utc DESC, e.execution_id DESC
                        """,
                        (ex_serial, g, ex_created, ex_created, exec_norm),
                    ).fetchall()
                    chosen_row: sqlite3.Row | None = None
                    for grow in g_rows:
                        gkeys = set(grow.keys())
                        cand_hg = grow["creator_host_gen"] if "creator_host_gen" in gkeys else None
                        if not _host_gen_compatible(ex_hg, cand_hg):
                            continue
                        if ex_doc and _norm_guid(grow["doc_id"]) != ex_doc:
                            continue
                        if isinstance(ex_bk, str) and ex_bk and grow["bake_key"] != ex_bk:
                            continue
                        if ex_pids and _norm_guid(grow["source_param_id"]) not in ex_pids:
                            continue
                        chosen_row = grow
                        break
                    if chosen_row is not None:
                        pdict = _artifact_row_to_dict(chosen_row)
                        if pdict["artifactId"] not in seen_aids:
                            seen_aids.add(pdict["artifactId"])
                            artifacts.append(pdict)

        return ex_dict, artifacts, True
    finally:
        conn.close()


def list_history(
    *,
    doc_id: str | None = None,
    execution_id: str | None = None,
    limit: int = 50,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[list[dict[str, Any]], bool]:
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return [], False
    try:
        bounded_limit = max(1, min(int(limit), 200))
        clauses: list[str] = []
        params: list[Any] = []
        if doc_id:
            clauses.append("doc_id = ?")
            params.append(_norm_guid(doc_id))
        if execution_id:
            clauses.append("execution_id = ?")
            params.append(_norm_guid(execution_id))
        where_sql = f"WHERE {' AND '.join(clauses)}" if clauses else ""
        rows = conn.execute(
            f"SELECT * FROM executions {where_sql} ORDER BY created_utc DESC, rowid DESC LIMIT ?",
            (*params, bounded_limit),
        ).fetchall()
        out: list[dict[str, Any]] = []
        for ex_row in rows:
            ex_dict = _execution_row_to_dict(ex_row)
            art_rows = conn.execute(
                "SELECT * FROM baked_artifacts WHERE execution_id = ? ORDER BY rowid ASC",
                (ex_row["execution_id"],),
            ).fetchall()
            ex_dict["bakedArtifacts"] = [_artifact_row_to_dict(a) for a in art_rows]
            out.append(ex_dict)
        return out, True
    finally:
        conn.close()


def get_preferred_snapshot_meta(
    doc_id: str,
    version_id: str,
    *,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[dict[str, Any] | None, bool]:
    conn = open_readonly_connection(storage_root)
    if conn is None:
        return None, False
    try:
        rows = conn.execute(
            """
            SELECT doc_id, version_id, extraction_source, version_basis, file_path, file_sha256, created_utc
            FROM graph_snapshots
            WHERE doc_id = ? AND version_id = ?
            """,
            (_norm_guid(doc_id), _norm_guid(version_id)),
        ).fetchall()
        if not rows:
            return None, True
        chosen = next((r for r in rows if r["extraction_source"] == "live_rhino9"), rows[0])
        return {
            "docId": chosen["doc_id"],
            "versionId": chosen["version_id"],
            "extractionSource": chosen["extraction_source"],
            "versionBasis": chosen["version_basis"],
            "filePath": chosen["file_path"],
            "fileSha256": chosen["file_sha256"],
            "createdUtc": chosen["created_utc"],
        }, True
    finally:
        conn.close()


def list_pending_receipt_files(
    *,
    storage_root: str | os.PathLike[str] | None = None,
    execution_id: str | None = None,
) -> list[Path]:
    if execution_id:
        p = pending_receipt_file_path(execution_id, storage_root)
        return [p] if p.is_file() else []
    pdir = pending_receipts_dir(storage_root)
    if not pdir.is_dir():
        return []

    def _sort_key(path: Path) -> tuple[str, float, str]:
        created = ""
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            if isinstance(data, dict) and isinstance(data.get("createdUtc"), str):
                created = data["createdUtc"]
        except (OSError, ValueError):
            pass
        try:
            mtime = path.stat().st_mtime
        except OSError:
            mtime = 0.0
        return (created, mtime, path.name)

    return sorted((p for p in pdir.glob("*.json") if p.is_file()), key=_sort_key)


def read_pending_receipt_file(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def delete_pending_receipt_file(
    execution_id: str,
    *,
    storage_root: str | os.PathLike[str] | None = None,
) -> bool:
    p = pending_receipt_file_path(execution_id, storage_root)
    if not p.is_file():
        return False
    try:
        p.unlink()
        return True
    except OSError:
        return False


def delete_execution_intent_file(
    execution_id: str,
    *,
    storage_root: str | os.PathLike[str] | None = None,
) -> None:
    norm = _norm_guid(execution_id)
    if not norm:
        return
    intent_path = pending_receipts_dir(storage_root) / f"{norm}.intent"
    try:
        if intent_path.is_file():
            intent_path.unlink()
    except OSError:
        pass


def ensure_committed_summary_recorded(
    receipt: dict[str, Any],
    *,
    storage_root: str | os.PathLike[str] | None = None,
    timeout_ms: int = 5000,
) -> bool:
    """
    Append C#-compatible CommittedExecutionSummary to committed-executions.jsonl under the shared cross-process mutex,
    repairing any torn JSONL tail before appending and fsyncing before returning True.
    """
    if not isinstance(receipt, dict):
        return False
    exec_id = _norm_guid(receipt.get("executionId"))
    if not exec_id:
        return False

    data_dir = resolve_data_dir(storage_root).resolve()
    ledger_path = data_dir / "committed-executions.jsonl"
    data_dir.mkdir(parents=True, exist_ok=True)

    summary_obj = {
        "executionId": exec_id,
        "operationId": str(receipt.get("operationId") or ""),
        "gh2DocIdentity": str(_norm_guid(receipt.get("gh2DocIdentity")) or receipt.get("gh2DocIdentity") or ""),
        "versionId": str(_norm_guid(receipt.get("versionId")) or receipt.get("versionId") or ""),
        "versionBasis": str(receipt.get("versionBasis") or "canonical_live_graph"),
        "epoch": int(receipt.get("epoch") or 0),
        "solveGeneration": int(receipt.get("solveGeneration") or 0),
        "rhinoDocSerial": int(receipt.get("rhinoDocSerial") or 0),
        "rhinoUndoSerial": int(receipt.get("rhinoUndoSerial") or 0),
        "bakeKey": receipt.get("bakeKey"),
        "updateMode": str(receipt.get("updateMode") or "append"),
        "bakedCount": int(receipt.get("bakedCount") or 0),
        "replacedCount": int(receipt.get("replacedCount") or 0),
        "unchangedCount": int(receipt.get("unchangedCount") or 0),
        "removedCount": int(receipt.get("removedCount") or 0),
        "skippedCount": int(receipt.get("skippedCount") or 0),
        "inputsDigestSha256": str(receipt.get("inputsDigestSha256") or ""),
        "createdUtc": str(receipt.get("createdUtc") or ""),
    }

    def _write_locked() -> bool:
        if ledger_path.is_file():
            for raw_line in ledger_path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
                line = raw_line.strip()
                if not line:
                    continue
                try:
                    parsed = json.loads(line)
                    if isinstance(parsed, dict) and _norm_guid(parsed.get("executionId")) == exec_id:
                        return True
                except ValueError:
                    continue

        line_bytes = (json.dumps(summary_obj, separators=(",", ":"), ensure_ascii=False) + "\n").encode("utf-8")
        with ledger_path.open("a+b") as fh:
            fh.seek(0, os.SEEK_END)
            size = fh.tell()
            if size > 0:
                fh.seek(-1, os.SEEK_END)
                last = fh.read(1)
                fh.seek(0, os.SEEK_END)
                if last != b"\n":
                    fh.write(b"\n")
            fh.write(line_bytes)
            fh.flush()
            os.fsync(fh.fileno())
        return True

    if sys.platform == "win32":
        import ctypes  # noqa: PLC0415

        path_hash = hashlib.sha256(str(ledger_path).upper().encode("utf-8")).hexdigest()[:16].upper()
        mutex_name = f"Local\\RookGh2CommittedExec_{path_hash}"
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.CreateMutexW(None, False, mutex_name)
        if not handle:
            return False
        wait_res = kernel32.WaitForSingleObject(handle, max(0, int(timeout_ms)))
        if wait_res not in (0x00000000, 0x00000080):  # WAIT_OBJECT_0 or WAIT_ABANDONED
            kernel32.CloseHandle(handle)
            return False
        try:
            return _write_locked()
        finally:
            try:
                kernel32.ReleaseMutex(handle)
            finally:
                kernel32.CloseHandle(handle)

    return _write_locked()


def _ext_ref_identity(ref: Mapping[str, Any]) -> tuple[str, str, str, str, str, str] | None:
    if not isinstance(ref, Mapping):
        return None
    sys_name = str(ref.get("system") or "").strip()
    origin = str(ref.get("canonicalOrigin") or "").strip()
    proj = str(ref.get("projectId") or "").strip()
    model = str(ref.get("modelId") or "").strip()
    ver = str(ref.get("versionId") or "").strip()
    app = _norm_guid(str(ref.get("applicationId") or ""))
    if not (sys_name and origin and proj and model and ver):
        return None
    return (sys_name, origin, proj, model, ver, app)


def append_external_artifact_refs(
    refs_by_aid: Mapping[str, Sequence[Mapping[str, Any]]],
    *,
    storage_root: str | os.PathLike[str] | None = None,
    busy_timeout_ms: int = 5000,
    deadline_monotonic: float | None = None,
) -> dict[str, Any]:
    """Idempotently back-link external artifact refs onto existing GH2 baked_artifacts rows."""
    if not refs_by_aid:
        return {
            "status": "committed",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
            "missingAids": [],
            "corruptAids": [],
        }

    if deadline_monotonic is not None and time.monotonic() >= deadline_monotonic:
        return {
            "status": "deadline_exceeded",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
            "missingAids": [],
            "corruptAids": [],
        }

    db_path = provenance_db_path(storage_root)
    if not db_path.is_file():
        return {
            "status": "no_ledger",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
            "missingAids": [str(k) for k in refs_by_aid.keys()],
            "corruptAids": [],
        }

    uri = f"{db_path.resolve().as_uri()}?mode=rw"
    timeout_s = max(0.0, int(busy_timeout_ms) / 1000.0)
    conn: sqlite3.Connection | None = None
    missing_aids: list[str] = []
    corrupt_aids: list[str] = []
    updated_count = 0
    already_linked_count = 0

    try:
        conn = sqlite3.connect(uri, uri=True, timeout=timeout_s, isolation_level=None)
        conn.row_factory = sqlite3.Row
        conn.execute(f"PRAGMA busy_timeout = {max(0, int(busy_timeout_ms))};")

        cols = {r[1] for r in conn.execute("PRAGMA table_info(baked_artifacts)").fetchall()}
        if "external_artifact_refs_json" not in cols:
            return {
                "status": "incompatible_schema",
                "updatedCount": 0,
                "alreadyLinkedCount": 0,
                "missingAids": [str(k) for k in refs_by_aid.keys()],
                "corruptAids": [],
            }

        conn.execute("BEGIN IMMEDIATE")
        for raw_aid, new_refs in refs_by_aid.items():
            if deadline_monotonic is not None and time.monotonic() >= deadline_monotonic:
                conn.execute("ROLLBACK")
                return {
                    "status": "deadline_exceeded",
                    "updatedCount": 0,
                    "alreadyLinkedCount": 0,
                    "missingAids": [],
                    "corruptAids": [],
                }
            norm_aid = _norm_guid(str(raw_aid))
            if not norm_aid:
                missing_aids.append(str(raw_aid))
                continue
            row = conn.execute(
                "SELECT external_artifact_refs_json FROM baked_artifacts WHERE artifact_id = ?",
                (norm_aid,),
            ).fetchone()
            if row is None:
                missing_aids.append(norm_aid)
                continue
            try:
                existing_list = json.loads(row["external_artifact_refs_json"] or "[]")
            except ValueError:
                corrupt_aids.append(norm_aid)
                continue
            if not isinstance(existing_list, list):
                corrupt_aids.append(norm_aid)
                continue

            merged = list(existing_list)
            seen_keys = {k for item in merged if (k := _ext_ref_identity(item)) is not None}
            row_changed = False
            for ref in new_refs:
                if not isinstance(ref, Mapping):
                    continue
                ident = _ext_ref_identity(ref)
                if ident is not None and ident in seen_keys:
                    continue
                if ident is not None:
                    seen_keys.add(ident)
                merged.append(dict(ref))
                row_changed = True

            if row_changed:
                encoded = json.dumps(merged, separators=(",", ":"), ensure_ascii=False)
                conn.execute(
                    "UPDATE baked_artifacts SET external_artifact_refs_json = ? WHERE artifact_id = ?",
                    (encoded, norm_aid),
                )
                updated_count += 1
            else:
                already_linked_count += 1

        conn.execute("COMMIT")
        return {
            "status": "committed",
            "updatedCount": updated_count,
            "alreadyLinkedCount": already_linked_count,
            "missingAids": missing_aids,
            "corruptAids": corrupt_aids,
        }
    except sqlite3.OperationalError as exc:
        if conn is not None and conn.in_transaction:
            try:
                conn.execute("ROLLBACK")
            except sqlite3.Error:
                pass
        if _is_busy_error(exc):
            return {
                "status": "retryable_busy",
                "updatedCount": 0,
                "alreadyLinkedCount": 0,
                "missingAids": [],
                "corruptAids": [],
                "error": str(exc),
            }
        return {
            "status": "io_error",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
            "missingAids": [],
            "corruptAids": [],
            "error": str(exc),
        }
    except (sqlite3.Error, OSError) as exc:
        if conn is not None and conn.in_transaction:
            try:
                conn.execute("ROLLBACK")
            except sqlite3.Error:
                pass
        return {
            "status": "io_error",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
            "missingAids": [],
            "corruptAids": [],
            "error": str(exc),
        }
    finally:
        if conn is not None:
            conn.close()
