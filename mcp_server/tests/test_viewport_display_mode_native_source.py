"""Source-level guards for the display mode in ``rhino_viewport``.

``POST /viewport`` typed the requested name into ``_-SetDisplayMode``. That
command waits at "Select a display mode" for any name it does not accept (an
unknown name, or "Shaded_NO LINES"), which blocked Rhino until it was closed.
For "Copy of Pen" it set "Pen" instead, and the response still said "Copy of
Pen". The native plug-in only runs inside Rhino, so these tests pin the code
that prevents this. They run without Rhino.

The behavioural counterparts are in ``test_viewport_display_mode_live.py``.
"""

from __future__ import annotations

import re

import pytest

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _public_tools, _read

HELPER = NATIVE / "Models" / "DisplayModes.h"
VIEWPORT = NATIVE / "Handlers" / "ViewportHandler.cpp"
DISPLAY_MODE = NATIVE / "Handlers" / "DisplayModeHandler.cpp"


def _handle_viewport() -> str:
    return _extract_function(_read(VIEWPORT), "void HandleViewport")


def _code(source: str) -> str:
    """The source without // comments."""
    return re.sub(r"//[^\n]*", "", source)


def test_viewport_does_not_type_the_display_mode_into_a_command() -> None:
    assert "_-SetDisplayMode" not in _code(_read(VIEWPORT))


def test_no_caller_text_reaches_a_command_line_in_viewport() -> None:
    """Commands are fixed text, or built from the capture path and numbers."""
    handler = _code(_handle_viewport())
    scripts = re.findall(r"RunScript\(docRuntimeSn, ([^,]+), 0\)", handler)

    assert sorted(scripts) == sorted(
        ["viewCmd.c_str()", 'L"_-Zoom _All _Extents"', "captureCmd.c_str()"]
    )
    # viewCmd comes only from the fixed table of standard views.
    assert "std::wstring viewCmd = ViewNameToCommand(viewName);" in handler


def test_both_routes_share_one_display_mode_lookup() -> None:
    for path in (VIEWPORT, DISPLAY_MODE):
        source = _code(_read(path))
        assert "ResolveDisplayMode(" in source, path.name
        assert "FindDisplayAttrsDesc(" not in source, path.name
        assert "CompareNoCase(pAttrs->" not in source, path.name


def test_unknown_display_mode_is_refused_before_anything_changes() -> None:
    handler = _code(_handle_viewport())
    resolved = handler.index(": ResolveDisplayMode(displayMode);")

    for change in ("create_directories(", "RunScript(", ".SetVP(", "ApplyDisplayMode("):
        assert resolved < handler.index(change), change


def test_refusal_names_the_modes_and_the_next_call() -> None:
    helper = _extract_function(_read(HELPER), "inline ON_UUID ResolveDisplayMode(")

    assert "throw std::invalid_argument(" in helper
    assert "DisplayModeNames()" in helper
    assert "rhino_display_modes" in helper


def test_mode_is_set_before_the_view_and_the_capture_and_read_back_after() -> None:
    handler = _code(_handle_viewport())

    apply = handler.index("ApplyDisplayMode(*view, requestedDisplayModeId);")
    capture = handler.index("captureCmd.c_str()")
    read_back = handler.index("AppliedDisplayModeName(*view, *viewport)")
    assert apply < handler.index("viewCmd.c_str()") < capture < read_back


def test_an_unidentified_mode_is_reported_as_unknown_not_as_a_mode_name() -> None:
    """The response said "current", which reads like the name of a mode."""
    assert '"current"' not in _code(_read(HELPER))

    handler = _code(_handle_viewport())
    assert "appliedDisplayMode.empty() ? nlohmann::json(nullptr)" in handler
    assert "Rhino did not say which display mode" in handler


def test_the_view_is_looked_up_again_after_the_commands() -> None:
    """A command can run other code that closes the view or changes the detail."""
    handler = _code(_handle_viewport())
    after = handler[handler.index("captureCmd.c_str(), 0)"):]

    view = after.index("view = CRhinoView::FromRuntimeSerialNumber(viewSn);")
    viewport = after.index("CRhinoViewport::FromRuntimeSerialNumber(viewportSn)")
    gone = after.index("if (!view || !viewport)")
    restore = after.index("viewport->SetVP(savedVP, false)")
    changed = after.index("view->ActiveViewport().RuntimeSerialNumber() != viewportSn")
    assert view < viewport < gone < after.index("AppliedDisplayModeName(") < restore < changed
    # The saved camera belongs to that viewport, never to the one active now.
    assert "view->ActiveViewport().SetVP" not in after
    assert "vpRestore" not in after


def test_a_picture_of_another_view_is_an_error() -> None:
    """The first view can be open and unchanged while Rhino captured another one."""
    handler = _code(_handle_viewport())
    after = handler[handler.index("captureCmd.c_str(), 0)"):]

    doc = after.index("CRhinoDoc::FromRuntimeSerialNumber(docRuntimeSn)")
    active = after.index("activeView->RuntimeSerialNumber() != viewSn")
    assert doc < active < after.index("Another view or layout detail became active")


def test_the_target_is_restored_and_a_failed_restore_is_reported() -> None:
    """SetVP can move the target, which is the point the user orbits around."""
    handler = _code(_handle_viewport())
    assert handler.index("savedTarget = vp.Target();") < handler.index("RunScript(")
    assert "viewport->SetTarget(savedTarget, false);" in handler
    assert 'data["cameraNote"] =' in handler[handler.index("if (!cameraRestored)"):]


def test_an_id_must_be_complete_and_nothing_else() -> None:
    """ON_UuidFromString ignores text after the id."""
    parse = _extract_function(_read(HELPER), "inline ON_UUID ParseDisplayModeId(")
    assert "IEquals(UuidToString(id), " in parse
    for path in (HELPER, DISPLAY_MODE):
        source = _code(_read(path)).replace(_code(parse), "")
        assert "ParseDisplayModeId(" in source, path.name
        assert "ON_UuidFromString(" not in source, path.name


def test_tier3_gets_a_checked_mode_id_instead_of_the_callers_text() -> None:
    """The managed lookup takes the start of a name, and ignores an unknown one."""
    handler = _code(_handle_viewport())
    tier3 = handler[handler.index('if (captureBackend == "tier3")'):]
    tier3 = tier3[: tier3.index("switch (invokeResult)")]

    resolve = tier3.index("ResolveDisplayMode(requested)")
    refuse = tier3.index("CRookServer::SendError(res, ex.what());")
    invoke = tier3.index("InvokeViewportCaptureTier3WithBody(")
    assert resolve < refuse < invoke
    replaced = tier3.index('body["displayMode"] =')
    assert replaced < tier3.index("forwardBody = body.dump();") < invoke
    assert "forwardBody" in tier3[invoke:]
    # "current" keeps its meaning there: capture with the mode the view has.
    assert 'IEquals(requested, "current")' in tier3


def test_a_mode_rhino_did_not_take_is_an_error_on_both_routes() -> None:
    apply = _code(_extract_function(_read(HELPER), "inline void ApplyDisplayMode"))
    set_mode = apply.index(".SetDisplayMode(modeId)")
    compare = apply.index("ON_UuidCompare(view.ActiveViewport().m_v.m_display_mode_id, modeId) != 0")
    assert set_mode < compare < apply.index("throw std::runtime_error(")

    route = _code(_extract_function(_read(DISPLAY_MODE), "void HandleSetDisplayMode"))
    assert route.index("ApplyDisplayMode(*pView, targetId);") < route.index('result["applied"] = true;')


def test_a_mode_is_found_by_the_english_name_that_rook_lists() -> None:
    """/display-modes lists the English name, so that one wins over a localized one."""
    helper = _code(_extract_function(_read(HELPER), "inline ON_UUID ResolveDisplayMode("))
    english = helper.index("CompareNoCase(pAttrs->EnglishName()) == 0")
    local = helper.index("CompareNoCase(pAttrs->LocalName()) == 0")
    assert english < local
    assert "english.empty() ? local : english" in helper


def test_a_name_that_two_modes_share_is_refused_with_their_ids() -> None:
    helper = _extract_function(_read(HELPER), "inline ON_UUID ResolveDisplayMode(")
    ambiguous = helper[helper.index("if (matches.size() > 1)"):]
    ambiguous = ambiguous[: ambiguous.index("}")]

    assert "throw std::invalid_argument(" in ambiguous
    assert "DisplayModeIds(matches)" in ambiguous
    assert "Nothing was changed" in ambiguous


@pytest.mark.asyncio
async def test_tool_description_states_the_name_rule(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_viewport"]
    text = tool.inputSchema["properties"]["displayMode"]["description"]

    assert "rhino_display_modes" in text
    assert "refused" in text
    assert "id" in text.split()
