"""Project folder scanner, inspection cache, and link prediction engine (`PI-2..PI-7`)."""
from __future__ import annotations

import json
import ntpath
import os
import platform
import sqlite3
import uuid
from collections import defaultdict
from pathlib import Path
from typing import Any

from .contracts import ensure_gh2_imports, load_contracts
from .db import open_db
from .identity import (
    ROOK_GH2_FILE_NAMESPACE,
    canonical_path_key,
    content_sha256,
    normalize_rel_path,
    resolve_real_path,
    uuid5_bytes,
)
from .matching import match_listen_to_shouts
from .storage import get_or_register_project, load_trusted_roots, utc_now_iso


def _consumer_context(consumer_real_path: str, doc_path: str) -> dict[str, str]:
    if doc_path == "":
        return {"kind": "file", "directory": ntpath.dirname(consumer_real_path.replace("/", "\\"))}
    return {"kind": "inner-document"}


def _slot_containment(containment, slot: dict[str, Any], context: dict[str, str], roots: list[str]) -> tuple[bool | None, str | None]:
    if not roots:
        return None, None
    res = containment.check_slot_containment(slot, context, roots)
    return bool(res["contained"]), str(res["reason"])


def predict_listen_link(
    *,
    listen: dict[str, Any],
    slots: list[dict[str, Any]],
    consumer_rel_path: str,
    consumer_real_path: str,
    files_by_key: dict[str, dict[str, Any]],
    shouts_by_rel: dict[str, list[dict[str, Any]]],
    trusted_roots: list[str],
    check_disk_outside_project: bool = True,
    deleted_keys: set[str] | None = None,
) -> dict[str, Any]:
    """Compute one predicted dependency link from a `Listen` declaration against live scan state.

    Shared by both `scan_project` (committed scan) and `queries.impact_preview` (what-if move/delete).
    """
    _, support = ensure_gh2_imports()
    from rook_gh2_support import containment, resolve  # noqa: PLC0415

    doc_path = listen["doc_path"]
    obj_index = int(listen["obj_index"])
    raw_active = listen.get("active_slot")
    active_slot = None if raw_active is None else int(raw_active)
    listener_name = listen.get("user_name")

    if active_slot is None:
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": None,
            "basis": "none",
            "target_raw_path": None,
            "target_rel_path": None,
            "target_canonical_key": None,
            "target_in_project": False,
            "target_exists": False,
            "target_trusted_contained": None,
            "target_trusted_reason": None,
            "match_status": "no_provider",
            "match_count": 0,
            "matched_shouts": [],
            "witness": "active_slot not declared in archive",
        }

    if active_slot == -1:
        consumer_key = canonical_path_key(consumer_real_path)
        shouts = [
            s for s in shouts_by_rel.get(consumer_rel_path, [])
            if s["doc_path"] == doc_path
        ]
        m = match_listen_to_shouts(listener_name, shouts)
        t_contained, t_reason = (None, None)
        if trusted_roots:
            r_self = containment._check_against_roots(consumer_real_path, tuple(trusted_roots))
            t_contained, t_reason = bool(r_self["contained"]), str(r_self["reason"])
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": active_slot,
            "basis": "local",
            "target_raw_path": consumer_real_path,
            "target_rel_path": consumer_rel_path,
            "target_canonical_key": consumer_key,
            "target_in_project": True,
            "target_exists": True,
            "target_trusted_contained": t_contained,
            "target_trusted_reason": t_reason,
            "match_status": m["match_status"],
            "match_count": m["match_count"],
            "matched_shouts": m["matched"],
            "witness": "same-document listener (active_slot=-1)",
        }

    active_entry = next((s for s in slots if int(s["slot_index"]) == active_slot), None)
    if active_entry is None:
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": active_slot,
            "basis": "none",
            "target_raw_path": None,
            "target_rel_path": None,
            "target_canonical_key": None,
            "target_in_project": False,
            "target_exists": False,
            "target_trusted_contained": None,
            "target_trusted_reason": None,
            "match_status": "no_provider",
            "match_count": 0,
            "matched_shouts": [],
            "witness": "active_slot has no declared slot entry",
        }

    slot_obj = {
        "relative": active_entry.get("relative_form"),
        "absolute": active_entry.get("absolute_form"),
    }
    ctx = _consumer_context(consumer_real_path, doc_path)
    blocked_deleted = deleted_keys or set()

    def exists_fn(candidate_path: str) -> bool:
        try:
            key = canonical_path_key(candidate_path)
        except ValueError:
            return False
        if key in files_by_key:
            return True
        if key in blocked_deleted:
            return False
        if check_disk_outside_project:
            return os.path.isfile(candidate_path)
        return False

    pred = resolve.predict_provider(slot_obj, ctx, exists_fn)
    candidate = pred["candidate"]
    basis = pred["basis"]
    witness = pred["witness"]

    if candidate is None:
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": active_slot,
            "basis": basis,
            "target_raw_path": None,
            "target_rel_path": None,
            "target_canonical_key": None,
            "target_in_project": False,
            "target_exists": False,
            "target_trusted_contained": None,
            "target_trusted_reason": None,
            "match_status": "missing_target",
            "match_count": 0,
            "matched_shouts": [],
            "witness": witness,
        }

    cand_key = canonical_path_key(candidate)
    target_file = files_by_key.get(cand_key)
    t_contained, t_reason = _slot_containment(containment, slot_obj, ctx, trusted_roots)

    if target_file is None:
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": active_slot,
            "basis": basis,
            "target_raw_path": candidate,
            "target_rel_path": None,
            "target_canonical_key": cand_key,
            "target_in_project": False,
            "target_exists": True,
            "target_trusted_contained": t_contained,
            "target_trusted_reason": t_reason,
            "match_status": "provider_unindexed",
            "match_count": 0,
            "matched_shouts": [],
            "witness": witness,
        }

    if target_file["status"] != "read":
        return {
            "source_rel_path": consumer_rel_path,
            "source_doc": doc_path,
            "source_index": obj_index,
            "listener_name": listener_name,
            "active_slot": active_slot,
            "basis": basis,
            "target_raw_path": target_file["real_path"],
            "target_rel_path": target_file["rel_path"],
            "target_canonical_key": cand_key,
            "target_in_project": True,
            "target_exists": True,
            "target_trusted_contained": t_contained,
            "target_trusted_reason": t_reason,
            "match_status": f"provider_{target_file['status']}",
            "match_count": 0,
            "matched_shouts": [],
            "witness": witness,
        }

    m = match_listen_to_shouts(listener_name, shouts_by_rel.get(target_file["rel_path"], []))
    return {
        "source_rel_path": consumer_rel_path,
        "source_doc": doc_path,
        "source_index": obj_index,
        "listener_name": listener_name,
        "active_slot": active_slot,
        "basis": basis,
        "target_raw_path": target_file["real_path"],
        "target_rel_path": target_file["rel_path"],
        "target_canonical_key": cand_key,
        "target_in_project": True,
        "target_exists": True,
        "target_trusted_contained": t_contained,
        "target_trusted_reason": t_reason,
        "match_status": m["match_status"],
        "match_count": m["match_count"],
        "matched_shouts": m["matched"],
        "witness": witness,
    }


def _collect_ghz_files(project_root: str) -> tuple[list[tuple[str, str]], list[dict[str, str]]]:
    """Deterministic walk over `project_root` returning `(files, walk_errors)`."""
    found: list[tuple[str, str]] = []
    walk_errors: list[dict[str, str]] = []
    root_len = len(project_root.rstrip("\\/"))

    def _on_walk_error(exc: OSError) -> None:
        err_path = getattr(exc, "filename", None) or project_root
        walk_errors.append({
            "path": str(err_path),
            "error_kind": type(exc).__name__,
            "message": str(exc),
        })

    for dirpath, dirnames, filenames in os.walk(project_root, onerror=_on_walk_error):
        dirnames.sort()
        filenames.sort()
        for fn in filenames:
            if fn.lower().endswith(".ghz"):
                full = os.path.join(dirpath, fn)
                rel = normalize_rel_path(full[root_len:].lstrip("\\/"))
                found.append((rel, full))
    found.sort(key=lambda item: item[0].lower())
    return found, walk_errors


def scan_project(
    project_root: str,
    *,
    project_id: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
    force_reindex: bool = False,
    max_files: int = 5000,
    version_namespace: uuid.UUID | None = None,
) -> dict[str, Any]:
    """Scan a project folder of `.ghz` files into Rook's offline SQLite index (`PI-1..PI-7`)."""
    if not isinstance(project_root, str) or not project_root.strip():
        raise ValueError("project_root must be a non-empty directory path.")
    if isinstance(max_files, bool) or not isinstance(max_files, int) or max_files < 1:
        raise ValueError("max_files must be a positive integer.")
    if not os.path.isdir(project_root):
        raise FileNotFoundError(f"Project folder does not exist or is not a directory: {project_root!r}")

    reader, _ = ensure_gh2_imports()
    from rook_gh2_support import containment, resolve  # noqa: PLC0415

    table, limits, contract_revision = load_contracts()
    max_archive_bytes = int(limits.get("limits", {}).get("archive_bytes", {}).get("value", 67108864))
    reg_info = get_or_register_project(project_root, project_id=project_id, storage_root=storage_root)
    pid = reg_info["project_id"]
    real_root = reg_info["project_root"]
    db_path = Path(reg_info["db_path"])

    ns = version_namespace if version_namespace is not None else ROOK_GH2_FILE_NAMESPACE
    ns_source = "explicit" if version_namespace is not None else "rook_default"

    trusted_info = load_trusted_roots(storage_root)
    trusted_roots = trusted_info["roots"] if trusted_info["status"] == "configured" else []

    all_paths, walk_errors = _collect_ghz_files(real_root)
    total_found = len(all_paths)
    unlisted_count = 0
    unlisted_by_reason: dict[str, int] = {}
    if total_found > max_files:
        unlisted_count = total_found - max_files
        unlisted_by_reason["max_files_limit"] = unlisted_count
        all_paths = all_paths[:max_files]

    scanned_at = utc_now_iso()
    scan_id = str(uuid.uuid4())
    machine = platform.node() or os.environ.get("COMPUTERNAME") or "unknown"

    conn = open_db(db_path)
    try:
        local_cache: dict[tuple[str, str], dict[str, Any]] = {}

        scanned_file_rows: list[dict[str, Any]] = []
        files_by_key: dict[str, dict[str, Any]] = {}
        shouts_by_rel: dict[str, list[dict[str, Any]]] = defaultdict(list)
        listens_to_predict: list[tuple[dict[str, Any], list[dict[str, Any]], str, str]] = []
        new_cache_entries: list[tuple[Any, ...]] = []

        doc_rows: list[tuple[Any, ...]] = []
        shout_rows: list[tuple[Any, ...]] = []
        listen_rows: list[tuple[Any, ...]] = []
        slot_rows: list[tuple[Any, ...]] = []
        other_io_rows: list[tuple[Any, ...]] = []

        status_counts = {"read": 0, "refused": 0, "error": 0}
        cache_hits = 0

        for rel_path, full_path in all_paths:
            real_file = resolve_real_path(full_path)
            canon_key = canonical_path_key(real_file)
            try:
                with open(full_path, "rb") as fh:
                    st = os.fstat(fh.fileno())
                    raw = fh.read(max_archive_bytes + 1)
                if len(raw) > max_archive_bytes:
                    reported_size = max(int(st.st_size), len(raw))
                    status_counts["refused"] += 1
                    row_dict = {
                        "rel_path": rel_path,
                        "real_path": real_file,
                        "canonical_key": canon_key,
                        "status": "refused",
                        "file_size": int(st.st_size),
                        "mtime_ns": int(st.st_mtime_ns),
                        "content_sha256": None,
                        "version_id": None,
                        "schema_version": None,
                        "refusal_code": "archive_too_large",
                        "refusal_cause": f"Archive size >= {reported_size} exceeds archive_bytes limit ({max_archive_bytes}).",
                        "error_kind": None,
                        "error_message": None,
                        "cache_hit": 0,
                        "inspection_json": None,
                    }
                    scanned_file_rows.append(row_dict)
                    files_by_key[canon_key] = row_dict
                    continue
            except OSError as exc:
                status_counts["error"] += 1
                row_dict = {
                    "rel_path": rel_path,
                    "real_path": real_file,
                    "canonical_key": canon_key,
                    "status": "error",
                    "file_size": None,
                    "mtime_ns": None,
                    "content_sha256": None,
                    "version_id": None,
                    "schema_version": None,
                    "refusal_code": None,
                    "refusal_cause": None,
                    "error_kind": type(exc).__name__,
                    "error_message": str(exc),
                    "cache_hit": 0,
                    "inspection_json": None,
                }
                scanned_file_rows.append(row_dict)
                files_by_key[canon_key] = row_dict
                continue

            sha = content_sha256(raw)
            ver_id = uuid5_bytes(ns, raw)
            cached = None
            if not force_reindex:
                cached = local_cache.get((sha, contract_revision))
                if cached is None:
                    db_cached = conn.execute(
                        "SELECT * FROM inspection_cache WHERE content_sha256 = ? AND contract_revision = ?",
                        (sha, contract_revision),
                    ).fetchone()
                    if db_cached is not None:
                        cached = dict(db_cached)
                        local_cache[(sha, contract_revision)] = cached

            if cached is not None:
                cache_hits += 1
                status = cached["status"]
                insp_json_text = cached["inspection_json"]
                refusal_code = cached["refusal_code"]
                refusal_cause = cached["refusal_cause"]
                hit_flag = 1
            else:
                hit_flag = 0
                try:
                    insp_bytes = reader.inspect(raw, table, limits)
                    status = "read"
                    insp_json_text = insp_bytes.decode("utf-8")
                    refusal_code = None
                    refusal_cause = None
                except reader.Refusal as exc:
                    status = "refused"
                    insp_json_text = None
                    refusal_code = exc.code
                    refusal_cause = exc.cause
                new_cache_entries.append((
                    sha, contract_revision, status, insp_json_text, refusal_code, refusal_cause, scanned_at
                ))
                local_cache[(sha, contract_revision)] = {
                    "content_sha256": sha,
                    "contract_revision": contract_revision,
                    "status": status,
                    "inspection_json": insp_json_text,
                    "refusal_code": refusal_code,
                    "refusal_cause": refusal_cause,
                }

            status_counts[status] += 1
            parsed = json.loads(insp_json_text) if insp_json_text is not None else None
            schema_ver = parsed.get("schema") if parsed is not None else None

            row_dict = {
                "rel_path": rel_path,
                "real_path": real_file,
                "canonical_key": canon_key,
                "status": status,
                "file_size": int(st.st_size),
                "mtime_ns": int(st.st_mtime_ns),
                "content_sha256": sha,
                "version_id": ver_id,
                "schema_version": schema_ver,
                "refusal_code": refusal_code,
                "refusal_cause": refusal_cause,
                "error_kind": None,
                "error_message": None,
                "cache_hit": hit_flag,
                "inspection_json": insp_json_text,
            }
            scanned_file_rows.append(row_dict)
            files_by_key[canon_key] = row_dict

            if parsed is None:
                continue

            for d in parsed.get("documents", []):
                refs = int(d["references"])
                doc_rows.append((
                    scan_id, rel_path, d["doc"], int(d["objects"]), refs, 1 if refs > 1 else 0
                ))

            inst_by_key = {
                (o["doc"], int(o["index"])): o["instance_id"]
                for o in parsed.get("objects", [])
            }

            for decl in parsed.get("declared", []):
                kind = decl["kind"]
                doc_p = decl["doc"]
                idx = int(decl["index"])
                type_id = decl["type_id"]
                inst_id = inst_by_key.get((doc_p, idx), "")

                if kind == "shout":
                    s_rec = {
                        "doc_path": doc_p,
                        "obj_index": idx,
                        "type_id": type_id,
                        "instance_id": inst_id,
                        "user_name": decl.get("user_name"),
                        "fallback_name": decl.get("fallback_name"),
                        "cluster_boundary": decl.get("cluster_boundary"),
                        "stream_backup": decl.get("stream_backup"),
                        "stream_data": decl.get("stream_data"),
                        "stream_path": decl.get("stream_path"),
                    }
                    shouts_by_rel[rel_path].append(s_rec)
                    shout_rows.append((
                        scan_id, rel_path, doc_p, idx, type_id, inst_id,
                        s_rec["user_name"], s_rec["fallback_name"], s_rec["cluster_boundary"],
                        None if s_rec["stream_backup"] is None else int(bool(s_rec["stream_backup"])),
                        None if s_rec["stream_data"] is None else int(bool(s_rec["stream_data"])),
                        s_rec["stream_path"],
                    ))
                elif kind == "listen":
                    raw_active = decl.get("active_slot")
                    active_slot = None if raw_active is None else int(raw_active)
                    l_rec = {
                        "doc_path": doc_p,
                        "obj_index": idx,
                        "type_id": type_id,
                        "instance_id": inst_id,
                        "active_slot": active_slot,
                        "user_name": decl.get("user_name"),
                        "fallback_name": decl.get("fallback_name"),
                        "cluster_boundary": decl.get("cluster_boundary"),
                    }
                    listen_rows.append((
                        scan_id, rel_path, doc_p, idx, type_id, inst_id,
                        active_slot, l_rec["user_name"], l_rec["fallback_name"], l_rec["cluster_boundary"],
                    ))
                    ctx = _consumer_context(real_file, doc_p)
                    slot_entries: list[dict[str, Any]] = []
                    for sl in decl.get("slots", []):
                        sl_idx = int(sl["slot"])
                        is_act = 1 if (active_slot is not None and sl_idx == active_slot) else 0
                        slot_dict = {"relative": sl.get("relative"), "absolute": sl.get("absolute")}
                        mat = resolve.materialize_slot(slot_dict, ctx)
                        proj_check = containment.check_slot_containment(slot_dict, ctx, [real_root])
                        proj_ok = 1 if proj_check["contained"] else 0
                        proj_reason = str(proj_check["reason"])
                        tr_ok, tr_reason = _slot_containment(containment, slot_dict, ctx, trusted_roots)
                        slot_entries.append({
                            "slot_index": sl_idx,
                            "is_active": is_act,
                            "relative_form": sl.get("relative"),
                            "absolute_form": sl.get("absolute"),
                        })
                        slot_rows.append((
                            scan_id, rel_path, doc_p, idx, sl_idx, is_act,
                            json.dumps(sl.get("relative"), sort_keys=True) if sl.get("relative") is not None else None,
                            json.dumps(sl.get("absolute"), sort_keys=True) if sl.get("absolute") is not None else None,
                            mat["relative"],
                            mat["absolute"],
                            proj_ok,
                            proj_reason,
                            None if tr_ok is None else int(tr_ok),
                            tr_reason,
                        ))
                    listens_to_predict.append((l_rec, slot_entries, rel_path, real_file))
                elif kind in ("data_to_file", "data_from_file", "image", "emap_shader"):
                    other_io_rows.append((
                        scan_id, rel_path, doc_p, idx, kind, type_id, json.dumps(decl, sort_keys=True)
                    ))

        predicted_rows: list[tuple[Any, ...]] = []
        for l_rec, slot_entries, rel_path, real_file in listens_to_predict:
            p = predict_listen_link(
                listen=l_rec,
                slots=slot_entries,
                consumer_rel_path=rel_path,
                consumer_real_path=real_file,
                files_by_key=files_by_key,
                shouts_by_rel=shouts_by_rel,
                trusted_roots=trusted_roots,
            )
            predicted_rows.append((
                scan_id,
                p["source_rel_path"],
                p["source_doc"],
                p["source_index"],
                p["listener_name"],
                p["active_slot"],
                p["basis"],
                p["target_raw_path"],
                p["target_rel_path"],
                p["target_canonical_key"],
                int(p["target_in_project"]),
                int(p["target_exists"]),
                None if p["target_trusted_contained"] is None else int(p["target_trusted_contained"]),
                p["target_trusted_reason"],
                p["match_status"],
                p["match_count"],
                json.dumps(p["matched_shouts"], sort_keys=True),
                p["witness"],
            ))

        with conn:
            conn.executemany(
                """
                INSERT OR REPLACE INTO inspection_cache (
                    content_sha256, contract_revision, status, inspection_json,
                    refusal_code, refusal_cause, cached_at
                ) VALUES (?, ?, ?, ?, ?, ?, ?)
                """,
                new_cache_entries,
            )
            conn.execute(
                """
                INSERT INTO scans (
                    scan_id, project_id, project_root, scanned_at, machine,
                    contract_revision, version_namespace, version_namespace_source,
                    total_files_found, total_files_indexed, unlisted_count, unlisted_by_reason_json,
                    trusted_roots_status, trusted_roots_json,
                    walk_errors_count, walk_errors_json, walk_errors_recorded
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    scan_id, pid, real_root, scanned_at, machine,
                    contract_revision, str(ns), ns_source,
                    total_found, len(scanned_file_rows), unlisted_count, json.dumps(unlisted_by_reason, sort_keys=True),
                    trusted_info["status"], json.dumps(trusted_roots),
                    len(walk_errors), json.dumps(walk_errors), 1,
                ),
            )
            conn.executemany(
                """
                INSERT INTO scan_files (
                    scan_id, rel_path, real_path, canonical_key, status, file_size, mtime_ns,
                    content_sha256, version_id, schema_version, refusal_code, refusal_cause,
                    error_kind, error_message, cache_hit, inspection_json
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                [
                    (
                        scan_id, r["rel_path"], r["real_path"], r["canonical_key"], r["status"],
                        r["file_size"], r["mtime_ns"], r["content_sha256"], r["version_id"],
                        r["schema_version"], r["refusal_code"], r["refusal_cause"],
                        r["error_kind"], r["error_message"], r["cache_hit"], r["inspection_json"],
                    )
                    for r in scanned_file_rows
                ],
            )
            conn.executemany(
                "INSERT INTO scan_documents (scan_id, rel_path, doc_path, objects_count, reference_count, shared_inner) VALUES (?, ?, ?, ?, ?, ?)",
                doc_rows,
            )
            conn.executemany(
                """
                INSERT INTO declared_shouts (
                    scan_id, rel_path, doc_path, obj_index, type_id, instance_id,
                    user_name, fallback_name, cluster_boundary, stream_backup, stream_data, stream_path
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                shout_rows,
            )
            conn.executemany(
                """
                INSERT INTO declared_listens (
                    scan_id, rel_path, doc_path, obj_index, type_id, instance_id,
                    active_slot, user_name, fallback_name, cluster_boundary
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                listen_rows,
            )
            conn.executemany(
                """
                INSERT INTO declared_listen_slots (
                    scan_id, rel_path, doc_path, obj_index, slot_index, is_active,
                    relative_form_json, absolute_form_json, materialized_relative, materialized_absolute,
                    project_contained, project_reason, trusted_contained, trusted_reason
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                slot_rows,
            )
            conn.executemany(
                "INSERT INTO declared_other_io (scan_id, rel_path, doc_path, obj_index, kind, type_id, payload_json) VALUES (?, ?, ?, ?, ?, ?, ?)",
                other_io_rows,
            )
            conn.executemany(
                """
                INSERT INTO predicted_links (
                    scan_id, source_rel_path, source_doc, source_index, listener_name, active_slot,
                    basis, target_raw_path, target_rel_path, target_canonical_key,
                    target_in_project, target_exists, target_trusted_contained, target_trusted_reason,
                    match_status, match_count, matched_shouts_json, witness
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                predicted_rows,
            )
    finally:
        conn.close()

    return {
        "success": True,
        "project_id": pid,
        "project_root": real_root,
        "scan_id": scan_id,
        "index_db_path": str(db_path),
        "contract_revision": contract_revision,
        "version_namespace": str(ns),
        "version_namespace_source": ns_source,
        "counts": {
            "files_found": total_found,
            "files_indexed": len(scanned_file_rows),
            "read": status_counts["read"],
            "refused": status_counts["refused"],
            "error": status_counts["error"],
            "walk_errors": len(walk_errors),
            "cache_hits": cache_hits,
            "shouts": len(shout_rows),
            "listens": len(listen_rows),
            "listen_slots": len(slot_rows),
            "other_io": len(other_io_rows),
            "predicted_links": len(predicted_rows),
        },
        "walk_errors": walk_errors,
        "trusted_roots": {
            "status": trusted_info["status"],
            "path": trusted_info["path"],
            "count": len(trusted_roots),
            "error": trusted_info["error"],
        },
        "scope": {
            "project_id": pid,
            "project_root": real_root,
            "scan_id": scan_id,
            "scanned_at": scanned_at,
            "machine": machine,
            "known_scope": f"scanned project folder ({len(scanned_file_rows)} of {total_found} .ghz files)",
            "walk_complete": len(walk_errors) == 0,
            "outside_consumers_known": False,
            "observed_links_available": False,
        },
        "freshness": {
            "scanned_at": scanned_at,
            "machine": machine,
            "changes_since_scan": "freshly scanned" if not walk_errors else "freshly scanned (incomplete directory walk)",
        },
        "unlistedCount": unlisted_count,
        "unlistedByReason": unlisted_by_reason,
    }
