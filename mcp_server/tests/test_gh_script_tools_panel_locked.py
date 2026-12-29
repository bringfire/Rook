"""Script tools while the chat panel is locked to one Grasshopper document (no Rhino needed).

The stand-in follows the companion's own rules: `ExecuteDirectGrasshopperDispatch` in
NativeGhBridgeRegistrar.cs, `GrasshopperDispatchContext.Execute`, and `ReceiptSnapshot` in
GrasshopperHandler.Readiness.cs.
"""

from __future__ import annotations

import pytest

from rook import server
from rook.gh_document_custody import (
    INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD,
    INTERNAL_GH_SCOPE_FIELD,
    GhDispatchContext,
    GhToolClassification,
    current_gh_dispatch_context,
    gh_dispatch_scope,
    project_current_gh_document_id,
)

from .test_gh_update_script_defer import _ready_wait, _receipt

DOC = "11111111-1111-4111-8111-111111111111"
OTHER = "22222222-2222-4222-8222-222222222222"
LOCKED = GhDispatchContext(GhToolClassification.MUTATION, DOC)


def _failure(error: str) -> dict:
    return {"success": False, "data": {"error": error, "message": error}}


class Companion:
    def __init__(self, *, active_during_wait: str = DOC):
        self.active = DOC
        self.active_during_wait = active_during_wait
        self.calls: list[tuple[str, str | None]] = []
        self.wait_payload: dict | None = None
        self.writes = 0

    async def __call__(self, endpoint, method="GET", data=None, **_):
        payload = dict(data or {})
        scope = payload.pop(INTERNAL_GH_SCOPE_FIELD, None)
        expected = payload.pop(INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD, None)
        self.calls.append((endpoint, scope))
        if endpoint == "/gh/wait-for-solve-readiness":
            self.wait_payload = payload
            self.active = self.active_during_wait
            if scope not in (None, "observation"):
                return _failure("invalid_arguments")
            if scope is not None and self.active != DOC:
                return _failure("gh_target_changed")
        elif scope == "mutation" and expected != self.active:
            return _failure("gh_target_changed")
        reply = self.answer(endpoint, payload, scoped=scope is not None)
        if scope is not None:
            reply["data"]["ghDocumentId"] = self.active
        return reply

    def answer(self, endpoint, payload, *, scoped):
        document = {"gh_document_id": DOC} if scoped else {}
        if endpoint == "/gh/wait-for-solve-readiness":
            reply = _ready_wait()
            reply["data"]["receipt"].update(document)
            return reply
        if endpoint == "/gh/script" and "script" in payload:
            self.writes += 1
            return {"success": True, "data": {
                "guid": "component-guid",
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": {**_receipt(), **document},
            }}
        return {"success": True, "data": {
            "/gh/script": {"Type": "GhPythonComponent", "guid": "component-guid"},
            "/gh/component": {"guid": "component-guid", "Params": {"Inputs": [], "Outputs": []}},
            "/gh/create-component": {"guid": "component-guid"},
            "/gh/script-params": {},
            "/gh/errors": {"errors": [], "warnings": []},
        }[endpoint]}


def _update():
    return server._execute_gh_update_script({"guid": "C1", "code": "A = 2", "language": "python"}, 6011)


def _create():
    return server._execute_gh_create_script(
        "python", {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]}, 6011
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("run", [_update, _create], ids=["update", "create"])
@pytest.mark.parametrize("context", [None, LOCKED], ids=["unlocked", "locked"])
async def test_a_written_script_is_reported_as_written(monkeypatch, run, context):
    companion = Companion()
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    with gh_dispatch_scope(context):
        result = project_current_gh_document_id(await run(), context)
        assert current_gh_dispatch_context() is context

    assert result["success"] is True, result
    assert companion.writes == 1
    scope = None if context is None else "mutation"
    assert companion.calls[-2:] == [
        ("/gh/wait-for-solve-readiness", None if context is None else "observation"),
        ("/gh/errors", scope),
    ]
    assert companion.wait_payload == {"readiness_receipt_id": "receipt-1", "timeout_ms": 10_000}


@pytest.mark.asyncio
@pytest.mark.parametrize("run", [_update, _create], ids=["update", "create"])
async def test_switching_documents_during_the_wait_still_reports_the_write(monkeypatch, run):
    companion = Companion(active_during_wait=OTHER)
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    with gh_dispatch_scope(LOCKED):
        result = project_current_gh_document_id(await run(), LOCKED)

    assert result["success"] is False
    assert result["data"]["error"] == "script_pipeline_incomplete"
    assert result["data"]["phase"] == "solve_readiness"
    assert result["data"]["final_write"] == {
        "dispatched": True, "success": True, "solve_relevant_mutation_committed": True
    }
    assert companion.writes == 1
    assert companion.calls[-1][0] == "/gh/wait-for-solve-readiness"  # the other document is not read


def test_a_receipt_may_name_its_document():
    receipt = {**_receipt(), "gh_document_id": DOC}
    assert server._validated_solve_readiness_receipt(receipt) is receipt


@pytest.mark.parametrize("bad", [
    None, "", "not-a-uuid", 7, "00000000-0000-0000-0000-000000000000", "AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA",
])
def test_a_receipt_with_an_invalid_document_is_refused(bad):
    assert server._validated_solve_readiness_receipt({**_receipt(), "gh_document_id": bad}) is None


@pytest.mark.parametrize("issued,reply_id,waited,accepted", [
    (None, None, None, True),
    (DOC, DOC, DOC, True),
    (DOC, OTHER, DOC, False),
    (DOC, DOC, OTHER, False),
    (DOC, OTHER, OTHER, False),
    (DOC, None, DOC, False),
    (DOC, DOC, None, False),
    (DOC, None, None, False),
    (None, DOC, DOC, False),
    (None, DOC, None, False),
    (None, None, DOC, False),
])
def test_a_wait_reply_must_name_the_document_of_the_write(issued, reply_id, waited, accepted):
    receipt = _receipt() if issued is None else {**_receipt(), "gh_document_id": issued}
    reply = _ready_wait()
    if reply_id is not None:
        reply["data"]["ghDocumentId"] = reply_id
    if waited is not None:
        reply["data"]["receipt"]["gh_document_id"] = waited
    assert (server._validated_ready_wait_receipt(reply, receipt) is not None) is accepted
