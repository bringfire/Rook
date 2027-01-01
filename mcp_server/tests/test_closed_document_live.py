"""Live-Rhino tests: a call that names a closed document is refused and changes nothing.

Such a call used to work in whatever document was active, and reported success.
With a RookNative from before this rule most of these tests fail, because the
call succeeds or changes the open document.

Run:
    pytest -m requires_rhino mcp_server/tests/test_closed_document_live.py

The Rhino named by ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID must run a
RookNative built from this source. The tests REPLACE its active document.
"""

from __future__ import annotations

import asyncio
import os
import sys
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any, AsyncIterator

import pytest

from .conftest import (  # noqa: F401 — fixture import
    _SRC,
    _get_harness_scope_from_env,
    _is_error,
    named_rhino,
    named_test_rhino,
    reset_document,
)


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

BOX = "<the box>"  # stands for its id, which each test learns when it makes the box
WRITE = "import scriptcontext as sc\nsc.doc.Strings.SetString('rook', 'wrong')"
TOP_FACE = {"ids": [BOX], "direction": [0, 0, 1], "faceIndex": 5}

CALLS = [
    ("/execute", {"code": WRITE}),
    ("/command", {"command": "_-SelNone"}),
    ("/command", {"command": "_-Point 0,0,0"}),
    ("/document/units", {"units": "Feet"}),
    ("/undo", {}),
    ("/delete", {"ids": [BOX]}),
    ("/select", {"ids": []}),
    ("/viewport", {}),
    ("/gumball/activate", {"ids": [BOX]}),
    ("/gumball/extrude", {**TOP_FACE, "distance": 5}),
    ("/gumball/cut", {**TOP_FACE, "distance": -1}),
    ("/scene/graph/reconcile", {}),
]
CHANGES_NOTHING = {"/viewport", "/scene/graph/reconcile"}
READS = ["/document", "/objects", "/layers", "/selection", "/materials", "/views", "/groups", "/blocks"]


def _each(calls: list[tuple[str, dict[str, Any]]]) -> Any:
    names = [f"{route} {body.get('command', '')}".strip() for route, body in calls]
    return pytest.mark.parametrize(("route", "body"), calls, ids=names)


@pytest.fixture(autouse=True)
def _gumball_off(named_rhino):
    """Skips without a test Rhino. The gumball outlives its document, so switch it off."""
    yield
    asyncio.run(_ok("/gumball/deactivate", {}))


async def _route(route: str, body: dict[str, Any], method: str = "POST") -> dict[str, Any]:
    from rook.bridge import call_rhino

    named_test_rhino()
    port, pid = _get_harness_scope_from_env()
    return await call_rhino(route, method, body, port=port, process_id=pid, timeout=40)


async def _ok(route: str, body: dict[str, Any], method: str = "POST") -> Any:
    result = await _route(route, body, method)
    assert not _is_error(result), result
    return result["data"]


async def _script(code: str) -> str:
    return (await _ok("/execute", {"code": code}))["output"].strip()


async def _active() -> int:
    return (await _ok("/document", {}, "GET"))["documentSerialNumber"]


async def _state(serial: int = 0) -> dict[str, Any]:
    """What a refused call must leave alone.

    Read without a script, which would itself become the last undo step.
    """
    named = {"documentSerialNumber": serial} if serial else {}
    return {
        "document": await _ok("/document", named, "GET"),  # with units and the modified flag
        "objects": await _ok("/objects", named, "GET"),
        "selection": await _ok("/selection", named, "GET"),
        "strings": await _ok("/usertext/document-get", named),
        "gumball": await _ok("/gumball/status", {}, "GET"),
    }


def _add_box(document: str) -> str:
    """Python that adds a 10 x 10 x 10 box named "box" to that document and prints its id."""
    return f"""
import Rhino
attributes = Rhino.DocObjects.ObjectAttributes()
attributes.Name = "box"
box = Rhino.Geometry.BoundingBox(0, 0, 0, 10, 10, 10)
print({document}.Objects.AddBrep(Rhino.Geometry.Brep.CreateFromBox(box), attributes))
"""


async def _fill() -> str:
    """One named, selected box in the active document."""
    box = await _script(_add_box("Rhino.RhinoDoc.ActiveDoc"))
    assert (await _ok("/select", {"ids": [box]}))["selectedCount"] == 1
    return box


async def _start() -> tuple[int, int, str]:
    """The serial number of a closed document, that of the active one, and the box in it."""
    await reset_document()
    closed = await _active()
    await reset_document()
    active = await _active()
    assert await _script(f"import Rhino\nprint(Rhino.RhinoDoc.FromRuntimeSerialNumber({closed}) is None)") == "True"
    assert active != closed
    return closed, active, await _fill()


def _with_box(body: dict[str, Any], box: str) -> dict[str, Any]:
    return {**body, "ids": [box]} if body.get("ids") == [BOX] else body


def _assert_refused(answer: Any, closed: int, active: int) -> None:
    """The whole text of the design, section 4.1, for an unsaved active document."""
    text = answer if isinstance(answer, str) else " ".join(str(value) for value in answer.values())
    assert (
        f"The document that this call names (documentSerialNumber {closed}) is not open: it was closed or "
        "replaced, or the number is wrong. No open document was changed. The active document is a new, "
        f"unsaved one (documentSerialNumber {active}). In a RookChat conversation, ask the user to reopen "
        "the conversation with the + button in that document's Rook panel. Otherwise read that document "
        f"with rhino_document first, then repeat the call with documentSerialNumber {active}."
    ) in text


def _height(state: dict[str, Any]) -> float:
    """Of the only object. The extruded box keeps its old top inside, so Rhino's volume says little."""
    [item] = state["objects"]["objects"]
    assert item["bbox"]["min"] == [0, 0, 0] and item["bbox"]["max"][:2] == [10, 10]
    return item["bbox"]["max"][2]


# --- closed ---------------------------------------------------------------------


@_each(CALLS)
async def test_a_call_for_a_closed_document_changes_nothing(route: str, body: dict[str, Any]) -> None:
    closed, active, box = await _start()
    earlier = await _state()
    await _script("import Rhino\nRhino.RhinoDoc.ActiveDoc.Objects.AddPoint(Rhino.Geometry.Point3d(1, 2, 3))")
    before = await _state()
    assert before["objects"]["totalCount"] == 2

    result = await _route(route, {**_with_box(body, box), "documentSerialNumber": closed})

    assert result["success"] is False, result
    _assert_refused(result["data"], closed, active)
    assert await _state() == before
    # The last undo step is still the point, and only the point.
    await _ok("/undo", {})
    assert (await _state())["objects"] == earlier["objects"]


@pytest.mark.parametrize("route", READS)
async def test_a_read_of_a_closed_document_is_refused(route: str) -> None:
    closed, active, _ = await _start()

    result = await _route(route, {"documentSerialNumber": closed}, "GET")

    assert result["success"] is False, result
    _assert_refused(result["data"], closed, active)
    await _ok(route, {"documentSerialNumber": active}, "GET")


@pytest.mark.parametrize("named", ["closed", "active"])
async def test_a_number_in_the_address_of_a_post_is_refused(named: str) -> None:
    closed, active, _ = await _start()
    before = await _state()

    result = await _route(f"/execute?documentSerialNumber={closed if named == 'closed' else active}", {"code": WRITE})

    assert result["success"] is False, result
    assert "Send documentSerialNumber in the JSON body, not in the address." in result["data"]
    assert await _state() == before


@_each(CALLS)
async def test_the_same_call_without_a_number_works(route: str, body: dict[str, Any]) -> None:
    """So the refusals above do not come from a bad body, and _state() sees what each call changes."""
    await reset_document()
    box = await _fill()
    before = await _state()

    data = await _ok(route, _with_box(body, box))

    after = await _state()
    assert (after == before) is (route in CHANGES_NOTHING)
    if route in ("/gumball/extrude", "/gumball/cut"):
        [item] = data
        assert item["ObjectId"] == box
        assert item["Success"] is True and item["Error"] is None, item
        assert _height(before) == 10
        assert _height(after) == pytest.approx(10 + body["distance"])


# --- open, but not active ---------------------------------------------------------


@asynccontextmanager
async def _another_document() -> AsyncIterator[tuple[int, str]]:
    """An open document that is not the active one, with a box."""
    # Kept in sticky: without a reference Python frees the document at some point.
    output = await _script(
        "import Rhino, scriptcontext\ndoc = Rhino.RhinoDoc.CreateHeadless(None)\n"
        f"scriptcontext.sticky['rook_test_doc'] = doc\nprint(doc.RuntimeSerialNumber)\n{_add_box('doc')}"
    )
    serial, box = output.split()
    try:
        yield int(serial), box
    finally:
        await _script("import scriptcontext\nscriptcontext.sticky.pop('rook_test_doc').Dispose()")


@_each(
    [
        ("/execute", {"code": WRITE}),
        ("/document/units", {"units": "Feet"}),
        ("/gumball/extrude", {**TOP_FACE, "distance": 5}),
    ]
)
async def test_an_open_document_is_changed_although_another_is_active(route: str, body: dict[str, Any]) -> None:
    await reset_document()
    await _fill()
    async with _another_document() as (other, box):
        active_before, other_before = await _state(), await _state(other)
        assert active_before["document"]["documentSerialNumber"] != other

        data = await _ok(route, {**_with_box(body, box), "documentSerialNumber": other})

        other_after = await _state(other)
        assert await _state() == active_before
        if route == "/execute":
            assert other_after["strings"] != other_before["strings"]
            assert "wrong" in str(other_after["strings"])
        elif route == "/document/units":
            assert other_before["document"]["units"] != "feet"
            assert other_after["document"]["units"] == "feet"
        else:
            [item] = data
            assert item["Success"] is True and item["Error"] is None, item
            assert (_height(other_before), _height(other_after)) == (10, 15)


@_each([("/gumball/activate", {"ids": [BOX]}), ("/scene/graph/reconcile", {})])
async def test_work_for_the_active_document_only_is_refused_in_another(route: str, body: dict[str, Any]) -> None:
    await reset_document()
    await _fill()
    async with _another_document() as (other, box):
        before = await _state(), await _state(other)

        result = await _route(route, {**_with_box(body, box), "documentSerialNumber": other})

        assert result["success"] is False, result
        assert result["data"]["errorCode"] == "document_not_active"
        assert f"documentSerialNumber {other}" in result["data"]["errorMessage"]
        assert (await _state(), await _state(other)) == before


# --- the other ways in ------------------------------------------------------------


async def test_a_locked_mcp_server_whose_document_was_closed(tmp_path: Path) -> None:
    """RookChat starts its Rook server like this, locked to the document of its panel."""
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client
    from rook.agent.chat.acp_storage import RookBinding
    from rook.agent.chat.prime_runtime import build_rook_mcp_server

    await reset_document()
    document = await _ok("/document", {}, "GET")
    closed = document["documentSerialNumber"]
    _, pid = _get_harness_scope_from_env()
    server = build_rook_mcp_server(
        RookBinding(
            profile="full",
            host_generation_id=document["hostGenerationId"],
            rhino_document_serial=closed,
            route_process_id=pid,
        )
    )
    locked = {entry.name: entry.value for entry in server.env}
    assert locked["ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER"] == str(closed)
    parameters = StdioServerParameters(
        command=sys.executable,
        args=server.args,
        cwd=str(_SRC.parent),
        env={**os.environ, "ANTHROPIC_API_KEY": "", "PYTHONPATH": str(_SRC), **locked},
    )
    tools = [("rhino_document", {}), ("rhino_execute", {"code": WRITE})]

    with open(tmp_path / "server-stderr.log", "w", encoding="utf-8") as errlog:
        async with stdio_client(parameters, errlog=errlog) as (read, write), ClientSession(read, write) as session:

            async def call(name: str, arguments: dict[str, Any]) -> str:
                answer = await asyncio.wait_for(session.call_tool(name, arguments), timeout=60)
                return "\n".join(item.text for item in answer.content)

            await asyncio.wait_for(session.initialize(), timeout=60)
            while_open = [await call(*tool) for tool in tools]
            assert str(closed) in while_open[0]
            assert not any("is not open" in text for text in while_open)
            assert "wrong" in str((await _state())["strings"])

            await reset_document()
            active = await _active()
            await _fill()
            before = await _state()

            for tool in tools:
                _assert_refused(await call(*tool), closed, active)
            assert await _state() == before


async def test_a_companion_route_for_a_closed_document() -> None:
    """A Tier 3 capture is made by the C# companion, which looks the document up itself."""
    closed, active, _ = await _start()
    built = await _script(
        "import System\n"
        "rook = [a for a in System.AppDomain.CurrentDomain.GetAssemblies() if a.GetName().Name == 'Rook']\n"
        "print(any(a.GetType('Rook.ClosedDocumentException') is not None for a in rook))"
    )
    if built != "True":
        pytest.skip("the companion (Rook.rhp) in this Rhino is missing or not built from this source")
    before = await _state()

    result = await _route("/viewport", {"captureBackend": "tier3", "documentSerialNumber": closed})

    assert result["success"] is False, result
    _assert_refused(result["data"], closed, active)
    assert await _state() == before
