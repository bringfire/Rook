"""Tests for universal per-call `session` projection, `shared_client` guardrails,
MCP 1.30.0 wire precedence, and PID-scoped GH session recording.
"""

from __future__ import annotations

import asyncio
import gc
import json
import os
import sys
import weakref
from pathlib import Path
from unittest.mock import AsyncMock, patch

import pytest
from mcp import types as mcp_types

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from rook import bridge, server, targeting
from rook.learning.gh_session_history import GHSessionRecorder, GHToolResult

HOST_GEN = "11111111-1111-1111-1111-111111111111"


def test_projection_caches_are_released_on_document_change():
    from rook.scene import scene_graph
    from rook.scene.containment_refinement import get_containment_refiner
    from rook.scene.exact_projection import get_exact_projector

    scene_graph.reset_scene_graphs_for_tests()
    try:
        with scene_graph.scene_document_scope(HOST_GEN, 1):
            old = weakref.ref(scene_graph.get_scene_graph())
            assert get_exact_projector() is get_exact_projector(old())
            assert get_containment_refiner() is get_containment_refiner(old())
        with scene_graph.scene_document_scope(HOST_GEN, 2):
            gc.collect()
            assert old() is None
    finally:
        scene_graph.reset_scene_graphs_for_tests()


@pytest.fixture(autouse=True)
def _reset_state(monkeypatch):
    targeting.reset_targeting_state_for_tests()
    server._reset_capability_index_cache()
    monkeypatch.delenv("ROOK_MCP_TARGET_MODE", raising=False)
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.delenv("ROOK_MCP_TARGET_HOST_GENERATION_ID", raising=False)
    monkeypatch.delenv("ROOK_MCP_TARGET_PROCESS_ID", raising=False)
    monkeypatch.delenv("ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER", raising=False)
    yield
    targeting.reset_targeting_state_for_tests()
    server._reset_capability_index_cache()


def _inst(port: int, pid: int, name: str = "Doc.3dm", plugin_type: str = "native") -> dict:
    return {
        "host": "127.0.0.1",
        "port": port,
        "processId": pid,
        "pluginType": plugin_type,
        "documentName": name,
        "hostGenerationId": HOST_GEN,
    }


async def _wire_call(name: str, arguments: dict | None = None):
    handler = server.mcp.request_handlers[mcp_types.CallToolRequest]
    req = mcp_types.CallToolRequest(
        params=mcp_types.CallToolRequestParams(name=name, arguments=arguments)
    )
    return (await handler(req)).root


@pytest.mark.asyncio
async def test_session_schema_projected_only_onto_rhino_routed_tools(monkeypatch):
    tools = {tool.name: tool for tool in await server.list_tools()}

    # Rhino-routed tools receive optional `session`
    for routed in ("rhino_layers", "rhino_execute", "gh_snapshot", "gh_canvas_zoom", "gh_session_note", "gh_session_end"):
        schema = tools[routed].inputSchema
        assert "session" in schema["properties"], routed
        assert schema["properties"]["session"]["type"] == "string"
        assert "session" not in (schema.get("required") or [])

    # Non-routed tools do NOT gain `session`
    for non_routed in ("knowledge_query", "rhino_sessions", "rhino_instances"):
        assert "session" not in (tools[non_routed].inputSchema.get("properties") or {})

    # Bespoke `session` tools keep their original constraints (required or minLength)
    assert "session" in (tools["rhino_session_capabilities"].inputSchema.get("required") or [])
    assert tools["speckle_publish"].inputSchema["properties"]["session"] == {"type": "string", "minLength": 1}
    assert "session" in tools["gh2_provenance"].inputSchema["properties"]

    # Panel-locked suppresses newly projected `session`
    targeting.reset_targeting_state_for_tests()
    targeting.initialize_from_environment({
        "ROOK_MCP_TARGET_MODE": "panel_locked",
        "ROOK_MCP_TARGET_HOST_GENERATION_ID": HOST_GEN,
        "ROOK_MCP_TARGET_PROCESS_ID": "7101",
        "ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER": "42",
    })
    locked_tools = {tool.name: tool for tool in await server.list_tools()}
    assert "session" not in locked_tools["rhino_layers"].inputSchema["properties"]


@pytest.mark.asyncio
async def test_gh_canvas_zoom_rejects_session_only_without_zoom_or_center():
    direct = await server.call_tool("gh_canvas_zoom", {"session": "rhino-7101"})
    assert "invalid_arguments" in direct[0].text
    assert "zoom" in direct[0].text

    wire = await _wire_call("gh_canvas_zoom", {"session": "rhino-7101"})
    assert wire.isError is True
    assert wire.structuredContent["data"]["error"] == "invalid_arguments"


@pytest.mark.asyncio
async def test_wire_call_precedence_and_capability_index_cache_across_mode_switches(monkeypatch):
    # Start in default mode, warm SDK tool cache & capability index
    await server.mcp._get_cached_tool_definition("rook_tools_call")
    await server.call_tool("rook_tools_read", {"name": "rhino_layers"})

    # Switch to shared_client + lean
    targeting.reset_targeting_state_for_tests()
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "shared_client")
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")

    # Hidden binding tool called directly on the wire -> reaches call_tool() -> shared_client_stateless_mode
    wire_hidden = await _wire_call("rhino_set_active_instance", {"match": "Foo"})
    assert wire_hidden.isError is True
    assert wire_hidden.structuredContent["data"]["error"] == "shared_client_stateless_mode"

    # Gateway read & call reflect `session` and hidden tool
    rec = await server.call_tool("rook_tools_read", {"name": "rhino_layers"})
    assert '"session"' in rec[0].text

    # Outer `session` rejected on both wire and direct call_tool with nested guidance
    wire_outer = await _wire_call("rook_tools_call", {"name": "rhino_layers", "session": "rhino-7101"})
    assert wire_outer.isError is True
    assert wire_outer.structuredContent["data"]["error"] == "invalid_arguments"
    assert "arguments" in wire_outer.structuredContent["data"]["fields"][0]

    # Explicit `"arguments": null` rejected identically on wire and direct call_tool (omitted `{}` still works)
    wire_null = await _wire_call("rook_tools_call", {"name": "rhino_instances", "arguments": None})
    direct_null = await server.call_tool("rook_tools_call", {"name": "rhino_instances", "arguments": None})
    assert wire_null.isError is True
    assert wire_null.structuredContent["data"]["error"] == "invalid_arguments"
    assert "invalid_arguments" in direct_null[0].text

    # Under readonly wall: containment -> readonly takes precedence over outer `session` AND hidden tool
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    wire_ro_outer = await _wire_call("rook_tools_call", {"name": "rhino_create", "session": "rhino-7101"})
    assert wire_ro_outer.isError is True
    assert wire_ro_outer.structuredContent["data"]["code"] == "tool_profile_blocked"

    wire_ro_hidden = await _wire_call("rhino_set_active_instance", {"match": "Foo"})
    assert wire_ro_hidden.isError is True
    assert wire_ro_hidden.structuredContent["data"]["code"] == "tool_profile_blocked"

    wire_ro_meta_hidden = await _wire_call("rook_tools_call", {"name": "rhino_set_active_instance", "arguments": {"match": "Foo"}})
    assert wire_ro_meta_hidden.isError is True
    assert wire_ro_meta_hidden.structuredContent["data"]["code"] == "tool_profile_blocked"


@pytest.mark.asyncio
async def test_gateway_union_types_and_minlength_for_gh2_and_speckle(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    # gh2_inspect_output param_name_or_index accepts int 0 without TypeError
    with patch.object(server, "call_tool", new_callable=AsyncMock) as mock_call:
        mock_call.return_value = [mcp_types.TextContent(type="text", text='{"ok": true}')]
        # Re-enter _handle_meta_tool directly so mock_call captures after validate_arguments
        res_int = await server._handle_meta_tool(
            "rook_tools_call",
            {"name": "gh2_inspect_output", "arguments": {"object_id": "abc", "param_name_or_index": 0}},
            server.Profile.LEAN,
        )
        assert not res_int[0].text.startswith("Error: ")
        mock_call.assert_awaited_once()

    # speckle_publish empty session fails minLength via gateway validation
    res_empty = await server.call_tool(
        "rook_tools_call",
        {
            "name": "speckle_publish",
            "arguments": {"project_id": "p", "model_id": "m", "session": ""},
        },
    )
    assert "invalid_arguments" in res_empty[0].text
    assert "minLength" in res_empty[0].text


@pytest.mark.asyncio
async def test_shared_client_routing_instances_and_async_concurrency(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "shared_client")
    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        _inst(9950, 7101, "Hallway.3dm"),
        _inst(9951, 7102, "Culver.3dm"),
        _inst(9960, 7103, "RoadOnly.3dm", plugin_type="roadcreator"),
    ])

    # rhino_instances advertises `session` ONLY for native PIDs, never RoadCreator-only PIDs
    with patch.object(targeting, "fetch_document_metadata", new_callable=AsyncMock, return_value={}):
        res = await server.call_tool("rhino_instances", {})
    payload = json.loads(res[0].text)
    assert payload["targetMode"] == "shared_client"
    assert payload["active"] is None
    by_pid = {item["processId"]: item for item in payload["instances"]}
    assert by_pid[7101]["session"] == "rhino-7101"
    assert by_pid[7102]["session"] == "rhino-7102"
    assert "session" not in by_pid[7103]

    # 2+ live Rhinos refuse BOTH unbound reads and unbound mutations
    read_err = await server.call_tool("rhino_layers", {})
    assert "multiple_rhino_instances" in read_err[0].text
    assert "shared_client" in read_err[0].text
    assert '"session": "rhino-7101"' in read_err[0].text

    mut_err = await server.call_tool("rhino_execute", {"code": "print(1)"})
    assert "multiple_rhino_instances" in mut_err[0].text

    # Single Rhino auto-routes cleanly with no session required
    monkeypatch.setattr(targeting, "discover_instances", lambda: [_inst(9950, 7101, "Hallway.3dm")])
    with patch.object(server, "call_rhino", new_callable=AsyncMock, return_value={"success": True, "data": []}):
        single_ok = await server.call_tool("rhino_layers", {})
    assert single_ok[0].text == "[]"

    # Concurrent chats targeting two live Rhinos stay isolated via ContextVar
    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        _inst(9950, 7101, "Hallway.3dm"),
        _inst(9951, 7102, "Culver.3dm"),
    ])
    observed: list[tuple[str, int | None, int | None]] = []

    async def fake_call_rhino(*_args, **_kwargs):
        ctx = bridge.get_rhino_request_context()
        await asyncio.sleep(0.01)
        ctx_after = bridge.get_rhino_request_context()
        observed.append(("before_after_match", ctx["port"], ctx_after["process_id"]))
        assert ctx == ctx_after
        return {"success": True, "data": {"port": ctx["port"]}}

    with patch.object(server, "call_rhino", side_effect=fake_call_rhino):
        res_a, res_b = await asyncio.gather(
            server.call_tool("rhino_layers", {"session": "rhino-7101"}),
            server.call_tool("rhino_layers", {"session": "rhino-7102"}),
        )
    assert json.loads(res_a[0].text)["port"] == 9950
    assert json.loads(res_b[0].text)["port"] == 9951
    assert set(observed) == {("before_after_match", 9950, 7101), ("before_after_match", 9951, 7102)}


@pytest.mark.asyncio
async def test_gh_session_recorder_isolates_windows_paths_and_same_second_end(tmp_path: Path):
    recorder = GHSessionRecorder(storage_dir=tmp_path)

    # 1. Alternating unsaved identically named canvases in two Rhino PIDs
    with bridge.rhino_request_context(port=9950, process_id=7101):
        id_a = await recorder.record("gh_edit", {"x": 1}, GHToolResult(success=True, outcome="success"), "unnamed.gh", "")
    with bridge.rhino_request_context(port=9951, process_id=7102):
        id_b = await recorder.record("gh_edit", {"x": 2}, GHToolResult(success=True, outcome="success"), "unnamed.gh", "")
        note_b = await recorder.add_note("note-B", id_b)
    with bridge.rhino_request_context(port=9950, process_id=7101):
        cur_a = await recorder.get_current()
        hist_a = await recorder.get_history()
    with bridge.rhino_request_context(port=9951, process_id=7102):
        cur_b = await recorder.get_current()
        hist_b = await recorder.get_history()

    assert note_b["success"] is True
    assert cur_a["session_id"] != cur_b["session_id"]
    assert hist_a["entries"][0]["params"] == {"x": 1}
    assert hist_a["entries"][0].get("notes") is None
    assert hist_b["entries"][0]["params"] == {"x": 2}
    assert hist_b["entries"][0].get("notes") == "note-B"

    # 2. Short path collision within one PID (C:\A_B\Model.gh vs C:\A\B_Model.gh)
    with bridge.rhino_request_context(port=9950, process_id=7101):
        await recorder.record("gh_edit", {"p": "one"}, GHToolResult(success=True, outcome="success"), "Model.gh", r"C:\A_B\Model.gh")
        await recorder.record("gh_edit", {"p": "two"}, GHToolResult(success=True, outcome="success"), "Model.gh", r"C:\A\B_Model.gh")
        # Reload fresh recorder from disk
        reloaded = GHSessionRecorder(storage_dir=tmp_path)
        h1 = await reloaded.get_history(document="Model.gh", document_path=r"C:\A_B\Model.gh")
        h2 = await reloaded.get_history(document="Model.gh", document_path=r"C:\A\B_Model.gh")
        assert [e["params"]["p"] for e in h1["entries"]] == ["one"]
        assert [e["params"]["p"] for e in h2["entries"]] == ["two"]

    # 3. Long identical saved path in two PIDs + same-second end + name-only end_session scoped to PID
    long_path = "C:/projects/" + ("very_long_folder_segment/" * 6) + "Model.gh"
    with bridge.rhino_request_context(port=9950, process_id=8101):
        await recorder.record("gh_edit", {"w": 1}, GHToolResult(success=True, outcome="success"), "Model.gh", long_path)
    with bridge.rhino_request_context(port=9951, process_id=8102):
        await recorder.record("gh_edit", {"w": 2}, GHToolResult(success=True, outcome="success"), "Model.gh", long_path)
        end_8102 = await recorder.end_session(document="Model.gh")
    with bridge.rhino_request_context(port=9950, process_id=8101):
        cur_8101 = await recorder.get_current()
        end_8101 = await recorder.end_session(document="Model.gh")

    assert cur_8101 is not None and cur_8101["status"] == "active"
    assert end_8102["file_path"] != end_8101["file_path"]
    assert Path(end_8102["file_path"]).is_file()
    assert Path(end_8101["file_path"]).is_file()


@pytest.mark.asyncio
async def test_internal_dispatch_gh_canvas_zoom_invalid_returns_envelope_without_nameerror():
    res = await server._call_tool_dispatch("gh_canvas_zoom", {})
    assert res["success"] is False
    assert res["data"]["error"] == "invalid_arguments"
    assert res["data"]["name"] == "gh_canvas_zoom"


@pytest.mark.asyncio
async def test_legacy_gh_session_migration_and_pid_scoped_archiving(tmp_path: Path):
    import json as _json
    from rook.learning.gh_session_history import GHSessionRecorder, load_session
    from rook import bridge

    recorder = GHSessionRecorder(storage_dir=tmp_path)
    legacy_doc_path = r"C:\work\Truss.gh"
    raw_body = legacy_doc_path.replace("\\", "/").lower()
    legacy_file = recorder._legacy_active_file(raw_body)
    legacy_payload = {
        "session_id": "gh_session_legacy_001",
        "document": "Truss.gh",
        "document_path": legacy_doc_path,
        "started": "2026-12-01T10:00:00Z",
        "last_activity": "2026-12-01T10:05:00Z",
        "status": "active",
        "entries": [
            {
                "entry_id": 1,
                "timestamp": "2026-12-01T10:01:00Z",
                "action": "gh_edit",
                "params": {},
                "outcome": "success",
                "notes": "important pre-upgrade note",
            }
        ],
    }

    # Case 1: Unscoped legacy session migrates directly into the new hashed filename.
    legacy_file.write_text(_json.dumps(legacy_payload), encoding="utf-8")
    loaded = await recorder._load_session(raw_body)
    assert loaded is not None
    assert loaded.session_id == "gh_session_legacy_001"
    assert loaded.entries[0].notes == "important pre-upgrade note"
    assert not legacy_file.exists()
    assert recorder._session_file(raw_body, active=True).is_file()

    # Case 2: PID-scoped load archives unowned legacy active session under its session_id.
    legacy_file.write_text(_json.dumps(legacy_payload), encoding="utf-8")
    with bridge.rhino_request_context(port=9950, process_id=5150):
        scoped_loaded = await recorder._load_session(f"rhino-5150::{raw_body}")
    assert scoped_loaded is None
    assert not legacy_file.exists()
    archived = tmp_path / "gh_session_legacy_001.json"
    assert archived.is_file()
    archived_data = _json.loads(archived.read_text(encoding="utf-8"))
    assert archived_data["entries"][0]["notes"] == "important pre-upgrade note"

    # Case 3: Second distinct legacy session with colliding session_id gets unique archive filename.
    legacy_payload_2 = dict(legacy_payload)
    legacy_payload_2["document"] = "Roof.gh"
    legacy_payload_2["document_path"] = r"C:\work\Roof.gh"
    legacy_payload_2["entries"] = [{
        "entry_id": 1,
        "timestamp": "2026-12-01T10:02:00Z",
        "action": "gh_edit",
        "params": {},
        "outcome": "success",
        "notes": "second legacy note",
    }]
    raw_body_2 = legacy_payload_2["document_path"].replace("\\", "/").lower()
    legacy_file_2 = recorder._legacy_active_file(raw_body_2)
    legacy_file_2.write_text(_json.dumps(legacy_payload_2), encoding="utf-8")
    with bridge.rhino_request_context(port=9950, process_id=5150):
        await recorder._load_session(f"rhino-5150::{raw_body_2}")
    assert not legacy_file_2.exists()
    colliding_archives = sorted(tmp_path.glob("gh_session_legacy_001*.json"))
    assert len(colliding_archives) == 2
    assert any("second legacy note" in p.read_text(encoding="utf-8") for p in colliding_archives)


@pytest.mark.asyncio
async def test_scene_graph_isolated_across_sessions_with_equal_sequence(monkeypatch):
    from rook import bridge
    from rook.scene import scene_graph

    scene_graph.reset_scene_graphs_for_tests()
    targeting.reset_targeting_state_for_tests()
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "shared_client")
    monkeypatch.setattr(
        targeting,
        "discover_instances",
        lambda: [
            {"port": 9950, "processId": 7101, "pluginType": "native", "documentName": "A.3dm", "hostGenerationId": "gen-9950"},
            {"port": 9951, "processId": 7102, "pluginType": "native", "documentName": "B.3dm", "hostGenerationId": "gen-9951"},
        ],
    )

    async def fake_call_rhino(route, method="GET", payload=None, port=None):
        eff_port = port if port is not None else (bridge.get_rhino_request_context() or {}).get("port")
        if route == "/document":
            return {"success": True, "data": {"hostGenerationId": f"gen-{eff_port}", "documentSerialNumber": 1}}
        if route == "/scene/graph":
            obj_id = "obj-a" if eff_port == 9950 else "obj-b"
            layer = "LayerA" if eff_port == 9950 else "LayerB"
            return {
                "success": True,
                "data": {
                    "sequence": 5,
                    "nodes": [{"id": obj_id, "name": obj_id, "layer": layer, "geometryType": "Brep"}],
                    "edges": [],
                },
            }
        if route == "/scene/graph/diff":
            return {
                "success": True,
                "data": {"currentSequence": 5, "addedNodes": [], "removedNodeIds": [], "modifiedNodes": [], "addedEdges": [], "removedEdges": []},
            }
        raise AssertionError(f"Unexpected route: {route}")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    monkeypatch.setattr(scene_graph, "call_rhino", fake_call_rhino)

    res_a = json.loads((await server.call_tool("scene_stats", {"session": "rhino-7101"}))[0].text)
    res_b = json.loads((await server.call_tool("scene_stats", {"session": "rhino-7102"}))[0].text)
    assert res_a["nodes"] == 1
    assert res_b["nodes"] == 1

    ctx_b = (await server.call_tool("scene_context", {"session": "rhino-7102", "object_ids": ["obj-a"], "sync": False}))[0].text
    assert "not in scene graph" in ctx_b
    assert "LayerA" not in ctx_b
    ctx_b_own = (await server.call_tool("scene_context", {"session": "rhino-7102", "object_ids": ["obj-b"], "sync": False}))[0].text
    assert "obj-b" in ctx_b_own
    assert "LayerB" in ctx_b_own
    scene_graph.reset_scene_graphs_for_tests()


@pytest.mark.asyncio
async def test_public_semantic_scene_queries_follow_pid_scoped_graph_and_port_dispatcher(monkeypatch):
    from rook import bridge
    from rook.agent.tool_dispatcher import ToolDispatcher, build_local_tools
    from rook.scene import scene_graph
    from rook.scene.relationship_fact_projection import project_relationship_facts_for_tool

    scene_graph.reset_scene_graphs_for_tests()
    targeting.reset_targeting_state_for_tests()
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "shared_client")

    instances = [
        {"port": 9960, "processId": 8101, "pluginType": "native", "documentName": "SoloA.3dm", "hostGenerationId": "gen-9960"},
    ]
    monkeypatch.setattr(targeting, "discover_instances", lambda: list(instances))

    async def fake_doc_and_scene_call(route, method="GET", payload=None, port=None):
        eff_port = port if port is not None else (bridge.get_rhino_request_context() or {}).get("port")
        if route == "/document":
            return {"success": True, "data": {"hostGenerationId": f"gen-{eff_port}", "documentSerialNumber": 1}}
        if route == "/scene/graph":
            return {"success": True, "data": {"sequence": 1 if eff_port == 9960 else 2, "nodes": [], "edges": []}}
        if route == "/scene/graph/diff":
            return {
                "success": True,
                "data": {"currentSequence": 1 if eff_port == 9960 else 2, "addedNodes": [], "removedNodeIds": [], "modifiedNodes": [], "addedEdges": [], "removedEdges": []},
            }
        raise AssertionError(f"Unexpected route: {route}")

    monkeypatch.setattr(server, "call_rhino", fake_doc_and_scene_call)
    monkeypatch.setattr(scene_graph, "call_rhino", fake_doc_and_scene_call)

    with bridge.rhino_request_context(port=9960, process_id=8101):
        sg_a = scene_graph.get_scene_graph()
        sg_a.source = ("gen-9960", 1)
        sg_a.graph.add_node("obj-a", name="BeamA", layer="StructA")
        sg_a.graph.add_node("joint-a", name="JointA", layer="StructA")
        sg_a.graph.add_edge(
            "obj-a",
            "joint-a",
            key="relationship_fact:a",
            relationship="connects",
            projectionKind="relationship_fact_v1",
            semanticRelationshipType="connects",
            fromFeature="BeamA.start",
            toFeature="JointA.point",
            contactKind="point_to_point",
            provenance="authored_assembly_graph",
            confidence=1.0,
            status="accepted",
            graphSource="test",
            graphRevision="g1",
            pose="p1",
        )
        sg_a._sequence = 1

    # Single-Rhino shared_client auto-targets rhino-8101 so public semantic queries read sg_a (and accept session=...).
    sem_auto = json.loads((await server.call_tool("scene_semantic_relationships", {"object_ids": ["obj-a"]}))[0].text)
    assert sem_auto["counts"]["relationshipFactCount"] == 1
    assert sem_auto["objects"][0]["facts"][0]["toFeature"] == "JointA.point"
    ctx_explicit = json.loads(
        (await server.call_tool("scene_object_semantic_context", {"session": "rhino-8101", "object_ids": ["obj-a"]}))[0].text
    )
    assert ctx_explicit["counts"]["relationshipFactCount"] == 1
    assert ctx_explicit["cards"][0]["groups"][0]["direction"] == "outgoing"
    assert ctx_explicit["cards"][0]["groups"][0]["groupKey"] == "connects:outgoing:accepted:authored_assembly_graph"

    # Two Rhinos: bare public semantic call refuses with multiple_rhino_instances, explicit session picks isolated graph.
    instances.append({"port": 9961, "processId": 8102, "pluginType": "native", "documentName": "SoloB.3dm", "hostGenerationId": "gen-9961"})
    with bridge.rhino_request_context(port=9961, process_id=8102):
        sg_b = scene_graph.get_scene_graph()
        sg_b.source = ("gen-9961", 1)
        sg_b.graph.add_node("obj-b", name="ColB", layer="StructB")
        sg_b.graph.add_node("joint-b", name="JointB", layer="StructB")
        sg_b.graph.add_edge(
            "obj-b",
            "joint-b",
            key="relationship_fact:b",
            relationship="connects",
            projectionKind="relationship_fact_v1",
            semanticRelationshipType="connects",
            fromFeature="ColB.start",
            toFeature="JointB.point",
            contactKind="point_to_point",
            provenance="authored_assembly_graph",
            confidence=1.0,
            status="accepted",
            graphSource="test",
            graphRevision="g1",
            pose="p1",
        )
        sg_b._sequence = 2

    ambiguous_text = (await server.call_tool("scene_semantic_relationships", {"object_ids": ["obj-a"]}))[0].text
    assert "multiple_rhino_instances" in ambiguous_text

    sem_b_for_a = json.loads(
        (await server.call_tool("scene_semantic_relationships", {"session": "rhino-8102", "object_ids": ["obj-a"]}))[0].text
    )
    assert sem_b_for_a["counts"]["relationshipFactCount"] == 0

    # Port-only ToolDispatcher & explicit-port fact projection isolate per port (never sharing default graph).
    with bridge.rhino_request_context(port=9960):
        sg_port_a = scene_graph.get_scene_graph()
        sg_port_a.graph.add_node("disp-a", name="DispBeam", layer="DispLayer")
        sg_port_a.graph.add_node("disp-joint", name="DispJoint", layer="DispLayer")
        sg_port_a.graph.add_edge(
            "disp-a",
            "disp-joint",
            key="relationship_fact:disp-a",
            relationship="connects",
            projectionKind="relationship_fact_v1",
            semanticRelationshipType="connects",
            fromFeature="DispBeam.start",
            toFeature="DispJoint.point",
            contactKind="point_to_point",
            provenance="authored_assembly_graph",
            confidence=1.0,
            status="accepted",
            graphSource="test",
            graphRevision="g1",
            pose="p1",
        )
        sg_port_a._sequence = 1

    dispatcher_a = ToolDispatcher(port=9960, local_tools=build_local_tools())
    disp_ctx = await dispatcher_a.dispatch("scene_object_semantic_context", {"object_ids": ["disp-a"]})
    disp_payload = disp_ctx.get("data", disp_ctx) if isinstance(disp_ctx.get("data"), dict) and "counts" in disp_ctx["data"] else disp_ctx
    assert disp_payload["counts"]["relationshipFactCount"] == 1
    assert disp_payload["cards"][0]["groups"][0]["direction"] == "outgoing"

    dispatcher_b = ToolDispatcher(port=9961, local_tools=build_local_tools())
    disp_b_ctx = await dispatcher_b.dispatch("scene_object_semantic_context", {"object_ids": ["disp-a"]})
    disp_b_payload = disp_b_ctx.get("data", disp_b_ctx) if isinstance(disp_b_ctx.get("data"), dict) and "counts" in disp_b_ctx["data"] else disp_b_ctx
    assert disp_b_payload["counts"]["relationshipFactCount"] == 0
    assert "disp-a" not in scene_graph.get_scene_graph().graph.nodes

    observed_ports: list[int | None] = []
    orig_get_sg = scene_graph.get_scene_graph

    def spy_get_scene_graph():
        observed_ports.append((bridge.get_rhino_request_context() or {}).get("port"))
        return orig_get_sg()

    monkeypatch.setattr(scene_graph, "get_scene_graph", spy_get_scene_graph)
    await project_relationship_facts_for_tool(
        poses=["p1"],
        object_ids=["obj-b"],
        port=9961,
    )
    assert observed_ports == [9961]

    # Offline no-Rhino fallback still works cleanly for public semantic queries without session.
    monkeypatch.setattr(scene_graph, "get_scene_graph", orig_get_sg)
    instances.clear()
    with bridge.rhino_request_context():
        sg_default = scene_graph.get_scene_graph()
        sg_default.graph.add_node("obj-default", name="DefaultObj", layer="DefaultLayer")
        sg_default.graph.add_node("joint-default", name="DefaultJoint", layer="DefaultLayer")
        sg_default.graph.add_edge(
            "obj-default",
            "joint-default",
            key="relationship_fact:def",
            relationship="connects",
            projectionKind="relationship_fact_v1",
            semanticRelationshipType="connects",
            fromFeature="DefaultObj.start",
            toFeature="DefaultJoint.point",
            contactKind="point_to_point",
            provenance="authored_assembly_graph",
            confidence=1.0,
            status="accepted",
            graphSource="test",
            graphRevision="g1",
            pose="p1",
        )
    offline_ctx = json.loads((await server.call_tool("scene_object_semantic_context", {"object_ids": ["obj-default"]}))[0].text)
    assert offline_ctx["counts"]["relationshipFactCount"] == 1
    assert offline_ctx["cards"][0]["groups"][0]["direction"] == "outgoing"
    scene_graph.reset_scene_graphs_for_tests()
    targeting.reset_targeting_state_for_tests()
