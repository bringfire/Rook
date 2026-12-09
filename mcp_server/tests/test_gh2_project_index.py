"""Unit, multi-file integration, shipped 231-file scan, and MCP tests for rook.gh2_index (`PI-1..PI-7`)."""
from __future__ import annotations

import asyncio
import json
import os
import sqlite3
import struct
import sys
import unicodedata
import uuid
from pathlib import Path

import pytest

from rook import server
from rook.gh2_index import (
    ROOK_GH2_FILE_NAMESPACE,
    match_listen_to_shouts,
    query_project,
    scan_project,
    uuid5_bytes,
)
from rook.gh2_index.contracts import _find_repo_gh2_dir
from rook.gh2_index.db import open_db
from rook.mcp_tool_profiles import PUBLIC_READONLY_TOOL_NAMES

_GH2_DIR = _find_repo_gh2_dir()
assert _GH2_DIR is not None
_TESTS_DIR = str(_GH2_DIR / "reader-py" / "tests")
if _TESTS_DIR not in sys.path:
    sys.path.insert(0, _TESTS_DIR)

import helpers as h  # noqa: E402

I32 = struct.Struct("<i").pack
LISTEN_TYPE = "00000000-0400-48a6-95da-69f309009e06"
SHOUT_TYPE = "00000000-0f71-4e41-9379-bbc5c94e3bfb"
CLUSTER_TYPE = h.CLUSTER
PLAIN_TYPE = "00000000-7c09-46f9-aa88-8c49817f7173"
EXAMPLES_DIR = Path(r"C:\Program Files\Rhino 9\Plug-ins\Grasshopper2\Documentation\English\Example Files")

_CONTRACTS_TABLE = json.loads((_GH2_DIR / "contracts" / "examined-types-table.json").read_text(encoding="utf-8"))


def _varint(n: int) -> bytes:
    out = bytearray()
    while n >= 0x80:
        out.append((n & 0x7F) | 0x80)
        n >>= 7
    out.append(n)
    return bytes(out)


def _utf8_text(s: str) -> bytes:
    raw = s.encode("utf-8")
    return _varint(len(raw)) + raw


def _path_form(form) -> bytes:
    if form is None:
        return b"\x00"
    folders, file_name, ext = form
    return b"\x01" + I32(len(folders)) + b"".join(_utf8_text(f) for f in folders) + _utf8_text(file_name) + _utf8_text(ext)


def _filepath_bytes(abs_form, rel_form) -> bytes:
    return _path_form(abs_form) + _path_form(rel_form)


def _default_item(name: str, vtype: str):
    if vtype == "Boolean":
        return h.boolean(name, False)
    if vtype == "Integer32":
        return h.int32(name, 0)
    if vtype == "Float32[]":
        return h.item(name, -h.FLOAT32, I32(2) + bytes(8))
    if vtype == "Guid128":
        return h.guid_item(name, h.instance(100))
    if vtype == "Guid128[]":
        return h.item(name, -h.GUID, I32(0))
    if vtype == "String":
        return h.string(name, "")
    raise AssertionError(f"Unsupported type {vtype}")


def _build_blob(
    type_id: str,
    blob_index: int,
    instance_n: int,
    *,
    obj_overrides: dict[str, bytes] | None = None,
    obj_extra_items: list[bytes] | None = None,
    extra_obj_children: list[bytes] | None = None,
) -> bytes:
    row = next(r for r in _CONTRACTS_TABLE["types"] if r["type_id"] == type_id)
    node_items: dict[str, dict[str, bytes]] = {"blob": {}, "obj": {}}
    mult: dict[str, str] = {"blob": "one", "obj": "one"}
    bag_entries: dict[str, tuple[int, int, bytes]] = {}
    for f in row["fields"]:
        if f["presence"] == "always":
            node_items[f["path"]][f["name"]] = _default_item(f["name"], f["value_types"][0])
    for c in row["children"]:
        p = c["path"]
        mult[p] = c["multiplicity"]
        if c["multiplicity"] != "one" or "[*]" in p:
            continue
        node_items.setdefault(p, {})
        for f in c["fields"]:
            if f["presence"] != "always":
                continue
            if f["channel"] == "keyed-bag":
                bag_entries[f["name"]] = (f["typ"][0], -h.FLOAT32, I32(2) + bytes(8))
            else:
                node_items[p][f["name"]] = _default_item(f["name"], f["value_types"][0])

    node_items["obj"]["__ioid"] = h.guid_item("__ioid", type_id)
    node_items["obj"]["id"] = h.guid_item("id", h.instance(instance_n))
    if obj_overrides:
        node_items["obj"].update(obj_overrides)

    def mk_node(path: str, seg: str, extra_items=(), extra_children=()):
        imap = dict(node_items.get(path, {}))
        children = list(extra_children)
        if path == "obj/CustomValues":
            entries = sorted(bag_entries.items())
            imap["Count"] = h.int32("Count", len(entries))
            items = list(imap.values())
            for i, (k, (typ, code, raw)) in enumerate(entries):
                items.append(h.string("Key", k, index=i))
                items.append(h.int32("Typ", typ, index=i))
                items.append(h.item("Val", code, raw, index=i))
        else:
            items = list(imap.values()) + list(extra_items)
        pref = path + "/"
        for cp, m in mult.items():
            if m == "one" and "[*]" not in cp and cp.startswith(pref) and "/" not in cp[len(pref):]:
                children.append(mk_node(cp, cp.rsplit("/", 1)[1]))
        return h.node(seg, sorted(items, key=h._item_key), sorted(children, key=h._node_key))

    obj_node = mk_node("obj", "obj", extra_items=obj_extra_items or (), extra_children=extra_obj_children or ())
    return h.node("blob", sorted(node_items["blob"].values(), key=h._item_key), [obj_node], index=blob_index)


def _write_ghz(path: Path, blobs: list[bytes]) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(h.ghz(h.document(blobs)))
    return path


def _call_mcp_json(name: str, args: dict) -> tuple[bool, dict]:
    res = asyncio.run(server.call_tool(name, args))
    text = res[0].text
    if text.startswith("Error: "):
        return False, json.loads(text[len("Error: "):])
    return True, json.loads(text)


# --- Identity & P-10 matching ---------------------------------------------------------------


def test_uuid5_bytes_rfc4122_and_non_utf8_bytes():
    # RFC 4122 standard vector: uuid5(NAMESPACE_DNS, "www.widgets.com")
    assert uuid5_bytes(uuid.NAMESPACE_DNS, b"www.widgets.com") == str(uuid.uuid5(uuid.NAMESPACE_DNS, "www.widgets.com"))
    # Raw arbitrary binary payload (invalid UTF-8) succeeds deterministically.
    raw = b"\xff\xfe\x00\x80\x81PK\x03\x04gh2"
    assert uuid5_bytes(ROOK_GH2_FILE_NAMESPACE, raw) == uuid5_bytes(ROOK_GH2_FILE_NAMESPACE, raw)
    assert uuid5_bytes(ROOK_GH2_FILE_NAMESPACE, raw) != uuid5_bytes(ROOK_GH2_FILE_NAMESPACE, raw + b"\x00")


def test_p10_matching_rules_verbatim():
    shouts = [
        {"doc_path": "", "obj_index": 0, "instance_id": "11111111-2222-3333-4444-555555555555", "user_name": "Grid[A]", "fallback_name": None},
        {"doc_path": "", "obj_index": 1, "instance_id": "22222222-2222-3333-4444-555555555555", "user_name": "Grid_B", "fallback_name": None},
        {"doc_path": "", "obj_index": 2, "instance_id": "33333333-2222-3333-4444-555555555555", "user_name": "Café", "fallback_name": None},
    ]

    # Empty / None never match
    assert match_listen_to_shouts(None, shouts)["match_status"] == "empty_listener_name"
    assert match_listen_to_shouts("", shouts)["match_status"] == "empty_listener_name"

    # Case-insensitive exact & literal brackets (fnmatch would break `[A]`)
    r_lit = match_listen_to_shouts("grid[a]", shouts)
    assert r_lit["match_status"] == "matched"
    assert [m["index"] for m in r_lit["matched"]] == [0]

    # `*` and `?` wildcards return all matches
    assert match_listen_to_shouts("grid?a", shouts)["match_count"] == 0
    assert match_listen_to_shouts("grid?a?", shouts)["matched"][0]["index"] == 0
    r_star = match_listen_to_shouts("grid*", shouts)
    assert r_star["match_status"] == "multi_matched"
    assert [m["index"] for m in r_star["matched"]] == [0, 1]
    assert match_listen_to_shouts("*", shouts)["match_count"] == 3

    # Instance ID with and without `{...}`
    assert match_listen_to_shouts("22222222-2222-3333-4444-555555555555", shouts)["matched"][0]["index"] == 1
    assert match_listen_to_shouts("{22222222-2222-3333-4444-555555555555}", shouts)["matched"][0]["index"] == 1

    # Surrounding whitespace and NFD decomposed Unicode do NOT match
    assert match_listen_to_shouts(" Grid[A] ", shouts)["match_status"] == "no_matching_shout"
    decomposed = unicodedata.normalize("NFD", "Café")
    assert match_listen_to_shouts(decomposed, shouts)["match_status"] == "no_matching_shout"


# --- Project scanning, separation, caching, queries -------------------------------------------


def test_registry_persists_across_db_rebuild_and_never_writes_into_project(tmp_path):
    proj = tmp_path / "project"
    data = tmp_path / "data"
    _write_ghz(proj / "a.ghz", [_build_blob(SHOUT_TYPE, 0, 1, obj_overrides={"UserName": h.string("UserName", "X")})])

    r1 = scan_project(str(proj), storage_root=data)
    assert sorted(p.name for p in proj.iterdir()) == ["a.ghz"]  # nothing written into user project folder

    db_file = Path(r1["index_db_path"])
    assert db_file.is_file()
    db_file.unlink()
    r2 = scan_project(str(proj), storage_root=data)
    assert r2["project_id"] == r1["project_id"]
    assert r2["counts"]["cache_hits"] == 0  # DB rebuilt cleanly, cache rebuilt


def test_multi_file_project_separation_health_and_oserror(tmp_path, monkeypatch):
    proj = tmp_path / "proj"
    data = tmp_path / "data"
    trusted = tmp_path / "trusted_root"
    trusted.mkdir()
    outside_dir = tmp_path / "outside_dir"

    shared_hash = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e"
    # Provider inside project with two Shouts and a shared inner document (references = 2)
    prov_blobs = [
        _build_blob(SHOUT_TYPE, 0, 1, obj_overrides={"UserName": h.string("UserName", "PanelThickness")}),
        _build_blob(SHOUT_TYPE, 1, 2, obj_overrides={"UserName": h.string("UserName", "Other")}),
        _build_blob(
            CLUSTER_TYPE, 2, 3,
            obj_overrides={"InnerDocumentHash": h.guid_item("InnerDocumentHash", shared_hash)},
            extra_obj_children=[h.document([h.blob(0, h.obj(PLAIN_TYPE, h.instance(4)))], name="InnerDocument")],
        ),
        _build_blob(
            CLUSTER_TYPE, 3, 5,
            obj_overrides={"InnerDocumentHash": h.guid_item("InnerDocumentHash", shared_hash)},
        ),
    ]
    _write_ghz(proj / "site" / "provider.ghz", prov_blobs)
    _write_ghz(proj / "site" / "provider_copy.ghz", prov_blobs)

    # External existing target outside project
    _write_ghz(outside_dir / "ext.ghz", [_build_blob(SHOUT_TYPE, 0, 99, obj_overrides={"UserName": h.string("UserName", "Ext")})])

    # Consumer with active slot 0 -> ../site/provider.ghz, inactive slot 1 -> ../missing/alt.ghz, plus local active_slot=-1 Listen
    cons_rel = (["..", "site"], "provider", ".ghz")
    cons_abs = (str((proj / "site").resolve()).split("\\"), "provider", ".ghz")
    alt_rel = (["..", "missing"], "alt", ".ghz")
    cons_blobs = [
        _build_blob(SHOUT_TYPE, 0, 10, obj_overrides={"UserName": h.string("UserName", "LocalVal")}),
        _build_blob(
            LISTEN_TYPE, 1, 11,
            obj_overrides={"DependencyIndex": h.int32("DependencyIndex", 0), "UserName": h.string("UserName", "Panel*")},
            obj_extra_items=[
                h.item("Dependency", h.FILEPATH, _filepath_bytes(cons_abs, cons_rel), index=0),
                h.item("Dependency", h.FILEPATH, _filepath_bytes(None, alt_rel), index=1),
            ],
        ),
        _build_blob(
            LISTEN_TYPE, 2, 12,
            obj_overrides={"DependencyIndex": h.int32("DependencyIndex", -1), "UserName": h.string("UserName", "LocalVal")},
        ),
    ]
    _write_ghz(proj / "facade" / "panels.ghz", cons_blobs)

    # Consumer pointing outside project
    esc_rel = (["..", "outside_dir"], "ext", ".ghz")
    _write_ghz(
        proj / "escaped.ghz",
        [_build_blob(
            LISTEN_TYPE, 0, 20,
            obj_overrides={"DependencyIndex": h.int32("DependencyIndex", 0), "UserName": h.string("UserName", "Ext")},
            obj_extra_items=[h.item("Dependency", h.FILEPATH, _filepath_bytes(None, esc_rel), index=0)],
        )],
    )

    # Refused v1 file and OSError unreadable file
    bad_v1 = h.ghz(h.document([]), version=b"0.1\x00" + bytes(21))
    (proj / "bad_v1.ghz").write_bytes(bad_v1)
    unreadable = _write_ghz(proj / "unreadable.ghz", [_build_blob(SHOUT_TYPE, 0, 30)])

    real_open = open

    def flaky_open(file, *args, **kwargs):
        if isinstance(file, (str, os.PathLike)) and Path(file).name == "unreadable.ghz":
            raise PermissionError("simulated lock")
        return real_open(file, *args, **kwargs)

    monkeypatch.setattr("builtins.open", flaky_open)

    # First scan: trusted-roots.json is absent -> never created by scanner
    scan_res = scan_project(str(proj), storage_root=data)
    assert not (data / "trusted-roots.json").exists()
    assert scan_res["trusted_roots"]["status"] == "missing"
    assert scan_res["counts"]["read"] == 4
    assert scan_res["counts"]["refused"] == 1
    assert scan_res["counts"]["error"] == 1

    # Verify observed_links table is strictly empty
    conn = open_db(Path(scan_res["index_db_path"]))
    try:
        assert conn.execute("SELECT COUNT(*) FROM observed_links").fetchone()[0] == 0
    finally:
        conn.close()

    # Now configure trusted-roots.json read-only with `trusted` (so all project/outside slots lie outside trusted roots)
    (data / "trusted-roots.json").write_text(json.dumps({"roots": [str(trusted)]}), encoding="utf-8")
    scan_res2 = scan_project(str(proj), storage_root=data)
    assert scan_res2["trusted_roots"]["status"] == "configured"

    # Reverse dependencies for provider.ghz
    rev = query_project(query="reverse_dependencies", project_root=str(proj), storage_root=data, file="site/provider.ghz")
    assert rev["success"] is True
    assert rev["freshness"]["changes_since_scan"] == "unknown unless re-checked"
    assert rev["scope"]["observed_links_available"] is False
    assert rev["total"] == 1
    assert rev["reverse_dependencies"][0]["source_rel_path"] == "facade/panels.ghz"
    assert rev["reverse_dependencies"][0]["matched_shouts"][0]["user_name"] == "PanelThickness"

    # Inactive slot is declared, NOT predicted
    reads = query_project(query="declared_reads", project_root=str(proj), storage_root=data, file="facade/panels.ghz")
    ext_listen = reads["declared_reads"][0]
    assert len(ext_listen["declared_slots"]) == 2
    assert ext_listen["declared_slots"][1]["active"] is False
    assert ext_listen["predicted"]["target_rel_path"] == "site/provider.ghz"

    # Health diagnostics
    health = query_project(query="health", project_root=str(proj), storage_root=data)
    assert len(health["duplicate_content_hashes"]) == 1
    assert health["duplicate_content_hashes"][0]["files"] == ["site/provider.ghz", "site/provider_copy.ghz"]
    assert len(health["shared_inner_documents"]) == 2
    assert all(d["references"] == 2 for d in health["shared_inner_documents"])
    assert any(r["rel_path"] == "bad_v1.ghz" and r["code"] == "format_version_unsupported" for r in health["refused_files"])
    assert any(e["rel_path"] == "unreadable.ghz" and e["kind"] == "PermissionError" for e in health["error_files"])
    assert any(s["rel_path"] == "escaped.ghz" for s in health["outside_project_slots"])
    assert len(health["outside_trusted_root_slots"]) >= 2


def test_unchanged_consumer_bytes_recompute_predictions_and_impact_preview(tmp_path):
    proj = tmp_path / "proj"
    data = tmp_path / "data"

    # Consumer points to ./provider.ghz (not yet created), listening for "Alpha"
    cons_path = proj / "sub" / "consumer.ghz"
    _write_ghz(
        cons_path,
        [_build_blob(
            LISTEN_TYPE, 0, 1,
            obj_overrides={"DependencyIndex": h.int32("DependencyIndex", 0), "UserName": h.string("UserName", "Alpha")},
            obj_extra_items=[h.item("Dependency", h.FILEPATH, _filepath_bytes(None, (["."], "provider", ".ghz")), index=0)],
        )],
    )

    # Scan 1: missing provider
    s1 = scan_project(str(proj), storage_root=data)
    d1 = query_project(query="dependencies", project_root=str(proj), storage_root=data)["dependencies"][0]
    assert d1["match_status"] == "missing_target"

    # Impact preview adding/moving nonexistent provider doesn't mutate index; adding provider changes Scan 2 despite cache hit
    prov_path = proj / "sub" / "provider.ghz"
    _write_ghz(prov_path, [_build_blob(SHOUT_TYPE, 0, 2, obj_overrides={"UserName": h.string("UserName", "Alpha")})])
    s2 = scan_project(str(proj), storage_root=data)
    f2 = query_project(query="files", project_root=str(proj), storage_root=data, file="sub/consumer.ghz")["files"][0]
    assert f2["cache_hit"] is True  # consumer bytes unchanged!
    d2 = query_project(query="dependencies", project_root=str(proj), storage_root=data)["dependencies"][0]
    assert d2["match_status"] == "matched"
    assert d2["target_rel_path"] == "sub/provider.ghz"

    # Preview moving provider away -> breaks link
    imp_prov = query_project(query="impact_preview", project_root=str(proj), storage_root=data, file="sub/provider.ghz", new_path="other/provider.ghz")
    assert len(imp_prov["broken"]) == 1
    assert imp_prov["broken"][0]["source_rel_path"] == "sub/consumer.ghz"

    # Preview moving consumer into another folder without provider -> breaks link
    imp_cons = query_project(query="impact_preview", project_root=str(proj), storage_root=data, file="sub/consumer.ghz", new_path="elsewhere/consumer.ghz")
    assert len(imp_cons["broken"]) == 1

    # Rename Shout inside provider.ghz -> consumer still hits cache yet prediction flips to no_matching_shout
    _write_ghz(prov_path, [_build_blob(SHOUT_TYPE, 0, 2, obj_overrides={"UserName": h.string("UserName", "Beta")})])
    scan_project(str(proj), storage_root=data)
    d3 = query_project(query="dependencies", project_root=str(proj), storage_root=data)["dependencies"][0]
    assert d3["match_status"] == "no_matching_shout"
    del s1, s2


# --- MCP tools & shipped 231 example scan ---------------------------------------------------


def test_mcp_tools_dispatch_and_lean_gateway_without_rhino(tmp_path, monkeypatch):
    proj = tmp_path / "proj"
    data = tmp_path / "data"
    _write_ghz(proj / "a.ghz", [_build_blob(SHOUT_TYPE, 0, 1, obj_overrides={"UserName": h.string("UserName", "Sig")})])

    # Available in readonly profile
    assert {"gh2_project_scan", "gh2_project_query"} <= PUBLIC_READONLY_TOOL_NAMES

    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    # Unscanned refusal names gh2_project_scan
    ok, payload = _call_mcp_json("gh2_project_query", {"query": "summary", "project_root": str(proj), "storage_root": str(data)})
    assert ok is False and payload["error"] == "project_not_indexed"
    assert payload["next_call"]["tool"] == "gh2_project_scan"

    # Scan via MCP tool
    ok_s, scan_data = _call_mcp_json("gh2_project_scan", {"project_root": str(proj), "storage_root": str(data)})
    assert ok_s is True and scan_data["counts"]["shouts"] == 1

    # Invalid query / unknown argument refused cleanly (P1)
    ok_bad, bad_q = _call_mcp_json("gh2_project_query", {"query": "bogus", "project_root": str(proj), "storage_root": str(data)})
    assert ok_bad is False and bad_q["error"] == "invalid_query"
    ok_unk, unk = _call_mcp_json("gh2_project_scan", {"project_root": str(proj), "bogus": 1})
    assert ok_unk is False and unk["error"] == "unknown_arguments"

    # Call both tools through rook_tools_call under lean profile with no Rhino running
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    ok_lr, read_schema = _call_mcp_json("rook_tools_read", {"name": "gh2_project_query"})
    assert ok_lr is True and read_schema["domain"] == "gh2" and read_schema["readonly_safe"] is True
    ok_lc, q_data = _call_mcp_json("rook_tools_call", {
        "name": "gh2_project_query",
        "arguments": {"query": "published_names", "project_root": str(proj), "storage_root": str(data)},
    })
    assert ok_lc is True and q_data["published_names"][0]["user_name"] == "Sig"


def test_shipped_231_rhino9_examples_scan_cleanly(tmp_path):
    assert EXAMPLES_DIR.is_dir(), f"Missing Rhino 9.1 example dir: {EXAMPLES_DIR}"
    data = tmp_path / "data"
    res = scan_project(str(EXAMPLES_DIR), storage_root=data)
    assert res["counts"]["files_found"] == 231
    assert res["counts"]["files_indexed"] == 231
    assert res["counts"]["read"] == 230
    assert res["counts"]["refused"] == 1
    assert res["counts"]["error"] == 0
    assert res["counts"]["listens"] == 22
    assert res["counts"]["shouts"] == 16

    health = query_project(query="health", project_root=str(EXAMPLES_DIR), storage_root=data)
    assert health["refused_files"] == [{
        "rel_path": "Group.ghz",
        "code": "format_version_unsupported",
        "cause": "format version 1 is not supported",
    }]


def test_offline_index_project_id_confinement_size_refusal_and_walk_errors(tmp_path, monkeypatch):
    from rook.gh2_index import scanner

    proj = tmp_path / "proj"
    data = tmp_path / "data"
    _write_ghz(proj / "small.ghz", [_build_blob(SHOUT_TYPE, 0, 1, obj_overrides={"UserName": h.string("UserName", "S1")})])
    (proj / "oversized.ghz").write_bytes(b"X" * 2048)

    # Path traversal in project_id must fail cleanly
    for bad_id in ("../escape", "sub/proj", "a\\b", ".."):
        with pytest.raises(ValueError, match="Invalid project_id"):
            scan_project(str(proj), project_id=bad_id, storage_root=data)

    # Lower archive_bytes limit in contracts to verify pre-read archive_too_large refusal
    orig_load = scanner.load_contracts

    def small_limit_contracts():
        table, limits, rev = orig_load()
        patched = json.loads(json.dumps(limits))
        patched["limits"]["archive_bytes"]["value"] = 1024
        return table, patched, rev

    monkeypatch.setattr(scanner, "load_contracts", small_limit_contracts)

    # Inject a simulated walk OSError via os.walk onerror callback
    real_walk = os.walk

    def fake_walk(top, *, onerror=None, **_kw):
        if onerror is not None:
            onerror(PermissionError(13, "Access is denied", os.path.join(str(top), "restricted")))
        yield from real_walk(top)

    monkeypatch.setattr(scanner.os, "walk", fake_walk)

    res = scan_project(str(proj), project_id="safe-proj-1", storage_root=data)
    assert res["counts"]["files_found"] == 2
    assert res["counts"]["read"] == 1
    assert res["counts"]["refused"] == 1
    assert res["counts"]["walk_errors"] == 1
    assert res["scope"]["walk_complete"] is False

    files_q = query_project(query="files", project_id="safe-proj-1", status="refused", storage_root=data)
    assert files_q["files"][0]["rel_path"] == "oversized.ghz"
    assert files_q["files"][0]["refusal"]["code"] == "archive_too_large"
    assert files_q["scope"]["walk_complete"] is False
    assert files_q["scope"]["walk_errors_count"] == 1

    # Case-insensitive project_id lookup finds safe-proj-1 and blocks collision on another root
    files_ci = query_project(query="files", project_id="SAFE-PROJ-1", storage_root=data)
    assert files_ci["scope"]["project_id"] == "safe-proj-1"
    other_proj = tmp_path / "proj_other"
    other_proj.mkdir()
    with pytest.raises(ValueError, match="already bound"):
        scan_project(str(other_proj), project_id="SAFE-PROJ-1", storage_root=data)


def test_offline_index_nullable_active_slot_in_listen(tmp_path, monkeypatch):
    from rook.gh2_index import scanner

    proj = tmp_path / "null_slot_proj"
    data = tmp_path / "data_null"
    _write_ghz(proj / "c.ghz", [_build_blob(SHOUT_TYPE, 0, 1, obj_overrides={"UserName": h.string("UserName", "S1")})])

    orig_inspect = scanner.inspect_ghz_bytes if hasattr(scanner, "inspect_ghz_bytes") else None
    del orig_inspect

    # Call reader through a thin wrapper that strips active_slot on one listen declaration
    real_ensure = scanner.ensure_gh2_imports

    class NullSlotReader:
        def __init__(self, inner):
            self._inner = inner

        def inspect(self, raw, table, limits):
            raw_bytes = self._inner.inspect(raw, table, limits)
            parsed = json.loads(raw_bytes.decode("utf-8"))
            parsed.setdefault("declared", []).append({
                "kind": "listen",
                "doc": "",
                "index": 99,
                "type_id": "2c8d3072-7956-48e0-a502-6c75cb25f92f",
                "user_name": "NullSlotListener",
                "active_slot": None,
                "slots": [],
            })
            return json.dumps(parsed).encode("utf-8")

        def __getattr__(self, item):
            return getattr(self._inner, item)

    def wrapped_ensure():
        r, s = real_ensure()
        return NullSlotReader(r), s

    monkeypatch.setattr(scanner, "ensure_gh2_imports", wrapped_ensure)
    res = scan_project(str(proj), project_id="null-slot", storage_root=data)
    assert res["counts"]["listens"] == 1
    assert res["counts"]["predicted_links"] == 1

    reads = query_project(query="declared_reads", project_id="null-slot", storage_root=data)
    assert reads["declared_reads"][0]["active_slot"] is None
    links = query_project(query="dependencies", project_id="null-slot", storage_root=data)
    assert links["dependencies"][0]["active_slot"] is None
    assert links["dependencies"][0]["match_status"] == "no_provider"


def test_offline_index_interrupted_migration_recovery_and_exact_case_precedence(tmp_path):
    import sqlite3
    from rook.gh2_index.db import open_db
    from rook.gh2_index.storage import lookup_project, project_db_path, registry_file, resolve_data_dir

    data = tmp_path / "data_migr"
    proj_a = tmp_path / "proj_exact"
    proj_b = tmp_path / "proj_folded"
    proj_a.mkdir()
    proj_b.mkdir()

    # Legacy dual-case registry: case-only entry first, exact-case entry second
    data_dir = resolve_data_dir(data)
    data_dir.mkdir(parents=True, exist_ok=True)
    reg_file = registry_file(data_dir)
    reg_file.write_text(json.dumps({
        "projects": [
            {"project_id": "projone", "project_root": str(proj_b), "canonical_key": str(proj_b).lower()},
            {"project_id": "ProjOne", "project_root": str(proj_a), "canonical_key": str(proj_a).lower()},
        ]
    }), encoding="utf-8")
    hit_exact = lookup_project(project_id="ProjOne", storage_root=data)
    assert hit_exact is not None and hit_exact["project_id"] == "ProjOne"

    # Build a legacy DB simulating an interrupted v2->v3 rename where rows sit in declared_listens__migr
    dbp = project_db_path(data_dir, "ProjOne")
    dbp.parent.mkdir(parents=True, exist_ok=True)
    raw = sqlite3.connect(str(dbp))
    raw.execute(
        """CREATE TABLE scans (
            scan_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, project_root TEXT NOT NULL,
            scanned_at TEXT NOT NULL, machine TEXT NOT NULL, contract_revision TEXT NOT NULL,
            version_namespace TEXT NOT NULL, version_namespace_source TEXT NOT NULL,
            total_files_found INTEGER NOT NULL, total_files_indexed INTEGER NOT NULL,
            unlisted_count INTEGER NOT NULL, unlisted_by_reason_json TEXT NOT NULL,
            trusted_roots_status TEXT NOT NULL, trusted_roots_json TEXT NOT NULL)"""
    )
    raw.execute(
        """CREATE TABLE declared_listens__migr (
            scan_id TEXT NOT NULL, rel_path TEXT NOT NULL, doc_path TEXT NOT NULL,
            obj_index INTEGER NOT NULL, type_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            active_slot INTEGER, user_name TEXT, fallback_name TEXT, cluster_boundary INTEGER,
            PRIMARY KEY (scan_id, rel_path, doc_path, obj_index))"""
    )
    raw.execute(
        "INSERT INTO scans VALUES ('s1','ProjOne',?,'2026-12-08T00:00:00Z','m1','r1','ns','rook_default',1,1,0,'{}','unconfigured','[]')",
        (str(proj_a),),
    )
    raw.execute(
        "INSERT INTO declared_listens__migr VALUES ('s1','a.ghz','',0,'2c8d3072-7956-48e0-a502-6c75cb25f92f','inst-1',0,'HistListen',NULL,NULL)"
    )
    raw.commit()
    raw.close()

    conn = open_db(dbp)
    conn.close()

    reads_hist = query_project(query="declared_reads", project_id="ProjOne", storage_root=data)
    assert len(reads_hist["declared_reads"]) == 1
    assert reads_hist["declared_reads"][0]["user_name"] == "HistListen"
    assert reads_hist["scope"]["walk_complete"] is None
    assert reads_hist["scope"]["walk_errors_count"] is None

    # M5: Case-only ambiguous lookup without exact match or project_root refuses cleanly
    with pytest.raises(ValueError, match="Ambiguous project_id"):
        lookup_project(project_id="PROJONE", storage_root=data)
    amb_res = query_project(query="declared_reads", project_id="PROJONE", storage_root=data)
    assert amb_res["success"] is False
    assert amb_res["error"] == "ambiguous_project_id"


def test_v3_two_populated_table_recovery_and_v3_provenance_preserved(tmp_path: Path):
    import pytest
    from rook.gh2_index.db import open_db
    from rook.gh2_index.queries import query_project
    from rook.gh2_index.scanner import scan_project
    from rook.gh2_index.storage import get_or_register_project, project_db_path

    data = tmp_path / "data_v5_migr"
    proj = tmp_path / "proj_migr"
    proj.mkdir()
    reg_info = get_or_register_project(str(proj), project_id="v3proj", storage_root=data)

    # Simulate v2->v3 upgrade (scans has walk_errors_count=0/'[]' without walk_errors_recorded)
    # AND two populated tables: older scan s1 in __migr + newer scan s2 in base table
    dbp = Path(reg_info["db_path"])
    dbp.parent.mkdir(parents=True, exist_ok=True)
    raw = sqlite3.connect(str(dbp))
    raw.executescript(
        """
        CREATE TABLE scans (
            scan_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, project_root TEXT NOT NULL,
            scanned_at TEXT NOT NULL, machine TEXT NOT NULL, contract_revision TEXT NOT NULL,
            version_namespace TEXT NOT NULL, version_namespace_source TEXT NOT NULL,
            total_files_found INTEGER NOT NULL, total_files_indexed INTEGER NOT NULL,
            unlisted_count INTEGER NOT NULL, unlisted_by_reason_json TEXT NOT NULL,
            trusted_roots_status TEXT NOT NULL, trusted_roots_json TEXT NOT NULL,
            walk_errors_count INTEGER NOT NULL DEFAULT 0,
            walk_errors_json TEXT NOT NULL DEFAULT '[]'
        );
        CREATE TABLE declared_listens (
            scan_id TEXT NOT NULL, rel_path TEXT NOT NULL, doc_path TEXT NOT NULL,
            obj_index INTEGER NOT NULL, type_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            active_slot INTEGER, user_name TEXT, fallback_name TEXT, cluster_boundary INTEGER,
            PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
        );
        CREATE TABLE declared_listens__migr (
            scan_id TEXT NOT NULL, rel_path TEXT NOT NULL, doc_path TEXT NOT NULL,
            obj_index INTEGER NOT NULL, type_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            active_slot INTEGER, user_name TEXT, fallback_name TEXT, cluster_boundary INTEGER,
            PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
        );
        CREATE TABLE predicted_links (
            scan_id TEXT NOT NULL, source_rel_path TEXT NOT NULL, source_doc TEXT NOT NULL,
            source_index INTEGER NOT NULL, listener_name TEXT, active_slot INTEGER,
            basis TEXT NOT NULL, target_raw_path TEXT, target_rel_path TEXT,
            target_canonical_key TEXT, target_in_project INTEGER NOT NULL, target_exists INTEGER NOT NULL,
            target_trusted_contained INTEGER, target_trusted_reason TEXT,
            match_status TEXT NOT NULL, match_count INTEGER NOT NULL,
            matched_shouts_json TEXT NOT NULL, witness TEXT NOT NULL,
            PRIMARY KEY (scan_id, source_rel_path, source_doc, source_index)
        );
        CREATE TABLE predicted_links__migr (
            scan_id TEXT NOT NULL, source_rel_path TEXT NOT NULL, source_doc TEXT NOT NULL,
            source_index INTEGER NOT NULL, listener_name TEXT, active_slot INTEGER,
            basis TEXT NOT NULL, target_raw_path TEXT, target_rel_path TEXT,
            target_canonical_key TEXT, target_in_project INTEGER NOT NULL, target_exists INTEGER NOT NULL,
            target_trusted_contained INTEGER, target_trusted_reason TEXT,
            match_status TEXT NOT NULL, match_count INTEGER NOT NULL,
            matched_shouts_json TEXT NOT NULL, witness TEXT NOT NULL,
            PRIMARY KEY (scan_id, source_rel_path, source_doc, source_index)
        );
        """
    )
    raw.execute(
        "INSERT INTO scans VALUES ('s1','v3proj',?,'2026-12-08T00:00:00Z','m1','r1','ns','rook_default',1,1,0,'{}','unconfigured','[]',0,'[]')",
        (str(proj),),
    )
    raw.execute(
        "INSERT INTO scans VALUES ('s2','v3proj',?,'2026-12-08T01:00:00Z','m1','r1','ns','rook_default',1,1,0,'{}','unconfigured','[]',0,'[]')",
        (str(proj),),
    )
    raw.execute(
        "INSERT INTO declared_listens__migr VALUES ('s1','hist.ghz','',0,'t1','i1',NULL,'HistoricListen',NULL,NULL)"
    )
    raw.execute(
        "INSERT INTO declared_listens VALUES ('s2','recent.ghz','',0,'t1','i2',0,'RecentListen',NULL,NULL)"
    )
    raw.execute(
        "INSERT INTO predicted_links__migr VALUES ('s1','hist.ghz','',0,'HistoricListen',NULL,'none',NULL,NULL,NULL,0,0,NULL,NULL,'missing',0,'[]','w1')"
    )
    raw.execute(
        "INSERT INTO predicted_links VALUES ('s2','recent.ghz','',0,'RecentListen',0,'none',NULL,NULL,NULL,0,0,NULL,NULL,'missing',0,'[]','w2')"
    )
    raw.commit()
    raw.close()

    conn = open_db(dbp)
    try:
        listen_scans = {r["scan_id"] for r in conn.execute("SELECT scan_id FROM declared_listens").fetchall()}
        pred_scans = {r["scan_id"] for r in conn.execute("SELECT scan_id FROM predicted_links").fetchall()}
        assert listen_scans == {"s1", "s2"}
        assert pred_scans == {"s1", "s2"}
        assert conn.execute("SELECT 1 FROM sqlite_master WHERE name='declared_listens__migr'").fetchone() is None
        assert conn.execute("SELECT 1 FROM sqlite_master WHERE name='predicted_links__migr'").fetchone() is None
    finally:
        conn.close()

    # M6: v2->v3->v5 historical (0, '[]') scan still renders walk_complete=None until a real v5 scan runs
    v3_q = query_project(query="declared_reads", project_id="v3proj", storage_root=data)
    assert v3_q["scope"]["walk_complete"] is None
    assert v3_q["scope"]["walk_errors_count"] is None

    scan_project(str(proj), project_id="v3proj", storage_root=data)
    v5_q = query_project(query="declared_reads", project_id="v3proj", storage_root=data)
    assert v5_q["scope"]["walk_complete"] is True
    assert v5_q["scope"]["walk_errors_count"] == 0

    # Conflicting rows on the same PK must raise without dropping either table
    db_conflict = tmp_path / "conflict.sqlite"
    rc = sqlite3.connect(str(db_conflict))
    rc.executescript(
        """
        CREATE TABLE declared_listens (
            scan_id TEXT NOT NULL, rel_path TEXT NOT NULL, doc_path TEXT NOT NULL,
            obj_index INTEGER NOT NULL, type_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            active_slot INTEGER, user_name TEXT, fallback_name TEXT, cluster_boundary INTEGER,
            PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
        );
        CREATE TABLE declared_listens__migr (
            scan_id TEXT NOT NULL, rel_path TEXT NOT NULL, doc_path TEXT NOT NULL,
            obj_index INTEGER NOT NULL, type_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            active_slot INTEGER, user_name TEXT, fallback_name TEXT, cluster_boundary INTEGER,
            PRIMARY KEY (scan_id, rel_path, doc_path, obj_index)
        );
        INSERT INTO declared_listens VALUES ('s1','a.ghz','',0,'t1','i1',0,'BaseName',NULL,NULL);
        INSERT INTO declared_listens__migr VALUES ('s1','a.ghz','',0,'t1','i1',0,'MigrName',NULL,NULL);
        """
    )
    rc.commit()
    rc.close()
    with pytest.raises(RuntimeError, match="conflict"):
        open_db(db_conflict)
    check_c = sqlite3.connect(str(db_conflict))
    try:
        assert check_c.execute("SELECT user_name FROM declared_listens").fetchone()[0] == "BaseName"
        assert check_c.execute("SELECT user_name FROM declared_listens__migr").fetchone()[0] == "MigrName"
    finally:
        check_c.close()


def _build_legacy_dff_ghz_bytes() -> bytes:
    dff_type = "00000000-304f-4153-94ac-221a9195c40e"
    entries = (
        ("ActiveSlot", 2, (h.INT32, h.i32(1))),
        ("Attr.Bounds", 106, (-h.FLOAT32, h.i32(4) + bytes(16))),
        ("Attr.Pivot", 102, (-h.FLOAT32, h.i32(2) + bytes(8))),
        ("SourceA", 10, (h.STRING, h.text(r"C:\legacy\a.ghdata"))),
        ("SourceB", 10, (h.STRING, h.text("relative_b.ghdata"))),
    )
    bag_items = (
        [h.int32("Count", len(entries))]
        + [h.string("Key", k, index=i) for i, (k, _, _) in enumerate(entries)]
        + [h.int32("Typ", t, index=i) for i, (_, t, _) in enumerate(entries)]
        + [h.item("Val", v[0], v[1], index=i) for i, (_, _, v) in enumerate(entries)]
    )
    custom_values = h.node("CustomValues", sorted(bag_items, key=h._item_key), [])
    nomen = h.node(
        "Nomen",
        sorted(
            [
                h.string("Chapter", "Params"),
                h.string("Info", "Load the contents of a Grasshopper data file."),
                h.string("Name", "Data From File"),
                h.int32("Rank", 0),
                h.string("Section", "Util"),
                h.int32("Slot", 0),
                h.guid_item("__ioid", "00000000-0000-0000-0000-000000000000"),
            ],
            key=h._item_key,
        ),
        [],
    )
    parameters = h.node(
        "Parameters",
        sorted([h.int32("MetaMixingBehaviour", 0), h.guid_item("__ioid", "00000000-0000-0000-0000-000000000000")], key=h._item_key),
        [h.node("in", [h.int32("n", 0)], []), h.node("out", [h.int32("n", 0)], [])],
    )
    dff_obj = h.obj(dff_type, h.instance(7), [h.int32("Threading", 0)], [custom_values, nomen, parameters])
    dff_blob = h.blob(
        0,
        dff_obj,
        [
            h.string("kind", "Grasshopper2.Components.Standard.DataFromFile"),
            h.string("name", "Data From File"),
            h.guid_item("pId", "00000000-390c-4df5-8778-eca7227dc7cb"),
            h.string("pName", "Grasshopper"),
        ],
    )
    return h.ghz(h.document([dff_blob]))


def test_legacy_dff_parity_and_stale_refusal_cache_invalidation(tmp_path: Path):
    import hashlib
    import subprocess
    from rook.gh2_index.contracts import ensure_gh2_imports, load_contracts
    from rook.gh2_index.storage import project_db_path

    reader, _ = ensure_gh2_imports()
    table, limits, rev_key = load_contracts()
    assert table["revision"] == "5"
    assert rev_key.startswith("table:5:")

    raw = _build_legacy_dff_ghz_bytes()
    py_bytes = reader.inspect(raw, table, limits)
    parsed = json.loads(py_bytes.decode("utf-8"))
    assert parsed["declared"][0]["active_slot"] == 1
    assert parsed["declared"][0]["slots"] == [
        {"path": r"C:\legacy\a.ghdata", "slot": 0},
        {"path": "relative_b.ghdata", "slot": 1},
    ]

    cli_exe = _GH2_DIR / "reader-cs" / "Rook.Gh2.Reader.Cli" / "bin" / "Release" / "net8.0" / "Rook.Gh2.Reader.Cli.exe"
    if cli_exe.is_file():
        probe = tmp_path / "legacy_probe.ghz"
        probe.write_bytes(raw)
        cs_out = subprocess.check_output(
            [
                str(cli_exe),
                "inspect",
                str(probe),
                "--table",
                str(_GH2_DIR / "contracts" / "examined-types-table.json"),
                "--limits",
                str(_GH2_DIR / "contracts" / "limits.json"),
            ]
        )
        assert cs_out == py_bytes

    # Pre-seed old unhashed revision refusal cache row (as from v6 table:4) and verify ordinary rescan misses cache
    proj = tmp_path / "legacy_proj"
    proj.mkdir()
    (proj / "legacy.ghz").write_bytes(raw)
    data = tmp_path / "storage"
    db_path = project_db_path(data, "legacy_proj_id")
    db_path.parent.mkdir(parents=True, exist_ok=True)
    c = open_db(db_path)
    try:
        c.execute(
            """
            INSERT INTO inspection_cache (
                content_sha256, contract_revision, status, inspection_json,
                refusal_code, refusal_cause, cached_at
            ) VALUES (?, ?, 'refused', NULL, 'examined_field_unexpected', 'old table:4 refusal', '2026-01-01T00:00:00Z')
            """,
            (hashlib.sha256(raw).hexdigest(), "table:4|limits:2|schema:rook.gh2.inspection/2"),
        )
        c.commit()
    finally:
        c.close()

    res = scan_project(str(proj), project_id="legacy_proj_id", storage_root=data, force_reindex=False)
    assert res["counts"]["cache_hits"] == 0
    assert res["counts"]["read"] == 1
    assert res["counts"]["refused"] == 0
    assert res["counts"]["other_io"] == 1
    assert res["contract_revision"] == rev_key
    c_verify = open_db(db_path)
    try:
        rows = c_verify.execute(
            "SELECT kind, payload_json FROM declared_other_io WHERE scan_id = ?",
            (res["scan_id"],),
        ).fetchall()
        assert len(rows) == 1
        assert rows[0]["kind"] == "data_from_file"
        payload = json.loads(rows[0]["payload_json"])
        assert payload["active_slot"] == 1
        assert payload["slots"] == [
            {"path": r"C:\legacy\a.ghdata", "slot": 0},
            {"path": "relative_b.ghdata", "slot": 1},
        ]
    finally:
        c_verify.close()


def test_mcp_gh2_project_scan_and_query_run_via_to_thread(monkeypatch):
    import asyncio
    import threading
    from rook import server
    import rook.gh2_index as gh2_index

    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    recorded_threads: list[tuple[str, bool]] = []

    async def exercise():
        loop_thread_id = threading.get_ident()

        def fake_scan(**kwargs):
            recorded_threads.append(("scan", threading.get_ident() != loop_thread_id))
            return {"project_id": "p", "counts": {"read": 0}}

        def fake_query(**kwargs):
            recorded_threads.append(("query", threading.get_ident() != loop_thread_id))
            return {"success": True, "matches": []}

        monkeypatch.setattr(gh2_index, "scan_project", fake_scan)
        monkeypatch.setattr(gh2_index, "query_project", fake_query)

        scan_res = await server.call_tool("gh2_project_scan", {"project_root": "."})
        query_res = await server.call_tool("gh2_project_query", {"query": "Shout", "project_root": "."})
        return scan_res, query_res

    scan_res, query_res = asyncio.run(exercise())
    assert json.loads(scan_res[0].text)["project_id"] == "p"
    assert json.loads(query_res[0].text)["matches"] == []
    assert recorded_threads == [("scan", True), ("query", True)]
