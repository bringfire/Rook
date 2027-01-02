"""Live-Rhino tests: a call that names a closed document is refused and changes nothing.

Such a call used to work in whatever document was active, and reported success.
With a RookNative from before this rule most of these tests fail, because the
call succeeds or changes the open document.

Run:
    pytest -m requires_rhino mcp_server/tests/test_closed_document_live.py

The Rhino named by ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID must run a
RookNative and a companion (Rook.rhp) built from this source. Without a companion
its tests are skipped, or fail if ROOK_LIVE_REQUIRE_COMPANION=1. The tests
REPLACE the active document, and open Grasshopper with a definition of their own.

The image tests save pictures in the user's artifact folder (%APPDATA%\\Rook),
because the companion knows no other, and delete exactly those through Rook.
"""

from __future__ import annotations

import asyncio
import os
import sys
from contextlib import asynccontextmanager
from functools import lru_cache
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
ACTIVE = "<the active document>"  # stands for its serial number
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
    ("/viewport", {"view": "Top", "zoomExtents": True}),
    ("/gumball/activate", {"ids": [BOX]}),
    ("/gumball/extrude", {**TOP_FACE, "distance": 5}),
    ("/gumball/cut", {**TOP_FACE, "distance": -1}),
    ("/scene/graph/reconcile", {}),
]
GENERATION_HEADER = "X-Rook-Expected-Host-Generation"
# With that header these routes demand the number of a document, so a call that
# leaves it out cannot be pinned.
NOT_PINNED_WITHOUT_A_NUMBER = {"/delete"}
READS = ["/document", "/objects", "/layers", "/selection", "/materials", "/views", "/groups", "/blocks"]


def _each(calls: list[tuple[str, dict[str, Any]]]) -> Any:
    names = [f"{route} {body.get('command', '')}".strip() for route, body in calls]
    return pytest.mark.parametrize(("route", "body"), calls, ids=names)


@lru_cache
def _host_generation(pid: int) -> str:
    """Of the named Rhino, read once, so that a Rhino which takes over its port is refused."""
    from rook.rhino_launch import OwnedRhinoDiscovery

    return OwnedRhinoDiscovery().read_owned_record(pid).raw["hostGenerationId"]


@pytest.fixture(autouse=True)
def _pinned_rhino(named_rhino, monkeypatch):
    """Skips without a test Rhino. Every request, also of reset and teardown, is for that Rhino only."""
    from rook.bridge import NATIVE_CLIENT_HEADERS

    _, pid = _get_harness_scope_from_env()
    monkeypatch.setitem(NATIVE_CLIENT_HEADERS, GENERATION_HEADER, _host_generation(pid))
    yield
    asyncio.run(_ok("/gumball/deactivate", {}))  # the gumball outlives its document


async def _route(route: str, body: dict[str, Any], method: str = "POST", timeout: float = 40) -> dict[str, Any]:
    from rook.bridge import call_rhino

    named_test_rhino()
    port, pid = _get_harness_scope_from_env()
    return await call_rhino(route, method, body, port=port, process_id=pid, timeout=timeout)


async def _ok(route: str, body: dict[str, Any], method: str = "POST") -> Any:
    result = await _route(route, body, method)
    assert not _is_error(result), result
    return result["data"]


async def _ok_without_a_number(route: str, body: dict[str, Any]) -> Any:
    from rook.bridge import NATIVE_CLIENT_HEADERS

    assert "documentSerialNumber" not in body
    if route not in NOT_PINNED_WITHOUT_A_NUMBER:
        return await _ok(route, body)
    await _active()  # refused if it is not the same Rhino any more
    with pytest.MonkeyPatch.context() as patch:
        patch.delitem(NATIVE_CLIENT_HEADERS, GENERATION_HEADER)
        return await _ok(route, body)


async def _script(code: str) -> str:
    return (await _ok("/execute", {"code": code}))["output"].strip()


async def _active() -> int:
    return (await _ok("/document", {}, "GET"))["documentSerialNumber"]


async def _state(serial: int = 0) -> dict[str, Any]:
    """What a refused call must leave alone, in the active document or in the one with that number.

    Read without a script, which would itself become the last undo step. So the
    cameras are not in it (see _cameras).
    """
    named = {"documentSerialNumber": serial or await _active()}
    return {
        "document": await _ok("/document", named, "GET"),  # with units and the modified flag
        "objects": await _ok("/objects", named, "GET"),
        "layers": await _ok("/layers", named, "GET"),
        "selection": await _ok("/selection", named, "GET"),
        "strings": (await _ok("/usertext/document-get", named))["userStrings"],
        "gumball": await _ok("/gumball/status", {}, "GET"),
        "graph": await _ok("/scene/graph", {}, "GET"),  # always of the active document
    }


async def _cameras() -> str:
    """Of every view of the active document. This runs a script."""
    return await _script(
        "import Rhino\n"
        "for view in Rhino.RhinoDoc.ActiveDoc.Views:\n"
        "    port = view.ActiveViewport\n"
        "    print(port.Name, port.CameraLocation, port.CameraTarget, port.CameraUp, port.GetFrustum())"
    )


async def _make_graph_stale() -> None:
    """The scene graph notes an object's layer when the object changes, not when the layer is renamed."""
    await _script("import Rhino\nRhino.RhinoDoc.ActiveDoc.Layers[0].Name = 'Renamed'")


def _graph_layers(state: dict[str, Any]) -> list[str]:
    return [node["layer"] for node in state["graph"]["nodes"]]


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


def _text(answer: Any) -> str:
    return answer if isinstance(answer, str) else " ".join(str(value) for value in answer.values())


def _assert_refused(answer: Any, closed: int, active: int) -> None:
    """The whole text of the design, section 4.1, for an unsaved active document."""
    assert (
        f"The document that this call names (documentSerialNumber {closed}) is not open: it was closed or "
        "replaced, or the number is wrong. No open document was changed. The active document is a new, "
        f"unsaved one (documentSerialNumber {active}). In a RookChat conversation, ask the user to reopen "
        "the conversation with the + button in that document's Rook panel. Otherwise read that document "
        f"with rhino_document first, then repeat the call with documentSerialNumber {active}."
    ) in _text(answer)


def _height(state: dict[str, Any]) -> float:
    """Of the only object. The extruded box keeps its old top inside, so Rhino's volume says little."""
    [item] = state["objects"]["objects"]
    assert item["bbox"]["min"] == [0, 0, 0] and item["bbox"]["max"][:2] == [10, 10]
    return item["bbox"]["max"][2]


def _assert_picture(path: str, width: int, height: int) -> None:
    """A PNG of that size. Deletes it."""
    picture = Path(path)
    head = picture.read_bytes()[:24]
    picture.unlink()
    assert head[:8] == b"\x89PNG\r\n\x1a\n"
    assert (int.from_bytes(head[16:20], "big"), int.from_bytes(head[20:24], "big")) == (width, height)


async def test_a_request_for_another_rhino_is_refused(monkeypatch) -> None:
    """Shows that the requests of this file carry the pin of _pinned_rhino, and that Rhino looks at it."""
    from rook.bridge import NATIVE_CLIENT_HEADERS

    await reset_document()
    before = await _state()
    with monkeypatch.context() as patch:
        patch.setitem(NATIVE_CLIENT_HEADERS, GENERATION_HEADER, "0" * 32)
        result = await _route("/execute", {"code": WRITE})

    assert result["success"] is False, result
    assert result["data"]["errorCode"] == "host_generation_mismatch"
    assert await _state() == before


# --- closed ---------------------------------------------------------------------


@_each(CALLS)
async def test_a_call_for_a_closed_document_changes_nothing(route: str, body: dict[str, Any]) -> None:
    closed, active, box = await _start()
    await _make_graph_stale()
    cameras = await _cameras()
    earlier = await _state()
    assert _graph_layers(earlier) != ["Renamed"]
    await _script("import Rhino\nRhino.RhinoDoc.ActiveDoc.Objects.AddPoint(Rhino.Geometry.Point3d(1, 2, 3))")
    before = await _state()
    assert before["objects"]["totalCount"] == 2

    result = await _route(route, {**_with_box(body, box), "documentSerialNumber": closed})

    assert result["success"] is False, result
    _assert_refused(result["data"], closed, active)
    assert await _state() == before
    # The next undo step is still the point, and only the point. What lies before it is not checked.
    await _ok("/undo", {})
    assert (await _state())["objects"] == earlier["objects"]
    assert await _cameras() == cameras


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
    """So the refusals above do not come from a bad body, and the checks there see what each call does."""
    await reset_document()
    box = await _fill()
    if route == "/scene/graph/reconcile":
        await _make_graph_stale()
    cameras = await _cameras()
    before = await _state()
    assert before["selection"]["count"] == 1 and before["document"]["units"] == "millimeters"
    assert before["strings"] == {} and before["gumball"]["enabled"] is False

    data = await _ok_without_a_number(route, _with_box(body, box))

    after = await _state()
    changed = {part for part in before if after[part] != before[part]}
    objects = {item["id"]: item for item in after["objects"]["objects"]}
    if route == "/execute":
        assert after["strings"] == {"rook": "wrong"}
        assert changed <= {"strings", "document"}
    elif body.get("command") == "_-SelNone" or route == "/select":
        assert after["selection"]["count"] == 0
        assert changed <= {"selection", "objects", "document"}
        assert set(objects) == {box}
    elif route == "/command":
        [point] = set(objects) - {box}
        assert data["objectIds"] == [point]
        assert objects[point]["type"] == "Point"
        assert objects[point]["bbox"] == {"min": [0, 0, 0], "max": [0, 0, 0]}
        assert box in objects
    elif route == "/document/units":
        assert after["document"]["units"] == "feet"
        assert (data["previousUnits"], data["newUnits"]) == ("Millimeters", "Feet")
    elif route == "/undo":
        assert objects == {}  # the last step made the box
    elif route == "/delete":
        assert data["deletedCount"] == 1
        assert objects == {}
    elif route == "/viewport":
        assert data["viewName"] == "Top"
        _assert_picture(data["filePath"], 800, 600)
        assert changed <= {"document"}
        assert await _cameras() != cameras
    elif route == "/gumball/activate":
        assert data["enabled"] is True and data["objectCount"] == 1
        assert after["gumball"]["enabled"] is True
        assert set(objects) == {box}
    elif route == "/scene/graph/reconcile":
        assert data["changes"] == 1
        assert _graph_layers(before) != ["Renamed"] and _graph_layers(after) == ["Renamed"]
        assert changed == {"graph"}
    else:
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
        if route == "/document/units":
            assert other_before["document"]["units"] != "feet"
            assert other_after["document"]["units"] == "feet"
        else:
            [item] = data
            assert item["Success"] is True and item["Error"] is None, item
            assert (_height(other_before), _height(other_after)) == (10, 15)


# Rhino gives a Python script the active document, whatever document /execute names.
@_each([("/execute", {"code": WRITE}), ("/gumball/activate", {"ids": [BOX]}), ("/scene/graph/reconcile", {})])
async def test_work_for_the_active_document_only_is_refused_in_another(route: str, body: dict[str, Any]) -> None:
    await reset_document()
    await _fill()
    async with _another_document() as (other, box):
        before = await _state(), await _state(other)

        result = await _route(route, {**_with_box(body, box), "documentSerialNumber": other})

        assert result["success"] is False, result
        assert result["data"]["errorCode"] == "document_not_active"
        text = result["data"]["error" if route == "/execute" else "errorMessage"]
        assert f"documentSerialNumber {other}" in text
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

            async def call(name: str, arguments: dict[str, Any]) -> Any:
                return await asyncio.wait_for(session.call_tool(name, arguments), timeout=60)

            await asyncio.wait_for(session.initialize(), timeout=60)
            while_open = [await call(*tool) for tool in tools]
            for answer in while_open:
                assert not answer.isError, answer
                assert answer.structuredContent["success"] is True
            assert while_open[0].structuredContent["data"]["documentSerialNumber"] == closed
            assert (await _state())["strings"] == {"rook": "wrong"}

            await reset_document()
            active = await _active()
            await _fill()
            before = await _state()

            for tool in tools:
                answer = await call(*tool)
                assert answer.isError is True, answer
                assert answer.structuredContent["success"] is False
                _assert_refused(answer.structuredContent["data"], closed, active)
                [content] = answer.content
                _assert_refused(content.text, closed, active)
            assert await _state() == before


# --- the C# companion, which looks the document up itself --------------------------


CENTER_BOX = "28061aae-04fb-4cb5-ac45-16f3b66bc0a4"
BREP_PARAMETER = "919e146f-30ae-4aae-be34-4d72f555e7da"
TARGET = "<the Center Box component>"  # stands for its id on the canvas
PARAMETER = "<the Brep parameter>"
REFERENCE = {"guid": PARAMETER, "rhinoId": BOX}
NAMES = {"name": "thing", "mappings": [{"index": 0, "objectName": "new"}]}

COMPANION_CALLS = [
    ("/gh/bake", {"targets": [{"instanceGuid": TARGET, "outputIndex": 0}], "layerName": "Baked"}),
    ("/gh/bake", {"bakeAll": True, "layerName": "Baked"}),
    ("/gh/set-reference", REFERENCE),
    ("/gh/edit", {"require": {"rhino_units": "Millimeters"}}),
    ("/gh/edit", {"require": {"rhino_document_serial": ACTIVE}}),
    ("/block/set-object-names", NAMES),
    ("/viewport", {"captureBackend": "tier3", "width": 200, "height": 150}),
    ("/vision/capture-viewport", {"width": 200, "height": 150}),
    ("/vision/capture-depth", {"max_edge": 200}),
]
COMPANION_IDS = [
    "bake",
    "bake all",
    "set-reference",
    "edit units",
    "edit serial",
    "block names",
    "viewport tier3",
    "capture-viewport",
    "capture-depth",
]
_each_companion_call = pytest.mark.parametrize(("route", "body"), COMPANION_CALLS, ids=COMPANION_IDS)


@pytest.fixture
def companion(_pinned_rhino):
    """Skips, or fails with ROOK_LIVE_REQUIRE_COMPANION=1, when no Rook.rhp is loaded.

    One that is not built from this source is not skipped: the tests show what it does.
    """
    loaded = asyncio.run(
        _script(
            "import System\n"
            "print('Rook' in [a.GetName().Name for a in System.AppDomain.CurrentDomain.GetAssemblies()])"
        )
    )
    if loaded != "True":
        missing = "no companion (Rook.rhp) is loaded in this Rhino"
        if os.environ.get("ROOK_LIVE_REQUIRE_COMPANION") == "1":
            pytest.fail(missing)
        pytest.skip(missing)


@pytest.fixture
def canvas(companion):
    """A Grasshopper definition of its own: a Center Box with its default values, and an empty Brep parameter."""
    asyncio.run(_script("import Rhino\nRhino.RhinoApp.GetPlugInObject('Grasshopper').ShowEditor()"))
    asyncio.run(_ok("/gh/document/new", {}))
    own = asyncio.run(_ok("/gh/status", {}, "GET"))["documentId"]
    try:
        yield asyncio.run(_fill_canvas())
    finally:
        # A changed definition that stays open would stop Rhino from closing with a question.
        left = asyncio.run(
            _script(
                "import clr\nclr.AddReference('Grasshopper')\nimport Grasshopper\n"
                "server = Grasshopper.Instances.DocumentServer\n"
                f"for doc in [d for d in server if str(d.DocumentID) == '{own}']: server.RemoveDocument(doc)\n"
                f"print(len([d for d in server if str(d.DocumentID) == '{own}']))"
            )
        )
        assert left == "0"


async def _epoch() -> int:
    return (await _ok("/gh/snapshot", {}))["epoch"]


async def _components() -> dict[str, str]:
    """Name by id."""
    return {item["guid"]: item["name"] for item in (await _ok("/gh/query", {}, "GET"))["objects"]}


async def _fill_canvas() -> dict[str, str]:
    edit = {
        "epoch": await _epoch(),
        "create": [
            {"temp_id": "T1", "guid": CENTER_BOX, "pos": [100, 100]},
            {"temp_id": "T2", "guid": BREP_PARAMETER, "pos": [100, 300]},
        ],
    }
    made = (await _ok("/gh/edit", edit))["edit_summary"]["instance_guids"]
    for _ in range(50):
        components = (await _ok("/gh/snapshot", {}))["components"]
        if any(out.get("data", {}).get("count") for item in components for out in item.get("outputs", [])):
            return {TARGET: made["T1"], PARAMETER: made["T2"]}
        await asyncio.sleep(0.2)
    raise AssertionError(f"Grasshopper did not solve the definition: {components}")


async def _canvas_state(canvas: dict[str, str]) -> dict[str, Any]:
    return {
        "components": await _components(),
        "reference": (await _ok("/gh/get-reference", {"guid": canvas[PARAMETER]}, "GET"))["references"],
    }


async def _block_names() -> list[str]:
    details = await _ok("/block/objects-detailed", {"name": "thing", "documentSerialNumber": await _active()}, "GET")
    return [item["name"] for item in details["objects"]]


async def _pictures() -> set[str]:
    """The artifacts of the last days, and the captures in the temporary folder."""
    import tempfile

    listed = (await _ok("/vision/artifacts", {"limit": 50}, "GET"))["artifacts"]
    captures = Path(tempfile.gettempdir(), "rook", "viewports")
    return {item["artifact_id"] for item in listed} | {str(path) for path in captures.glob("*")}


async def _remove_artifact(answer: dict[str, Any]) -> None:
    """Only the one that this answer says it made."""
    data = answer.get("data")
    if isinstance(data, dict) and "artifact_id" in data:
        gone = await _ok(f"/vision/artifacts/{data['artifact_id']}", {}, "DELETE")
        assert gone == {"artifact_id": data["artifact_id"], "deleted": True}
        assert not Path(data["file_path"]).exists()


async def _with_block() -> None:
    """Block "thing" with one unnamed point."""
    await _script(
        "import Rhino\npoint = Rhino.Geometry.Point(Rhino.Geometry.Point3d(50, 0, 0))\n"
        "attributes = Rhino.DocObjects.ObjectAttributes()\n"
        "Rhino.RhinoDoc.ActiveDoc.InstanceDefinitions.Add("
        "'thing', '', Rhino.Geometry.Point3d.Origin, [point], [attributes])"
    )
    assert await _block_names() == [""]


async def _companion_body(
    route: str, body: dict[str, Any], canvas: dict[str, str], box: str, active: int
) -> dict[str, Any]:
    if "targets" in body:
        return {**body, "targets": [{**body["targets"][0], "instanceGuid": canvas[TARGET]}]}
    if body is REFERENCE:
        return {"guid": canvas[PARAMETER], "rhinoId": box}
    if route == "/gh/edit":
        require = {key: active if value == ACTIVE else value for key, value in body["require"].items()}
        created = {"temp_id": "T1", "guid": BREP_PARAMETER, "pos": [100, 500]}
        return {"epoch": await _epoch(), "create": [created], "require": require}
    return body


@_each_companion_call
async def test_a_companion_call_for_a_closed_document_changes_nothing(
    canvas: dict[str, str], route: str, body: dict[str, Any]
) -> None:
    closed, active, box = await _start()
    await _with_block()
    request = await _companion_body(route, body, canvas, box, active)
    before = await _state(), await _canvas_state(canvas), await _block_names(), await _pictures()

    result = await _route(route, {**request, "documentSerialNumber": closed})

    try:
        assert (await _state(), await _canvas_state(canvas), await _block_names(), await _pictures()) == before
        assert result["success"] is False, result
        _assert_refused(result["data"], closed, active)
    finally:
        await _remove_artifact(result)


@pytest.mark.parametrize("named", ["no number", "0", "active"])
@_each_companion_call
async def test_the_same_companion_call_for_the_active_document_works(
    canvas: dict[str, str], route: str, body: dict[str, Any], named: str
) -> None:
    """0 counts as no number."""
    _, active, box = await _start()
    await _with_block()
    request = await _companion_body(route, body, canvas, box, active)
    number = {"no number": {}, "0": {"documentSerialNumber": 0}, "active": {"documentSerialNumber": active}}[named]
    before, canvas_before, pictures = await _state(), await _canvas_state(canvas), await _pictures()
    assert canvas_before["reference"] == []

    result = await _route(route, {**request, **number})

    try:
        assert not _is_error(result), result
        data = result["data"]
        after, canvas_after = await _state(), await _canvas_state(canvas)
        if route == "/gh/bake":
            [baked] = {item["id"] for item in after["objects"]["objects"]} - {box}
            assert data["perTarget"][0]["bakedIds"] == [baked]
            assert "Baked" in [layer["name"] for layer in after["layers"]["layers"]]
            assert "Baked" not in [layer["name"] for layer in before["layers"]["layers"]]
            assert canvas_after == canvas_before
        elif route == "/gh/set-reference":
            assert [item["rhinoId"] for item in canvas_after["reference"]] == [box]
            assert after == before
        elif route == "/gh/edit":
            [created] = set(canvas_after["components"]) - set(canvas_before["components"])
            assert canvas_after["components"][created] == "Brep"
            assert after == before
        elif route == "/block/set-object-names":
            assert await _block_names() == ["new"]
        else:
            assert after == before and canvas_after == canvas_before
            new = await _pictures() - pictures
            if route == "/viewport":
                assert data["captureBackend"] == "tier3"
                assert new == {data["filePath"]}
                _assert_picture(data["filePath"], 200, 150)
            else:
                assert new == {data["artifact_id"]}
                assert Path(data["file_path"]).read_bytes()[:8] == b"\x89PNG\r\n\x1a\n"
    finally:
        await _remove_artifact(result)


async def test_a_wrong_unit_is_still_refused(canvas: dict[str, str]) -> None:
    """Of the active document: the answer names the unit, not a closed document."""
    _, active, box = await _start()
    request = await _companion_body("/gh/edit", {"require": {"rhino_units": "Feet"}}, canvas, box, active)
    before = await _canvas_state(canvas)

    for number in ({}, {"documentSerialNumber": active}):
        result = await _route("/gh/edit", {**request, **number})

        assert result["success"] is False, result
        assert result["data"]["error"] == "gh_edit_requirement_failed"
        assert result["data"]["failed"] == [
            {"requirement": "rhino_units", "expected": "Feet", "actual": "Millimeters"}
        ]
        assert await _canvas_state(canvas) == before


async def test_0_in_the_address_of_a_companion_read_counts_as_no_number(canvas: dict[str, str]) -> None:
    without = await _ok("/gh/query", {}, "GET")
    assert without["objectCount"] == 2

    assert await _ok("/gh/query", {"documentSerialNumber": 0}, "GET") == without


@pytest.mark.parametrize("name", [None, "Grundri\u00df \u4e09 caf\u00e9.3dm"], ids=["unsaved", "saved"])
async def test_both_plugins_refuse_with_the_same_text(companion, tmp_path: Path, name: str | None) -> None:
    closed, active, _ = await _start()
    if name:
        await _ok("/document/save", {"path": str(tmp_path / name)})
        document = await _ok("/document", {}, "GET")
        assert (document["documentSerialNumber"], document["name"]) == (active, name)

    native = await _route("/objects", {"documentSerialNumber": closed}, "GET")
    by_companion = await _route("/viewport", {"captureBackend": "tier3", "documentSerialNumber": closed})

    assert native["success"] is False and by_companion["success"] is False, (native, by_companion)
    assert native["data"]["errorCode"] == "stale_document_serial"
    assert by_companion["data"] == native["data"]["error"]
    described = f"'{name}'" if name else "a new, unsaved one"
    assert f"The active document is {described} (documentSerialNumber {active})." in by_companion["data"]
