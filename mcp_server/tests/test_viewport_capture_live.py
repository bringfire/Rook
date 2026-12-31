"""Live-Rhino tests: the picture ``rhino_viewport`` writes is the one asked for.

These tests delete all objects, and change the views, the TMP folder and the
capture settings of the Rhino they use. So they use only the Rhino named by
ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID. Start one for testing, for example with
``rhino_workbench_launch``, which returns both numbers. Never name a Rhino that
somebody works in. Without the two variables every test is skipped, and if they do
not name one running Rhino every test fails; in both cases nothing is sent to any
Rhino. ``test_viewport_capture_live_guard.py`` proves that.

That Rhino must run a RookNative built from this source.

Run:
    pytest -m requires_rhino mcp_server/tests/test_viewport_capture_live.py
"""

from __future__ import annotations

import getpass
import os
import struct
import subprocess
from pathlib import Path
from typing import Any, AsyncIterator

import pytest
import pytest_asyncio
from PIL import Image, ImageChops

from .conftest import _is_error
from .test_runscript_safety_live import _assert_owned_runtime_binding
from .test_viewport_display_mode_live import _assert_idle, _call, _camera, _modes, _ok, _run


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_RGB, _RGBA = 2, 6


@pytest.fixture(autouse=True)
def _only_a_rhino_started_for_testing() -> None:
    """Runs before every test here, and sends nothing itself."""
    missing = [n for n in ("ROOK_RHINO_PORT", "ROOK_RHINO_PROCESS_ID") if not os.environ.get(n)]
    if missing:
        pytest.skip(f"{' and '.join(missing)} not set: these tests delete all objects, "
                    "so they need a Rhino that was started for testing")
    _assert_owned_runtime_binding()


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
    # Another Rhino can use the same folder.
    assert f"_{os.environ['ROOK_RHINO_PROCESS_ID']}_" in Path(captured["filePath"]).name


@pytest.mark.parametrize(
    ("width", "used"),
    # As a 32-bit number, the last one is 200.
    [(50, 100), (4294967496, 4000)],
)
async def test_a_size_outside_the_limits_is_reported(width: int, used: int) -> None:
    captured = await _capture(width=width, height=150, scale=0)
    assert (captured["width"], captured["height"]) == (used, 150)
    assert f"width {width}, height 150, scale 0" in captured["message"]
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


async def _reference(path: Path, option: str | None) -> Image.Image:
    """The same picture, taken by RhinoCommon instead of the command."""
    await _run(f"""
import scriptcontext as sc, Rhino, System.Drawing
capture = Rhino.Display.ViewCapture()
capture.Width, capture.Height = 300, 200
capture.ScaleScreenItems = capture.Preview = capture.TransparentBackground = False
for name in ("DrawGrid", "DrawAxes", "DrawGridAxes"):
    setattr(capture, name, name == {option!r})
bitmap = capture.CaptureToBitmap(sc.doc.Views.ActiveView)
bitmap.Save({str(path)!r}, System.Drawing.Imaging.ImageFormat.Png)
bitmap.Dispose()
""")
    with Image.open(path) as picture:
        return picture.convert("RGB")


# Two pictures of one view can differ by 1 of 255 in a pixel. World axes make a difference of
# 37, the grid and the axes of the construction plane more, and another display mode over 50.
_SAME = 8


def _difference(first: Image.Image, second: Image.Image) -> int:
    """The largest difference of a colour, from 0 to 255."""
    difference = ImageChops.difference(first.convert("RGB"), second.convert("RGB"))
    return max(high for _low, high in difference.getextrema())


def _looks_same(first: str, second: str) -> bool:
    with Image.open(first) as a, Image.open(second) as b:
        return _difference(a, b) <= _SAME


async def test_grid_axes_and_transparency_reach_the_picture(tmp_path: Path) -> None:
    await _ok("rhino_create", {"type": "SPHERE", "center": [0, 0, 0], "radius": 5})
    size = {"width": 300, "height": 200, "displayMode": "Shaded"}
    options = {None: None, "drawGrid": "DrawGrid", "drawWorldAxes": "DrawAxes",
               "drawCPlaneAxes": "DrawGridAxes"}

    pictures = {}
    for asked in options:
        captured = await _capture(**size, **({asked: True} if asked else {}))
        assert _png(captured["filePath"])[2] == _RGB
        with Image.open(captured["filePath"]) as picture:
            pictures[asked] = picture.convert("RGB")
    for asked, name in options.items():
        reference = await _reference(tmp_path / f"{name}.png", name)
        # Each option draws its own thing, and not that of another one.
        differences = {a: _difference(pictures[a], reference) for a in options}
        assert [a for a in options if differences[a] <= _SAME] == [asked], differences

    transparent = await _capture(**size, transparentBackground=True)
    assert _png(transparent["filePath"])[2] == _RGBA
    # Rhino remembers options, so the next plain picture must turn them off again.
    plain = await _capture(**size)
    assert _png(plain["filePath"])[2] == _RGB
    with Image.open(plain["filePath"]) as picture:
        assert _difference(picture, pictures[None]) <= _SAME


@pytest.mark.parametrize("zoom", [False, True])
async def test_the_first_picture_after_a_mode_change_shows_the_new_mode(zoom: bool) -> None:
    """A capture uses the mode of the last paint, and Zoom Extents fits what that paint showed."""

    async def picture(mode: str) -> str:
        captured = await _capture(width=300, height=200, displayMode=mode, zoomExtents=zoom)
        assert captured["displayMode"] == mode
        return captured["filePath"]

    for before, after in (("Wireframe", "Shaded"), ("Shaded", "Wireframe"), ("Wireframe", "Ghosted")):
        await picture(before)
        # A new object, never painted in the other mode: until then Zoom Extents fits its lines.
        await _run("import rhinoscriptsyntax as rs\nrs.DeleteObjects(rs.AllObjects() or [])")
        await _ok("rhino_create", {"type": "SPHERE", "center": [0, 0, 0], "radius": 5})
        old, first, second = await picture(before), await picture(after), await picture(after)
        assert not _looks_same(first, old), f"{before} to {after}: the first picture shows {before}"
        assert _looks_same(first, second), f"{before} to {after}: the first two pictures differ"


async def _show_rhino(command: int) -> None:
    await _run(f"""
import ctypes, Rhino
from ctypes import wintypes
show = ctypes.windll.user32.ShowWindow
show.argtypes = [wintypes.HWND, ctypes.c_int]
show(int(Rhino.RhinoApp.MainWindowHandle().ToInt64()), {command})
Rhino.RhinoApp.Wait()
""")


async def test_a_mode_that_a_minimized_rhino_cannot_show_is_refused() -> None:
    """Rhino paints nothing while it is minimized, so the picture would show the old mode."""
    await _ok("rhino_create", {"type": "SPHERE", "center": [0, 0, 0], "radius": 5})
    size = {"width": 300, "height": 200}
    shaded = await _capture(**size, displayMode="Shaded")
    folder = Path(shaded["filePath"]).parent
    minimize, restore = 7, 4  # without taking the focus from the person at the computer
    await _show_rhino(minimize)
    try:
        # Nothing to paint, so this one is right.
        same = await _capture(**size)
        assert _looks_same(same["filePath"], shaded["filePath"])

        own = f"*_{os.environ['ROOK_RHINO_PROCESS_ID']}_*.png"  # another Rhino can use the folder
        frustum, files = await _frustum(), set(folder.glob(own))
        refused = await _call(
            "rhino_viewport", {**size, "displayMode": "Wireframe", "zoomExtents": True}
        )
        assert _is_error(refused), refused
        assert "minimized" in str(refused)
        assert "'Shaded'" in str(refused) and "'Wireframe'" in str(refused)
        assert set(folder.glob(own)) == files
        assert await _frustum() == frustum
        await _assert_idle()
        # Also if the mode was set by an earlier call.
        assert _is_error(await _call("rhino_viewport", size))
    finally:
        await _show_rhino(restore)
    # The next call that the message names.
    captured = await _capture(**size)
    assert captured["displayMode"] == "Wireframe"
    assert not _looks_same(captured["filePath"], shaded["filePath"])


async def _frustum() -> list[float]:
    output = await _run(
        "import scriptcontext as sc\nimport Rhino\n"
        "c = Rhino.DocObjects.ViewportInfo(sc.doc.Views.ActiveView.ActiveViewport)\n"
        "print('|'.join(repr(v) for v in (c.FrustumLeft, c.FrustumRight, c.FrustumBottom, c.FrustumTop)))\n"
    )
    return [float(value) for value in output.split("|")]


_WIDE, _TALL = (900, 300), (300, 600)
# The title of the view that is active before and after. When another view becomes active,
# Rhino's Properties panel sometimes gives it the title of the view before. With one title
# for both, that changes nothing.
_VIEW = "Perspective"


async def _set_up_view(projection: str, shape: tuple[int, int]) -> None:
    """One long box, seen from the side in a new view of a known shape and projection.

    A new view, because making one of Rhino's own views float and docking it again
    crashed Rhino 8 (stack overflow in RhinoCore.dll).
    """
    if shape == _WIDE:
        box = (100, 5, 5)
    else:
        box = (5, 100, 5) if projection == "Top" else (5, 5, 100)
    output = await _run(f"""
import scriptcontext as sc, Rhino, System.Drawing
import rhinoscriptsyntax as rs
from Rhino.Geometry import Box, Interval, Plane, Point3d
if rs.AllObjects():
    rs.DeleteObjects(rs.AllObjects())
box = {box!r}
sc.doc.Objects.AddBox(Box(Plane.WorldXY, *[Interval(0, side) for side in box]))
perspective = Rhino.Display.DefinedViewportProjection.Perspective
view = sc.doc.Views.Add({_VIEW!r}, perspective,
                        System.Drawing.Rectangle(50, 50, {shape[0]}, {shape[1]}), True)
view.Size = System.Drawing.Size({shape[0]}, {shape[1]})
sc.doc.Views.ActiveView = view
viewport = view.ActiveViewport
if {projection!r} == "Top":
    # With the title: without it Rhino calls the view "Top".
    viewport.SetProjection(Rhino.Display.DefinedViewportProjection.Top, {_VIEW!r}, False)
else:
    x, z = box[0] / 2.0, box[2] / 2.0
    viewport.SetCameraLocations(Point3d(x, 2, z), Point3d(x + 20, -200, z + 20))
    if {projection!r} == "TwoPoint":
        viewport.ChangeToTwoPointPerspectiveProjection(50.0)
view.Redraw()
print(viewport.Size.Width, viewport.Size.Height, viewport.IsParallelProjection,
      viewport.IsTwoPointPerspectiveProjection)
""")
    assert output == f"{shape[0]} {shape[1]} {projection == 'Top'} {projection == 'TwoPoint'}"


@pytest_asyncio.fixture
async def _view_closed_after(_only_a_rhino_started_for_testing: None) -> AsyncIterator[None]:
    yield
    await _run(f"""
import scriptcontext as sc
views = list(sc.doc.Views)
sc.doc.Views.ActiveView = [v for v in views if v.MainViewport.Name == {_VIEW!r} and not v.Floating][0]
for view in views:
    if view.Floating:
        view.Close()
""")


async def _box_in_picture(width: int, height: int) -> tuple[int, int, int, int]:
    captured = await _capture(
        width=width, height=height, displayMode="Shaded", zoomExtents=True, transparentBackground=True
    )
    with Image.open(captured["filePath"]) as picture:
        return picture.convert("RGBA").getchannel("A").getbbox()


@pytest.mark.parametrize(
    ("projection", "shape"),
    [("Top", _WIDE), ("Top", _TALL), ("Perspective", _WIDE), ("Perspective", _TALL), ("TwoPoint", _WIDE)],
)
async def test_zoom_extents_shows_the_whole_view_in_a_picture_of_any_shape(
    projection: str, shape: tuple[int, int], _view_closed_after: None
) -> None:
    await _set_up_view(projection, shape)
    before = await _frustum()
    # In the shape of the viewport nothing is corrected. This is what Rhino shows. In a
    # perspective view it leaves almost no margin, so "touches no edge" would not do here.
    whole = await _box_in_picture(*shape)
    assert 0 < whole[0] < whole[2] < shape[0] and 0 < whole[1] < whole[3] < shape[1]

    for width, height in ((300, 300), (200, 600), (600, 200)):
        # The view, smaller, in the middle of the picture. Cut off, the box would be larger.
        scale = min(width / shape[0], height / shape[1])
        expected = [
            (side - shape[i % 2] / 2) * scale + (width, height)[i % 2] / 2
            for i, side in enumerate(whole)
        ]
        assert await _box_in_picture(width, height) == pytest.approx(expected, abs=2), (width, height)
        assert await _frustum() == pytest.approx(before)


@pytest.mark.parametrize("shape", [_WIDE, _TALL])
async def test_the_review_picture_shows_all_that_the_overlay_framed(
    shape: tuple[int, int], _view_closed_after: None
) -> None:
    from rook.bridge import call_rhino
    from rook.reconcile.review import _focus_item

    port, process_id = (int(os.environ[f"ROOK_RHINO_{name}"]) for name in ("PORT", "PROCESS_ID"))

    async def call(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None) -> dict[str, Any]:
        return await call_rhino(endpoint, method, data, port=port, process_id=process_id)

    await _set_up_view("Top", shape)
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    serial_number, object_id = (await _run(
        "import scriptcontext as sc\nimport rhinoscriptsyntax as rs\n"
        "print(sc.doc.RuntimeSerialNumber, rs.AllObjects()[0])"
    )).split()
    session = {"document_serial_number": int(serial_number), "unit_scale": 1.0}
    # The whole box is the target, so the label of the overlay is in the middle, not at an end.
    box = {"min": [0, 0, 0], "max": [100, 5, 5] if shape == _WIDE else [5, 100, 5]}
    item = {
        "item_id": "R1", "after_uuid": object_id, "risk_tier": "routine_proposal",
        "summary_line": "", "why_needs_review": "", "after_bounds_m": box,
    }
    try:
        focused = await _focus_item(call, session, item, capture_viewport=True)
        assert focused["viewport_image_error"] is None
        assert focused["camera_framed"] is True
        assert _png(focused["viewport_image_path"])[:2] == shape

        # The two ends of the box along the long side of the view, in pixels.
        side = 0 if shape == _WIDE else 1
        corners = await _run(f"""
import scriptcontext as sc
from Rhino.Geometry import Point3d
viewport = sc.doc.Views.ActiveView.ActiveViewport
for corner in ({box["min"]!r}, {box["max"]!r}):
    at = viewport.WorldToClient(Point3d(*corner))
    print(at.X, at.Y)
""")
        ends = sorted(float(line.split()[side]) for line in corners.splitlines())
        assert 0 < ends[0] < ends[1] < shape[side]

        # The box is what differs from the same picture without it.
        await _run("import rhinoscriptsyntax as rs\nrs.DeleteObjects(rs.AllObjects())")
        empty = await _capture(width=shape[0], height=shape[1])
        with Image.open(focused["viewport_image_path"]) as a, Image.open(empty["filePath"]) as b:
            changed = ImageChops.difference(a.convert("RGB"), b.convert("RGB")).convert("L")
        shown = changed.point(lambda value: 255 * (value > _SAME)).getbbox()
        assert (shown[side], shown[side + 2]) == pytest.approx(ends, abs=4)
    finally:
        await call("/reconcile/overlay/clear", "POST", {"documentSerialNumber": int(serial_number)})
    await _assert_idle()


async def test_the_corrected_camera_is_not_in_the_view_undo_list(_view_closed_after: None) -> None:
    undo = "import rhinoscriptsyntax as rs\nrs.Command('_UndoView')"
    zoom = "import rhinoscriptsyntax as rs\nrs.Command('_-Zoom {}')"
    await _set_up_view("Top", _WIDE)

    async def view_width() -> float:
        left, right, _, _ = await _frustum()
        return right - left

    # UndoView works here: it brings back what was shown before a zoom.
    await _run(zoom.format("_All _Extents"))
    zoomed = await view_width()
    await _run(zoom.format("_Factor 0.5"))
    assert await view_width() == pytest.approx(2 * zoomed)
    await _run(undo)
    assert await view_width() == pytest.approx(zoomed)

    # Zoom Extents shows the same width, so only the correction has another one.
    await _capture(width=300, height=300, zoomExtents=True)
    for _ in range(2):
        await _run(undo)
        assert await view_width() == pytest.approx(zoomed)


async def test_zoom_extents_in_a_locked_view_is_refused_and_changes_nothing(_view_closed_after: None) -> None:
    await _set_up_view("Perspective", _WIDE)
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    await _run("import scriptcontext as sc\nsc.doc.Views.ActiveView.ActiveViewport.LockedProjection = True")
    camera, frustum = await _camera(), await _frustum()

    refused = await _call(
        "rhino_viewport",
        {"width": 300, "height": 300, "zoomExtents": True, "displayMode": "Wireframe"},
    )
    assert _is_error(refused), refused
    assert "locked" in str(refused)
    assert "without zoomExtents" in str(refused)
    # The camera text has the display mode in it.
    assert await _camera() == camera
    assert await _frustum() == frustum
    await _assert_idle()

    # The next call that the message names.
    captured = await _capture(width=300, height=300)
    assert (captured["width"], captured["height"]) == (300, 300)
    assert await _camera() == camera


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


async def test_a_folder_that_forbids_deleting_is_refused_and_nothing_is_captured(tmp_path: Path) -> None:
    folder = tmp_path / "rook" / "viewports"
    folder.mkdir(parents=True)
    user = getpass.getuser()
    # Deleting a file is allowed by the file or by its folder, so forbid both.
    for rule in (f"{user}:(DC)", f"{user}:(OI)(IO)(DE)"):
        subprocess.run(["icacls", str(folder), "/deny", rule], check=True, capture_output=True)
    await _ok("rhino_display_mode_set", {"name": "Shaded"})
    old = await _set_temp(str(tmp_path))
    try:
        refused = await _call(
            "rhino_viewport", {"width": 200, "height": 150, "displayMode": "Wireframe"}
        )
        assert _is_error(refused), refused
        assert "cannot be deleted" in str(refused)
        assert "TEMP" in str(refused)
        assert (await _modes())[1] == "Shaded"
        assert [f.stat().st_size for f in folder.iterdir()] == [0]
        await _assert_idle()
    finally:
        await _set_temp(old)
        subprocess.run(
            ["icacls", str(folder), "/remove:d", user, "/T"], check=True, capture_output=True
        )
