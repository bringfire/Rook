"""Live-Rhino tests: ``rhino_command_interactive_cancel`` clears any prompt.

Run:
    pytest -m requires_rhino mcp_server/tests/test_command_cancel_live.py

Rhino must be running with a RookNative built from this source. Use a throwaway
session: with an older plug-in some prompts stay open, and that Rhino then has
to be closed. If more than one Rhino is open, name the one to use with
ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID.
"""

from __future__ import annotations

import asyncio
import time
from typing import Any

import pytest

from .conftest import _get_harness_scope_from_env, _is_error


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_ASK = """
import Rhino
from Rhino.Input.Custom import GetInteger, GetNumber, GetObject, GetOption, GetPoint, GetString
def ask(getter, prompt, how="Get"):
    getter.SetCommandPrompt(prompt)
    return str(getattr(getter, how)())
"""

# Each script prints the answers it got.
_YES_NO = "g = GetOption(); g.AddOption('Yes'); g.AddOption('No'); print(ask(g, 'PROBE'))"
_SCRIPTS = {
    "text": "print(ask(GetString(), 'PROBE'))",
    "text with spaces": "print(ask(GetString(), 'PROBE', 'GetLiteralString'))",
    "number": "print(ask(GetNumber(), 'PROBE'))",
    "integer": "print(ask(GetInteger(), 'PROBE'))",
    "point": "print(ask(GetPoint(), 'PROBE'))",
    "object": "print(ask(GetObject(), 'PROBE'))",
    "yes or no": _YES_NO,
}


async def _call(name: str, arguments: dict[str, Any]) -> Any:
    from rook.server import _mcp_tool_executor

    scope = _get_harness_scope_from_env()
    session = {"session": f"rhino-{scope[1]}"} if scope else {}
    return await _mcp_tool_executor(name, {**arguments, **session})


async def _ok(name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    res = await _call(name, arguments)
    assert not _is_error(res), f"{name}({arguments!r}) failed: {res!r}"
    return res


async def _open_prompt(code: str, expected: str) -> asyncio.Task[Any]:
    """Start a script that asks for input, and wait until Rhino is asking."""
    # The first script in a new Rhino starts Python, which can take many seconds.
    await _ok("rhino_execute", {"code": "print('ready')"})
    script = asyncio.create_task(_call("rhino_execute", {"code": code}))
    deadline = time.monotonic() + 8
    state: Any = None
    while time.monotonic() < deadline:
        state = await _call("rhino_command_interactive_prompt", {})
        if isinstance(state, dict) and state.get("is_active") and expected in state["prompt"]:
            return script
        await asyncio.sleep(0.1)
    pytest.fail(f"Rhino never asked for {expected!r}: {state!r}")


async def _cancel() -> None:
    cancelled = await _ok("rhino_command_interactive_cancel", {})
    assert cancelled["cancelled"] is True, cancelled
    assert cancelled["verified"] is True, cancelled
    # A busy Rhino can miss the short time-out of a prompt read, so read again.
    prompt: Any = None
    for _ in range(10):
        prompt = await _call("rhino_command_interactive_prompt", {})
        if not _is_error(prompt):
            break
        await asyncio.sleep(0.2)
    assert not _is_error(prompt) and prompt["is_active"] is False, prompt


async def _output(script: asyncio.Task[Any]) -> list[str]:
    result = await asyncio.wait_for(script, 10)
    assert not _is_error(result), result
    return result["output"].split()


@pytest.mark.parametrize("kind", list(_SCRIPTS))
async def test_cancel_clears_the_prompt_without_answering_it(kind: str) -> None:
    script = await _open_prompt(_ASK + _SCRIPTS[kind], "PROBE")
    await _cancel()
    # A free-text prompt took "_Cancel" as the text and carried on with it.
    assert await _output(script) == ["Cancel"]


async def test_cancel_clears_a_command_that_rejects_unknown_text() -> None:
    code = "import Rhino\nRhino.RhinoApp.RunScript('_-SetDisplayMode NoSuchMode', False)"
    script = await _open_prompt(code, "Select a display mode")
    await _cancel()
    await _output(script)


async def test_cancel_clears_a_script_that_asks_again() -> None:
    asks = "print(*[ask(GetString(), 'PROBE %d' % i) for i in range(4)])"
    script = await _open_prompt(_ASK + asks, "PROBE 0")
    await _cancel()
    assert await _output(script) == ["Cancel"] * 4


async def test_cancel_changes_nothing_when_no_command_is_active() -> None:
    created = await _ok(
        "rhino_execute",
        {
            "code": "import Rhino\nd = Rhino.RhinoDoc.ActiveDoc\n"
            "i = d.Objects.AddPoint(1, 2, 3)\nd.Objects.Select(i)\nprint(i)"
        },
    )
    object_id = created["output"].strip().lower()
    before = await _ok("rhino_selection", {})
    assert object_id in str(before).lower(), before

    await _cancel()

    # Escape, and the _Cancel command, both clear the selection.
    assert await _ok("rhino_selection", {}) == before
