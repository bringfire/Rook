"""Source-level guards for the picture that ``rhino_viewport`` takes.

``POST /viewport`` put the file name first in ``_-ViewCaptureToFile``. The
command ends at the file name, so size, scale, grid, axes and transparency were
never read, and the response repeated the requested size. The native plug-in
only runs inside Rhino, so these tests pin the code that prevents this. They
run without Rhino.

The behavioural counterparts are in ``test_viewport_capture_live.py``.
"""

from __future__ import annotations

import re

import pytest

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _public_tools, _read

VIEWPORT = NATIVE / "Handlers" / "ViewportHandler.cpp"

_OPTIONS = [
    "_Unit=_Pixels",
    "_LockAspectRatio=_No",
    "_Width=",
    "_Height=",
    "_Scale=",
    "_DrawGrid=",
    "_DrawWorldAxes=",
    "_DrawCPlaneAxes=",
    "_TransparentBackground=",
]


def _handle_viewport() -> str:
    """HandleViewport without // comments."""
    return re.sub(r"//[^\n]*", "", _extract_function(_read(VIEWPORT), "void HandleViewport"))


def _capture_command() -> str:
    handler = _handle_viewport()
    start = handler.index("std::wstring captureCmd")
    return handler[start : handler.index(";", start)]


def test_every_capture_option_comes_before_the_file_name() -> None:
    command = _capture_command()
    file_name = command.index("filePath")
    for option in _OPTIONS:
        assert command.index(option) < file_name, option


def test_options_rhino_remembers_are_set_before_the_size() -> None:
    """With Unit=Inches there is no Scale option, so "_Scale=1" becomes the file name.
    With LockAspectRatio=Yes the height changes the width."""
    command = _capture_command()
    assert command.index("_Unit=_Pixels") < command.index("_LockAspectRatio=_No")
    assert command.index("_LockAspectRatio=_No") < command.index("_Width=")


def test_capture_path_never_goes_through_the_ansi_code_page() -> None:
    handler = _handle_viewport()
    assert ".string()" not in handler
    assert 'data["filePath"] = WideToUtf8(filePath.c_str());' in handler


def test_folder_is_tried_before_anything_changes() -> None:
    """Rhino saves on the desktop, and reports success, if it cannot use the folder."""
    handler = _handle_viewport()
    tried = handler.index("std::ofstream(filePath")
    for change in ("ApplyDisplayMode(", "RunScript(", ".SetVP("):
        assert tried < handler.index(change), change


def test_reported_size_is_read_from_the_file() -> None:
    handler = _handle_viewport()
    read = handler.index("ReadPngSize(filePath, pngWidth, pngHeight)")
    assert handler.index("captureCmd.c_str()") < read
    assert read < handler.index('data["width"] = pngWidth;')
    assert 'data["height"] = pngHeight;' in handler


def test_zoom_extents_is_fitted_to_the_shape_of_the_picture() -> None:
    """Rhino zooms to the shape of the viewport and cuts off the longer side."""
    handler = _handle_viewport()
    zoomed = handler.index("_-Zoom _All _Extents")
    fitted = handler.index("ZoomOutToPictureShape(*zoomedView, *zoomedViewport, width, height);")
    assert zoomed < fitted < handler.index("captureCmd.c_str()")
    # It changes the camera, so it must be undone with the rest.
    assert handler.index("ON_Viewport savedVP = vp.VP();") < zoomed
    assert fitted < handler.index("viewport->SetVP(savedVP, false)")


@pytest.mark.asyncio
async def test_tool_description_states_what_the_reported_size_is(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_viewport"]
    assert "real size" in tool.description
    assert "width x scale" in tool.inputSchema["properties"]["scale"]["description"]
