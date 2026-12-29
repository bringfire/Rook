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
    assert "FindDisplayAttrsDesc(" in _code(_read(HELPER))
    for path in (VIEWPORT, DISPLAY_MODE):
        source = _code(_read(path))
        assert "ResolveDisplayModeByName(" in source, path.name
        assert "FindDisplayAttrsDesc(" not in source, path.name


def test_unknown_display_mode_is_refused_before_anything_changes() -> None:
    handler = _code(_handle_viewport())
    resolved = handler.index("ResolveDisplayModeByName(")

    for change in ("create_directories(", "RunScript(", ".SetVP(", "ApplyDisplayMode("):
        assert resolved < handler.index(change), change


def test_refusal_names_the_modes_and_the_next_call() -> None:
    helper = _extract_function(_read(HELPER), "ResolveDisplayModeByName")

    assert "throw std::invalid_argument(" in helper
    assert "DisplayModeNames()" in helper
    assert "rhino_display_modes" in helper


def test_mode_is_set_before_the_view_and_the_capture_and_read_back_after() -> None:
    handler = _code(_handle_viewport())

    apply = handler.index("ApplyDisplayMode(*view, requestedDisplayModeId);")
    capture = handler.index("captureCmd.c_str()")
    read_back = handler.index(
        "const std::string appliedDisplayMode = AppliedDisplayModeName(*view);"
    )
    assert apply < handler.index("viewCmd.c_str()") < capture < read_back
    assert 'data["displayMode"] = appliedDisplayMode;' in handler


def test_a_mode_rhino_did_not_take_is_an_error_on_both_routes() -> None:
    apply = _code(_extract_function(_read(HELPER), "inline void ApplyDisplayMode"))
    set_mode = apply.index(".SetDisplayMode(modeId)")
    compare = apply.index("ON_UuidCompare(view.ActiveViewport().m_v.m_display_mode_id, modeId) != 0")
    assert set_mode < compare < apply.index("throw std::runtime_error(")

    route = _code(_extract_function(_read(DISPLAY_MODE), "void HandleSetDisplayMode"))
    assert route.index("ApplyDisplayMode(*pView, targetId);") < route.index('result["applied"] = true;')


def test_a_mode_is_found_by_the_english_name_that_rook_lists() -> None:
    """The SDK lookup takes the localized name; /display-modes lists the English one."""
    helper = _code(_extract_function(_read(HELPER), "ResolveDisplayModeByName"))
    assert "CompareNoCase(pAttrs->EnglishName()) == 0" in helper


@pytest.mark.asyncio
async def test_tool_description_states_the_name_rule(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_viewport"]
    text = tool.inputSchema["properties"]["displayMode"]["description"]

    assert "rhino_display_modes" in text
    assert "refused" in text
