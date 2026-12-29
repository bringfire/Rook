"""Live-Rhino tests: ``rhino_viewport`` sets the display mode it was asked for.

Run:
    pytest -m requires_rhino mcp_server/tests/test_viewport_display_mode_live.py

Rhino must be running with a RookNative built from this source. Use a throwaway
session: an older plug-in stops at a command prompt on the first bad name, and
that Rhino then has to be closed. If more than one Rhino is open, name the one
to use with ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID.
"""

from __future__ import annotations

from pathlib import Path
from typing import Any

import pytest

from .conftest import _get_harness_scope_from_env, _is_error


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_SIZE = {"width": 200, "height": 150}


async def _call(name: str, arguments: dict[str, Any]) -> Any:
    from rook.server import _mcp_tool_executor

    scope = _get_harness_scope_from_env()
    session = {"session": f"rhino-{scope[1]}"} if scope else {}
    return await _mcp_tool_executor(name, {**arguments, **session})


async def _ok(name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    res = await _call(name, arguments)
    assert not _is_error(res), f"{name}({arguments!r}) failed: {res!r}"
    return res


async def _modes() -> tuple[list[str], str]:
    """All mode names, and the active one."""
    modes = (await _ok("rhino_display_modes", {}))["modes"]
    return [m["name"] for m in modes], next(m["name"] for m in modes if m["isActive"])


async def _assert_idle() -> None:
    prompt = await _ok("rhino_command_interactive_prompt", {})
    assert prompt["is_active"] is False, prompt


async def test_every_listed_mode_is_applied_and_reported() -> None:
    names, _ = await _modes()
    for name in names:
        # These two start a renderer, which is slow and not what is tested here.
        if name in ("Raytraced", "V-Ray Interactive"):
            continue
        captured = await _ok("rhino_viewport", {"displayMode": name, **_SIZE})
        assert captured["displayMode"] == name
        assert (await _modes())[1] == name
        await _assert_idle()

    # The names that failed. A Rhino with only the stock modes has none.
    if not any(" " in name for name in names):
        pytest.skip("all modes passed, but none has a space in its name")


async def test_the_picture_is_taken_in_the_requested_mode() -> None:
    await _ok("rhino_create", {"type": "SPHERE", "center": [0, 0, 0], "radius": 5})
    pictures = {}
    for name in ("Wireframe", "Rendered", "Wireframe"):
        captured = await _ok("rhino_viewport", {"displayMode": name, "zoomExtents": True, **_SIZE})
        picture = Path(captured["filePath"]).read_bytes()
        # The same mode gives the same picture, so a difference means the mode.
        assert pictures.setdefault(name, picture) == picture
    assert pictures["Wireframe"] != pictures["Rendered"]


async def test_name_is_matched_without_case_and_reported_as_listed() -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    captured = await _ok("rhino_viewport", {"displayMode": "wireFRAME", **_SIZE})
    assert captured["displayMode"] == "Wireframe"


async def test_mode_is_reported_when_none_was_requested() -> None:
    await _ok("rhino_display_mode_set", {"name": "Ghosted"})
    captured = await _ok("rhino_viewport", _SIZE)
    assert captured["displayMode"] == "Ghosted"


@pytest.mark.parametrize("name", ["NoSuchMode", "No Such Mode", "Rend", "Shaded _Enter"])
async def test_unknown_mode_is_refused_and_changes_nothing(name: str) -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})

    refused = await _call("rhino_viewport", {"displayMode": name, "view": "Top", **_SIZE})

    assert _is_error(refused), refused
    message = str(refused)
    assert name in message
    assert "Wireframe" in message
    assert "rhino_display_modes" in message
    assert (await _modes())[1] == "Shaded"
    await _assert_idle()
