"""Offline GH2 project index queries, reverse dependencies, move impact preview, and health diagnostics (`PI-3..PI-7`)."""
from __future__ import annotations

import json
import os
from collections import defaultdict
from pathlib import Path
from typing import Any

from .db import open_db
from .identity import canonical_path_key, normalize_rel_path, resolve_lexical_target
from .scanner import predict_listen_link
from .storage import lookup_project

VALID_QUERIES = (
    "summary",
    "files",
    "published_names",
    "declared_reads",
    "dependencies",
    "reverse_dependencies",
    "impact_preview",
    "health",
)
VALID_STATUS_FILTERS = ("read", "refused", "error")


def _refusal(code: str, message: str, *, next_call: dict[str, Any] | None = None, **extra: Any) -> dict[str, Any]:
    out: dict[str, Any] = {"success": False, "error": code, "message": message}
    if next_call is not None:
        out["next_call"] = next_call
    out.update(extra)
    return out


def _paginate(items: list[Any], limit: int, offset: int) -> tuple[list[Any], int, dict[str, int]]:
    sliced = items[offset:offset + limit]
    dropped = max(0, len(items) - len(sliced))
    reasons: dict[str, int] = {"pagination": dropped} if dropped else {}
    return sliced, dropped, reasons


def _resolve_project_file_filter(file_rows: list[Any], file_arg: str) -> tuple[str | None, list[str]]:
    norm = normalize_rel_path(file_arg)
    exact = [r["rel_path"] for r in file_rows if r["rel_path"] == norm or r["rel_path"].lower() == norm.lower()]
    if len(exact) == 1:
        return exact[0], []
    by_name = [r["rel_path"] for r in file_rows if os.path.basename(r["rel_path"]).lower() == norm.lower()]
    if len(by_name) == 1:
        return by_name[0], []
    return None, exact or by_name


def query_project(
    *,
    query: str,
    project_root: str | None = None,
    project_id: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
    file: str | None = None,
    name: str | None = None,
    new_path: str | None = None,
    status: str | None = None,
    limit: int = 100,
    offset: int = 0,
) -> dict[str, Any]:
    """Query the latest committed scan of a registered GH2 project (`PI-4`, `PI-5`)."""
    if query not in VALID_QUERIES:
        return _refusal(
            "invalid_query",
            f"Unknown query {query!r}. Accepted queries: {', '.join(VALID_QUERIES)}.",
            accepted_queries=list(VALID_QUERIES),
        )
    if status is not None and status not in VALID_STATUS_FILTERS:
        return _refusal(
            "invalid_status_filter",
            f"Unknown status filter {status!r}. Accepted values: {', '.join(VALID_STATUS_FILTERS)}.",
            accepted_statuses=list(VALID_STATUS_FILTERS),
        )
    if isinstance(limit, bool) or not isinstance(limit, int) or limit < 1 or limit > 1000:
        return _refusal("invalid_limit", "limit must be an integer between 1 and 1000.")
    if isinstance(offset, bool) or not isinstance(offset, int) or offset < 0:
        return _refusal("invalid_offset", "offset must be a non-negative integer.")
    if project_root is None and project_id is None:
        return _refusal(
            "missing_project_identifier",
            "Provide either project_root or project_id.",
        )

    try:
        reg = lookup_project(project_root=project_root, project_id=project_id, storage_root=storage_root)
    except ValueError as exc:
        return _refusal("ambiguous_project_id", str(exc))
    if reg is None or not Path(reg["db_path"]).is_file():
        return _refusal(
            "project_not_indexed",
            "Project has not been scanned yet (or its local index DB was removed).",
            next_call={
                "tool": "gh2_project_scan",
                "arguments": {"project_root": project_root} if project_root else {},
            },
        )

    conn = open_db(Path(reg["db_path"]))
    try:
        scan = conn.execute(
            "SELECT * FROM scans WHERE project_id = ? ORDER BY scanned_at DESC, rowid DESC LIMIT 1",
            (reg["project_id"],),
        ).fetchone()
        if scan is None:
            return _refusal(
                "project_not_indexed",
                "Project registry entry exists, but no completed scan was found.",
                next_call={"tool": "gh2_project_scan", "arguments": {"project_root": reg["project_root"]}},
            )

        scan_id = scan["scan_id"]
        scan_unlisted = int(scan["unlisted_count"])
        scan_unlisted_reasons = json.loads(scan["unlisted_by_reason_json"])
        walk_recorded = scan["walk_errors_recorded"] if "walk_errors_recorded" in scan.keys() else None
        raw_walk_cnt = scan["walk_errors_count"] if "walk_errors_count" in scan.keys() else None
        if raw_walk_cnt is None or (int(raw_walk_cnt) == 0 and walk_recorded != 1):
            walk_errors_count = None
            walk_complete = None
        else:
            walk_errors_count = int(raw_walk_cnt)
            walk_complete = walk_errors_count == 0
        scope = {
            "project_id": scan["project_id"],
            "project_root": scan["project_root"],
            "scan_id": scan_id,
            "scanned_at": scan["scanned_at"],
            "machine": scan["machine"],
            "contract_revision": scan["contract_revision"],
            "version_namespace": scan["version_namespace"],
            "version_namespace_source": scan["version_namespace_source"],
            "known_scope": f"scanned project folder ({scan['total_files_indexed']} of {scan['total_files_found']} .ghz files)",
            "walk_complete": walk_complete,
            "walk_errors_count": walk_errors_count,
            "outside_consumers_known": False,
            "observed_links_available": False,
        }
        if walk_errors_count is None:
            freshness_note = "unknown unless re-checked (historical scan did not record directory walk completeness)"
        elif walk_errors_count > 0:
            freshness_note = f"unknown unless re-checked (scan had {walk_errors_count} incomplete directory walk error(s))"
        else:
            freshness_note = "unknown unless re-checked"
        freshness = {
            "scanned_at": scan["scanned_at"],
            "machine": scan["machine"],
            "changes_since_scan": freshness_note,
        }

        def wrap(payload: dict[str, Any], page_dropped: int = 0, page_reasons: dict[str, int] | None = None) -> dict[str, Any]:
            reasons = dict(scan_unlisted_reasons)
            if page_dropped and page_reasons:
                for k, v in page_reasons.items():
                    reasons[k] = reasons.get(k, 0) + v
            return {
                "success": True,
                "query": query,
                **payload,
                "scope": scope,
                "freshness": freshness,
                "unlistedCount": scan_unlisted + page_dropped,
                "unlistedByReason": reasons,
            }

        file_rows = conn.execute(
            "SELECT * FROM scan_files WHERE scan_id = ? ORDER BY rel_path", (scan_id,)
        ).fetchall()

        target_rel: str | None = None
        if file is not None:
            resolved_rel, candidates = _resolve_project_file_filter(file_rows, file)
            if resolved_rel is None:
                return _refusal(
                    "file_not_found_in_scan" if not candidates else "ambiguous_file_filter",
                    f"File {file!r} matched {len(candidates)} files in scan."
                    if candidates
                    else f"File {file!r} was not found in the latest scan of {scan['project_root']!r}.",
                    candidates=candidates,
                    scope=scope,
                    freshness=freshness,
                )
            target_rel = resolved_rel

        if query == "summary":
            counts = {
                "files_found": scan["total_files_found"],
                "files_indexed": scan["total_files_indexed"],
                "read": sum(1 for r in file_rows if r["status"] == "read"),
                "refused": sum(1 for r in file_rows if r["status"] == "refused"),
                "error": sum(1 for r in file_rows if r["status"] == "error"),
                "shouts": conn.execute("SELECT COUNT(*) FROM declared_shouts WHERE scan_id = ?", (scan_id,)).fetchone()[0],
                "listens": conn.execute("SELECT COUNT(*) FROM declared_listens WHERE scan_id = ?", (scan_id,)).fetchone()[0],
                "predicted_links": conn.execute("SELECT COUNT(*) FROM predicted_links WHERE scan_id = ?", (scan_id,)).fetchone()[0],
                "predicted_missing": conn.execute(
                    "SELECT COUNT(*) FROM predicted_links WHERE scan_id = ? AND match_status = 'missing_target'", (scan_id,)
                ).fetchone()[0],
                "shared_inner_documents": conn.execute(
                    "SELECT COUNT(*) FROM scan_documents WHERE scan_id = ? AND shared_inner = 1", (scan_id,)
                ).fetchone()[0],
            }
            return wrap({"counts": counts, "trusted_roots_status": scan["trusted_roots_status"]})

        if query == "files":
            items = []
            for r in file_rows:
                if status is not None and r["status"] != status:
                    continue
                if target_rel is not None and r["rel_path"] != target_rel:
                    continue
                items.append({
                    "rel_path": r["rel_path"],
                    "real_path": r["real_path"],
                    "status": r["status"],
                    "file_size": r["file_size"],
                    "content_sha256": r["content_sha256"],
                    "version_id": r["version_id"],
                    "schema": r["schema_version"],
                    "refusal": (
                        {"code": r["refusal_code"], "cause": r["refusal_cause"]}
                        if r["refusal_code"] is not None else None
                    ),
                    "error": (
                        {"kind": r["error_kind"], "message": r["error_message"]}
                        if r["error_kind"] is not None else None
                    ),
                    "cache_hit": bool(r["cache_hit"]),
                })
            page, dropped, reasons = _paginate(items, limit, offset)
            return wrap({"total": len(items), "files": page}, dropped, reasons)

        if query == "published_names":
            sql = "SELECT * FROM declared_shouts WHERE scan_id = ?"
            params: list[Any] = [scan_id]
            if target_rel is not None:
                sql += " AND rel_path = ?"
                params.append(target_rel)
            if name is not None:
                sql += " AND lower(COALESCE(user_name, '')) = ?"
                params.append(name.lower())
            sql += " ORDER BY rel_path, doc_path, obj_index"
            rows = [dict(r) for r in conn.execute(sql, params).fetchall()]
            items = [
                {
                    "rel_path": r["rel_path"],
                    "doc": r["doc_path"],
                    "index": r["obj_index"],
                    "instance_id": r["instance_id"],
                    "user_name": r["user_name"],
                    "fallback_name": r["fallback_name"],
                    "cluster_boundary": r["cluster_boundary"],
                    "stream_path": r["stream_path"],
                    "stream_data": None if r["stream_data"] is None else bool(r["stream_data"]),
                    "stream_backup": None if r["stream_backup"] is None else bool(r["stream_backup"]),
                }
                for r in rows
            ]
            page, dropped, reasons = _paginate(items, limit, offset)
            return wrap({"total": len(items), "published_names": page}, dropped, reasons)

        if query == "declared_reads":
            sql = "SELECT * FROM declared_listens WHERE scan_id = ?"
            params = [scan_id]
            if target_rel is not None:
                sql += " AND rel_path = ?"
                params.append(target_rel)
            sql += " ORDER BY rel_path, doc_path, obj_index"
            listens = conn.execute(sql, params).fetchall()

            slots_by_listen: dict[tuple[str, str, int], list[dict[str, Any]]] = defaultdict(list)
            for sl in conn.execute(
                "SELECT * FROM declared_listen_slots WHERE scan_id = ? ORDER BY slot_index", (scan_id,)
            ).fetchall():
                slots_by_listen[(sl["rel_path"], sl["doc_path"], int(sl["obj_index"]))].append({
                    "slot": int(sl["slot_index"]),
                    "active": bool(sl["is_active"]),
                    "relative": json.loads(sl["relative_form_json"]) if sl["relative_form_json"] else None,
                    "absolute": json.loads(sl["absolute_form_json"]) if sl["absolute_form_json"] else None,
                    "materialized_relative": sl["materialized_relative"],
                    "materialized_absolute": sl["materialized_absolute"],
                    "project_contained": None if sl["project_contained"] is None else bool(sl["project_contained"]),
                    "project_reason": sl["project_reason"],
                    "trusted_contained": None if sl["trusted_contained"] is None else bool(sl["trusted_contained"]),
                    "trusted_reason": sl["trusted_reason"],
                })

            pred_by_listen: dict[tuple[str, str, int], dict[str, Any]] = {}
            for pr in conn.execute("SELECT * FROM predicted_links WHERE scan_id = ?", (scan_id,)).fetchall():
                pred_by_listen[(pr["source_rel_path"], pr["source_doc"], int(pr["source_index"]))] = {
                    "basis": pr["basis"],
                    "target_raw_path": pr["target_raw_path"],
                    "target_rel_path": pr["target_rel_path"],
                    "target_in_project": bool(pr["target_in_project"]),
                    "target_exists": bool(pr["target_exists"]),
                    "match_status": pr["match_status"],
                    "match_count": int(pr["match_count"]),
                    "matched_shouts": json.loads(pr["matched_shouts_json"]),
                    "witness": pr["witness"],
                }

            items = []
            for lr in listens:
                key = (lr["rel_path"], lr["doc_path"], int(lr["obj_index"]))
                items.append({
                    "rel_path": lr["rel_path"],
                    "doc": lr["doc_path"],
                    "index": int(lr["obj_index"]),
                    "instance_id": lr["instance_id"],
                    "user_name": lr["user_name"],
                    "fallback_name": lr["fallback_name"],
                    "cluster_boundary": lr["cluster_boundary"],
                    "active_slot": None if lr["active_slot"] is None else int(lr["active_slot"]),
                    "declared_slots": slots_by_listen.get(key, []),
                    "predicted": pred_by_listen.get(key),
                })
            page, dropped, reasons = _paginate(items, limit, offset)
            return wrap({"total": len(items), "declared_reads": page}, dropped, reasons)

        if query == "dependencies":
            sql = "SELECT * FROM predicted_links WHERE scan_id = ?"
            params = [scan_id]
            if target_rel is not None:
                sql += " AND source_rel_path = ?"
                params.append(target_rel)
            sql += " ORDER BY source_rel_path, source_doc, source_index"
            items = [
                {
                    "source_rel_path": r["source_rel_path"],
                    "source_doc": r["source_doc"],
                    "source_index": int(r["source_index"]),
                    "listener_name": r["listener_name"],
                    "active_slot": None if r["active_slot"] is None else int(r["active_slot"]),
                    "basis": r["basis"],
                    "target_raw_path": r["target_raw_path"],
                    "target_rel_path": r["target_rel_path"],
                    "target_in_project": bool(r["target_in_project"]),
                    "target_exists": bool(r["target_exists"]),
                    "target_trusted_contained": None if r["target_trusted_contained"] is None else bool(r["target_trusted_contained"]),
                    "target_trusted_reason": r["target_trusted_reason"],
                    "match_status": r["match_status"],
                    "match_count": int(r["match_count"]),
                    "matched_shouts": json.loads(r["matched_shouts_json"]),
                    "witness": r["witness"],
                }
                for r in conn.execute(sql, params).fetchall()
            ]
            page, dropped, reasons = _paginate(items, limit, offset)
            return wrap({"total": len(items), "dependencies": page}, dropped, reasons)

        if query == "reverse_dependencies":
            if target_rel is None and name is None:
                return _refusal(
                    "missing_filter",
                    "reverse_dependencies requires `file` and/or `name`.",
                )
            sql = "SELECT * FROM predicted_links WHERE scan_id = ?"
            params = [scan_id]
            if target_rel is not None:
                sql += " AND target_rel_path = ?"
                params.append(target_rel)
            sql += " ORDER BY source_rel_path, source_doc, source_index"
            candidates = conn.execute(sql, params).fetchall()
            items = []
            for r in candidates:
                shouts = json.loads(r["matched_shouts_json"])
                if name is not None:
                    n_low = name.lower()
                    name_hit = any(
                        (s.get("user_name") or "").lower() == n_low
                        or str(s.get("instance_id", "")).lower() == n_low
                        for s in shouts
                    )
                    if not name_hit:
                        continue
                items.append({
                    "source_rel_path": r["source_rel_path"],
                    "source_doc": r["source_doc"],
                    "source_index": int(r["source_index"]),
                    "listener_name": r["listener_name"],
                    "basis": r["basis"],
                    "target_rel_path": r["target_rel_path"],
                    "target_raw_path": r["target_raw_path"],
                    "match_status": r["match_status"],
                    "matched_shouts": shouts,
                })
            page, dropped, reasons = _paginate(items, limit, offset)
            return wrap({"total": len(items), "reverse_dependencies": page}, dropped, reasons)

        if query == "impact_preview":
            if target_rel is None:
                return _refusal("missing_filter", "impact_preview requires `file` inside the scanned project.")
            trusted_roots = json.loads(scan["trusted_roots_json"])

            orig_by_rel = {r["rel_path"]: dict(r) for r in file_rows}
            moving_file = orig_by_rel[target_rel]
            old_real = moving_file["real_path"]
            old_key = moving_file["canonical_key"]

            sim_files_by_key: dict[str, dict[str, Any]] = {}
            for r in file_rows:
                if r["rel_path"] != target_rel:
                    sim_files_by_key[r["canonical_key"]] = dict(r)

            shouts_by_rel: dict[str, list[dict[str, Any]]] = defaultdict(list)
            for s in conn.execute("SELECT * FROM declared_shouts WHERE scan_id = ?", (scan_id,)).fetchall():
                shouts_by_rel[s["rel_path"]].append(dict(s))

            deleted_keys = {old_key}
            moved_rel: str | None = None
            moved_real: str | None = None
            if new_path is not None and new_path.strip():
                moved_real = resolve_lexical_target(scan["project_root"], new_path)
                moved_key = canonical_path_key(moved_real)
                root_pref = scan["project_root"].rstrip("\\/") + "\\"
                if moved_real.lower().startswith(root_pref.lower()):
                    moved_rel = normalize_rel_path(moved_real[len(root_pref):])
                else:
                    moved_rel = new_path
                sim_record = dict(moving_file)
                sim_record["rel_path"] = moved_rel
                sim_record["real_path"] = moved_real
                sim_record["canonical_key"] = moved_key
                sim_files_by_key[moved_key] = sim_record
                shouts_by_rel[moved_rel] = list(shouts_by_rel.get(target_rel, []))

            all_listens = conn.execute("SELECT * FROM declared_listens WHERE scan_id = ?", (scan_id,)).fetchall()
            slots_by_listen: dict[tuple[str, str, int], list[dict[str, Any]]] = defaultdict(list)
            for sl in conn.execute(
                "SELECT * FROM declared_listen_slots WHERE scan_id = ? ORDER BY slot_index", (scan_id,)
            ).fetchall():
                slots_by_listen[(sl["rel_path"], sl["doc_path"], int(sl["obj_index"]))].append({
                    "slot_index": int(sl["slot_index"]),
                    "is_active": int(sl["is_active"]),
                    "relative_form": json.loads(sl["relative_form_json"]) if sl["relative_form_json"] else None,
                    "absolute_form": json.loads(sl["absolute_form_json"]) if sl["absolute_form_json"] else None,
                })
            old_preds = {
                (p["source_rel_path"], p["source_doc"], int(p["source_index"])): dict(p)
                for p in conn.execute("SELECT * FROM predicted_links WHERE scan_id = ?", (scan_id,)).fetchall()
            }

            broken = []
            retargeted = []
            newly_resolved = []
            unchanged_count = 0

            for lrow in all_listens:
                l_dict = dict(lrow)
                l_key = (l_dict["rel_path"], l_dict["doc_path"], int(l_dict["obj_index"]))
                before = old_preds[l_key]
                is_moving_consumer = l_dict["rel_path"] == target_rel

                if is_moving_consumer and moved_real is None:
                    # Deleted consumer file stops participating.
                    if before["target_exists"]:
                        broken.append({
                            "source_rel_path": target_rel,
                            "source_doc": l_dict["doc_path"],
                            "source_index": int(l_dict["obj_index"]),
                            "reason": "consumer_removed",
                            "before_target": before["target_raw_path"],
                        })
                    else:
                        unchanged_count += 1
                    continue

                cons_rel = moved_rel if (is_moving_consumer and moved_rel is not None) else l_dict["rel_path"]
                cons_real = moved_real if (is_moving_consumer and moved_real is not None) else orig_by_rel[l_dict["rel_path"]]["real_path"]
                after = predict_listen_link(
                    listen=l_dict,
                    slots=slots_by_listen.get(l_key, []),
                    consumer_rel_path=cons_rel,
                    consumer_real_path=cons_real,
                    files_by_key=sim_files_by_key,
                    shouts_by_rel=shouts_by_rel,
                    trusted_roots=trusted_roots,
                    deleted_keys=deleted_keys,
                )

                before_key = before["target_canonical_key"]
                after_key = after["target_canonical_key"]
                if before_key and not after_key:
                    broken.append({
                        "source_rel_path": cons_rel,
                        "source_doc": l_dict["doc_path"],
                        "source_index": int(l_dict["obj_index"]),
                        "listener_name": l_dict["user_name"],
                        "before_target": before["target_raw_path"],
                        "after_status": after["match_status"],
                    })
                elif not before_key and after_key:
                    newly_resolved.append({
                        "source_rel_path": cons_rel,
                        "source_doc": l_dict["doc_path"],
                        "source_index": int(l_dict["obj_index"]),
                        "listener_name": l_dict["user_name"],
                        "after_target": after["target_raw_path"],
                        "after_basis": after["basis"],
                        "match_status": after["match_status"],
                    })
                elif before_key != after_key or (before["basis"] != after["basis"]) or (before["target_rel_path"] != after["target_rel_path"]):
                    retargeted.append({
                        "source_rel_path": cons_rel,
                        "source_doc": l_dict["doc_path"],
                        "source_index": int(l_dict["obj_index"]),
                        "listener_name": l_dict["user_name"],
                        "before_target": before["target_raw_path"],
                        "after_target": after["target_raw_path"],
                        "before_basis": before["basis"],
                        "after_basis": after["basis"],
                    })
                else:
                    unchanged_count += 1

            return wrap({
                "file": target_rel,
                "old_real_path": old_real,
                "new_path": moved_rel,
                "operation": "move" if moved_rel is not None else "remove",
                "broken": broken,
                "retargeted": retargeted,
                "newly_resolved": newly_resolved,
                "unchanged_count": unchanged_count,
            })

        # query == "health"
        missing_targets = [
            {
                "source_rel_path": r["source_rel_path"],
                "source_doc": r["source_doc"],
                "source_index": int(r["source_index"]),
                "listener_name": r["listener_name"],
                "active_slot": None if r["active_slot"] is None else int(r["active_slot"]),
                "match_status": r["match_status"],
            }
            for r in conn.execute(
                "SELECT * FROM predicted_links WHERE scan_id = ? AND match_status IN ('missing_target', 'no_provider') ORDER BY source_rel_path, source_doc, source_index",
                (scan_id,),
            ).fetchall()
        ]
        name_mismatches = [
            {
                "source_rel_path": r["source_rel_path"],
                "source_doc": r["source_doc"],
                "source_index": int(r["source_index"]),
                "listener_name": r["listener_name"],
                "target_rel_path": r["target_rel_path"],
                "match_status": r["match_status"],
            }
            for r in conn.execute(
                "SELECT * FROM predicted_links WHERE scan_id = ? AND match_status IN ('no_matching_shout', 'empty_listener_name') ORDER BY source_rel_path, source_doc, source_index",
                (scan_id,),
            ).fetchall()
        ]
        outside_project_slots = [
            {
                "rel_path": r["rel_path"],
                "doc": r["doc_path"],
                "index": int(r["obj_index"]),
                "slot": int(r["slot_index"]),
                "active": bool(r["is_active"]),
                "materialized_relative": r["materialized_relative"],
                "materialized_absolute": r["materialized_absolute"],
                "reason": r["project_reason"],
            }
            for r in conn.execute(
                "SELECT * FROM declared_listen_slots WHERE scan_id = ? AND project_contained = 0 ORDER BY rel_path, doc_path, obj_index, slot_index",
                (scan_id,),
            ).fetchall()
        ]
        outside_trusted_root_slots = [
            {
                "rel_path": r["rel_path"],
                "doc": r["doc_path"],
                "index": int(r["obj_index"]),
                "slot": int(r["slot_index"]),
                "active": bool(r["is_active"]),
                "materialized_relative": r["materialized_relative"],
                "materialized_absolute": r["materialized_absolute"],
                "reason": r["trusted_reason"],
            }
            for r in conn.execute(
                "SELECT * FROM declared_listen_slots WHERE scan_id = ? AND trusted_contained = 0 ORDER BY rel_path, doc_path, obj_index, slot_index",
                (scan_id,),
            ).fetchall()
        ]
        by_sha: dict[str, list[str]] = defaultdict(list)
        for r in file_rows:
            if r["content_sha256"]:
                by_sha[r["content_sha256"]].append(r["rel_path"])
        duplicate_content_hashes = [
            {"content_sha256": sha, "files": sorted(paths)}
            for sha, paths in sorted(by_sha.items())
            if len(paths) > 1
        ]

        shared_inner_docs = []
        file_map = {r["rel_path"]: r for r in file_rows}
        for d in conn.execute(
            "SELECT * FROM scan_documents WHERE scan_id = ? AND shared_inner = 1 ORDER BY rel_path, doc_path",
            (scan_id,),
        ).fetchall():
            insp = json.loads(file_map[d["rel_path"]]["inspection_json"])
            binders = [
                {"doc": o["doc"], "index": o["index"], "stored": o["inner"]["stored"]}
                for o in insp.get("objects", [])
                if o.get("inner") and o["inner"].get("doc") == d["doc_path"]
            ]
            shared_inner_docs.append({
                "rel_path": d["rel_path"],
                "doc": d["doc_path"],
                "references": int(d["reference_count"]),
                "objects": int(d["objects_count"]),
                "bound_objects": binders,
            })

        refused_files = [
            {
                "rel_path": r["rel_path"],
                "code": r["refusal_code"],
                "cause": r["refusal_cause"],
            }
            for r in file_rows
            if r["status"] == "refused"
        ]
        error_files = [
            {
                "rel_path": r["rel_path"],
                "kind": r["error_kind"],
                "message": r["error_message"],
            }
            for r in file_rows
            if r["status"] == "error"
        ]

        return wrap({
            "trusted_roots_status": scan["trusted_roots_status"],
            "missing_targets": missing_targets,
            "name_mismatches": name_mismatches,
            "outside_project_slots": outside_project_slots,
            "outside_trusted_root_slots": outside_trusted_root_slots,
            "duplicate_content_hashes": duplicate_content_hashes,
            "shared_inner_documents": shared_inner_docs,
            "refused_files": refused_files,
            "error_files": error_files,
        })
    finally:
        conn.close()
