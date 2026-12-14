"""Tests for Step 5A dual-host Rhino detection, FileVersion resolution, and launch routing."""

from __future__ import annotations

import json
import sys
from pathlib import Path
from unittest.mock import AsyncMock, patch

import pytest

SRC_DIR = Path(__file__).resolve().parents[1] / "src"
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))


@pytest.fixture(autouse=True)
def _reset_targeting_state():
    from rook import targeting

    targeting.reset_targeting_state_for_tests()
    yield
    targeting.reset_targeting_state_for_tests()


def _parse_tool_text(text: str) -> dict:
    raw = text[len("Error: "):] if text.startswith("Error: ") else text
    return json.loads(raw)


def test_detect_installed_rhino_hosts_handles_7_trap_and_path_variants():
    from rook import rhino_launch

    seen_reg_keys: list[str] = []

    def fake_reg(reg_ver: str):
        seen_reg_keys.append(reg_ver)
        if reg_ver == "8.0":
            return {
                "Path": r"C:\Custom\Rhino 8\System\\",
                "InstallPath": r"C:\Wrong\Rhino 8",
            }
        if reg_ver == "9.0":
            return {
                "InstallPath": r"D:\Apps\Rhino 9 WIP\\",
            }
        return None

    r8_exe = Path(r"C:\Custom\Rhino 8\System\Rhino.exe")
    r9_exe = Path(r"D:\Apps\Rhino 9 WIP\System\Rhino.exe")
    majors = {str(r8_exe): 8, str(r9_exe): 9}

    detected = rhino_launch.detect_installed_rhino_hosts(
        read_reg=fake_reg,
        read_file_major=lambda p: majors.get(str(p)),
        path_exists=lambda p: str(p) in majors,
        program_files=r"C:\Program Files",
    )

    assert "7.0" not in seen_reg_keys
    assert detected == {"8": r8_exe, "9": r9_exe}


def test_detect_installed_rhino_hosts_uses_file_major_over_misdirected_key():
    from rook import rhino_launch

    misdirected = Path(r"C:\Program Files\Rhino 8\System\Rhino.exe")

    def fake_reg(reg_ver: str):
        if reg_ver == "9.0":
            return {"Path": r"C:\Program Files\Rhino 8\System"}
        return None

    # Simulates an exe whose FileMajorPart is 8 even under key 9.0 (or ProductVersion 9).
    detected = rhino_launch.detect_installed_rhino_hosts(
        read_reg=fake_reg,
        read_file_major=lambda p: 8 if str(p) == str(misdirected) else None,
        path_exists=lambda p: str(p) == str(misdirected),
    )

    assert detected == {}


def test_resolve_rhino_executable_auto_and_explicit_and_override():
    from rook import rhino_launch

    r8_exe = Path(r"C:\Program Files\Rhino 8\System\Rhino.exe")
    r9_exe = Path(r"C:\Program Files\Rhino 9\System\Rhino.exe")

    def _run(rhino_version: str, reg_map: dict, major_map: dict, env: dict | None = None):
        return rhino_launch.resolve_rhino_executable(
            rhino_version,
            env=env or {},
            read_reg=lambda k: reg_map.get(k),
            read_file_major=lambda p: major_map.get(str(p)),
            path_exists=lambda p: str(p) in major_map,
        )

    # Dual-host auto prefers Rhino 8.
    res = _run("auto", {"8.0": {"Path": str(r8_exe.parent)}, "9.0": {"Path": str(r9_exe.parent)}},
               {str(r8_exe): 8, str(r9_exe): 9})
    assert res.ok and res.path == r8_exe and res.resolved_major == 8

    # Rhino 9-only auto selects Rhino 9.
    res9 = _run("auto", {"9.0": {"Path": str(r9_exe.parent)}}, {str(r9_exe): 9})
    assert res9.ok and res9.path == r9_exe and res9.resolved_major == 9

    # Explicit "8" on Rhino 9-only fails cleanly.
    res8_missing = _run("8", {"9.0": {"Path": str(r9_exe.parent)}}, {str(r9_exe): 9})
    assert not res8_missing.ok and res8_missing.error_code == "rhino_executable_not_found"

    # ROOK_RHINO_EXE conflicting with explicit rhino_version fails with mismatch.
    res_mismatch = _run(
        "9",
        {},
        {str(r8_exe): 8},
        env={"ROOK_RHINO_EXE": str(r8_exe)},
    )
    assert not res_mismatch.ok and res_mismatch.error_code == "rhino_version_mismatch"

    # Invalid rhino_version string rejected cleanly.
    res_bad = _run("10", {}, {})
    assert not res_bad.ok and res_bad.error_code == "invalid_rhino_version"


@pytest.mark.asyncio
async def test_rhino_launch_external_dual_host_finds_rhino9_without_launch_or_rebind(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()
    active_ref = targeting.InstanceRef(port=9950, process_id=8100)
    targeting.set_active_target(active_ref)

    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        {"host": "127.0.0.1", "port": 9950, "processId": 8100, "pluginType": "native", "hostGenerationId": "11111111-1111-1111-1111-111111111118"},
        {"host": "127.0.0.1", "port": 9951, "processId": 9100, "pluginType": "native", "hostGenerationId": "11111111-1111-1111-1111-111111111119"},
    ])

    async def fake_call_rhino(endpoint, *args, port=None, **kwargs):
        assert endpoint == "/capabilities"
        if port == 9951:
            return {
                "schemaVersion": 1,
                "processId": 9100,
                "hostGenerationId": "11111111-1111-1111-1111-111111111119",
                "rhinoMajorVersion": 9,
                "domains": [],
            }
        return {
            "schemaVersion": 1,
            "processId": 8100,
            "hostGenerationId": "11111111-1111-1111-1111-111111111118",
            "rhinoMajorVersion": 8,
            "domains": [],
        }

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    with patch.object(server.workbench, "launch_owned_workbench", new_callable=AsyncMock) as mock_launch:
        result = await server.call_tool("rhino_launch", {"rhino_version": "9"})

    payload = _parse_tool_text(result[0].text)
    assert payload["status"] == "already_running"
    assert payload["processId"] == 9100
    assert payload["rhinoMajorVersion"] == 9
    assert payload["canonicalTool"] == "rhino_workbench_launch"
    mock_launch.assert_not_awaited()
    assert targeting._ACTIVE_TARGET == active_ref


@pytest.mark.asyncio
async def test_rhino_launch_invalid_version_and_bridge_error_handling(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    # Invalid rhino_version returns structured error with canonicalTool on internal dispatch.
    bad_res = await server.call_tool("rhino_launch", {"rhino_version": "7"})
    bad_payload = _parse_tool_text(bad_res[0].text)
    assert bad_payload["code"] == "invalid_rhino_version"
    assert bad_payload["canonicalTool"] == "rhino_workbench_launch"

    # Bridge error dict (success=False) triggers fallback launch rather than false already_running.
    async def bridge_err(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        return {"success": False, "error": "bridge unavailable"}

    monkeypatch.setattr(server, "call_rhino", bridge_err)
    with patch.object(server.workbench, "launch_owned_workbench", new_callable=AsyncMock) as mock_launch:
        mock_launch.return_value = {"success": True, "data": {"session": "rhino-9", "processId": 9, "port": 64009}}
        res = await server.call_tool("rhino_launch", {"rhino_version": "9"})

    payload = _parse_tool_text(res[0].text)
    assert payload["session"] == "rhino-9"
    mock_launch.assert_awaited_once_with(readiness_timeout_seconds=90, rhino_version="9")


@pytest.mark.asyncio
async def test_panel_lock_rejects_mismatched_explicit_rhino_version(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()
    targeting.initialize_from_environment({
        "ROOK_MCP_TARGET_MODE": "panel_locked",
        "ROOK_MCP_TARGET_HOST_GENERATION_ID": "11111111-1111-1111-1111-111111111111",
        "ROOK_MCP_TARGET_PROCESS_ID": "7101",
        "ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER": "42",
    })

    async def cap_rhino8(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        return {
            "schemaVersion": 1,
            "processId": 7101,
            "hostGenerationId": "11111111-1111-1111-1111-111111111111",
            "rhinoMajorVersion": 8,
            "domains": [],
        }

    monkeypatch.setattr(server, "call_rhino", cap_rhino8)
    with patch.object(server.workbench, "launch_owned_workbench", new_callable=AsyncMock) as mock_launch:
        res = await server.call_tool("rhino_launch", {"rhino_version": "9"})

    payload = _parse_tool_text(res[0].text)
    assert payload["code"] == "workbench_requires_external_scope"
    mock_launch.assert_not_awaited()


@pytest.mark.asyncio
async def test_rhino_launch_auto_skips_unreachable_first_candidate_without_rebind(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()
    monkeypatch.setenv("ROOK_MCP_TARGET_MODE", "shared_client")
    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        {"host": "127.0.0.1", "port": 9950, "processId": 8100, "pluginType": "native", "hostGenerationId": "11111111-1111-1111-1111-111111111118"},
        {"host": "127.0.0.1", "port": 9951, "processId": 9100, "pluginType": "native", "hostGenerationId": "11111111-1111-1111-1111-111111111119"},
    ])

    async def fake_call_rhino(endpoint, *args, port=None, **kwargs):
        assert endpoint == "/capabilities"
        if port is None or port == 9950:
            return {"success": False, "error": "connection refused"}
        return {
            "schemaVersion": 1,
            "processId": 9100,
            "hostGenerationId": "11111111-1111-1111-1111-111111111119",
            "rhinoMajorVersion": 9,
            "domains": [],
        }

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    with patch.object(server.workbench, "launch_owned_workbench", new_callable=AsyncMock) as mock_launch:
        result = await server.call_tool("rhino_launch", {})

    payload = _parse_tool_text(result[0].text)
    assert payload["status"] == "already_running"
    assert payload["processId"] == 9100
    assert payload["rhinoMajorVersion"] == 9
    mock_launch.assert_not_awaited()
    assert targeting.get_active_target() is None
    assert targeting.should_auto_bind_launched_instance() is False
