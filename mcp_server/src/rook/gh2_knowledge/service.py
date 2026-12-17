"""MCP service handlers for GH2 knowledge query, offline/live indexing, and learning."""

from __future__ import annotations

import asyncio
import os
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from rook.bridge import preflight_gh2_target, validate_gh2_target_instance
from rook.dispatch_registry import DispatchContext

from .models import (
    SOURCE_PRIORITY,
    VALID_NOTE_TYPES,
    VALID_RECORD_NOTE_TYPES,
    VALID_SOURCE_KINDS,
    VALID_TIERS,
    CorpusRootError,
    InvalidNoteIdError,
    InvalidQueryError,
    KnowledgeRecord,
    NoteContainmentError,
    NoteSizeError,
    slugify_note_id,
    validate_note_id,
)
from .parsers import discover_rhino9_corpus_root, parse_installed_rhino9_corpus
from .store import (
    commit_index_projection,
    load_bundled_notes,
    query_knowledge,
    read_existing_index_meta,
    record_user_note,
    resolve_bundled_gh2_knowledge_root,
    resolve_knowledge_db_path,
)


def _err(error: str, message: str, **extra: Any) -> dict[str, Any]:
    payload: dict[str, Any] = {"error": error, "message": message, **extra}
    return {"success": False, "data": payload}


def _validate_enum_list(
    val: Any,
    *,
    field_name: str,
    allowed: tuple[str, ...],
) -> tuple[list[str] | None, dict[str, Any] | None]:
    if val is None:
        return None, None
    if not isinstance(val, list) or any(not isinstance(item, str) for item in val):
        return None, _err("invalid_arguments", f"'{field_name}' must be an array of strings.")
    invalid = [item for item in val if item not in allowed]
    if invalid:
        return None, _err(
            "invalid_arguments",
            f"'{field_name}' contains invalid value(s): {', '.join(invalid)}. Allowed: {', '.join(allowed)}.",
        )
    return list(dict.fromkeys(val)), None


async def handle_knowledge_query(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    del ctx
    args = arguments if isinstance(arguments, dict) else {}
    query = args.get("query")
    if not isinstance(query, str) or not query.strip():
        return _err("invalid_query", "'query' must be a non-empty search string.")

    tier = args.get("tier", "context")
    if not isinstance(tier, str) or tier not in VALID_TIERS:
        return _err("invalid_arguments", f"'tier' must be one of: {', '.join(VALID_TIERS)}.")

    types, type_err = _validate_enum_list(args.get("types"), field_name="types", allowed=VALID_NOTE_TYPES)
    if type_err is not None:
        return type_err

    source_kinds, kind_err = _validate_enum_list(
        args.get("source_kinds"),
        field_name="source_kinds",
        allowed=VALID_SOURCE_KINDS,
    )
    if kind_err is not None:
        return kind_err

    limit = args.get("limit", 8)
    if isinstance(limit, bool) or not isinstance(limit, int) or limit < 1 or limit > 25:
        return _err("invalid_arguments", "'limit' must be an integer between 1 and 25.")

    try:
        data = await asyncio.to_thread(
            query_knowledge,
            query=query,
            tier=tier,
            types=types,
            source_kinds=source_kinds,
            limit=limit,
        )
    except InvalidQueryError as exc:
        return _err("invalid_query", str(exc))
    except NoteContainmentError as exc:
        return _err("path_containment_error", str(exc))

    return {"success": True, "data": data}


def _catalogue_item_to_record(item: dict[str, Any], *, now_utc: str) -> KnowledgeRecord | None:
    io_id_raw = item.get("ioId")
    if not isinstance(io_id_raw, str) or not io_id_raw.strip():
        return None
    if "name" not in item:
        return None
    name_raw = item.get("name")
    if name_raw is not None and not isinstance(name_raw, str):
        return None
    io_id = io_id_raw.strip()
    type_full_name = str(item.get("typeFullName") or "").strip()
    fallback_type = type_full_name.rsplit(".", 1)[-1].split("`", 1)[0] if type_full_name else ""
    name = (name_raw or "").strip() or fallback_type or io_id
    info = str(item.get("info") or "").strip()
    chapter = str(item.get("chapter") or "").strip()
    section = str(item.get("section") or "").strip()
    plugin_name = str(item.get("pluginName") or "").strip()
    plugin_id = str(item.get("pluginId") or "").strip()
    obsolete = bool(item.get("obsolete"))

    summary = info or f"GH2 component '{name}' ({chapter}/{section})."
    context = f"{summary}\nRibbon: {chapter} > {section}\nPlugin: {plugin_name} ({plugin_id})\nType: {type_full_name}".strip()
    tags = tuple(dict.fromkeys(t for t in ("live_library", chapter.lower(), section.lower(), plugin_name.lower()) if t))
    return KnowledgeRecord(
        item_id=f"lib:{io_id}",
        logical_note_id=None,
        source_kind="live_library",
        note_type="component",
        source_priority=SOURCE_PRIORITY["live_library"],
        title=name,
        summary=summary,
        context_text=context,
        errors=("Marked obsolete in GH2 library.",) if obsolete else (),
        raw={
            "ioId": io_id,
            "name": name,
            "info": info,
            "chapter": chapter,
            "section": section,
            "obsolete": obsolete,
            "pluginId": plugin_id,
            "pluginName": plugin_name,
            "pluginVersion": item.get("pluginVersion"),
            "typeFullName": type_full_name,
        },
        content_sha256=None,
        tags=tags,
        component_search_text=" ".join(p for p in (name, io_id, plugin_name, type_full_name, chapter, section) if p),
        raw_search_text=f"{name} {io_id} {type_full_name}",
        updated_at_utc=now_utc,
    )


async def _fetch_live_library_records(ctx: DispatchContext) -> tuple[list[KnowledgeRecord] | None, str | None, dict[str, Any] | None]:
    if ctx.verified_instance is not None:
        err_res, host_gen, selected_port, selected_instance = validate_gh2_target_instance(
            ctx.verified_instance,
            endpoint="/gh2/library",
            instances=ctx.discovered_instances,
            fallback_port=ctx.port,
        )
    else:
        err_res, host_gen, selected_port, selected_instance = preflight_gh2_target(
            endpoint="/gh2/library",
            port=ctx.port,
        )
    if err_res is not None:
        return None, None, err_res
    if not host_gen:
        return None, None, _err("gh2_host_not_found", "Verified Rhino 9 instance missing hostGenerationId for /gh2/library.")

    cursor: str | None = None
    expected_plugin_hash: str | None = None
    expected_total_matching: int | None = None
    total_seen = 0
    records_by_id: dict[str, KnowledgeRecord] = {}
    now_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    pages = 0

    while True:
        payload: dict[str, Any] = {"host_generation_id": host_gen, "include_obsolete": True}
        if cursor is not None:
            payload["cursor"] = cursor
        res = await ctx.call_rhino(
            "/gh2/library",
            "POST",
            payload,
            port=selected_port,
            timeout=45.0,
            verified_instance=selected_instance,
        )
        if not res.get("success"):
            return None, None, res

        data = res.get("data")
        if not isinstance(data, dict):
            return None, None, _err("gh2_invalid_library_response", "Live /gh2/library returned malformed payload.")
        page_hash = str(data.get("pluginSetHash") or "").strip()
        if not page_hash:
            return None, None, _err("gh2_invalid_library_response", "Live /gh2/library missing pluginSetHash.")
        if expected_plugin_hash is None:
            expected_plugin_hash = page_hash
        elif page_hash != expected_plugin_hash:
            return (
                None,
                None,
                _err(
                    "plugin_set_changed_during_index",
                    "Live GH2 pluginSetHash changed across /gh2/library pagination; retaining prior library snapshot.",
                ),
            )

        raw_items = data.get("items")
        if not isinstance(raw_items, list):
            return None, None, _err("gh2_invalid_library_response", "Live /gh2/library returned missing or non-list 'items'.")

        total_matching = data.get("totalMatching")
        returned_count = data.get("returnedCount")
        unlisted_count = data.get("unlistedCount")
        for count_name, count_val in (
            ("totalMatching", total_matching),
            ("returnedCount", returned_count),
            ("unlistedCount", unlisted_count),
        ):
            if isinstance(count_val, bool) or not isinstance(count_val, int) or count_val < 0:
                return None, None, _err(
                    "gh2_invalid_library_response",
                    f"Live /gh2/library returned invalid '{count_name}'.",
                )

        if returned_count != len(raw_items):
            return None, None, _err(
                "gh2_invalid_library_response",
                f"Live /gh2/library returnedCount ({returned_count}) disagreed with items length ({len(raw_items)}).",
            )

        if expected_total_matching is None:
            expected_total_matching = total_matching
        elif total_matching != expected_total_matching:
            return (
                None,
                None,
                _err(
                    "plugin_set_changed_during_index",
                    "Live GH2 totalMatching changed across /gh2/library pagination; retaining prior library snapshot.",
                ),
            )

        for idx, item in enumerate(raw_items):
            if not isinstance(item, dict):
                return None, None, _err(
                    "gh2_invalid_library_response",
                    f"Live /gh2/library item[{idx}] is not an object.",
                )
            rec = _catalogue_item_to_record(item, now_utc=now_utc)
            if rec is None:
                return None, None, _err(
                    "gh2_invalid_library_response",
                    f"Live /gh2/library item[{idx}] is missing required 'ioId' or 'name'.",
                )
            if rec.item_id in records_by_id:
                return None, None, _err(
                    "gh2_invalid_library_response",
                    f"Live /gh2/library returned duplicate item '{rec.item_id}'.",
                )
            records_by_id[rec.item_id] = rec

        total_seen += len(raw_items)
        if unlisted_count != (expected_total_matching - total_seen):
            return None, None, _err(
                "gh2_invalid_library_response",
                f"Live /gh2/library unlistedCount ({unlisted_count}) inconsistent with totalMatching ({expected_total_matching}) and cumulative returned ({total_seen}).",
            )
        next_cursor = data.get("nextCursor")
        if unlisted_count > 0:
            if not isinstance(next_cursor, str) or not next_cursor.strip():
                return None, None, _err(
                    "gh2_invalid_library_response",
                    "Live /gh2/library reported unlistedCount > 0 without a valid nextCursor.",
                )
            cursor = next_cursor
            pages += 1
            if pages > 500:
                return None, None, _err("gh2_library_pagination_limit", "Exceeded maximum 500 pages fetching /gh2/library.")
        else:
            if next_cursor is not None and str(next_cursor).strip() != "":
                return None, None, _err(
                    "gh2_invalid_library_response",
                    "Live /gh2/library returned nextCursor when unlistedCount == 0.",
                )
            break

    if expected_total_matching is not None and (
        total_seen != expected_total_matching or len(records_by_id) != expected_total_matching
    ):
        return None, None, _err(
            "gh2_invalid_library_response",
            f"Live /gh2/library returned {len(records_by_id)} unique / {total_seen} total items but reported totalMatching={expected_total_matching}.",
        )

    return list(records_by_id.values()), expected_plugin_hash, None


def build_offline_knowledge_index(
    *,
    storage_root: str | os.PathLike[str] | None = None,
    bundled_root: str | os.PathLike[str] | None = None,
    explicit_rhino9_dir: str | None = None,
    include_examples: bool = True,
    include_sdk_xml: bool = True,
    force_rebuild: bool = False,
) -> dict[str, Any]:
    """Build or refresh the GH2 SQLite FTS5 knowledge index without requiring a running Rhino host."""
    db_path = resolve_knowledge_db_path(storage_root)
    data_dir = db_path.parent
    effective_bundled = (
        Path(bundled_root) if bundled_root is not None else resolve_bundled_gh2_knowledge_root()
    )
    if not (
        effective_bundled.is_dir()
        and (effective_bundled / "manifest.json").is_file()
        and (effective_bundled / "notes").is_dir()
    ):
        raise CorpusRootError(
            "invalid_bundled_root",
            f"Bundled GH2 knowledge corpus is missing manifest.json or notes/: {effective_bundled}",
        )
    if not load_bundled_notes(effective_bundled):
        raise CorpusRootError(
            "invalid_bundled_root",
            f"Bundled GH2 knowledge corpus contains no valid curated notes: {effective_bundled}",
        )
    rhino9_dir, _dir_kind, _ = discover_rhino9_corpus_root(explicit_rhino9_dir, data_dir=data_dir)
    existing_meta = read_existing_index_meta(storage_root)
    corpus_parsed = None
    if rhino9_dir is not None:
        corpus_parsed = parse_installed_rhino9_corpus(
            rhino9_dir,
            include_examples=include_examples,
            include_sdk_xml=include_sdk_xml,
            existing_xml_sha256=existing_meta.get("xml_sha256"),
            sdk_xml_already_indexed=(existing_meta.get("sdk_xml_indexed") == "true"),
            force_rebuild=force_rebuild,
        )
    return commit_index_projection(
        storage_root=storage_root,
        bundled_root=effective_bundled,
        rhino9_dir=rhino9_dir,
        corpus_parsed=corpus_parsed,
        include_examples=include_examples,
        include_sdk_xml=include_sdk_xml,
        include_live_library=False,
        live_records=None,
        live_plugin_hash=None,
        force_rebuild=force_rebuild,
    )


async def handle_knowledge_index(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    args = arguments if isinstance(arguments, dict) else {}
    t0 = time.perf_counter()

    for flag_name, default in (
        ("include_live_library", False),
        ("include_sdk_xml", True),
        ("include_examples", True),
        ("force_rebuild", False),
    ):
        val = args.get(flag_name, default)
        if not isinstance(val, bool):
            return _err("invalid_arguments", f"'{flag_name}' must be a boolean.")

    include_live_library = bool(args.get("include_live_library", False))
    include_sdk_xml = bool(args.get("include_sdk_xml", True))
    include_examples = bool(args.get("include_examples", True))
    force_rebuild = bool(args.get("force_rebuild", False))
    explicit_dir = args.get("rhino9_gh2_dir")
    if explicit_dir is not None and not isinstance(explicit_dir, str):
        return _err("invalid_arguments", "'rhino9_gh2_dir' must be a string path.")

    if not include_live_library and (args.get("session") is not None or args.get("port") is not None):
        return _err(
            "live_selectors_require_include_live_library",
            "'session' and 'port' are valid only when include_live_library=true.",
        )

    db_path = resolve_knowledge_db_path()
    data_dir = db_path.parent
    try:
        rhino9_dir, _dir_kind, _ = await asyncio.to_thread(
            discover_rhino9_corpus_root, explicit_dir, data_dir=data_dir
        )
    except CorpusRootError as exc:
        return _err(exc.error_code, exc.message)

    existing_meta = await asyncio.to_thread(read_existing_index_meta)
    corpus_parsed = None
    if rhino9_dir is not None:
        corpus_parsed = await asyncio.to_thread(
            parse_installed_rhino9_corpus,
            rhino9_dir,
            include_examples=include_examples,
            include_sdk_xml=include_sdk_xml,
            existing_xml_sha256=existing_meta.get("xml_sha256"),
            sdk_xml_already_indexed=(existing_meta.get("sdk_xml_indexed") == "true"),
            force_rebuild=force_rebuild,
        )

    live_records: list[KnowledgeRecord] | None = None
    live_hash: str | None = None
    if include_live_library:
        live_records, live_hash, live_err = await _fetch_live_library_records(ctx)
        if live_err is not None:
            return live_err

    try:
        summary = await asyncio.to_thread(
            commit_index_projection,
            storage_root=None,
            bundled_root=None,
            rhino9_dir=rhino9_dir,
            corpus_parsed=corpus_parsed,
            include_examples=include_examples,
            include_sdk_xml=include_sdk_xml,
            include_live_library=include_live_library,
            live_records=live_records,
            live_plugin_hash=live_hash,
            force_rebuild=force_rebuild,
        )
    except NoteContainmentError as exc:
        return _err("path_containment_error", str(exc))

    post_meta = await asyncio.to_thread(read_existing_index_meta)
    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 2)
    live_status = "indexed" if include_live_library else (
        "indexed" if post_meta.get("live_library_indexed") == "true" else "skipped"
    )
    return {
        "success": True,
        "data": {
            "indexPath": summary["indexPath"],
            "elapsedMs": elapsed_ms,
            "rhino9CorpusAvailable": rhino9_dir is not None,
            "rhino9Gh2Dir": str(rhino9_dir) if rhino9_dir else None,
            "countsBySource": summary["countsBySource"],
            "skippedCount": summary["skippedCount"],
            "skippedFiles": summary["skippedFiles"],
            "liveLibraryStatus": live_status,
        },
    }


async def handle_record_learning(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    del ctx
    args = arguments if isinstance(arguments, dict) else {}
    note_type = args.get("note_type")
    title = args.get("title")
    summary = args.get("summary")

    if not isinstance(note_type, str) or note_type not in VALID_RECORD_NOTE_TYPES:
        return _err(
            "invalid_arguments",
            f"'note_type' must be one of: {', '.join(VALID_RECORD_NOTE_TYPES)}.",
        )
    if not isinstance(title, str) or not title.strip():
        return _err("invalid_arguments", "'title' must be a non-empty string.")
    if not isinstance(summary, str) or not summary.strip():
        return _err("invalid_arguments", "'summary' must be a non-empty string.")

    context = args.get("context")
    if context is not None and not isinstance(context, str):
        return _err("invalid_arguments", "'context' must be a string.")

    errors = args.get("errors")
    if errors is not None and (not isinstance(errors, list) or any(not isinstance(e, str) for e in errors)):
        return _err("invalid_arguments", "'errors' must be an array of strings.")

    tags = args.get("tags")
    if tags is not None and (not isinstance(tags, list) or any(not isinstance(t, str) for t in tags)):
        return _err("invalid_arguments", "'tags' must be an array of strings.")

    gh1_pitfall = args.get("gh1_pitfall")
    if gh1_pitfall is not None and not isinstance(gh1_pitfall, str):
        return _err("invalid_arguments", "'gh1_pitfall' must be a string.")

    raw = args.get("raw")
    if raw is not None and not isinstance(raw, dict):
        return _err("invalid_arguments", "'raw' must be a JSON object.")

    raw_note_id = args.get("note_id")
    try:
        if raw_note_id is not None:
            note_id = validate_note_id(raw_note_id)
        else:
            note_id = slugify_note_id(note_type, title)
    except InvalidNoteIdError as exc:
        return _err("invalid_note_id", str(exc))

    try:
        return await asyncio.to_thread(
            record_user_note,
            note_id=note_id,
            note_type=note_type,
            title=title,
            summary=summary,
            context=context,
            errors=errors,
            tags=tags,
            gh1_pitfall=gh1_pitfall,
            raw=raw,
        )
    except NoteSizeError as exc:
        return _err("note_too_large", str(exc))
    except NoteContainmentError as exc:
        return _err("path_containment_error", str(exc))
