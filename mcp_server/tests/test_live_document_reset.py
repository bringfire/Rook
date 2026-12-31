"""The live tests' document reset must not destroy a user's unsaved work.

With one Rhino open, Rook connects to it by itself. So a test run started
without naming a throwaway Rhino works on whatever the user has open.
These tests run the reset's real script against a stand-in for Rhino.
"""

from __future__ import annotations

import contextlib
import io
import sys
import types

import pytest

from . import conftest

PID = 4242


class FakeRhino:
    def __init__(self, *, modified: bool) -> None:
        self.serial = 1
        self.doc = types.SimpleNamespace(RuntimeSerialNumber=1, Modified=modified)
        self.new_works = True

    async def tool(self, name, arguments):
        if name == "rhino_execute":
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                exec(arguments["code"], {})
            return {"success": True, "output": output.getvalue()}
        assert (name, arguments) == ("rhino_document_ops", {"action": "new"})
        if self.doc.Modified or not self.new_works:
            return {"success": False, "data": {"errorCode": "new_document_failed"}}
        self.serial += 1
        self.doc = types.SimpleNamespace(RuntimeSerialNumber=self.serial, Modified=False)
        return {"success": True, "name": "Untitled"}


@pytest.fixture
def rhino(monkeypatch):
    from rook import server

    fake = FakeRhino(modified=True)

    class RhinoDoc:
        ActiveDoc = property(lambda self: fake.doc)

    process = types.SimpleNamespace(GetCurrentProcess=lambda: types.SimpleNamespace(Id=PID))
    monkeypatch.setitem(sys.modules, "Rhino", types.SimpleNamespace(RhinoDoc=RhinoDoc()))
    monkeypatch.setitem(
        sys.modules,
        "System",
        types.SimpleNamespace(Diagnostics=types.SimpleNamespace(Process=process)),
    )
    monkeypatch.setattr(server, "_mcp_tool_executor", fake.tool)
    monkeypatch.setattr(conftest, "_documents_of_this_run", set())
    monkeypatch.delenv("ROOK_RHINO_PORT", raising=False)
    monkeypatch.delenv("ROOK_RHINO_PROCESS_ID", raising=False)
    return fake


def _name_session(monkeypatch, pid: int) -> None:
    monkeypatch.setenv("ROOK_RHINO_PORT", "9000")
    monkeypatch.setenv("ROOK_RHINO_PROCESS_ID", str(pid))


async def _assert_refused(rhino) -> None:
    before = rhino.doc

    result = await conftest.reset_document()

    assert result["data"]["errorCode"] == "not_a_test_document"
    assert rhino.doc is before
    assert rhino.doc.Modified is True


@pytest.mark.asyncio
async def test_reset_refuses_unsaved_work_in_an_unnamed_rhino(rhino):
    await _assert_refused(rhino)


@pytest.mark.asyncio
async def test_reset_refuses_when_connected_to_another_rhino_than_the_named_one(rhino, monkeypatch):
    _name_session(monkeypatch, PID + 1)

    await _assert_refused(rhino)


@pytest.mark.asyncio
async def test_reset_drops_changes_in_the_named_rhino(rhino, monkeypatch):
    _name_session(monkeypatch, PID)

    assert not conftest._is_error(await conftest.reset_document())
    assert rhino.doc.RuntimeSerialNumber == 2


@pytest.mark.asyncio
async def test_reset_drops_changes_in_a_document_it_created(rhino):
    rhino.doc.Modified = False
    assert not conftest._is_error(await conftest.reset_document())
    rhino.doc.Modified = True

    assert not conftest._is_error(await conftest.reset_document())
    assert rhino.doc.RuntimeSerialNumber == 3


@pytest.mark.asyncio
async def test_a_document_opened_after_the_reset_is_not_a_test_document(rhino):
    rhino.doc.Modified = False
    await conftest.reset_document()
    rhino.doc = types.SimpleNamespace(RuntimeSerialNumber=77, Modified=True)

    await _assert_refused(rhino)


@pytest.mark.asyncio
async def test_reset_passes_on_a_failure_of_new(rhino):
    rhino.doc.Modified = False
    rhino.new_works = False

    result = await conftest.reset_document()

    assert result["data"]["errorCode"] == "new_document_failed"
