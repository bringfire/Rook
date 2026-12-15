from __future__ import annotations

import os
import sys
from unittest.mock import AsyncMock, patch

import httpx
import pytest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from rook import bridge, server, targeting
from rook.agent import tool_dispatcher, tool_groups


RECONSTRUCTION_TOOL_NAMES = [
    "rhino_2d_to_3d_models",
    "rhino_2d_to_3d_submit",
    "rhino_2d_to_3d_remove_background",
    "rhino_2d_to_3d_assemble_view_set",
    "rhino_2d_to_3d_jobs",
    "rhino_2d_to_3d_status",
    "rhino_2d_to_3d_cancel",
    "rhino_2d_to_3d_result",
    "rhino_2d_to_3d_import",
    "rhino_2d_to_3d_postprocess",
]

RECONSTRUCTION_READONLY_TOOL_NAMES = [
    "rhino_2d_to_3d_models",
    "rhino_2d_to_3d_jobs",
    "rhino_2d_to_3d_status",
    "rhino_2d_to_3d_result",
]


@pytest.fixture(autouse=True)
def fake_rhino_discovery(monkeypatch):
    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        {"host": "127.0.0.1", "port": 9950, "processId": 7101, "pluginType": "native"},
    ])


@pytest.mark.asyncio
async def test_all_reconstruction_tools_registered():
    tools = await server.list_tools()
    names = {t.name for t in tools}
    for name in RECONSTRUCTION_TOOL_NAMES:
        assert name in names


@pytest.mark.asyncio
async def test_reconstruction_submit_requires_source_artifact_id_and_model_id():
    tools = await server.list_tools()
    submit = {t.name: t for t in tools}["rhino_2d_to_3d_submit"]

    assert set(submit.inputSchema.get("required", [])) == {"model_id"}
    assert "source_artifact_id" in submit.inputSchema["properties"]
    assert "prompt" in submit.inputSchema["properties"]
    assert "views" in submit.inputSchema["properties"]
    assert "path" not in submit.inputSchema["properties"]
    assert "image_path" not in submit.inputSchema["properties"]
    assert "local_path" not in submit.inputSchema["properties"]

    # model_id must advertise the enforced contract (required; no default promise).
    # Reject the stale "default Hunyuan ... when omitted" wording. The explicit
    # phrase "no implicit default" is allowed even though it contains "default",
    # so do NOT assert a bare absence of the word "default".
    model_id_desc = submit.inputSchema["properties"]["model_id"]["description"]
    assert "default Hunyuan" not in model_id_desc
    assert "when omitted" not in model_id_desc
    assert "no implicit default" in model_id_desc
    assert "rhino_2d_to_3d_models" in model_id_desc


@pytest.mark.asyncio
async def test_reconstruction_models_dispatches_get(monkeypatch):
    calls = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None):
        calls.append((endpoint, method, data))
        return {"success": True, "data": {"models": []}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    await server.call_tool("rhino_2d_to_3d_models", {})

    assert calls == [("/reconstruction/2d-to-3d/models", "GET", None)]


@pytest.mark.asyncio
async def test_reconstruction_models_query_flags(monkeypatch):
    calls = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None):
        calls.append((endpoint, method, data))
        return {"success": True, "data": {"models": []}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    await server.call_tool("rhino_2d_to_3d_models", {"include_experimental": True})

    assert calls == [("/reconstruction/2d-to-3d/models?include_experimental=true", "GET", None)]


@pytest.mark.asyncio
async def test_reconstruction_submit_dispatches_post_with_artifact_body():
    args_in = {
        "source_artifact_id": "12345678-1234-1234-1234-123456789abc",
        "source_role": "image",
        "model_id": "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d",
        "preprocessing_chain": [],
        "options": {"enable_pbr": True, "enable_geometry": False},
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "X", "state": "queued"}}
        await server.call_tool("rhino_2d_to_3d_submit", args_in)
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/jobs", "POST", args_in)
    assert mock.call_args.kwargs["timeout"] > 180  # Allow the managed callback to return the job ID.


@pytest.mark.asyncio
async def test_reconstruction_remove_background_registered_and_requires_source_artifact_id():
    tools = await server.list_tools()
    by_name = {t.name: t for t in tools}
    assert "rhino_2d_to_3d_remove_background" in by_name

    tool = by_name["rhino_2d_to_3d_remove_background"]
    assert set(tool.inputSchema.get("required", [])) == {"source_artifact_id"}
    assert "source_artifact_id" in tool.inputSchema["properties"]
    assert "path" not in tool.inputSchema["properties"]


@pytest.mark.asyncio
async def test_reconstruction_remove_background_dispatches_owned_route():
    args_in = {
        "source_artifact_id": "12345678-1234-1234-1234-123456789abc",
        "source_role": "image",
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "X", "state": "queued"}}
        await server.call_tool("rhino_2d_to_3d_remove_background", args_in)
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/background-removals", "POST", args_in)
    assert mock.call_args.kwargs["timeout"] > 180


def test_reconstruction_remove_background_bridge_route():
    assert tool_dispatcher.BRIDGE_ROUTES["rhino_2d_to_3d_remove_background"] == (
        "/reconstruction/2d-to-3d/background-removals",
        "POST",
    )


@pytest.mark.asyncio
async def test_reconstruction_status_encodes_job_id(monkeypatch):
    calls = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None):
        calls.append((endpoint, method, data))
        return {"success": True, "data": {"job": {}}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    await server.call_tool("rhino_2d_to_3d_status", {"job_id": "bad?x=1"})

    assert calls[0][0] == "/reconstruction/2d-to-3d/jobs/bad%3Fx%3D1"
    assert calls[0][1:] == ("GET", None)


@pytest.mark.asyncio
async def test_reconstruction_cancel_dispatches_post_with_empty_body():
    guid = "12345678-1234-1234-1234-123456789abc"
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"state": "cancelled"}}
        await server.call_tool("rhino_2d_to_3d_cancel", {"job_id": guid})
    args, _ = mock.call_args
    assert args == (f"/reconstruction/2d-to-3d/jobs/{guid}/cancel", "POST", {})


@pytest.mark.asyncio
async def test_reconstruction_result_dispatches_get():
    guid = "12345678-1234-1234-1234-123456789abc"
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"result_artifact_id": "pkg"}}
        await server.call_tool("rhino_2d_to_3d_result", {"job_id": guid})
    args, _ = mock.call_args
    assert args == (f"/reconstruction/2d-to-3d/jobs/{guid}/result", "GET", None)


@pytest.mark.asyncio
async def test_reconstruction_jobs_limit_forwarded_as_query():
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"jobs": []}}
        await server.call_tool("rhino_2d_to_3d_jobs", {"limit": None})
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/jobs", "GET", None)


def test_reconstruction_dispatcher_jobs_omits_null_limit():
    endpoint, method, data = tool_dispatcher._reconstruction_jobs({"limit": None})

    assert endpoint == "/reconstruction/2d-to-3d/jobs"
    assert method == "GET"
    assert data is None


@pytest.mark.asyncio
async def test_reconstruction_import_dispatches_owned_route():
    args_in = {
        "package_id": "12345678-1234-1234-1234-123456789abc",
        "targetLayer": "Rook::Reconstruction",
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"imported_ids": []}}
        await server.call_tool("rhino_2d_to_3d_import", args_in)
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/import", "POST", args_in)


@pytest.mark.parametrize("tool_name", [
    "rhino_2d_to_3d_status",
    "rhino_2d_to_3d_cancel",
    "rhino_2d_to_3d_result",
])
@pytest.mark.asyncio
async def test_reconstruction_path_param_tools_reject_slash_before_http(tool_name):
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        result = await server.call_tool(tool_name, {"job_id": "bad/segment"})
    mock.assert_not_called()
    assert "Error:" in result[0].text
    assert "job_id" in result[0].text


def test_reconstruction_dispatcher_routes_partitioned():
    bridge = set(tool_dispatcher.BRIDGE_ROUTES)
    transform = set(tool_dispatcher.TRANSFORM_FUNCTIONS)
    for name in RECONSTRUCTION_TOOL_NAMES:
        assert (name in bridge) ^ (name in transform)


def test_reconstruction_dispatcher_status_transform_encodes_job_id():
    endpoint, method, data = tool_dispatcher._reconstruction_status({"job_id": "bad?x=1"})
    assert endpoint == "/reconstruction/2d-to-3d/jobs/bad%3Fx%3D1"
    assert method == "GET"
    assert data is None


def test_reconstruction_tool_groups():
    assert set(tool_groups.TOOL_GROUPS["reconstruction"]) == set(RECONSTRUCTION_TOOL_NAMES)
    assert set(tool_groups.TOOL_GROUPS["reconstruction_readonly"]) == set(RECONSTRUCTION_READONLY_TOOL_NAMES)
    assert "reconstruction_readonly" in tool_groups.READONLY_ALLOWED_GROUPS
    assert "reconstruction" not in tool_groups.MCP_ONLY_GROUPS
    assert "reconstruction_readonly" not in tool_groups.MCP_ONLY_GROUPS


@pytest.mark.asyncio
async def test_reconstruction_assemble_view_set_registered_and_requires_views():
    by_name = {t.name: t for t in await server.list_tools()}
    assert "rhino_2d_to_3d_assemble_view_set" in by_name
    tool = by_name["rhino_2d_to_3d_assemble_view_set"]
    assert "views" in tool.inputSchema["required"]


@pytest.mark.asyncio
async def test_reconstruction_assemble_view_set_dispatches_owned_route():
    args_in = {"views": [{"slot": "front", "artifact_id": "x"}]}
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"view_set_artifact_id": None, "views": []}}
        await server.call_tool("rhino_2d_to_3d_assemble_view_set", args_in)
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/view-sets", "POST", args_in)


def test_reconstruction_assemble_view_set_bridge_route():
    assert tool_dispatcher.BRIDGE_ROUTES["rhino_2d_to_3d_assemble_view_set"] == (
        "/reconstruction/2d-to-3d/view-sets", "POST")


def test_reconstruction_assemble_view_set_is_mutating_group_only():
    assert "rhino_2d_to_3d_assemble_view_set" in tool_groups.TOOL_GROUPS["reconstruction"]
    assert "rhino_2d_to_3d_assemble_view_set" not in tool_groups.TOOL_GROUPS["reconstruction_readonly"]


@pytest.mark.asyncio
async def test_reconstruction_t3d_submit_dispatches_prompt_without_source_artifact():
    args_in = {
        "model_id": "tripo/v3.1/text-to-model",
        "prompt": "sculpted brass stool",
        "preprocessing_chain": [],
        "options": {"quad": True, "geometry_quality": "standard", "texture": True, "pbr": True},
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "T3D1", "state": "queued"}}
        await server.call_tool("rhino_2d_to_3d_submit", args_in)
    args, kwargs = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/jobs", "POST", args_in)
    assert kwargs["timeout"] == 310.0


@pytest.mark.asyncio
async def test_reconstruction_sparse_mv3d_submit_forwards_front_source_and_views():
    args_in = {
        "source_artifact_id": "12345678-1234-1234-1234-123456789abc",
        "source_role": "image",
        "model_id": "tripo/v3.1/multiview-to-model",
        "preprocessing_chain": [],
        "views": [
            {"slot": "front", "artifact_id": "12345678-1234-1234-1234-123456789abc", "role": "image"},
            {"slot": "back", "artifact_id": "87654321-4321-4321-4321-cba987654321", "role": "image"},
        ],
        "options": {"quad": True},
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "MV1", "state": "queued"}}
        await server.call_tool("rhino_2d_to_3d_submit", args_in)
    args, kwargs = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/jobs", "POST", args_in)
    assert kwargs["timeout"] == 310.0


@pytest.mark.asyncio
async def test_reconstruction_postprocess_schema_dispatch_group_and_policy():
    by_name = {t.name: t for t in await server.list_tools()}
    assert "rhino_2d_to_3d_postprocess" in by_name
    schema = by_name["rhino_2d_to_3d_postprocess"].inputSchema
    assert set(schema["required"]) == {"source_package_id", "operation"}
    assert set(schema["properties"]["operation"]["enum"]) == {"retopology", "convert"}
    assert "model_id" in schema["properties"]
    assert "options" in schema["properties"]

    args_in = {
        "source_package_id": "12345678-1234-1234-1234-123456789abc",
        "operation": "retopology",
        "options": {"quad": True, "face_limit": 8000},
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "PP1", "state": "queued"}}
        await server.call_tool("rhino_2d_to_3d_postprocess", args_in)
    args, kwargs = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/postprocess", "POST", args_in)
    assert kwargs["timeout"] == 310.0

    assert tool_dispatcher.BRIDGE_ROUTES["rhino_2d_to_3d_postprocess"] == (
        "/reconstruction/2d-to-3d/postprocess",
        "POST",
    )
    assert "rhino_2d_to_3d_postprocess" in tool_groups.TOOL_GROUPS["reconstruction"]
    assert "rhino_2d_to_3d_postprocess" not in tool_groups.TOOL_GROUPS["reconstruction_readonly"]
    policy = targeting.policy_for_tool("rhino_2d_to_3d_postprocess")
    assert policy.requires_rhino is True
    assert policy.risk == "mutate"


@pytest.mark.asyncio
async def test_reconstruction_dispatcher_forwards_310s_timeouts():
    for name in (
        "rhino_2d_to_3d_submit",
        "rhino_2d_to_3d_remove_background",
        "rhino_2d_to_3d_postprocess",
    ):
        assert tool_dispatcher._BRIDGE_ROUTE_TIMEOUTS[name] == 310.0

    dispatcher = tool_dispatcher.ToolDispatcher(port=9950)
    with patch.object(tool_dispatcher, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"job_id": "PP2", "state": "queued"}}
        await dispatcher.dispatch(
            "rhino_2d_to_3d_postprocess",
            {"source_package_id": "pkg-1", "operation": "convert", "options": {"target_format": "FBX"}},
        )
    assert mock.call_args.args == (
        "/reconstruction/2d-to-3d/postprocess",
        "POST",
        {"source_package_id": "pkg-1", "operation": "convert", "options": {"target_format": "FBX"}},
        9950,
    )
    assert mock.call_args.kwargs["timeout"] == 310.0


@pytest.mark.asyncio
async def test_reconstruction_import_schema_exposes_smart_import_and_repair_fields():
    by_name = {t.name: t for t in await server.list_tools()}
    props = by_name["rhino_2d_to_3d_import"].inputSchema["properties"]
    for key in (
        "import_mode",
        "target_size",
        "size_axis",
        "up_axis_fix",
        "grounding",
        "import_id",
        "repair_imported_ids",
        "asset_role",
        "import_mode_applied",
        "job_id",
        "path",
        "source_path",
        "applied_transform",
        "warnings",
    ):
        assert key in props
    assert set(props["import_mode_applied"]["enum"]) == {"mesh", "subd", "mixed"}
    assert props["warnings"]["items"]["oneOf"] == [{"type": "string"}, {"type": "object"}]

    args_in = {
        "package_id": "12345678-1234-1234-1234-123456789abc",
        "import_mode": "subd",
        "target_size": 1.5,
        "size_axis": "height",
        "grounding": "cplane",
    }
    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"imported_ids": ["obj-1"], "import_mode_applied": "subd"}}
        await server.call_tool("rhino_2d_to_3d_import", args_in)
    args, _ = mock.call_args
    assert args == ("/reconstruction/2d-to-3d/import", "POST", args_in)


def test_reconstruction_postprocess_write_recovery_diagnosis():
    assert (
        bridge._WRITE_RECOVERY["/reconstruction/2d-to-3d/postprocess"]
        == "Check rhino_2d_to_3d_jobs before submitting another paid job."
    )
    diagnosed = bridge.diagnose_bridge_failure(
        {"endpoint": "/reconstruction/2d-to-3d/postprocess", "method": "POST"},
        httpx.ReadTimeout("timed out"),
    )
    assert diagnosed["data"]["retryable"] is False
    assert diagnosed["data"]["outcome"] == "indeterminate"
    assert "rhino_2d_to_3d_jobs" in diagnosed["data"]["next_action"]
