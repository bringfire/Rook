"""Source-level guards for the picture that ``rhino_viewport`` takes.

``POST /viewport`` put the file name first in ``_-ViewCaptureToFile``. The
command ends at the file name, so size, scale, grid, axes and transparency were
never read, and the response repeated the requested size. The native plug-in
only runs inside Rhino, so these tests pin the code that prevents this. They
run without Rhino.

What needs no Rhino at all (limits, file name, folder, PNG and frustum) is in
``ViewportCaptureChecks.h`` and is tested by ``ViewportCaptureChecksTests.cpp``,
which every native build runs. The behavioural counterparts are in
``test_viewport_capture_live.py``.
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
    tried = handler.index("TryCaptureFolder(filePath)")
    refused = handler.index("if (trial != FolderTrial::Usable)")
    assert tried < refused
    tried = handler.index("throw", refused)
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
    assert "fitted = zoomedView && zoomedViewport &&" in handler
    assert zoomed < fitted < handler.index("captureCmd.c_str()")
    # It changes the camera, so it must be undone with the rest.
    assert handler.index("ON_Viewport savedVP = vp.VP();") < zoomed
    restored = handler.index("viewport->SetVP(savedVP, false)")
    assert fitted < restored
    # Without it there is no picture, and the error comes after the camera is back.
    assert handler.index("if (fitted)") < handler.index("captureCmd.c_str()")
    assert restored < handler.index("if (!fitted)") < handler.index("ReadPngSize(")


def test_the_view_is_painted_between_the_mode_and_everything_that_depends_on_it() -> None:
    """A capture uses the display mode that the view was last painted with, Zoom Extents
    fits what that paint showed, and Redraw only asks Rhino to paint later."""
    handler = _handle_viewport()
    paint = handler.index("view->UpdateWindow();")
    # UpdateWindow paints only what a Redraw asked for, and other code can set a mode without one.
    asked = handler.index("if (!ModeOfLastPaintIfOther(*view, vp).empty())")
    assert handler.index("ApplyDisplayMode(") < asked < handler.index("view->Redraw();") < paint
    for later in ("viewCmd.c_str()", "SetVP(pNamedView->m_vp", "_-Zoom", "captureCmd.c_str()"):
        assert paint < handler.index(later), later
    # Painting can run other code, which can close the view.
    closed = handler.index("closed while Rhino painted it")
    assert paint < handler.index("FromRuntimeSerialNumber(viewSn)", paint) < closed
    assert closed < handler.index("wrongMode = ModeOfLastPaintIfOther(")


def test_a_view_that_would_show_another_mode_is_not_captured() -> None:
    """A minimized Rhino paints nothing."""
    handler = _handle_viewport()
    checked = handler.index("wrongMode = ModeOfLastPaintIfOther(*view, vp);")
    refused = handler.index("throw", handler.index("if (!wrongMode.empty())"))
    assert handler.index("view->UpdateWindow();") < checked < refused
    # Refused before the camera changes.
    for change in ("RunScript(", "SetVP("):
        assert refused < handler.index(change), change
    # The advice fits the reason. No live test can switch redrawing off: Rhino
    # switches it on again when the script ends.
    assert "WhyNotPainted()" in handler
    why = _extract_function(_read(NATIVE / "Models" / "DisplayModes.h"), "inline std::string WhyNotPainted")
    assert why.index("IsDrawingEnabled()") < why.index("RedrawEnabled = True") < why.index("IsIconic(")


def test_zoom_extents_in_a_locked_view_is_refused_before_anything_changes() -> None:
    """Zoom Extents does nothing there, and Rhino takes no other camera."""
    handler = _handle_viewport()
    locked = handler.index("if (zoomExtents && view->ActiveViewport().m_v.m_bLockedProjection)")
    refused = handler.index("throw", locked)
    for change in ("TryCaptureFolder(", "ApplyDisplayMode(", "RunScript(", ".SetVP("):
        assert refused < handler.index(change), change


def test_the_corrected_camera_is_checked_and_stays_out_of_the_view_undo_list() -> None:
    fit = _extract_function(_read(VIEWPORT), "static bool ZoomOutToPictureShape")
    assert "!camera.GetFrustum(" in fit
    assert "!camera.SetFrustum(" in fit
    # The last argument is bAddToViewStack, which is true if it is left out.
    assert "!viewport.SetVP(camera, true, false)" in fit


def test_every_native_build_runs_the_checks_that_need_no_rhino() -> None:
    build = _read(NATIVE.parents[1] / "build_native.ps1")
    assert "ViewportCaptureChecksTests.cpp" in build
    assert '"$viewportCaptureTestExecutable"\n' in build.replace("\r\n", "\n")


@pytest.mark.asyncio
async def test_tool_description_states_what_the_reported_size_is(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_viewport"]
    assert "real size" in tool.description
    assert "width x scale" in tool.inputSchema["properties"]["scale"]["description"]
    assert "locked" in tool.inputSchema["properties"]["zoomExtents"]["description"]
    assert "minimized" in tool.inputSchema["properties"]["displayMode"]["description"]


def test_the_overlay_route_reports_the_size_of_the_view_that_is_captured() -> None:
    """The reconcile review asks /viewport for a picture of that shape."""
    from rook.reconcile import review

    overlay = _extract_function(
        _read(NATIVE / "Handlers" / "ReconcileOverlayHandler.cpp"), "void HandleReconcileOverlayShow("
    )
    framed = overlay.index("FrameActiveViewportToBounds(")
    # The same view as in /viewport, after the framing.
    assert overlay.index("targetDoc->ActiveView()") > framed
    assert "ScreenPortSize()" in overlay
    assert '{"viewportSize", ' in overlay

    limits = f"{review.CAPTURE_MIN_PX}, {review.CAPTURE_MAX_PX})"
    source = _read(VIEWPORT)
    assert f'"width", 800, {limits}' in source
    assert f'"height", 600, {limits}' in source
