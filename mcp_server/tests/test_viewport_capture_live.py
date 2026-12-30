"""Live-Rhino tests: the picture ``rhino_viewport`` writes is the one asked for.

Run:
    pytest -m requires_rhino mcp_server/tests/test_viewport_capture_live.py

Rhino must be running with a RookNative built from this source. Use a throwaway
session: the tests delete all objects and change the capture settings Rhino remembers.
If more than one Rhino is open, name the one to use with ROOK_RHINO_PORT and
ROOK_RHINO_PROCESS_ID.
"""

from __future__ import annotations

import struct
from pathlib import Path
from typing import Any

import pytest
from PIL import Image

from .conftest import _is_error
from .test_viewport_display_mode_live import _assert_idle, _call, _modes, _ok


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_RGB, _RGBA = 2, 6


def _png(path: str) -> tuple[int, int, int]:
    """Width, height and colour type in the file."""
    head = Path(path).read_bytes()[:26]
    assert head[:8] == b"\x89PNG\r\n\x1a\n"
    width, height, _depth, colour_type = struct.unpack(">IIBB", head[16:26])
    return width, height, colour_type


async def _capture(**arguments: Any) -> dict[str, Any]:
    """Capture, and check that the response gives the size of the file."""
    captured = await _ok("rhino_viewport", arguments)
    assert (captured["width"], captured["height"]) == _png(captured["filePath"])[:2]
    await _assert_idle()
    return captured


async def _set_temp(folder: str) -> str:
    """Point the temp folder of the Rhino process somewhere else; returns the old one."""
    result = await _ok(
        "rhino_execute",
        {
            "code": "import System\n"
            "print(System.Environment.GetEnvironmentVariable('TMP'))\n"
            f"System.Environment.SetEnvironmentVariable('TMP', {ascii(folder)})\n"
        },
    )
    return result["output"].strip()


@pytest.mark.parametrize(
    ("asked", "size"),
    [
        ({"width": 200, "height": 150}, (200, 150)),
        ({"width": 800, "height": 600}, (800, 600)),
        ({"width": 200, "height": 150, "scale": 3}, (600, 450)),
        ({}, (800, 600)),
        ({"width": 4000, "height": 4000}, (4000, 4000)),
    ],
)
async def test_picture_has_the_requested_size(asked: dict[str, Any], size: tuple[int, int]) -> None:
    captured = await _capture(**asked)
    assert (captured["width"], captured["height"]) == size
    assert "limits" not in captured["message"]


async def test_a_size_outside_the_limits_is_reported() -> None:
    captured = await _capture(width=50, height=150, scale=0)
    assert (captured["width"], captured["height"]) == (100, 150)
    assert "width 50, height 150, scale 0" in captured["message"]
    assert "limits" in captured["message"]


@pytest.mark.parametrize(
    "remembered", ["_Unit=_Inches _Width=3 _Height=2", "_Unit=_Pixels _LockAspectRatio=_Yes _Width=500"]
)
async def test_settings_rhino_remembers_do_not_change_the_picture(
    remembered: str, tmp_path: Path
) -> None:
    script = f'_-ViewCaptureToFile {remembered} "{tmp_path / "by_hand.png"}"'
    await _ok("rhino_execute", {"code": f"import rhinoscriptsyntax as rs\nrs.Command({script!r})"})
    assert (tmp_path / "by_hand.png").exists()

    captured = await _capture(width=200, height=190)
    assert (captured["width"], captured["height"]) == (200, 190)


async def test_grid_axes_and_transparency_reach_the_picture() -> None:
    await _ok("rhino_create", {"type": "SPHERE", "center": [0, 0, 0], "radius": 5})
    size = {"width": 300, "height": 200, "displayMode": "Shaded"}
    plain = await _capture(**size)
    plain_bytes = Path(plain["filePath"]).read_bytes()
    # Two plain pictures are the same, so a difference below means the option.
    assert Path((await _capture(**size))["filePath"]).read_bytes() == plain_bytes
    assert _png(plain["filePath"])[2] == _RGB

    for option in ("drawGrid", "drawWorldAxes", "drawCPlaneAxes"):
        captured = await _capture(**size, **{option: True})
        assert Path(captured["filePath"]).read_bytes() != plain_bytes, option

    transparent = await _capture(**size, transparentBackground=True)
    assert _png(transparent["filePath"])[2] == _RGBA


async def _frustum() -> list[float]:
    result = await _ok(
        "rhino_execute",
        {
            "code": "import scriptcontext as sc\nimport Rhino\n"
            "c = Rhino.DocObjects.ViewportInfo(sc.doc.Views.ActiveView.ActiveViewport)\n"
            "print('|'.join(repr(v) for v in (c.FrustumLeft, c.FrustumRight, c.FrustumBottom, c.FrustumTop)))\n"
        },
    )
    return [float(value) for value in result["output"].strip().split("|")]


@pytest.mark.parametrize("size", [(200, 600), (600, 200), (300, 300)])
@pytest.mark.parametrize("box", [(100, 5), (5, 100)])
async def test_zoom_extents_shows_everything_in_a_picture_of_any_shape(
    size: tuple[int, int], box: tuple[int, int]
) -> None:
    await _ok("rhino_execute", {"code": "import rhinoscriptsyntax as rs\nrs.DeleteObjects(rs.AllObjects())"})
    await _ok(
        "rhino_create",
        {"type": "BOX", "origin": [0, 0, 0], "width": box[0], "depth": box[1], "height": 5},
    )
    before = await _frustum()
    captured = await _capture(
        width=size[0], height=size[1], view="Top", displayMode="Shaded",
        zoomExtents=True, transparentBackground=True,
    )
    assert await _frustum() == pytest.approx(before)
    with Image.open(captured["filePath"]) as picture:
        # Where the box is. Cut off, it would touch an edge.
        left, top, right, bottom = picture.convert("RGBA").getchannel("A").getbbox()
    assert 0 < left < right < size[0]
    assert 0 < top < bottom < size[1]


async def test_the_largest_request_ends_without_a_prompt() -> None:
    """Rhino cannot write 40000 x 40000 pixels. It must say so, not wait or pretend."""
    refused = await _call("rhino_viewport", {"width": 9000, "height": 4000, "scale": 10})
    assert _is_error(refused), refused
    assert "40000 x 40000" in str(refused)
    assert "smaller" in str(refused)
    assert "limits" in str(refused)
    await _assert_idle()

    await _capture(width=200, height=150)


async def test_a_folder_with_letters_outside_ascii_works(tmp_path: Path) -> None:
    folder = tmp_path / "André 日本"
    folder.mkdir()
    old = await _set_temp(str(folder))
    try:
        captured = await _capture(width=200, height=150)
        assert Path(captured["filePath"]).is_relative_to(folder)
    finally:
        await _set_temp(old)


async def test_an_unusable_folder_is_refused_and_nothing_is_captured(tmp_path: Path) -> None:
    # A file where the capture folder should be. rhino_execute needs "rook" itself.
    (tmp_path / "rook").mkdir()
    (tmp_path / "rook" / "viewports").write_text("")
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    old = await _set_temp(str(tmp_path))
    try:
        refused = await _call(
            "rhino_viewport", {"width": 200, "height": 150, "displayMode": "Wireframe"}
        )
        assert _is_error(refused), refused
        assert "Nothing was changed" in str(refused)
        assert "TEMP" in str(refused)
        assert (await _modes())[1] == "Shaded"
        await _assert_idle()
    finally:
        await _set_temp(old)
