"""Live-Rhino tests: ``rhino_viewport`` sets the display mode it was asked for.

Run:
    pytest -m requires_rhino mcp_server/tests/test_viewport_display_mode_live.py

Rhino must be running with a RookNative built from this source. Use a throwaway
session: an older plug-in stops at a command prompt on the first bad name, and
that Rhino then has to be closed. If more than one Rhino is open, name the one
to use with ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID.
"""

from __future__ import annotations

import asyncio
import time
from pathlib import Path
from typing import Any

import pytest

from .conftest import _get_harness_scope_from_env, _is_error


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_SIZE = {"width": 200, "height": 150}

_CAMERA = """
import scriptcontext as sc
vp = sc.doc.Views.ActiveView.ActiveViewport
print("|".join(str(v) for v in (vp.DisplayMode.Id, vp.IsParallelProjection,
                                vp.CameraLocation, vp.CameraDirection, vp.CameraUp,
                                vp.CameraTarget)))
"""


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


async def _ids() -> tuple[dict[str, str], str]:
    """The id of each mode by name, and the active id."""
    modes = (await _ok("rhino_display_modes", {}))["modes"]
    return {m["name"]: m["id"] for m in modes}, next(m["id"] for m in modes if m["isActive"])


async def _run(code: str) -> str:
    return (await _ok("rhino_execute", {"code": code}))["output"].strip()


async def _camera() -> str:
    """Display mode id, projection and camera of the active viewport.

    Not its name: a capture of "Top" leaves that name on the viewport.
    """
    state = await _run(_CAMERA)
    assert state.count("|") == 5, state
    return state


async def _assert_idle() -> None:
    # Rook waits 250 ms for the prompt. Rhino can be busy for longer, for example after it
    # has started or after a large picture, and then Rook reports the state as uncertain.
    deadline = time.monotonic() + 10
    prompt = await _call("rhino_command_interactive_prompt", {})
    while "state_uncertain" in str(prompt) and time.monotonic() < deadline:
        await asyncio.sleep(0.25)
        prompt = await _call("rhino_command_interactive_prompt", {})
    assert not _is_error(prompt), prompt
    assert prompt["is_active"] is False, prompt


async def test_every_listed_mode_is_applied_and_reported() -> None:
    names, _ = await _modes()
    ids, _ = await _ids()
    assert len(ids) == len(names), "two modes share a name, so a name does not identify one"
    for name in names:
        # These two start a renderer, which is slow and not what is tested here.
        if name in ("Raytraced", "V-Ray Interactive"):
            continue
        captured = await _ok("rhino_viewport", {"displayMode": name, **_SIZE})
        assert captured["displayMode"] == name
        assert (await _ids())[1] == ids[name]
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


async def test_mode_can_be_given_by_id() -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    ids, _ = await _ids()
    captured = await _ok("rhino_viewport", {"displayMode": ids["Ghosted"], **_SIZE})
    assert captured["displayMode"] == "Ghosted"
    assert (await _ids())[1] == ids["Ghosted"]


async def test_the_camera_is_put_back_after_a_capture_of_another_view() -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    before = await _camera()
    captured = await _ok("rhino_viewport", {"view": "Top", "zoomExtents": True, **_SIZE})
    assert captured["viewName"] == "Top"
    assert await _camera() == before


async def test_a_layout_detail_is_captured_and_reported() -> None:
    title = "RookDisplayModeTest"
    opened = await _run(f"""
import scriptcontext as sc, Rhino
page = sc.doc.Views.AddPageView("{title}", 100, 100)
detail = page.AddDetailView("d", Rhino.Geometry.Point2d(10, 10), Rhino.Geometry.Point2d(90, 90),
                            Rhino.Display.DefinedViewportProjection.Perspective)
sc.doc.Views.ActiveView = page
print(page.SetActiveDetail(detail.Id))
""")
    try:
        assert opened == "True"
        before = await _camera()
        captured = await _ok("rhino_viewport", {"displayMode": "Ghosted", "view": "Top", **_SIZE})
        assert captured["displayMode"] == "Ghosted"
        after = await _camera()
        assert after.split("|")[1:] == before.split("|")[1:]
        assert after.split("|")[0] == (await _ids())[0]["Ghosted"].strip("{}").lower()
        await _assert_idle()
    finally:
        await _run(f"""
import scriptcontext as sc
for v in sc.doc.Views.GetPageViews():
    if v.PageName == "{title}":
        v.Close()
sc.doc.Views.ActiveView = sc.doc.Views.Find("Perspective", False)
""")


@pytest.mark.parametrize("backend", ["legacy", "tier3"])
@pytest.mark.parametrize("name", ["NoSuchMode", "No Such Mode", "Rend", "Shaded _Enter"])
async def test_unknown_mode_is_refused_and_changes_nothing(name: str, backend: str) -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    before = await _camera()
    assert before.split("|")[1] == "False", "this test needs a perspective view, to notice Top"

    refused = await _call(
        "rhino_viewport",
        {"displayMode": name, "view": "Top", "captureBackend": backend, **_SIZE},
    )

    assert _is_error(refused), refused
    message = str(refused)
    assert name in message
    assert "Wireframe" in message
    assert "rhino_display_modes" in message
    assert await _camera() == before
    await _assert_idle()


@pytest.mark.parametrize("backend", ["legacy", "tier3"])
async def test_an_id_with_text_after_it_is_refused(backend: str) -> None:
    """Rhino's own id parser stops after the id and ignores the rest."""
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    ids, _ = await _ids()
    before = await _camera()

    refused = await _call(
        "rhino_viewport",
        {"displayMode": ids["Ghosted"] + " garbage", "captureBackend": backend, **_SIZE},
    )
    assert _is_error(refused), refused
    assert await _camera() == before


async def test_tier3_takes_a_name_an_id_and_current() -> None:
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    ids, _ = await _ids()
    for asked, expected in (("wireFRAME", "Wireframe"), (ids["Ghosted"], "Ghosted"),
                            ("current", "Shaded")):
        captured = await _ok(
            "rhino_viewport", {"displayMode": asked, "captureBackend": "tier3", **_SIZE}
        )
        assert captured["displayMode"] == expected, asked
