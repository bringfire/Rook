"""Phase 4.0 unit, concurrency, security, and corpus integration tests for GH2 knowledge."""

from __future__ import annotations

import asyncio
import concurrent.futures
import hashlib
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import threading
import uuid
import zipfile
from pathlib import Path
from unittest.mock import patch

import pytest

from rook import dispatch_registry, server, targeting
from rook.agent.external_mcp import collect_wire_dispatch_evidence
from rook.gh2_index import contracts as gh2_contracts
from rook.gh2_knowledge import models, parsers, store
from rook.mcp_tool_profiles import PUBLIC_LEAN_TOOL_NAMES, PUBLIC_READONLY_TOOL_NAMES

_REPO_ROOT = Path(__file__).resolve().parents[2]


def _inst(port: int, pid: int, doc: str = "Studio.3dm", *, major: int = 9, gen_suffix: str = "") -> dict:
    return {
        "port": port,
        "processId": pid,
        "sessionId": f"rhino-{pid}",
        "pluginType": "native",
        "host": "127.0.0.1",
        "rhinoMajorVersion": major,
        "document": {"name": doc, "path": f"C:\\Projects\\{doc}", "serialNumber": 7},
        "capabilities": {
            "hostGenerationId": f"gen-{pid}{gen_suffix}",
            "domains": [{"domainId": "gh2.bridge", "ready": True}] if major >= 9 else [],
            "gh2": {"bridge": True, "majorVersion": major} if major >= 9 else None,
        },
    }


def _parse_tool_text(res) -> tuple[bool, dict]:
    raw = res[0].text
    is_err = raw.startswith("Error: ")
    payload = json.loads(raw.removeprefix("Error: ") if is_err else raw)
    return not is_err, payload


def test_strangler_fig_registration_profiles_and_fresh_subprocess(monkeypatch):
    slice4 = {"gh2_knowledge_query", "gh2_knowledge_index", "gh2_record_learning"}
    evidence = collect_wire_dispatch_evidence("rook.server")
    assert slice4 <= set(evidence.names)
    assert slice4 <= set(dispatch_registry.TOOL_HANDLERS)

    monkeypatch.delenv("ROOK_ENABLE_INTERACTIVE_COMMAND_LEARNING", raising=False)
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    full_names = {t.name for t in asyncio.run(server.list_tools())}
    assert slice4 <= full_names
    assert "gh2_knowledge_query" in PUBLIC_READONLY_TOOL_NAMES
    assert {"gh2_knowledge_index", "gh2_record_learning"}.isdisjoint(PUBLIC_READONLY_TOOL_NAMES)
    assert slice4.isdisjoint(PUBLIC_LEAN_TOOL_NAMES)

    code = (
        "import asyncio, json; "
        "from rook import dispatch_registry, server; "
        "tools = {t.name for t in asyncio.run(server.list_tools())}; "
        "print(json.dumps({'handlers': sorted(dispatch_registry.TOOL_HANDLERS), "
        "'slice4_in_list': sorted({'gh2_knowledge_query','gh2_knowledge_index','gh2_record_learning'} & tools)}))"
    )
    env = dict(os.environ)
    env["PYTHONPATH"] = str(_REPO_ROOT / "mcp_server" / "src")
    proc = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, check=True, env=env)
    parsed = json.loads(proc.stdout.strip().splitlines()[-1])
    assert slice4 <= set(parsed["handlers"])
    assert set(parsed["slice4_in_list"]) == slice4


def test_readonly_wall_blocks_index_and_record_direct_and_meta(monkeypatch, tmp_path):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    for tool_name, args in (
        ("gh2_knowledge_index", {}),
        ("gh2_record_learning", {"note_type": "recipe", "title": "T", "summary": "S"}),
    ):
        ok_direct, direct = _parse_tool_text(asyncio.run(server.call_tool(tool_name, args)))
        assert not ok_direct
        assert direct["code"] == "tool_profile_blocked"
        assert direct["tool"] == tool_name

        ok_meta, meta = _parse_tool_text(
            asyncio.run(server.call_tool("rook_tools_call", {"name": tool_name, "arguments": args}))
        )
        assert not ok_meta
        assert meta["code"] == "tool_profile_blocked"
        assert meta["tool"] == tool_name


def test_validation_parity_across_direct_and_meta_and_offline_isolation(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    # Blank & punctuation-only queries -> invalid_query across both entry points
    for bad_q in ("", "   ", "...", "---", "_", "<>"):
        ok_d, d = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": bad_q})))
        ok_m, m = _parse_tool_text(
            asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_knowledge_query", "arguments": {"query": bad_q}}))
        )
        assert not ok_d and not ok_m
        assert d["error"] == "invalid_query"
        assert m["error"] == "invalid_query"

    # Array item enum rejection via rook_tools_call (capability_index array item enum check) AND direct
    ok_d_type, d_type = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "slider", "types": ["typo"]})))
    ok_m_type, m_type = _parse_tool_text(
        asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_knowledge_query", "arguments": {"query": "slider", "types": ["typo"]}}))
    )
    assert not ok_d_type and not ok_m_type
    assert d_type["error"] == "invalid_arguments"
    assert m_type["error"] == "invalid_arguments"

    # Limit out-of-range rejected cleanly on both (zero silent clamping)
    for bad_lim in (0, 26):
        ok_d_lim, _ = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "slider", "limit": bad_lim})))
        ok_m_lim, _ = _parse_tool_text(
            asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_knowledge_query", "arguments": {"query": "slider", "limit": bad_lim}}))
        )
        assert not ok_d_lim and not ok_m_lim

    # Non-boolean include_live_library & offline session/port rejected cleanly
    ok_nb, nb = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {"include_live_library": "yes"})))
    assert not ok_nb and nb["error"] == "invalid_arguments"

    ok_sel_d, sel_d = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_index", {"include_live_library": False, "session": "rhino-1"}))
    )
    ok_sel_m, sel_m = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "rook_tools_call",
                {"name": "gh2_knowledge_index", "arguments": {"include_live_library": False, "session": "rhino-1"}},
            )
        )
    )
    assert not ok_sel_d and not ok_sel_m
    assert sel_d["error"] == "live_selectors_require_include_live_library"
    assert sel_m["error"] == "live_selectors_require_include_live_library"

    # Offline index MUST NOT invoke discovery or call_rhino
    fake_corpus = tmp_path / "empty_r9"
    fake_corpus.mkdir()
    with (
        patch("rook.targeting.discover_instances", side_effect=AssertionError("offline index touched discovery")),
        patch("rook.server.call_rhino", side_effect=AssertionError("offline index called bridge")),
    ):
        ok_off, off = _parse_tool_text(
            asyncio.run(server.call_tool("gh2_knowledge_index", {"rhino9_gh2_dir": str(fake_corpus)}))
        )
        assert ok_off
        assert off["countsBySource"]["curated_note"] >= 2
        assert off["liveLibraryStatus"] == "skipped"


@pytest.mark.asyncio
async def test_live_library_enrichment_targeting_pagination_and_retention(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(tmp_path / "r9_empty"))
    (tmp_path / "r9_empty").mkdir()

    r9_a = _inst(50101, 1111, "A.3dm", major=9)
    r9_b = _inst(50102, 2222, "B.3dm", major=9)
    r8_only = _inst(50103, 3333, "Old.3dm", major=8)

    # 1. Two Rhino 9 instances without selector -> multiple_rhino_instances (no silent fallback)
    with patch("rook.targeting.discover_instances", return_value=[r9_a, r9_b]):
        ok_amb, amb = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_amb and amb["error"] == "multiple_rhino_instances"

    # 2. Sole Rhino 8 -> gh2_requires_rhino_9
    with patch("rook.targeting.discover_instances", return_value=[r8_only]):
        ok_r8, r8 = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_r8 and r8["error"] == "gh2_requires_rhino_9"

    # 3. Valid paginated live index sends host_generation_id on EVERY POST including page 1
    seen_calls: list[dict] = []

    async def _paged_library(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        seen_calls.append({"endpoint": endpoint, "method": method, "payload": payload, "port": port, "inst": verified_instance})
        assert endpoint == "/gh2/library"
        assert method == "POST"
        assert port == 50102
        assert payload["host_generation_id"] == "gen-2222"
        if "cursor" not in payload:
            return {
                "success": True,
                "data": {
                    "pluginSetHash": "phash-v1",
                    "totalMatching": 2,
                    "returnedCount": 1,
                    "unlistedCount": 1,
                    "nextCursor": "cur-2",
                    "items": [
                        {
                            "ioId": "io-box",
                            "name": "BoxByPoints",
                            "info": "Creates box from corners",
                            "chapter": "Prim",
                            "section": "Box",
                            "obsolete": False,
                            "pluginId": "pid-1",
                            "pluginName": "Standard",
                            "pluginVersion": "2.0",
                            "typeFullName": "Grasshopper2.Components.Box",
                        }
                    ],
                },
            }
        return {
            "success": True,
            "data": {
                "pluginSetHash": "phash-v1",
                "totalMatching": 2,
                "returnedCount": 1,
                "unlistedCount": 0,
                "nextCursor": None,
                "items": [
                    {
                        "ioId": "io-loft",
                        "name": "LoftCurvePair",
                        "info": "Lofts curves",
                        "chapter": "Surf",
                        "section": "Freeform",
                        "obsolete": False,
                        "pluginId": "pid-1",
                        "pluginName": "Standard",
                        "pluginVersion": "2.0",
                        "typeFullName": "Grasshopper2.Components.Loft",
                    }
                ],
            },
        }

    with (
        patch("rook.targeting.discover_instances", return_value=[r9_a, r9_b]),
        patch("rook.server.discover_instances", return_value=[r9_a, r9_b]),
        patch("rook.server.call_rhino", side_effect=_paged_library),
    ):
        ok_live, live = _parse_tool_text(
            await server.call_tool("gh2_knowledge_index", {"include_live_library": True, "session": "rhino-2222"})
        )
        assert ok_live
        assert len(seen_calls) == 2
        assert live["liveLibraryStatus"] == "indexed"
        assert live["countsBySource"]["live_library"] == 2

    # 4. Page-2 failure retains prior 2 live_library items intact!
    async def _fail_page_two(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if "cursor" not in payload:
            return {
                "success": True,
                "data": {
                    "pluginSetHash": "phash-v1",
                    "totalMatching": 2,
                    "returnedCount": 1,
                    "unlistedCount": 1,
                    "nextCursor": "cur-2",
                    "items": [{"ioId": "io-only-page1", "name": "TempComp", "info": "p1"}],
                },
            }
        return {"success": False, "data": {"error": "stale_cursor", "message": "plugin changed"}}

    with (
        patch("rook.targeting.discover_instances", return_value=[r9_b]),
        patch("rook.server.call_rhino", side_effect=_fail_page_two),
    ):
        ok_fail2, fail2 = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_fail2 and fail2["error"] == "stale_cursor"

    # 4b. Malformed *successful* page advertising unlistedCount=32 with no cursor & empty items retains prior snapshot!
    async def _malformed_successful_page(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        return {
            "success": True,
            "data": {
                "pluginSetHash": "phash-v2",
                "totalMatching": 32,
                "returnedCount": 0,
                "unlistedCount": 32,
                "nextCursor": None,
                "items": [],
            },
        }

    with (
        patch("rook.targeting.discover_instances", return_value=[r9_b]),
        patch("rook.server.call_rhino", side_effect=_malformed_successful_page),
    ):
        ok_mal, mal = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_mal and mal["error"] == "gh2_invalid_library_response"

    # 4c. Duplicate ioId across pages fails cleanly with gh2_invalid_library_response & retains prior 2-item snapshot!
    async def _dup_id_pages(endpoint, method="POST", payload=None, port=None, timeout=None, verified_instance=None):
        if "cursor" not in payload:
            return {
                "success": True,
                "data": {
                    "pluginSetHash": "phash-v3",
                    "totalMatching": 2,
                    "returnedCount": 1,
                    "unlistedCount": 1,
                    "nextCursor": "c-dup",
                    "items": [{"ioId": "io-box", "name": "BoxByPoints", "info": "p1"}],
                },
            }
        return {
            "success": True,
            "data": {
                "pluginSetHash": "phash-v3",
                "totalMatching": 2,
                "returnedCount": 1,
                "unlistedCount": 0,
                "nextCursor": None,
                "items": [{"ioId": "io-box", "name": "BoxByPoints", "info": "dup"}],
            },
        }

    with (
        patch("rook.targeting.discover_instances", return_value=[r9_b]),
        patch("rook.server.call_rhino", side_effect=_dup_id_pages),
    ):
        ok_dup, dup_err = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_dup and dup_err["error"] == "gh2_invalid_library_response"

    ok_q, q_res = _parse_tool_text(await server.call_tool("gh2_knowledge_query", {"query": "LoftCurvePair"}))
    assert ok_q and q_res["totalHits"] == 1

    # 5. Generation drift between targeting and pre-page-1 validation rejects cleanly
    with (
        patch("rook.targeting.discover_instances", return_value=[r9_b]),
        patch("rook.gh2_knowledge.service.validate_gh2_target_instance", return_value=({"success": False, "data": {"error": "stale_host_generation", "message": "gen drifted"}}, None, None, None)),
    ):
        ok_drift, drift = _parse_tool_text(await server.call_tool("gh2_knowledge_index", {"include_live_library": True}))
        assert not ok_drift and drift["error"] == "stale_host_generation"


def test_sqlite_delete_mode_concurrency_uri_escaping_and_sidecars(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    # Legal Windows # and % characters in data directory MUST NOT lose ?mode=ro!
    special_data = tmp_path / "data#hash%20pct"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(special_data))
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(tmp_path / "r9_absent"))

    # State 1: Absent DB -> unbuilt, zero files/dirs created by read!
    ok_unbuilt, q_unbuilt = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "Slider"})))
    assert ok_unbuilt
    assert q_unbuilt["indexStatus"] == "unbuilt"
    assert not special_data.exists()

    # Build index in #/% path
    r9_empty = tmp_path / "r9_empty"
    r9_empty.mkdir()
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_empty))
    ok_idx, _ = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
    assert ok_idx
    db_path = special_data / store.DB_FILENAME
    assert db_path.is_file()
    # Neither -wal, -shm, nor stray fragment files exist
    assert not (special_data / f"{store.DB_FILENAME}-wal").exists()
    assert not (special_data / f"{store.DB_FILENAME}-shm").exists()
    assert not (tmp_path / "data").exists()

    # State 2: Normal concurrent mode=ro read during writer BEGIN IMMEDIATE succeeds reading prior snapshot
    w_conn = sqlite3.connect(str(db_path), timeout=5.0, isolation_level=None)
    w_conn.execute("BEGIN IMMEDIATE")
    try:
        res_conc = store.query_knowledge(query="Slider", storage_root=special_data)
        assert res_conc["indexStatus"] == "indexed"
        assert res_conc["totalHits"] >= 1
    finally:
        w_conn.execute("ROLLBACK")
        w_conn.close()

    # State 3: Real two-connection exclusive lock held -> genuine busy_fallback without mocks
    ex_conn = sqlite3.connect(str(db_path), timeout=0.1, isolation_level=None)
    ex_conn.execute("BEGIN EXCLUSIVE")
    orig_connect_ro = store._connect_ro
    try:
        def _short_timeout_ro(path: Path) -> sqlite3.Connection:
            c = orig_connect_ro(path)
            c.execute("PRAGMA busy_timeout = 20;")
            return c

        with patch.object(store, "_connect_ro", side_effect=_short_timeout_ro):
            res_busy = store.query_knowledge(query="Slider", storage_root=special_data)
            assert res_busy["indexStatus"] == "busy_fallback"
            assert res_busy["totalHits"] >= 1
    finally:
        ex_conn.execute("ROLLBACK")
        ex_conn.close()

    # State 4: Genuine interrupted SQLite rollback journal -> unavailable_hot_journal cleanly without deleting/creating files
    hj_conn = sqlite3.connect(str(db_path), timeout=5.0, isolation_level=None)
    hj_conn.execute("PRAGMA journal_mode = DELETE;")
    hj_conn.execute("PRAGMA cache_size = 1;")
    hj_conn.execute("BEGIN IMMEDIATE;")
    hj_conn.execute("UPDATE knowledge_items SET updated_at_utc = 'dirty-hot-journal';")
    journal_path = special_data / f"{store.DB_FILENAME}-journal"
    assert journal_path.is_file()
    saved_journal = journal_path.read_bytes()
    assert len(saved_journal) > 512
    hj_conn.execute("ROLLBACK;")
    hj_conn.close()
    journal_path.write_bytes(saved_journal)
    try:
        res_hj = store.query_knowledge(query="Slider", storage_root=special_data)
        assert res_hj["indexStatus"] == "unavailable_hot_journal"
        assert res_hj["totalHits"] >= 1
        assert journal_path.is_file()
    finally:
        journal_path.unlink(missing_ok=True)


def test_shared_writer_lock_first_use_partial_merge_shadowing_and_scope_clearing(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "data"
    r9_dir = tmp_path / "r9_synthetic"
    (r9_dir / "net8.0").mkdir(parents=True)
    (r9_dir / "net8.0" / "Grasshopper2.xml").write_text(
        "<doc><members>"
        "<member name=\"T:Grasshopper2.Data.ITree\"><summary>Tree container with <see cref=\"T:Grasshopper2.Data.ITwig\"/>.</summary></member>"
        "<member name=\"T:Grasshopper2.UI.HiddenDialog\"><summary>Must not be indexed.</summary></member>"
        "</members></doc>",
        encoding="utf-8",
    )
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_dir))

    # 1. Partial failure during record_learning preserves authoritative JSON + projects noteId & error inside data
    def _boom(_p, _payload):
        raise sqlite3.OperationalError("simulated disk busy")

    partial = store.record_user_note(
        note_id="custom_partial_note",
        note_type="recipe",
        title="Custom Recovery Note",
        summary="Retry handles sync failures cleanly.",
        storage_root=data_dir,
        _test_before_sqlite_hook=_boom,
    )
    assert partial["success"] is False
    assert partial["data"]["error"] == "index_sync_failed"
    assert partial["data"]["noteId"] == "custom_partial_note"
    assert partial["data"]["noteSaved"] is True
    assert partial["data"]["indexSynced"] is False

    # Verify _project_tool_result preserves BOTH error and noteId publicly
    projected = server._project_tool_result(partial, public_mcp=True)
    assert projected.isError is True
    assert projected.structuredContent["data"]["error"] == "index_sync_failed"
    assert projected.structuredContent["data"]["noteId"] == "custom_partial_note"

    # Also verify live SQLite sync failure recovery through BOTH direct gh2_record_learning and rook_tools_call
    # with _public_mcp=True asserting structured CallToolResult.isError and recovery fields.
    with patch.object(store, "_connect_rw", side_effect=sqlite3.OperationalError("simulated sync failure")):
        rec_args = {
            "note_type": "recipe",
            "note_id": "mcp_partial_note",
            "title": "MCP Partial Recovery Note",
            "summary": "Verify recovery fields across direct and meta entry points.",
        }
        res_d = asyncio.run(server.call_tool("gh2_record_learning", rec_args, _public_mcp=True))
        res_m = asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_record_learning", "arguments": rec_args}, _public_mcp=True))
        for res_pub in (res_d, res_m):
            assert res_pub.isError is True
            info = res_pub.structuredContent["data"]
            assert info["error"] == "index_sync_failed"
            assert info["noteId"] == "mcp_partial_note"
            assert info["noteSaved"] is True
            assert info["indexSynced"] is False
            assert info.get("recoveryHint")

    # 2. Recording first user note (before gh2_knowledge_index) initializes DB with bundled_corpus_indexed=false;
    # query returns partial_user_only AND merges bundled notes + searches user raw fields + shadows curated note by noteId!
    first_use_dir = tmp_path / "data_first_use"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(first_use_dir))
    ok_fu_rec, _ = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {
                    "note_type": "topic",
                    "note_id": "partial_exact_slider",
                    "title": "Slider",
                    "summary": "Exact user title outranks bundled mention on single unified scale.",
                    "raw": {"widgetCode": "CustomWidgetId"},
                },
            )
        )
    )
    assert ok_fu_rec
    ok_fu_q, fu_q = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "Slider", "limit": 1}))
    )
    assert ok_fu_q and fu_q["indexStatus"] == "partial_user_only"
    assert fu_q["items"][0]["itemId"] == "user:partial_exact_slider"
    assert fu_q["items"][0]["sourceKind"] == "user_note"
    ok_fu_raw, fu_raw = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "CustomWidgetId"}))
    )
    assert ok_fu_raw and fu_raw["indexStatus"] == "partial_user_only"
    assert fu_raw["totalHits"] == 1 and fu_raw["items"][0]["itemId"] == "user:partial_exact_slider"

    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    ok_rec, rec_out = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {
                    "note_type": "component",
                    "note_id": "gh2_component_slider_basics",
                    "title": "Overridden User Slider Note",
                    "summary": "User override completely shadows curated note.",
                    "errors": ["UniqueErrorTokenForSearch"],
                },
            )
        )
    )
    assert ok_rec and rec_out["indexSynced"] is True

    ok_q_partial, q_partial = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "gh2_update_script"})))
    assert ok_q_partial and q_partial["indexStatus"] == "partial_user_only" and q_partial["totalHits"] >= 1

    # Searching original curated title MUST NOT resurrect shadowed curated note!
    ok_q_shadow, q_shadow = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "undo verification", "limit": 25})))
    assert ok_q_shadow and all(it["itemId"] != "curated:gh2_component_slider_basics" for it in q_shadow["items"])

    # Errors-only query hits cleanly!
    ok_q_err, q_err = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "UniqueErrorTokenForSearch", "tier": "errors"})))
    assert ok_q_err and q_err["totalHits"] == 1
    assert q_err["items"][0]["content"]["errors"] == ["UniqueErrorTokenForSearch"]

    # 3. Interleaved rebuild vs concurrent gh2_record_learning (same shared writer lock ensures JSON & SQLite match)
    barrier = threading.Event()
    entered = threading.Event()

    def _hook():
        entered.set()
        barrier.wait(timeout=3.0)

    def _run_concurrent_record():
        assert entered.wait(timeout=3.0)
        res = store.record_user_note(
            note_id="gh2_component_slider_basics",
            note_type="component",
            title="ConcurrencyWinnerTitle",
            summary="Latest revision B won lock cleanly.",
            storage_root=data_dir,
        )
        assert res["success"]
        barrier.set()

    with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
        fut = pool.submit(_run_concurrent_record)
        corpus = parsers.parse_installed_rhino9_corpus(r9_dir, include_examples=True, include_sdk_xml=True)
        store.commit_index_projection(
            storage_root=data_dir,
            bundled_root=None,
            rhino9_dir=r9_dir,
            corpus_parsed=corpus,
            include_examples=True,
            include_sdk_xml=True,
            include_live_library=False,
            live_records=None,
            live_plugin_hash=None,
            force_rebuild=False,
            _test_before_lock_read_hook=_hook,
        )
        fut.result(timeout=5.0)

    json_sha = json.loads((data_dir / store.USER_NOTES_DIRNAME / "gh2_component_slider_basics.json").read_text(encoding="utf-8"))["contentSha256"]
    conn_chk = sqlite3.connect(str(data_dir / store.DB_FILENAME))
    row_chk = conn_chk.execute("SELECT title, content_sha256 FROM knowledge_items WHERE item_id = 'user:gh2_component_slider_basics'").fetchone()
    conn_chk.close()
    assert row_chk == ("ConcurrencyWinnerTitle", json_sha)

    # 4. Scope clearing: index -> force_rebuild(include_sdk_xml=False, include_examples=False) -> index(re-enable unchanged)
    ok_dis, dis = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_index", {"include_sdk_xml": False, "include_examples": False, "force_rebuild": True}))
    )
    assert ok_dis and dis["countsBySource"]["sdk_xml"] == 0
    meta_after_dis = store.read_existing_index_meta(data_dir)
    assert meta_after_dis["sdk_xml_indexed"] == "false" and meta_after_dis["xml_sha256"] == ""

    ok_reen, reen = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_index", {"include_sdk_xml": True, "include_examples": True}))
    )
    assert ok_reen and reen["countsBySource"]["sdk_xml"] == 1


def test_fts5_and_fallback_search_token_parity(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "data"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    r9_empty = tmp_path / "r9_empty"
    r9_empty.mkdir()
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_empty))

    # Before indexing (unbuilt fallback): "lid" misses Slider; "gh2-edit" matches notes containing gh2_edit; "gh2-update-script" hits cleanly
    q1 = store.query_knowledge(query="lid", limit=25, storage_root=data_dir)
    q2 = store.query_knowledge(query="gh2-edit", limit=25, storage_root=data_dir)
    q3 = store.query_knowledge(query="gh2-update-script", limit=25, storage_root=data_dir)
    assert q1["totalHits"] == 0
    assert q2["totalHits"] >= 2
    assert q3["totalHits"] >= 1 and any(it["itemId"] == "curated:gh2_recipe_preserve_script_wires" for it in q3["items"])

    # After indexing (SQLite FTS5): exact same outcomes and item IDs!
    ok_idx, _ = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
    assert ok_idx
    q1_db = store.query_knowledge(query="lid", limit=25, storage_root=data_dir)
    q2_db = store.query_knowledge(query="gh2-edit", limit=25, storage_root=data_dir)
    q3_db = store.query_knowledge(query="gh2-update-script", limit=25, storage_root=data_dir)
    assert q1_db["totalHits"] == 0
    assert {it["itemId"] for it in q2_db["items"]} == {it["itemId"] for it in q2["items"]}
    assert {it["itemId"] for it in q3_db["items"]} == {it["itemId"] for it in q3["items"]}


def test_synthetic_corpus_parsers_and_path_containment(monkeypatch, tmp_path):
    # Synthetic .term, .spec (pipe-separated examples + ignored trailing headers), XML with <see cref>, and .ghz ports[]
    synth = tmp_path / "synth_docs"
    (synth / "Documentation" / "English" / "Terms").mkdir(parents=True)
    (synth / "Documentation" / "English" / "Specs").mkdir(parents=True)
    (synth / "net8.0").mkdir(parents=True)

    term_file = synth / "Documentation" / "English" / "Terms" / "DataTree.term"
    term_file.write_text(
        "Word: IgnoredSuffix (synthetic test header)\n"
        "Class: Data\n"
        "Definition: First paragraph.\n\nSecond paragraph.\n"
        "Internal: SECRET_INTERNAL_SHOULD_NOT_INDEX\n"
        "Author: Test\nState: Finished\n",
        encoding="utf-8",
    )
    term_rec = parsers.parse_term_file(term_file)
    assert term_rec.title == "DataTree"
    assert "IgnoredSuffix" not in term_rec.title
    assert "SECRET_INTERNAL_SHOULD_NOT_INDEX" not in term_rec.context_text
    assert "Second paragraph." in term_rec.context_text

    spec_file = synth / "Documentation" / "English" / "Specs" / "ModifyHSL.spec"
    spec_file.write_text(
        "Id: 11111111-2222-3333-4444-555555555555\n"
        "Simple: Adjust colour channels.\n"
        "Examples: Alpha.ghz | Beta.ghz\n"
        "Notes: TRAILING_NOTE_EXCLUDED\nState: Draft\n",
        encoding="utf-8",
    )
    spec_rec = parsers.parse_spec_file(spec_file)
    assert spec_rec.raw["examples"] == ["Alpha.ghz", "Beta.ghz"]
    assert "TRAILING_NOTE_EXCLUDED" not in spec_rec.context_text

    # Synthetic .ghz topology payload containing ports[] with modifiers
    sample_ghz_topo = {
        "file_sha256": "abc123",
        "documents": [
            {
                "objects": [
                    {
                        "type_id": "t-1",
                        "type_name": "Extrude",
                        "name": "ExtrudeProfile",
                        "ports": [
                            {
                                "direction": "In",
                                "name": "Profile",
                                "modifiers": {
                                    "graft": True,
                                    "flatten": True,
                                    "simplify": False,
                                    "reverse": False,
                                    "expression_enabled": False,
                                    "expression_text": None,
                                },
                            }
                        ],
                    }
                ],
                "wires": [{"from": "a", "to": "b"}],
            }
        ],
    }
    comp_entries, comp_terms, mod_terms, obj_cnt, wire_cnt = parsers._summarize_topology_payload(sample_ghz_topo)
    assert comp_entries == [("t-1", "ExtrudeProfile")]
    assert mod_terms == ["graft", "flatten"]
    assert obj_cnt == 1 and wire_cnt == 1

    # Path containment: directory at trusted-roots.json -> trusted_roots_malformed; roots: [] -> trusted_roots_empty
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    d_bad_tr = tmp_path / "data_tr_dir"
    (d_bad_tr / "trusted-roots.json").mkdir(parents=True)
    with pytest.raises(models.CorpusRootError) as ei:
        parsers.discover_rhino9_corpus_root(str(synth), data_dir=d_bad_tr)
    assert ei.value.error_code == "trusted_roots_malformed"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(d_bad_tr))
    ok_tr1_d, tr1_d = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {"rhino9_gh2_dir": str(synth)})))
    ok_tr1_m, tr1_m = _parse_tool_text(
        asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_knowledge_index", "arguments": {"rhino9_gh2_dir": str(synth)}}))
    )
    assert not ok_tr1_d and not ok_tr1_m
    assert tr1_d["error"] == "trusted_roots_malformed" and tr1_m["error"] == "trusted_roots_malformed"

    d_empty_tr = tmp_path / "data_tr_empty"
    d_empty_tr.mkdir()
    (d_empty_tr / "trusted-roots.json").write_text('{"roots": []}', encoding="utf-8")
    with pytest.raises(models.CorpusRootError) as ei2:
        parsers.discover_rhino9_corpus_root(str(synth), data_dir=d_empty_tr)
    assert ei2.value.error_code == "trusted_roots_empty"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(d_empty_tr))
    ok_tr2_d, tr2_d = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {"rhino9_gh2_dir": str(synth)})))
    ok_tr2_m, tr2_m = _parse_tool_text(
        asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_knowledge_index", "arguments": {"rhino9_gh2_dir": str(synth)}}))
    )
    assert not ok_tr2_d and not ok_tr2_m
    assert tr2_d["error"] == "trusted_roots_empty" and tr2_m["error"] == "trusted_roots_empty"

    # Reserved Windows note ID & >64 KiB rejected; junction gh2-user-notes refused
    for bad_id in ("con", "nul", "com1", "../escape"):
        with pytest.raises(models.InvalidNoteIdError):
            models.validate_note_id(bad_id)

    with pytest.raises(models.NoteSizeError):
        store.record_user_note(note_id="oversized_note", note_type="recipe", title="Big", summary="x" * 70000, storage_root=tmp_path / "d_sz")

    # Windows junction containment tests: gh2-user-notes junction outside data_dir & dangling trusted-roots.json junction
    if sys.platform == "win32":
        outside_notes = tmp_path / "outside_notes_target"
        outside_notes.mkdir()
        d_junc = tmp_path / "data_junc"
        d_junc.mkdir()
        junc_notes = d_junc / store.USER_NOTES_DIRNAME
        subprocess.run(["cmd", "/c", "mklink", "/J", str(junc_notes), str(outside_notes)], check=True, capture_output=True)
        try:
            with pytest.raises(models.NoteContainmentError):
                store.validate_user_notes_dir(d_junc, create_if_missing=True)
            with pytest.raises(models.NoteContainmentError):
                store.query_knowledge(query="Slider", storage_root=d_junc)
            with pytest.raises(models.NoteContainmentError):
                store.load_user_notes(d_junc)
        finally:
            subprocess.run(["cmd", "/c", "rmdir", str(junc_notes)], capture_output=True)

        d_tr_junc = tmp_path / "data_tr_junc"
        d_tr_junc.mkdir()
        missing_target = tmp_path / "does_not_exist_target"
        tr_junc = d_tr_junc / "trusted-roots.json"
        subprocess.run(["cmd", "/c", "mklink", "/J", str(tr_junc), str(missing_target)], check=True, capture_output=True)
        try:
            with pytest.raises(models.CorpusRootError) as ei_j:
                parsers.discover_rhino9_corpus_root(str(synth), data_dir=d_tr_junc)
            assert ei_j.value.error_code == "trusted_roots_malformed"
        finally:
            subprocess.run(["cmd", "/c", "rmdir", str(tr_junc)], capture_output=True)


def test_real_installed_rhino9_corpus_and_group_ghz_skip(monkeypatch, tmp_path):
    real_r9 = Path(models.DEFAULT_RHINO9_GH2_DIR)
    if not real_r9.is_dir():
        pytest.skip("Rhino 9 Grasshopper2 install directory not present on this machine.")

    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "real_corpus_data"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    monkeypatch.delenv("ROOK_RHINO9_GH2_DIR", raising=False)

    ok_idx, idx_res = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
    assert ok_idx
    counts = idx_res["countsBySource"]
    assert counts["rhino9_example_ghz"] >= 225
    assert counts["rhino9_spec"] >= 50
    assert counts["rhino9_term"] >= 500
    assert counts["rhino9_topic"] >= 9
    assert counts["sdk_xml"] > 100
    assert any(
        s["sourcePath"].endswith("Group.ghz") and s["reasonCode"] == "format_version_unsupported"
        for s in idx_res["skippedFiles"]
    )

    ok_q, q_res = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_query", {"query": "ColourFromHsv", "tier": "context"})))
    assert ok_q and q_res["indexStatus"] == "indexed" and q_res["totalHits"] >= 1


def test_clean_wheel_bundled_lookup_outside_checkout(tmp_path):
    """Build and extract rook-mcp wheel outside checkout and confirm bundled knowledge resolution."""
    wheel_out = tmp_path / "dist"
    wheel_out.mkdir()
    proc = subprocess.run(
        [sys.executable, "-m", "pip", "wheel", "--no-deps", str(_REPO_ROOT / "mcp_server"), "-w", str(wheel_out)],
        capture_output=True,
        text=True,
        check=True,
    )
    assert proc.returncode == 0

    wheels = list(wheel_out.glob("rook_mcp-*.whl"))
    assert len(wheels) == 1
    extracted = tmp_path / "site_pkg"
    with zipfile.ZipFile(wheels[0]) as zf:
        zf.extractall(extracted)

    probe_cwd = tmp_path / "external_cwd"
    probe_cwd.mkdir()
    code = (
        "import json, os, rook; "
        "from rook.gh2_knowledge import store; "
        "os.environ['ROOK_GH2_DATA_DIR'] = r'" + str(tmp_path / "ext_data") + "'; "
        "root = store.resolve_bundled_gh2_knowledge_root(); "
        "res = store.query_knowledge(query='gh2_update_script'); "
        "print(json.dumps({'rook_file': rook.__file__, 'root': str(root), 'hits': res['totalHits'], 'status': res['indexStatus']}))"
    )
    env = dict(os.environ)
    for k in ("ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "ROOK_MODE"):
        env.pop(k, None)
    env["PYTHONPATH"] = str(extracted)
    run_ext = subprocess.run([sys.executable, "-c", code], cwd=str(probe_cwd), capture_output=True, text=True, check=True, env=env)
    parsed = json.loads(run_ext.stdout.strip().splitlines()[-1])
    assert str(extracted) in parsed["rook_file"]
    assert "_bundled" in parsed["root"]
    assert parsed["status"] == "unbuilt" and parsed["hits"] >= 1


def test_round1_review_regressions_unicode_oversize_sdk_concurrency_and_manifest(monkeypatch, tmp_path):
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    data_dir = tmp_path / "data"
    r9_xml = tmp_path / "r9_with_xml"
    (r9_xml / "net8.0").mkdir(parents=True)
    (r9_xml / "net8.0" / "Grasshopper2.xml").write_text(
        "<doc><members><member name=\"T:Grasshopper2.Data.ITree\"><summary>Tree docs</summary></member></members></doc>",
        encoding="utf-8",
    )
    r9_no_xml = tmp_path / "r9_without_xml"
    r9_no_xml.mkdir()

    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_xml))

    # 1. User note override updates BOTH user_note and curated_note counts, preserves multi-word tags, and unicode-folds accents!
    ok_base, base_idx = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
    assert ok_base
    orig_curated = base_idx["countsBySource"]["curated_note"]
    assert base_idx["countsBySource"]["sdk_xml"] == 1

    ok_rec, _ = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {
                    "note_id": "gh2_component_slider_basics",
                    "note_type": "component",
                    "title": "Override Café 한글 Ｍ Slider",
                    "summary": "Accent and width folding without literal ascii tag.",
                    "tags": ["tree shape"],
                },
            )
        )
    )
    assert ok_rec
    meta_after_override = store.read_existing_index_meta(data_dir)
    counts_override = json.loads(meta_after_override["counts_json"])
    assert counts_override["user_note"] == 1
    assert counts_override["curated_note"] == orig_curated - 1

    # Query "cafe", "한글", and half-width "M" match identically in BOTH indexed AND fallback; tag "tree shape" stays one intact element!
    for uq in ("cafe", "한글", "M"):
        q_idx = store.query_knowledge(query=uq, storage_root=data_dir)
        assert q_idx["totalHits"] == 1 and "tree shape" in q_idx["items"][0]["tags"], (uq, q_idx)
    (data_dir / store.DB_FILENAME).unlink()
    for uq in ("cafe", "한글", "M"):
        q_fb = store.query_knowledge(query=uq, storage_root=data_dir)
        assert q_fb["indexStatus"] == "unbuilt" and q_fb["totalHits"] == 1 and "tree shape" in q_fb["items"][0]["tags"], (uq, q_fb)

    # 2. Malformed user notes (numeric/string tags, padded noteId, mismatch, >64 KiB) are skipped without crashing valid notes
    notes_dir = data_dir / store.USER_NOTES_DIRNAME
    (notes_dir / "spoof_name.json").write_text(
        json.dumps(
            {
                "schemaVersion": models.NOTE_SCHEMA_VERSION,
                "noteId": "gh2_topic_datatree",
                "noteType": "topic",
                "title": "Spoofed",
                "tiers": {"quick": "Should be ignored"},
            }
        ),
        encoding="utf-8",
    )
    (notes_dir / "bad_numeric_tags.json").write_text(
        json.dumps(
            {
                "schemaVersion": models.NOTE_SCHEMA_VERSION,
                "noteId": "bad_numeric_tags",
                "noteType": "topic",
                "title": "BadTagsNum",
                "tags": 123,
                "tiers": {"quick": "Numeric tags should be ignored cleanly"},
            }
        ),
        encoding="utf-8",
    )
    (notes_dir / "bad_string_tags.json").write_text(
        json.dumps(
            {
                "schemaVersion": models.NOTE_SCHEMA_VERSION,
                "noteId": "bad_string_tags",
                "noteType": "topic",
                "title": "BadTagsStr",
                "tags": "abc",
                "tiers": {"quick": "String tags should be ignored cleanly"},
            }
        ),
        encoding="utf-8",
    )
    (notes_dir / "padded_id.json").write_text(
        json.dumps(
            {
                "schemaVersion": models.NOTE_SCHEMA_VERSION,
                "noteId": " padded_id ",
                "noteType": "topic",
                "title": "PaddedId",
                "tiers": {"quick": "Whitespace-padded noteId must be rejected cleanly"},
            }
        ),
        encoding="utf-8",
    )
    (notes_dir / "oversized_file.json").write_text("{" + "x" * 70000 + "}", encoding="utf-8")
    loaded = store.load_user_notes(data_dir)
    assert [r.logical_note_id for r in loaded] == ["gh2_component_slider_basics"]
    assert store.query_knowledge(query="Slider", storage_root=data_dir)["totalHits"] >= 1

    # 3. Switching to a corpus root without XML clears stale sdk_xml rows; interleaved lock clearing re-parses XML
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_no_xml))
    ok_noxml, noxml_idx = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
    assert ok_noxml and noxml_idx["countsBySource"].get("sdk_xml", 0) == 0
    assert store.read_existing_index_meta(data_dir)["sdk_xml_indexed"] == "false"

    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_xml))
    assert _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))[0]

    def _wipe_sdk_under_hook():
        with store.acquire_knowledge_write_lock(data_dir):
            c = store._connect_rw(data_dir / store.DB_FILENAME)
            c.execute("BEGIN IMMEDIATE")
            store._delete_source_kinds(c, ("sdk_xml",))
            c.execute("COMMIT")
            c.close()

    pre_meta = store.read_existing_index_meta(data_dir)
    corpus_skip = parsers.parse_installed_rhino9_corpus(
        r9_xml,
        include_examples=True,
        include_sdk_xml=True,
        existing_xml_sha256=pre_meta["xml_sha256"],
        sdk_xml_already_indexed=True,
    )
    assert corpus_skip["sdk_reparsed"] is False
    reconciled = store.commit_index_projection(
        storage_root=data_dir,
        bundled_root=None,
        rhino9_dir=r9_xml,
        corpus_parsed=corpus_skip,
        include_examples=True,
        include_sdk_xml=True,
        include_live_library=False,
        live_records=None,
        live_plugin_hash=None,
        force_rebuild=False,
        _test_before_lock_read_hook=_wipe_sdk_under_hook,
    )
    assert reconciled["countsBySource"]["sdk_xml"] == 1

    # 4. Concurrent asyncio index + query: query MUST finish while parser is held at barrier!
    parse_entered = threading.Event()
    parse_release = threading.Event()
    orig_parse_corpus = parsers.parse_installed_rhino9_corpus

    def _barrier_parse(*args, **kwargs):
        parse_entered.set()
        assert parse_release.wait(timeout=5.0), "Parser barrier timed out"
        return orig_parse_corpus(*args, **kwargs)

    async def _concurrent_barrier_calls():
        with patch("rook.gh2_knowledge.service.parse_installed_rhino9_corpus", side_effect=_barrier_parse):
            idx_task = asyncio.create_task(server.call_tool("gh2_knowledge_index", {"force_rebuild": True}))
            while not parse_entered.is_set():
                await asyncio.sleep(0.01)
            q_res = await server.call_tool("gh2_knowledge_query", {"query": "Slider"})
            assert not idx_task.done(), "Indexing blocked event loop instead of offloading to worker thread"
            parse_release.set()
            idx_res = await idx_task
            return _parse_tool_text(idx_res), _parse_tool_text(q_res)

    (ok_ci, _), (ok_cq, cq) = asyncio.run(_concurrent_barrier_calls())
    assert ok_ci and ok_cq and cq["totalHits"] >= 1

    # 4b. Broken XML clears sdk_xml_indexed='false' (unified readiness rule)
    r9_bad_xml = tmp_path / "r9_bad_xml"
    (r9_bad_xml / "net8.0").mkdir(parents=True)
    (r9_bad_xml / "net8.0" / "Grasshopper2.xml").write_text("<doc><unclosed>", encoding="utf-8")
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_bad_xml))
    ok_bxml, bxml_idx = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {"force_rebuild": True})))
    assert ok_bxml and bxml_idx["countsBySource"]["sdk_xml"] == 0
    bad_meta = store.read_existing_index_meta(data_dir)
    assert bad_meta["sdk_xml_indexed"] == "false" and bad_meta["xml_sha256"] == ""

    # 4c. parse_ghz_file honors 64 MiB dict limits['limits']['archive_bytes']['value'] rather than defaulting to 16 MiB
    u1_ghz = _REPO_ROOT / "knowledge" / "gh2" / "examples" / "curriculum" / "unit-01-basics-and-editing.ghz"
    table_c, limits_c, *_ = gh2_contracts.load_contracts()
    expected_archive_bytes = int(limits_c["limits"]["archive_bytes"]["value"])
    assert expected_archive_bytes == 64 * 1024 * 1024
    seen_max_bytes: list[int | None] = []
    orig_read_contained = parsers._read_contained_bytes

    def _spy_read_contained(path, *, root_dir=None, max_bytes=None):
        seen_max_bytes.append(max_bytes)
        return orig_read_contained(path, root_dir=root_dir, max_bytes=max_bytes)

    with patch.object(parsers, "_read_contained_bytes", side_effect=_spy_read_contained):
        rec_c, skip_c = parsers.parse_ghz_file(u1_ghz, table=table_c, limits=limits_c, source_kind="curriculum_ghz")
        assert rec_c is not None and skip_c is None
        assert seen_max_bytes == [expected_archive_bytes + 1]

    # 4d. Lossy non-ASCII titles without explicit note_id disambiguate instead of silently overwriting
    ok_k1, k1 = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {"note_type": "topic", "title": "한글", "summary": "Korean title 1."},
            )
        )
    )
    ok_k2, k2 = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {"note_type": "topic", "title": "나무", "summary": "Korean title 2."},
            )
        )
    )
    assert ok_k1 and ok_k2 and k1["noteId"] != k2["noteId"]
    assert Path(k1["notePath"]).is_file() and Path(k2["notePath"]).is_file()

    # ASCII punctuation variants without explicit note_id ("set value" vs "set_value") must also disambiguate cleanly
    ok_k3, k3 = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {"note_type": "topic", "title": "set value", "summary": "Space-separated title."},
            )
        )
    )
    ok_k4, k4 = _parse_tool_text(
        asyncio.run(
            server.call_tool(
                "gh2_record_learning",
                {"note_type": "topic", "title": "set_value", "summary": "Underscore-separated title."},
            )
        )
    )
    assert ok_k3 and ok_k4 and k3["noteId"] != k4["noteId"]
    assert Path(k3["notePath"]).is_file() and Path(k4["notePath"]).is_file()
    assert json.loads(Path(k3["notePath"]).read_text(encoding="utf-8"))["title"] == "set value"
    assert json.loads(Path(k4["notePath"]).read_text(encoding="utf-8"))["title"] == "set_value"

    # 4e. Empty-admitted XML corpus sets sdk_xml_indexed=true with count 0 and reuses cleanly without reparse;
    # root missing Documentation/English sets rhino9_spec_indexed=false cleanly
    r9_empty_xml = tmp_path / "r9_empty_xml"
    (r9_empty_xml / "net8.0").mkdir(parents=True)
    (r9_empty_xml / "net8.0" / "Grasshopper2.xml").write_text(
        "<doc><members><member name=\"T:Grasshopper2.UI.OnlyDialog\"><summary>Excluded UI</summary></member></members></doc>",
        encoding="utf-8",
    )
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(r9_empty_xml))
    ok_ez, ez_res = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {"force_rebuild": True})))
    assert ok_ez and ez_res["countsBySource"]["sdk_xml"] == 0
    ez_meta = store.read_existing_index_meta(data_dir)
    assert ez_meta["sdk_xml_indexed"] == "true"
    assert ez_meta["rhino9_spec_indexed"] == "false"
    assert ez_meta["rhino9_term_indexed"] == "false"
    assert ez_meta["rhino9_topic_indexed"] == "false"
    assert ez_meta["rhino9_examples_indexed"] == "false"
    assert store.query_knowledge(query="Slider", storage_root=data_dir)["rhino9Indexed"] is True

    with patch.object(parsers, "parse_sdk_xml", side_effect=AssertionError("Valid 0-symbol XML should be reused without reparsing")):
        ok_ez2, _ = _parse_tool_text(asyncio.run(server.call_tool("gh2_knowledge_index", {})))
        assert ok_ez2

    ok_no_docs, _ = _parse_tool_text(
        asyncio.run(server.call_tool("gh2_knowledge_index", {"force_rebuild": True, "include_sdk_xml": False}))
    )
    assert ok_no_docs
    assert store.query_knowledge(query="Slider", storage_root=data_dir)["rhino9Indexed"] is False

    # 5. Incomplete primary knowledge/gh2 (missing manifest.json) falls back to valid wheel _bundled
    incomplete = tmp_path / "incomplete_root"
    (incomplete / "gh2" / "notes").mkdir(parents=True)
    fake_pkg_dir = tmp_path / "fake_wheel_pkg" / "rook" / "gh2_knowledge"
    (fake_pkg_dir / "_bundled" / "notes").mkdir(parents=True)
    (fake_pkg_dir / "_bundled" / "manifest.json").write_text('{"noteCount": 0}', encoding="utf-8")
    with (
        patch.object(store, "get_bundled_knowledge_root", return_value=incomplete),
        patch.object(store, "__file__", str(fake_pkg_dir / "store.py")),
    ):
        resolved = store.resolve_bundled_gh2_knowledge_root()
        assert resolved == (fake_pkg_dir / "_bundled")
