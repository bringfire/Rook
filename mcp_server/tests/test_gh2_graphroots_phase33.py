"""Phase 3.3 tests: offline .ghz topology extraction C#/Python parity & Schema v2 mapping."""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
from pathlib import Path
from unittest.mock import patch

import pytest

from rook import server, targeting
from rook.gh2_graphroots import offline_adapter, validator


def _repo_root() -> Path:
    return Path(__file__).resolve().parents[2]


def test_csharp_and_python_extract_topology_byte_identical_on_phase30_fixtures():
    root = _repo_root()
    lim_path = root / "gh2" / "contracts" / "limits.json"
    tbl_path = root / "gh2" / "contracts" / "examined-types-table.json"
    cli_dll = root / "gh2" / "reader-cs" / "Rook.Gh2.Reader.Cli" / "bin" / "Debug" / "net8.0" / "Rook.Gh2.Reader.Cli.dll"

    topo_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_topology.ghz"
    shared_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_shared_clusters.ghz"
    assert cli_dll.is_file(), f"Missing built CLI: {cli_dll}"
    assert topo_ghz.is_file(), f"Missing required fixture: {topo_ghz}"
    assert shared_ghz.is_file(), f"Missing required fixture: {shared_ghz}"

    reader_py_dir = str(root / "gh2" / "reader-py")
    if reader_py_dir not in sys.path:
        sys.path.insert(0, reader_py_dir)
    import rook_gh2_reader  # noqa: PLC0415

    lim = json.loads(lim_path.read_text(encoding="utf-8"))
    tbl = json.loads(tbl_path.read_text(encoding="utf-8"))

    for ghz_path in (topo_ghz, shared_ghz):
        py_bytes = rook_gh2_reader.extract_topology(ghz_path, tbl, lim)
        proc = subprocess.run(
            ["dotnet", str(cli_dll), "topology", str(ghz_path), "--table", str(tbl_path), "--limits", str(lim_path)],
            capture_output=True,
            check=False,
        )
        assert proc.returncode == 0, proc.stderr.decode("utf-8", errors="replace")
        assert py_bytes == proc.stdout


def test_offline_reproducible_archive_fields_match_phase30_reopened_live_report():
    root = _repo_root()
    topo_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_topology.ghz"
    shared_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_shared_clusters.ghz"
    report_path = root / "artifacts" / "rhino9-gh2" / "phase_3" / "phase-3-0-report.json"
    assert topo_ghz.is_file() and shared_ghz.is_file()
    assert report_path.is_file(), f"Missing Phase 3.0 report: {report_path}"

    report = json.loads(report_path.read_text(encoding="utf-8"))

    # 1. Topology fixture vs phase-3-0-report.json
    res_topo = offline_adapter.extract_ghz_snapshot(topo_ghz, include_extensions=True)
    snap = res_topo["snapshot"]
    validator.ImportSnapshotValidator.validate(snap)

    assert len(snap["documents"]) == 1
    assert len(snap["nodes"]) == report["fixtureA"]["postObjectCount"] == 14
    assert len(snap["edges"]) == report["fixtureA"]["postWireCount"] == 4

    root_doc = snap["documents"][0]
    assert root_doc["extensions"]["gh2.extractionSource"] == "offline_ghz"
    assert root_doc["extensions"]["gh2.versionBasis"] == "file_bytes"
    assert root_doc["extensions"]["gh2.fileSha256"] == hashlib.sha256(topo_ghz.read_bytes()).hexdigest()

    # Multi-wire order on Addition Value A port matches SliderA then SliderB
    add_info = report["fixtureA"]["addObjPost"]
    add_id = add_info["instanceId"]
    val_a_id = add_info["inputs"][0]["paramId"]
    val_a_port = next(p for p in snap["ports"] if p["portId"] == val_a_id)
    assert val_a_port["direction"] == "In"
    assert val_a_port["access"] == "tree"
    val_a_mods = json.loads(val_a_port["extensions"]["gh2.modifiersJson"])
    assert val_a_mods["flatten"] is True
    assert val_a_mods["expressionText"] == "x * 2"

    incoming_to_add = [e for e in snap["edges"] if e["targetPortId"] == val_a_id]
    expected_multi_sources = [w["sourceParamId"] for w in report["fixtureA"]["postMultiWiresTargetAdd"]]
    assert [e["sourcePortId"] for e in incoming_to_add] == expected_multi_sources
    assert [e["extensions"]["gh2.wireOrder"] for e in incoming_to_add] == [0.0, 1.0]

    # Group membership matches ProbeGroup
    grp_info = report["fixtureA"]["groupPost"][0]
    members = {m["memberNodeId"] for m in snap["groupMemberships"] if m["groupNodeId"] == grp_info["instanceId"]}
    assert members == set(grp_info["memberIds"])

    # Scripts decoded with Base64 source + normalized language
    scripts = [n for n in snap["nodes"] if n.get("source")]
    assert len(scripts) == 2
    assert {n["language"] for n in scripts} == {"python", "csharp"}
    assert any("OutVal = float(InVal) + 1.0" in n["source"] for n in scripts)
    assert any("OutStr = InNum.ToString();" in n["source"] for n in scripts)

    # Rhino reference GUID extracted cleanly from CurveParameter + locked/hidden polarity
    curve_node = next(n for n in snap["nodes"] if "4a33f054-6ad0-4d72-a77e-b4a96648a1b4" in (n.get("extensions", {}).get("gh2.rhinoReferenceIds") or []))
    assert curve_node["extensions"]["gh2.hidden"] is True
    toggle_node = next(n for n in snap["nodes"] if n["nodeId"] == "1acc37c8-bb32-4d1e-b89c-a3395f8f557b")
    assert toggle_node["locked"] is True
    add_node = next(n for n in snap["nodes"] if n["nodeId"] == add_id)
    assert add_node["locked"] is False

    # 2. Shared clusters fixture: BOTH Cluster nodes share one child Document & VersionId + map boundary mediators
    res_shared = offline_adapter.extract_ghz_snapshot(shared_ghz, include_extensions=True)
    snap_sh = res_shared["snapshot"]
    validator.ImportSnapshotValidator.validate(snap_sh)
    assert len(snap_sh["documents"]) == 2
    child_doc = next(d for d in snap_sh["documents"] if d.get("isNested") is True)
    cluster_nodes = [n for n in snap_sh["nodes"] if n["kind"] == "Cluster"]
    assert len(cluster_nodes) == 2
    assert all(n["extensions"]["gh.clusterVersionId"] == child_doc["versionId"] for n in cluster_nodes)
    assert len({n["extensions"]["gh.clusterParamMap"] for n in cluster_nodes}) == 2
    # Boundary edges carry gh.clusterSourcePortId / gh.clusterTargetPortId
    assert any("gh.clusterTargetPortId" in (e.get("extensions") or {}) for e in snap_sh["edges"])
    assert any("gh.clusterSourcePortId" in (e.get("extensions") or {}) for e in snap_sh["edges"])


def test_offline_mapper_resolves_both_parent_shared_clusters_and_keeps_cluster_version_without_ext():
    sample_topo = {
        "archive": {"format_version": 2, "sha256": "deadbeef", "size": 100},
        "documents": [
            {
                "doc": "",
                "inner_hash": None,
                "is_nested": False,
                "objects": [
                    {
                        "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {}, "stored": True},
                        "group": None, "hidden": False, "id": "aaaaaaaa-0000-0000-0000-000000000001", "kind": "Cluster",
                        "listen": None, "locked": False, "name": "Cluster", "nick_name": "SharedC", "pivot_hex": ["00002041", "00004041"],
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [], "script": None, "shout": None,
                        "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": None,
                    },
                    {
                        "blob_index": 1, "blob_kind": "component", "cluster": {"inner_doc": "/1", "inner_hash": "22222222-2222-2222-2222-222222222222", "param_map": {}, "stored": True},
                        "group": None, "hidden": False, "id": "aaaaaaaa-0000-0000-0000-000000000002", "kind": "Cluster",
                        "listen": None, "locked": False, "name": "Cluster", "nick_name": "Outer1", "pivot_hex": None,
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [], "script": None, "shout": None,
                        "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": None,
                    },
                    {
                        "blob_index": 2, "blob_kind": "component", "cluster": {"inner_doc": "/2", "inner_hash": "33333333-3333-3333-3333-333333333333", "param_map": {}, "stored": True},
                        "group": None, "hidden": False, "id": "aaaaaaaa-0000-0000-0000-000000000003", "kind": "Cluster",
                        "listen": None, "locked": False, "name": "Cluster", "nick_name": "Outer2", "pivot_hex": None,
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [], "script": None, "shout": None,
                        "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": None,
                    },
                ],
                "wires": [],
            },
            {
                "doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "is_nested": True,
                "objects": [
                    {
                        "blob_index": 0, "blob_kind": "parameter", "cluster": None, "group": None, "hidden": False,
                        "id": "bbbbbbbb-0000-0000-0000-000000000001", "kind": "Parameter", "listen": None, "locked": False,
                        "name": "Number", "nick_name": "X", "pivot_hex": None,
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [{"access": "item", "cluster_mediator_id": None, "direction": "Out", "input_ids": [], "modifiers": None, "name": "X", "output_ids": [], "port_id": "bbbbbbbb-0000-0000-0000-000000000001", "rhino_ref_ids": []}],
                        "script": None, "shout": None,
                        "type_id": "00000000-1111-1111-1111-111111111111", "type_name": "Grasshopper2.Parameters.Standard.NumberParameter", "widget": None,
                    },
                ],
                "wires": [],
            },
            {
                "doc": "/1", "inner_hash": "22222222-2222-2222-2222-222222222222", "is_nested": True,
                "objects": [
                    {
                        "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {"cccccccc-0000-0000-0000-000000000001": "dddddddd-0000-0000-0000-000000000001"}, "stored": False},
                        "group": None, "hidden": False, "id": "cccccccc-0000-0000-0000-000000000010", "kind": "Cluster",
                        "listen": None, "locked": False, "name": "Cluster", "nick_name": None, "pivot_hex": None,
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [], "script": None, "shout": None,
                        "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": None,
                    },
                ],
                "wires": [],
            },
            {
                "doc": "/2", "inner_hash": "33333333-3333-3333-3333-333333333333", "is_nested": True,
                "objects": [
                    {
                        "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {"eeeeeeee-0000-0000-0000-000000000001": "dddddddd-0000-0000-0000-000000000001"}, "stored": False},
                        "group": None, "hidden": False, "id": "eeeeeeee-0000-0000-0000-000000000020", "kind": "Cluster",
                        "listen": None, "locked": False, "name": "Cluster", "nick_name": None, "pivot_hex": None,
                        "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                        "ports": [], "script": None, "shout": None,
                        "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": None,
                    },
                ],
                "wires": [],
            },
        ],
        "plugins": [{"core": True, "id": "00000000-390c-4df5-8778-eca7227dc7cb", "name": "Grasshopper", "object_type_ids": [], "version": "9.1.26315.13001"}],
        "schema": "rook.gh2.topology/1",
    }

    snap = offline_adapter.map_topology_to_snapshot(
        json.dumps(sample_topo).encode("utf-8"),
        b"sample-ghz-bytes",
        include_extensions=False,
    )
    assert len(snap["documents"]) == 4
    shared_doc = snap["documents"][1]
    assert len([n for n in snap["nests"] if n["childVersionId"] == shared_doc["versionId"]]) == 3
    for cl in [n for n in snap["nodes"] if n["kind"] == "Cluster"]:
        assert cl["extensions"]["gh.clusterVersionId"]


@pytest.mark.asyncio
async def test_mcp_offline_snapshot_and_push_end_to_end_zero_rhino(monkeypatch, tmp_path):
    root = _repo_root()
    topo_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_topology.ghz"
    assert topo_ghz.is_file(), f"Missing required fixture: {topo_ghz}"

    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(tmp_path / "data"))

    # Copy fixture under tmp_path and test with zero Rhino instances
    out_json = tmp_path / "out" / "exported_snapshot.json"
    with patch("rook.targeting.discover_instances", return_value=[]):
        # 1. readonly allows gh2_graphroots_snapshot(path=...)
        monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
        raw_snap = await server.call_tool("gh2_graphroots_snapshot", {"path": str(topo_ghz)})
        snap_data = json.loads(raw_snap[0].text)
        assert snap_data["extractionSource"] == "offline_ghz"
        assert snap_data["versionBasis"] == "file_bytes"
        assert len(snap_data["snapshot"]["nodes"]) == 14

        # 2. readonly blocks gh2_graphroots_push(path=..., output_path=...)
        raw_blk = await server.call_tool("gh2_graphroots_push", {"path": str(topo_ghz), "output_path": str(out_json)})
        assert json.loads(raw_blk[0].text.removeprefix("Error: "))["code"] == "tool_profile_blocked"

        # 3. full exports offline snapshot to disk with zero network calls
        monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
        raw_push = await server.call_tool("gh2_graphroots_push", {"path": str(topo_ghz), "output_path": str(out_json)})
        push_data = json.loads(raw_push[0].text)
        assert push_data["sourceKind"] == "offline_ghz"
        assert push_data["fileResult"]["ok"] is True
        assert push_data["graphqlResult"] is None
        written = json.loads(out_json.read_text(encoding="utf-8"))
        validator.ImportSnapshotValidator.validate(written)


@pytest.mark.asyncio
async def test_offline_adapter_refuses_oversized_ghz_before_unbounded_read(monkeypatch, tmp_path):
    from unittest.mock import patch
    from rook import server

    oversized = tmp_path / "oversized.ghz"
    oversized.write_bytes(b"PK\x03\x04" + b"\x00" * 256)

    orig_load = offline_adapter.load_contracts
    monkeypatch.setattr(
        offline_adapter,
        "load_contracts",
        lambda: (orig_load()[0], {**orig_load()[1], "archive_bytes": 64}, orig_load()[2]),
    )

    with patch("rook.targeting.discover_instances", return_value=[]):
        raw_err = await server.call_tool("gh2_graphroots_snapshot", {"path": str(oversized)})
        err = json.loads(raw_err[0].text.removeprefix("Error: "))
        assert err["error"] == "ghz_reader_refused"
        assert err["refusalCode"] == "work_limit_exceeded"


def test_offline_shared_cluster_version_id_matches_portable_hasher():
    root = _repo_root()
    shared_ghz = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures" / "phase3_shared_clusters.ghz"
    assert shared_ghz.is_file()

    res = offline_adapter.extract_ghz_snapshot(shared_ghz, include_extensions=True)
    snap_with_ext = res["snapshot"]
    res_no_ext = offline_adapter.extract_ghz_snapshot(shared_ghz, include_extensions=False)
    snap_no_ext = res_no_ext["snapshot"]

    child_with = next(d for d in snap_with_ext["documents"] if d.get("isNested") is True)
    child_no = next(d for d in snap_no_ext["documents"] if d.get("isNested") is True)
    assert child_with["versionId"] == child_no["versionId"]
    assert child_with["documentId"] == child_with["versionId"]
    clusters = [n for n in snap_with_ext["nodes"] if n["kind"] == "Cluster"]
    assert len(clusters) == 2
    assert {c["extensions"]["gh.clusterVersionId"] for c in clusters} == {child_with["versionId"]}


def test_offline_nested_child_nick_name_and_modifier_change_version_id_and_clones_dedup():
    def _build_topo(child_nick: str, *, grafted: bool = False) -> bytes:
        mods = (
            {
                "graft": True,
                "flatten": False,
                "simplify": False,
                "reverse": False,
                "remove_nulls": False,
                "remove_empty_twigs": False,
                "remove_invalid_items": False,
                "sort": False,
                "expression_enabled": False,
                "expression_text": None,
            }
            if grafted
            else None
        )
        return json.dumps(
            {
                "schema": "rook.gh2.topology/1",
                "archive": {"format_version": 2, "sha256": "deadbeef", "size": 100},
                "documents": [
                    {
                        "doc": "",
                        "inner_hash": None,
                        "is_nested": False,
                        "objects": [
                            {
                                "blob_index": 0,
                                "blob_kind": "component",
                                "id": "aaaaaaaa-0000-0000-0000-000000000001",
                                "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d",
                                "type_name": "Grasshopper2.Components.Standard.Cluster",
                                "kind": "Cluster",
                                "name": "Cluster",
                                "nick_name": "C1",
                                "locked": False,
                                "hidden": False,
                                "ports": [],
                                "group": None,
                                "script": None,
                                "widget": None,
                                "listen": None,
                                "shout": None,
                                "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "stored": True, "param_map": {}},
                            },
                            {
                                "blob_index": 1,
                                "blob_kind": "component",
                                "id": "aaaaaaaa-0000-0000-0000-000000000002",
                                "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d",
                                "type_name": "Grasshopper2.Components.Standard.Cluster",
                                "kind": "Cluster",
                                "name": "Cluster",
                                "nick_name": "C2",
                                "locked": False,
                                "hidden": False,
                                "ports": [],
                                "group": None,
                                "script": None,
                                "widget": None,
                                "listen": None,
                                "shout": None,
                                "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "stored": False, "param_map": {}},
                            },
                        ],
                        "wires": [],
                    },
                    {
                        "doc": "/0",
                        "inner_hash": "11111111-1111-1111-1111-111111111111",
                        "is_nested": True,
                        "objects": [
                            {
                                "blob_index": 0,
                                "blob_kind": "parameter",
                                "id": "bbbbbbbb-0000-0000-0000-000000000001",
                                "type_id": "00000000-1111-1111-1111-111111111111",
                                "type_name": "Grasshopper2.Parameters.Standard.NumberParameter",
                                "kind": "Parameter",
                                "name": "Number",
                                "nick_name": child_nick,
                                "locked": False,
                                "hidden": False,
                                "ports": [
                                    {
                                        "port_id": "bbbbbbbb-0000-0000-0000-000000000001",
                                        "direction": "Out",
                                        "access": "item",
                                        "name": child_nick,
                                        "cluster_mediator_id": None,
                                        "input_ids": [],
                                        "output_ids": [],
                                        "modifiers": mods,
                                        "rhino_ref_ids": [],
                                    }
                                ],
                                "cluster": None,
                                "group": None,
                                "script": None,
                                "widget": None,
                                "listen": None,
                                "shout": None,
                            }
                        ],
                        "wires": [],
                    },
                ],
                "plugins": [],
            }
        ).encode("utf-8")

    snap_base = offline_adapter.map_topology_to_snapshot(_build_topo("InnerNum"), b"123")
    snap_ren = offline_adapter.map_topology_to_snapshot(_build_topo("RenamedMediator"), b"123")
    snap_mod = offline_adapter.map_topology_to_snapshot(_build_topo("InnerNum", grafted=True), b"123")

    assert len(snap_base["documents"]) == 2
    base_child = snap_base["documents"][1]["versionId"]
    assert len({n["extensions"]["gh.clusterVersionId"] for n in snap_base["nodes"] if n["kind"] == "Cluster"}) == 1
    assert snap_ren["documents"][1]["versionId"] != base_child
    assert snap_mod["documents"][1]["versionId"] != base_child
    assert snap_ren["documents"][1]["versionId"] != snap_mod["documents"][1]["versionId"]
