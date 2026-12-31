"""Live checks of rhino_block_refresh with good, damaged and missing .3dm files.

Rhino answers some damaged files with a message box that only a person can
close. A test that meets one fails after WAIT seconds and leaves that Rhino
blocked: the tests after it fail too.
"""

from __future__ import annotations

import asyncio
import os

import pytest

from rook.server import _mcp_tool_executor

from .conftest import _is_error
from .test_block_link_live import _content, _instance_box, _run, _write_file

pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

WAIT = 20
# The source file after the change, and where the block is then.
TALLER = "source.Objects.Delete(next(iter(source.Objects)).Id)\n" \
    "source.Objects.AddBrep(rg.Box(rg.Plane.WorldXY, rg.Interval(10, 12), rg.Interval(4, 5), rg.Interval(0, 3)).ToBrep())"
REFRESHED = [100, 0, 0, 102, 1, 3]


async def _link(path: str) -> list[float]:
    """Links the file and returns where the block is."""
    await _write_file(path, "")
    res = await _mcp_tool_executor("rhino_block_link", {
        "path": path, "name": "LINKED", "updateType": "linked", "insertionPoint": [100, 0, 0]})
    assert not _is_error(res), res
    return await _instance_box("LINKED")


async def _refresh() -> dict:
    try:
        return await asyncio.wait_for(_mcp_tool_executor("rhino_block_refresh", {"name": "LINKED"}), WAIT)
    except asyncio.TimeoutError:
        pytest.fail("rhino_block_refresh waits for a person")


def _change(path: str, change) -> None:
    with open(path, "rb") as handle:
        data = handle.read()
    with open(path, "wb") as handle:
        handle.write(change(data))


NOT_3DM = {
    "zero bytes": lambda d: b"",
    "text": lambda d: b"not a Rhino file",
    "header only": lambda d: d[:32],
    "header and garbage": lambda d: d[:32] + b"x" * 5000,
    "no header": lambda d: b"x" * 32 + d[32:],
    "version 0": lambda d: d[:24] + b"       0" + d[32:],
    "drawing renamed": lambda d: b"AC1032" + bytes(5000),
}


@pytest.mark.parametrize("damage", NOT_3DM)
async def test_a_file_that_is_no_3dm_is_refused_and_the_block_stays(fresh_document, tmp_path, damage):
    path = str(tmp_path / "source.3dm")
    placed = await _link(path)
    before = await _content()
    _change(path, NOT_3DM[damage])
    res = await _refresh()
    assert _is_error(res), res
    assert "not a readable .3dm" in str(res) and "left as it was" in str(res), res
    assert await _content() == before
    assert await _instance_box("LINKED") == placed

    # The link still works once the file is good again.
    await _write_file(path, TALLER)
    res = await _refresh()
    assert not _is_error(res), res
    assert await _instance_box("LINKED") == REFRESHED


async def test_a_missing_file_is_named(fresh_document, tmp_path):
    path = str(tmp_path / "source.3dm")
    placed = await _link(path)
    os.remove(path)
    res = await _refresh()
    assert _is_error(res), res
    assert "not found" in str(res) and "source.3dm" in str(res) and "left as it was" in str(res), res
    assert await _instance_box("LINKED") == placed


@pytest.mark.parametrize("kind", ["empty", "newer Rhino", "cut in half"])
async def test_a_file_rhino_does_not_take_is_not_called_refreshed(fresh_document, tmp_path, kind):
    path = str(tmp_path / "source.3dm")
    placed = await _link(path)
    if kind == "empty":
        await _write_file(path, "", box=False)
    elif kind == "newer Rhino":
        _change(path, lambda d: d[:24] + b"      90" + d[32:])
    else:
        _change(path, lambda d: d[: len(d) // 2])
    res = await _refresh()
    assert _is_error(res), res
    assert "'refreshed': True" not in str(res) and "left as it was" in str(res), res
    assert await _instance_box("LINKED") == placed


@pytest.mark.parametrize("kind", ["Rhino 2", "Rhino 5", "Rhino 8", "text after the end", "last byte missing"])
async def test_a_file_rhino_can_read_is_refreshed(fresh_document, tmp_path, kind):
    path = str(tmp_path / "source.3dm")
    placed = await _link(path)
    await _write_file(path, TALLER)
    if kind in ("Rhino 2", "Rhino 5"):
        await _run(f"""
import Rhino
assert Rhino.FileIO.File3dm.Read({path!r}).Write({path!r}, {kind[-1]})
""")
    if kind == "text after the end":
        _change(path, lambda d: d + b"text")
    if kind == "last byte missing":
        _change(path, lambda d: d[:-1])
    res = await _refresh()
    assert not _is_error(res), res
    assert res["refreshed"] is True, res
    assert await _instance_box("LINKED") == REFRESHED
