"""Unit tests for script solve-readiness propagation (no Rhino needed)."""

from __future__ import annotations

import itertools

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

DOC = "11111111-1111-4111-8111-111111111111"
OTHER = "22222222-2222-4222-8222-222222222222"
ZERO = "00000000-0000-0000-0000-000000000000"
MUTATION_OF_DOC = GhDispatchContext(GhToolClassification.MUTATION, DOC)


def _receipt(
    status: str = "pending",
    *,
    receipt_id: str = "receipt-1",
    solution_run_epoch: int | None = None,
    completed_solution_run_epoch: int = 7,
) -> dict[str, object]:
    return {
        "schema": "rook.gh_solve_readiness_receipt:v1",
        "receipt_id": receipt_id,
        "document_session_id": "session-1",
        "mutation_epoch": 8,
        "solution_run_epoch": solution_run_epoch,
        "completed_solution_run_epoch": completed_solution_run_epoch,
        "status": status,
        "reason": None,
        "completion_signal": "solution_end" if status == "ready" else None,
        "issued_at": "2026-08-12T12:00:00+00:00",
        "completed_at": "2026-08-12T12:00:01+00:00" if status == "ready" else None,
    }


def _ready_wait(receipt_id: str = "receipt-1") -> dict[str, object]:
    return {
        "success": True,
        "data": {
            "schema": "rook.gh_solve_readiness_wait_result:v1",
            "wait_status": "ready",
            "receipt": _receipt(
                "ready",
                receipt_id=receipt_id,
                solution_run_epoch=9,
                completed_solution_run_epoch=9,
            ),
        },
    }


def test_accepted_schedule_is_verified_even_when_completion_was_unverified_at_write_time():
    from rook.server import _gh_update_script_should_defer

    deferred, flags = _gh_update_script_should_defer(
        {
            "schedule_classification": "rir_mediated_schedule_requested",
            "schedule_acceptance": "accepted",
            "schedule_failure_code": None,
            "solve_scheduled": True,
            "verification_deferred": True,
            "solver_locked": True,
            "solver_state_known": True,
        }
    )

    assert deferred is False
    assert flags == {
        "schedule_classification": "rir_mediated_schedule_requested",
        "schedule_acceptance": "accepted",
        "schedule_failure_code": None,
        "verification_deferred": True,
        "solver_locked": True,
        "solver_state_known": True,
        "solve_scheduled": True,
    }


def test_unknown_schedule_acceptance_remains_deferred_without_retry():
    from rook.server import _gh_update_script_should_defer

    deferred, flags = _gh_update_script_should_defer(
        {
            "schedule_classification": "async_schedule_requested",
            "schedule_acceptance": "unknown",
            "schedule_failure_code": "schedule_acceptance_unknown",
            "solve_scheduled": False,
            "verification_deferred": True,
        }
    )

    assert deferred is True
    assert flags["schedule_failure_code"] == "schedule_acceptance_unknown"


def test_conclusively_unaccepted_schedule_remains_deferred():
    from rook.server import _gh_update_script_should_defer

    for acceptance in ("not_attempted", "unavailable"):
        deferred, _ = _gh_update_script_should_defer(
            {
                "schedule_acceptance": acceptance,
                "verification_deferred": True,
            }
        )
        assert deferred is True


def test_defer_true_when_solver_locked():
    from rook.server import _gh_update_script_should_defer

    deferred, flags = _gh_update_script_should_defer(
        {"verification_deferred": True, "solver_locked": True, "solver_state_known": True}
    )
    assert deferred is True
    assert flags["solver_locked"] is True


def test_defer_false_when_enabled_and_scheduled():
    from rook.server import _gh_update_script_should_defer

    deferred, flags = _gh_update_script_should_defer(
        {"verification_deferred": False, "solver_locked": False, "solver_state_known": True, "solve_scheduled": True}
    )
    assert deferred is False


def test_defer_handles_missing_flags():
    from rook.server import _gh_update_script_should_defer

    deferred, flags = _gh_update_script_should_defer({})
    assert deferred is False
    assert flags == {}


def test_script_pipeline_incomplete_has_one_closed_monotonic_shape():
    receipt = _receipt()
    script_receipt = {"schema": "rook.gh_script_receipt:v1"}

    result = server._script_pipeline_incomplete(
        "post_write_verification",
        component_created=True,
        pins_configured=True,
        component_guid="component-guid",
        component_short_id=None,
        final_write_dispatched=True,
        final_write_success=True,
        solve_relevant_mutation_committed=True,
        solve_readiness_receipt=receipt,
        script_receipt=script_receipt,
    )

    assert result == {
        "success": False,
        "data": {
            "error": "script_pipeline_incomplete",
            "phase": "post_write_verification",
            "committed_preparatory": {
                "component_created": True,
                "pins_configured": True,
            },
            "component": {"guid": "component-guid", "short_id": None},
            "final_write": {
                "dispatched": True,
                "success": True,
                "solve_relevant_mutation_committed": True,
            },
            "solve_readiness_receipt": receipt,
            "script_receipt": script_receipt,
        },
    }
    assert result["data"]["solve_readiness_receipt"] is receipt
    assert result["data"]["script_receipt"] is script_receipt


@pytest.mark.parametrize(
    "mutation",
    [
        lambda value: value.pop("receipt_id"),
        lambda value: value.__setitem__("mutation_epoch", True),
        lambda value: value.__setitem__("solution_run_epoch", "9"),
        lambda value: value.__setitem__("status", "invented"),
        lambda value: value.update({
            "status": "ready",
            "solution_run_epoch": None,
            "completion_signal": "solution_end",
            "completed_at": "2026-08-12T12:00:01+00:00",
        }),
        lambda value: value.__setitem__("extra", 1),
    ],
)
def test_solve_readiness_receipt_validation_is_closed_and_preserves_identity(mutation):
    receipt = _receipt()
    assert server._validated_solve_readiness_receipt(receipt) is receipt

    malformed = _receipt()
    mutation(malformed)
    assert server._validated_solve_readiness_receipt(malformed) is None


@pytest.mark.asyncio
async def test_create_script_waits_on_exact_final_receipt_without_sleep(monkeypatch):
    pending = _receipt()
    calls: list[tuple[str, str, object]] = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, timeout=None):
        calls.append((route, method, payload))
        if route == "/gh/create-component":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script-params":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script":
            return {
                "success": True,
                "data": {
                    "guid": "component-guid",
                    "solve_relevant_mutation_committed": True,
                    "solve_readiness_receipt": pending,
                },
            }
        if route == "/gh/wait-for-solve-readiness":
            return _ready_wait()
        if route == "/gh/errors":
            return {"success": True, "data": {"errors": [], "warnings": []}}
        raise AssertionError(f"unexpected route: {route}")

    async def forbidden_sleep(*args, **kwargs):
        raise AssertionError("fixed sleep used as readiness evidence")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    monkeypatch.setattr(server.asyncio, "sleep", forbidden_sleep)

    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["success"] is True
    data = result["data"]
    assert data["solve_relevant_mutation_committed"] is True
    assert data["solve_readiness_receipt"] is pending
    assert data["script_receipt"] is not pending
    assert "solve_readiness_receipt" not in data["script_receipt"]
    assert [route for route, _, _ in calls] == [
        "/gh/create-component",
        "/gh/script-params",
        "/gh/script",
        "/gh/wait-for-solve-readiness",
        "/gh/errors",
    ]
    assert calls[3][2] == {"readiness_receipt_id": "receipt-1", "timeout_ms": 10_000}
    assert sum(route == "/gh/script" for route, _, _ in calls) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("write_success", "commit_value", "receipt_value", "expected_phase"),
    [
        (True, None, None, "source_write"),
        (True, False, _receipt(), "source_write"),
        (False, True, _receipt(), "source_write"),
        (True, True, None, "solve_readiness"),
        (True, True, {**_receipt(), "schema": "wrong"}, "solve_readiness"),
    ],
)
async def test_create_script_final_write_failures_are_monotonic_and_never_wait(
    monkeypatch,
    write_success,
    commit_value,
    receipt_value,
    expected_phase,
):
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/create-component":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script-params":
            return {"success": True, "data": {}}
        if route == "/gh/script":
            data = {}
            if commit_value is not None:
                data["solve_relevant_mutation_committed"] = commit_value
            if receipt_value is not None:
                data["solve_readiness_receipt"] = receipt_value
            return {"success": write_success, "data": data}
        raise AssertionError("post-write contact is forbidden")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["success"] is False
    data = result["data"]
    assert data["error"] == "script_pipeline_incomplete"
    assert data["phase"] == expected_phase
    assert data["committed_preparatory"] == {
        "component_created": True,
        "pins_configured": True,
    }
    assert data["final_write"]["dispatched"] is True
    assert data["final_write"]["success"] is write_success
    assert data["final_write"]["solve_relevant_mutation_committed"] is commit_value
    assert data["solve_readiness_receipt"] is receipt_value
    assert calls == ["/gh/create-component", "/gh/script-params", "/gh/script"]


@pytest.mark.asyncio
async def test_create_script_final_write_exception_retains_preparatory_facts(monkeypatch):
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/create-component":
            return {"success": True, "data": {
                "guid": "component-guid",
                "short_id": "C7",
            }}
        if route == "/gh/script-params":
            return {"success": True, "data": {}}
        if route == "/gh/script":
            raise RuntimeError("transport closed")
        raise AssertionError("unexpected contact")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result == server._script_pipeline_incomplete(
        "source_write",
        component_created=True,
        pins_configured=True,
        component_guid="component-guid",
        component_short_id="C7",
        final_write_dispatched=True,
        final_write_success=None,
        solve_relevant_mutation_committed=None,
        solve_readiness_receipt=None,
        script_receipt=None,
    )
    assert calls == ["/gh/create-component", "/gh/script-params", "/gh/script"]


@pytest.mark.asyncio
async def test_create_script_malformed_success_retains_known_creation_commit(monkeypatch):
    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        assert route == "/gh/create-component"
        return {"success": True, "data": "missing component identity"}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["data"]["phase"] == "component_creation"
    assert result["data"]["committed_preparatory"] == {
        "component_created": True,
        "pins_configured": False,
    }
    assert result["data"]["component"] == {"guid": None, "short_id": None}


@pytest.mark.asyncio
@pytest.mark.parametrize("wait_result", [
    {"success": True, "data": {"schema": "rook.gh_solve_readiness_wait_result:v1", "wait_status": "timeout", "receipt": _receipt()}},
    {"success": True, "data": {"schema": "rook.gh_solve_readiness_wait_result:v1", "wait_status": "terminal", "receipt": _receipt("solver_locked")}},
    {"success": False, "data": {"error": "readiness_receipt_unknown"}},
])
async def test_create_script_wait_refusal_retains_final_receipt_without_error_poll(
    monkeypatch,
    wait_result,
):
    pending = _receipt()
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/create-component":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script-params":
            return {"success": True, "data": {}}
        if route == "/gh/script":
            return {"success": True, "data": {
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": pending,
            }}
        if route == "/gh/wait-for-solve-readiness":
            return wait_result
        raise AssertionError("error polling after failed readiness")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["success"] is False
    assert result["data"]["phase"] == "solve_readiness"
    assert result["data"]["solve_readiness_receipt"] is pending
    assert calls[-1] == "/gh/wait-for-solve-readiness"


@pytest.mark.asyncio
async def test_create_script_wait_exception_is_solve_readiness_and_stops(monkeypatch):
    pending = _receipt()
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/create-component":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script-params":
            return {"success": True, "data": {}}
        if route == "/gh/script":
            return {"success": True, "data": {
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": pending,
            }}
        if route == "/gh/wait-for-solve-readiness":
            raise TimeoutError("wait transport timed out")
        raise AssertionError("post-wait read is forbidden")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["data"]["phase"] == "solve_readiness"
    assert result["data"]["solve_readiness_receipt"] is pending
    assert calls[-1] == "/gh/wait-for-solve-readiness"


@pytest.mark.asyncio
async def test_create_script_post_write_failure_retains_both_receipts(monkeypatch):
    pending = _receipt()

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        if route == "/gh/create-component":
            return {"success": True, "data": {"guid": "component-guid"}}
        if route == "/gh/script-params":
            return {"success": True, "data": {}}
        if route == "/gh/script":
            return {"success": True, "data": {
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": pending,
            }}
        if route == "/gh/wait-for-solve-readiness":
            return _ready_wait()
        if route == "/gh/errors":
            return {"success": False, "data": "diagnostics unavailable"}
        raise AssertionError("unexpected contact")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
    )

    assert result["success"] is False
    assert result["data"]["phase"] == "post_write_verification"
    assert result["data"]["solve_readiness_receipt"] is pending
    assert result["data"]["script_receipt"]["version"] == 1
    assert "solve_readiness_receipt" not in result["data"]["script_receipt"]


@pytest.mark.asyncio
async def test_update_script_uses_one_final_write_waits_and_preserves_receipt(monkeypatch):
    pending = _receipt(receipt_id="update-receipt")
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, timeout=None):
        calls.append((route, method, payload))
        if route == "/gh/script" and method == "POST" and payload == {"guid": "C1"}:
            return {"success": True, "data": {"Type": "GhPythonComponent", "guid": "component-guid"}}
        if route == "/gh/component":
            return {"success": True, "data": {"guid": "component-guid", "Params": {"Inputs": [], "Outputs": []}}}
        if route == "/gh/script" and "script" in payload:
            return {"success": True, "data": {
                "guid": "component-guid",
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": pending,
            }}
        if route == "/gh/wait-for-solve-readiness":
            return _ready_wait("update-receipt")
        if route == "/gh/errors":
            return {"success": True, "data": {"errors": [], "warnings": []}}
        raise AssertionError(f"unexpected route: {route}")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_update_script(
        {"guid": "C1", "code": "A = 2", "language": "python"},
        6011,
    )

    assert result["success"] is True
    assert result["data"]["solve_readiness_receipt"] is pending
    assert result["data"]["solve_relevant_mutation_committed"] is True
    assert sum(route == "/gh/script" and method == "POST" and "script" in payload for route, method, payload in calls) == 1
    assert [route for route, _, _ in calls][-2:] == [
        "/gh/wait-for-solve-readiness",
        "/gh/errors",
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize("receipt_value", [None, "malformed-receipt"])
async def test_update_script_receipt_admission_failure_retains_raw_value(
    monkeypatch,
    receipt_value,
):
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/script" and payload == {"guid": "C1"}:
            return {"success": True, "data": {
                "Type": "GhPythonComponent",
                "guid": "component-guid",
            }}
        if route == "/gh/component":
            return {"success": True, "data": {
                "guid": "component-guid",
                "Params": {"Inputs": [], "Outputs": []},
            }}
        if route == "/gh/script" and "script" in payload:
            return {"success": True, "data": {
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": receipt_value,
            }}
        raise AssertionError("receipt refusal must stop contact")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_update_script(
        {"guid": "C1", "code": "A = 2", "language": "python"},
        6011,
    )

    assert result["data"]["phase"] == "solve_readiness"
    assert result["data"]["solve_readiness_receipt"] is receipt_value
    assert calls[-1] == "/gh/script"


@pytest.mark.asyncio
async def test_update_script_wait_exception_is_solve_readiness_and_stops(monkeypatch):
    pending = _receipt(receipt_id="update-wait-exception")
    calls = []

    async def fake_call_rhino(route, method="GET", payload=None, port=None, **kwargs):
        calls.append(route)
        if route == "/gh/script" and payload == {"guid": "C1"}:
            return {"success": True, "data": {
                "Type": "GhPythonComponent",
                "guid": "component-guid",
            }}
        if route == "/gh/component":
            return {"success": True, "data": {
                "guid": "component-guid",
                "Params": {"Inputs": [], "Outputs": []},
            }}
        if route == "/gh/script" and "script" in payload:
            return {"success": True, "data": {
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": pending,
            }}
        if route == "/gh/wait-for-solve-readiness":
            raise TimeoutError("wait transport timed out")
        raise AssertionError("post-wait read is forbidden")

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    result = await server._execute_gh_update_script(
        {"guid": "C1", "code": "A = 2", "language": "python"},
        6011,
    )

    assert result["data"]["phase"] == "solve_readiness"
    assert result["data"]["solve_readiness_receipt"] is pending
    assert calls[-1] == "/gh/wait-for-solve-readiness"


# --- Document-scoped calls (chat panel locked to one document) ---


def test_receipt_with_document_id_is_accepted():
    receipt = {**_receipt(), "gh_document_id": DOC}
    assert server._validated_solve_readiness_receipt(receipt) is receipt


@pytest.mark.parametrize(
    "bad",
    [
        None,
        "",
        "not-a-uuid",
        ZERO,
        "AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA",
        DOC.replace("-", ""),
        "{" + DOC + "}",
        7,
    ],
)
def test_receipt_with_bad_document_id_is_refused(bad):
    receipt = {**_receipt(), "gh_document_id": bad}
    assert server._validated_solve_readiness_receipt(receipt) is None


def test_receipt_with_document_id_and_an_extra_field_is_refused():
    receipt = {**_receipt(), "gh_document_id": DOC, "extra": 1}
    assert server._validated_solve_readiness_receipt(receipt) is None


def _with_id(value: dict[str, object], key: str, document_id: str | None):
    return value if document_id is None else {**value, key: document_id}


@pytest.mark.parametrize(
    ("issued", "envelope", "waited"),
    list(itertools.product((None, DOC), (None, DOC, OTHER), (None, DOC, OTHER))),
)
def test_wait_reply_must_name_the_issued_document_or_none(issued, envelope, waited):
    reply = _ready_wait()
    data = _with_id(reply["data"], "ghDocumentId", envelope)
    data["receipt"] = _with_id(data["receipt"], "gh_document_id", waited)
    reply["data"] = data

    admitted = server._validated_ready_wait_receipt(
        reply, _with_id(_receipt(), "gh_document_id", issued)
    )

    if (issued, envelope, waited) in {(None, None, None), (DOC, DOC, DOC)}:
        assert admitted is data["receipt"]
    else:
        assert admitted is None


@pytest.mark.parametrize("issued", [None, DOC])
def test_wait_reply_with_an_extra_field_is_refused(issued):
    reply = _ready_wait()
    reply["data"]["receipt"] = _with_id(
        reply["data"]["receipt"], "gh_document_id", issued
    )
    reply["data"] = {**_with_id(reply["data"], "ghDocumentId", issued), "extra": 1}

    assert server._validated_ready_wait_receipt(
        reply, _with_id(_receipt(), "gh_document_id", issued)
    ) is None


@pytest.mark.parametrize(
    ("expected", "envelope", "written"),
    list(itertools.product((None, DOC), (None, DOC, OTHER), (None, DOC, OTHER))),
)
def test_write_receipt_must_name_the_expected_and_replying_document(
    expected, envelope, written
):
    receipt = _with_id(_receipt(), "gh_document_id", written)
    data = _with_id(
        {
            "solve_relevant_mutation_committed": True,
            "solve_readiness_receipt": receipt,
        },
        "ghDocumentId",
        envelope,
    )
    context = (
        None
        if expected is None
        else GhDispatchContext(GhToolClassification.MUTATION, expected)
    )

    with gh_dispatch_scope(context):
        success, committed, raw, admitted = server._script_write_evidence(
            {"success": True, "data": data}
        )

    assert (success, committed) == (True, True)
    assert raw is receipt
    # Without a scope only the receipt itself is checked, as before.
    unscoped = expected is None and written is None
    if unscoped or (expected, envelope, written) == (DOC, DOC, DOC):
        assert admitted is receipt
    else:
        assert admitted is None


class _Companion:
    """Stand-in for the HTTP bridge that answers scoped requests like the companion."""

    def __init__(
        self,
        *,
        receipt_document: str | None = DOC,
        wait_reply=None,
        switches: dict[str, str] | None = None,
    ):
        self.receipt_document = receipt_document
        self.wait_reply = wait_reply
        # Route -> document that becomes active just before that route is called.
        self.switches = switches or {}
        self.active = DOC
        self.calls: list[tuple[str, str | None, str | None, dict[str, object]]] = []

    async def __call__(
        self,
        endpoint,
        method="GET",
        data=None,
        *,
        port=None,
        process_id=None,
        timeout=None,
        verified_instance=None,
    ):
        payload = dict(data or {})
        scope = payload.pop(INTERNAL_GH_SCOPE_FIELD, None)
        expected = payload.pop(INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD, None)
        self.calls.append((endpoint, scope, expected, payload))
        self.active = self.switches.get(endpoint, self.active)
        if endpoint == "/gh/wait-for-solve-readiness":
            if scope not in (None, "observation"):
                return {"success": False, "data": {"error": "invalid_arguments"}}
            if self.wait_reply is not None:
                return self.wait_reply
        if expected is not None and expected != self.active:
            return {"success": False, "data": {"error": "gh_target_changed"}}
        reply = self._reply(endpoint, payload)
        if scope is not None:
            reply["ghDocumentId"] = self.active
        return {"success": True, "data": reply}

    def _reply(self, endpoint, payload):
        if endpoint == "/gh/create-component":
            return {"guid": "component-guid"}
        if endpoint == "/gh/script-params":
            return {"guid": "component-guid"}
        if endpoint == "/gh/script" and "script" in payload:
            return {
                "guid": "component-guid",
                "solve_relevant_mutation_committed": True,
                "solve_readiness_receipt": _with_id(
                    _receipt(), "gh_document_id", self.receipt_document
                ),
            }
        if endpoint == "/gh/script":
            return {"Type": "GhPythonComponent", "guid": "component-guid"}
        if endpoint == "/gh/component":
            return {
                "guid": "component-guid",
                "Params": {"Inputs": [], "Outputs": []},
            }
        if endpoint == "/gh/wait-for-solve-readiness":
            data = _ready_wait()["data"]
            data["receipt"] = _with_id(
                data["receipt"], "gh_document_id", self.receipt_document
            )
            return data
        if endpoint == "/gh/errors":
            return {"errors": [], "warnings": []}
        if endpoint == "/gh/document":
            return {"name": "test.gh", "path": ""}
        raise AssertionError(f"unexpected route: {endpoint}")

    def routes(self) -> list[str]:
        return [endpoint for endpoint, _, _, _ in self.calls]

    def scope_of(self, endpoint) -> tuple[str | None, str | None]:
        (found,) = [call[1:3] for call in self.calls if call[0] == endpoint]
        return found

    def script_writes(self) -> int:
        return sum(
            endpoint == "/gh/script" and "script" in payload
            for endpoint, _, _, payload in self.calls
        )


async def _run_update(**extra):
    return await server._execute_gh_update_script(
        {"guid": "C1", "code": "A = 2", "language": "python", **extra},
        6011,
    )


async def _run_create(**options):
    return await server._execute_gh_create_script(
        "python",
        {"code": "A = 1", "pins_in": [], "pins_out": ["A:int"]},
        6011,
        **options,
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("run", [_run_update, _run_create])
async def test_script_tool_succeeds_inside_a_mutation_scope(monkeypatch, run):
    companion = _Companion()
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    with gh_dispatch_scope(MUTATION_OF_DOC):
        result = await run()
        assert current_gh_dispatch_context() is MUTATION_OF_DOC
        final = project_current_gh_document_id(result, MUTATION_OF_DOC)

    assert final["success"] is True
    assert final["data"]["ghDocumentId"] == DOC
    assert final["data"]["solve_readiness_receipt"]["gh_document_id"] == DOC
    assert companion.scope_of("/gh/wait-for-solve-readiness") == ("observation", DOC)
    # The next request is a mutation again: the outer scope is back.
    assert companion.scope_of("/gh/errors") == ("mutation", DOC)
    # Everything else, the script write included, is a mutation of that document.
    assert {
        call[1:3]
        for call in companion.calls
        if call[0] != "/gh/wait-for-solve-readiness"
    } == {("mutation", DOC)}
    assert companion.script_writes() == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("run", "options"),
    [
        (_run_update, {"check_errors": False}),
        (_run_create, {"defer_verification": True}),
    ],
)
@pytest.mark.parametrize(
    ("receipt_document", "accepted"), [(DOC, True), (OTHER, False), (None, False)]
)
async def test_script_write_without_a_wait_still_checks_the_document(
    monkeypatch, run, options, receipt_document, accepted
):
    companion = _Companion(receipt_document=receipt_document)
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    with gh_dispatch_scope(MUTATION_OF_DOC):
        result = await run(**options)

    assert result["success"] is accepted
    if not accepted:
        assert result["data"]["error"] == "script_pipeline_incomplete"
        assert result["data"]["phase"] == "solve_readiness"
        assert result["data"]["final_write"]["success"] is True
    assert "/gh/wait-for-solve-readiness" not in companion.routes()
    assert companion.script_writes() == 1


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "wait_reply",
    [
        {"success": False, "data": {"error": "gh_target_changed"}},
        {"success": True, "data": {**_ready_wait()["data"], "ghDocumentId": OTHER}},
    ],
    ids=["refused by the companion", "answered by another document"],
)
async def test_a_refused_wait_reaches_the_outer_scope(monkeypatch, wait_reply):
    companion = _Companion(wait_reply=wait_reply)
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    with gh_dispatch_scope(MUTATION_OF_DOC):
        result = await _run_update()
        assert current_gh_dispatch_context() is MUTATION_OF_DOC
        final = project_current_gh_document_id(result, MUTATION_OF_DOC)

    assert result["data"]["phase"] == "solve_readiness"
    assert final["success"] is False
    assert final["data"]["error"] == "gh_target_changed"
    assert companion.routes()[-1] == "/gh/wait-for-solve-readiness"
    assert companion.script_writes() == 1


@pytest.mark.asyncio
async def test_the_outer_scope_is_back_after_a_wait_that_raises(monkeypatch):
    async def broken_bridge(*args, **kwargs):
        raise TimeoutError("wait transport timed out")

    monkeypatch.setattr(server, "_bridge_call_rhino", broken_bridge)

    with gh_dispatch_scope(MUTATION_OF_DOC):
        with pytest.raises(TimeoutError):
            await server._wait_for_gh_solve_readiness("receipt-1", 6011)
        assert current_gh_dispatch_context() is MUTATION_OF_DOC


@pytest.mark.asyncio
async def test_an_unscoped_wait_is_sent_as_before(monkeypatch):
    sent = []

    async def bridge(endpoint, method="GET", data=None, **kwargs):
        sent.append((endpoint, method, data))
        return _ready_wait()

    monkeypatch.setattr(server, "_bridge_call_rhino", bridge)

    assert await server._wait_for_gh_solve_readiness("receipt-1", 6011) == _ready_wait()
    assert sent == [
        (
            "/gh/wait-for-solve-readiness",
            "POST",
            {"readiness_receipt_id": "receipt-1", "timeout_ms": 10_000},
        )
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize("run", [_run_update, _run_create])
async def test_script_tool_without_a_scope_still_succeeds(monkeypatch, run):
    companion = _Companion(receipt_document=None)
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    result = await run()

    assert result["success"] is True
    assert {call[1:3] for call in companion.calls} == {(None, None)}
    assert companion.script_writes() == 1


_WAIT = "/gh/wait-for-solve-readiness"
_RECORD = "/gh/document"  # read after the tool, to record it in the session history


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("tool", "arguments", "switches"),
    [
        (tool, arguments, switches)
        for tool, arguments in (
            ("gh_update_script", {"guid": "C1", "code": "A = 2", "language": "python"}),
            (
                "gh_create_script",
                {
                    "language": "python",
                    "code": "A = 1",
                    "pins_in": [],
                    "pins_out": ["A:int"],
                },
            ),
        )
        for switches in (
            {_WAIT: OTHER},
            {_WAIT: OTHER, _RECORD: DOC},
            {_RECORD: OTHER},
        )
    ]
    + [("gh_set_script", {"guid": "C1", "script": "A = 2"}, {_RECORD: OTHER})],
)
async def test_a_document_change_after_the_write_still_reports_the_write(
    monkeypatch, tool, arguments, switches
):
    companion = _Companion(switches=switches)
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    result = await server._call_tool_dispatch_with_gh_context(
        tool, arguments, context=MUTATION_OF_DOC, routed_port=6011
    )

    assert companion.script_writes() == 1
    assert result["success"] is False
    data = result["data"]
    assert data["error"] == "gh_target_changed"
    assert f"already changed document {DOC}" in data["message"]
    done = data["tool_result"]
    if _WAIT in switches:
        assert done["success"] is False
        assert done["data"]["phase"] == "solve_readiness"
        assert done["data"]["component"]["guid"] == "component-guid"
        assert done["data"]["final_write"] == {
            "dispatched": True,
            "success": True,
            "solve_relevant_mutation_committed": True,
        }
    else:
        assert done["success"] is True
        assert done["data"]["solve_relevant_mutation_committed"] is True


@pytest.mark.asyncio
async def test_a_document_change_before_the_write_does_not_claim_a_write(monkeypatch):
    companion = _Companion(switches={"/gh/component": OTHER})
    monkeypatch.setattr(server, "_bridge_call_rhino", companion)

    result = await server._call_tool_dispatch_with_gh_context(
        "gh_update_script",
        {"guid": "C1", "code": "A = 2", "language": "python"},
        context=MUTATION_OF_DOC,
        routed_port=6011,
    )

    assert companion.script_writes() == 0
    assert result["data"]["error"] == "gh_target_changed"
    assert "already changed" not in result["data"]["message"]
    assert result["data"]["tool_result"]["data"]["final_write"]["dispatched"] is False
