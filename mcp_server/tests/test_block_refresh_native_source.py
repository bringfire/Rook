"""Source-level guards for rhino_block_refresh.

Given a .3dm that is not one, Rhino opens a message box that ``bQuiet`` does
not suppress, and waits for a person. The native plug-in only runs inside
Rhino; the behavioural counterpart is in ``test_block_refresh_live.py``.
"""

from __future__ import annotations

import pytest

from .test_layer_object_tools_native_source import _public_tools
from .test_block_locked_instances_native_source import _body, _in_order


def test_the_file_is_checked_before_rhino_is_given_it() -> None:
    _in_order(
        _body("void HandleBlockRefresh("),
        "if (!CRhinoFileUtilities::FileExists(linkedPath)) throw std::invalid_argument(",
        # Only .3dm: Rhino reads other formats through their own import plug-ins.
        "if (ON_FileSystemPath::FilePathHas3dmExtension(linkedPath, false) && !Has3dmStartSection(linkedPath))"
        " throw std::invalid_argument(",
        "UpdateLinkedInstanceDefinition(",
    )


def test_only_the_start_of_the_file_is_read() -> None:
    # Rhino loads some files whose end is missing, which a full read refuses.
    body = _body("static bool Has3dmStartSection(")
    _in_order(body, "if (!file.FileIsOpen()) return true;", "return file.Read3dmStartSection(")
    assert "Read3dmTables" not in body and "ONX_Model" not in body


def test_a_refresh_that_fails_does_not_say_refreshed() -> None:
    body = _body("void HandleBlockRefresh(")
    _in_order(
        body,
        "bool refreshed =",
        "wr.success = refreshed;",
        'wr.data["refreshed"] = refreshed;',
        "if (!refreshed) wr.data[\"error\"] =",
    )


@pytest.mark.asyncio
async def test_the_description_says_when_a_refresh_is_refused_and_what_can_wait(monkeypatch) -> None:
    text = (await _public_tools(monkeypatch))["rhino_block_refresh"].description
    for part in ("missing", "not a readable .3dm", "left as it was", "DWG", "waits"):
        assert part in text, part
