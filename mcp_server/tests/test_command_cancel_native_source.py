"""Source-level guards for cancelling a Rhino prompt.

``POST /command/cancel`` typed ``_Cancel``. A prompt that takes text reads that
as its answer: "Select a display mode" rejected it and kept waiting, and a
free-text prompt accepted it while the route reported a cancel. Typing ``!``
does nothing at a prompt opened by a script. Escape worked at every prompt
tried. The native plug-in only runs inside Rhino, so these tests pin the code.
They run without Rhino.

The behavioural counterparts are in ``test_command_cancel_live.py``.
"""

from __future__ import annotations

import re

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _read

INTERACTIVE = NATIVE / "Handlers" / "CommandInteractiveHandler.cpp"
COMMAND = NATIVE / "Handlers" / "CommandHandler.cpp"


def _code(source: str) -> str:
    """The source without // comments."""
    return re.sub(r"//[^\n]*", "", source)


def _function(path, signature: str) -> str:
    return _code(_extract_function(_read(path), signature))


def test_cancel_route_types_nothing_at_the_prompt() -> None:
    route = _function(INTERACTIVE, "void HandleCommandCancel")
    assert "RunScript(" not in route
    assert "CancelActivePrompt()" in route


def test_execute_types_nothing_at_a_prompt_its_script_left_open() -> None:
    route = _function(COMMAND, "void HandleExecute")
    assert "_Cancel" not in route
    assert route.count("RunScript(") == 1  # the script itself
    assert "CancelActivePrompt()" in route


def test_escape_is_sent_only_while_something_is_active() -> None:
    """At an idle command line Escape clears the user's selection."""
    helper = _function(INTERACTIVE, "std::future<EscapeProbe> DispatchEscapeIfActive")
    idle_return = helper.index("return probe;")
    assert "IsCommandActive()" in helper[:idle_return]
    # The dispatcher's own check also asks Rhino, for commands older than the plug-in.
    assert "InCommand(false)" in helper[:idle_return]
    assert idle_return < helper.index("VK_ESCAPE")
    assert "DispatchPolicy::CommandControl" in helper


def test_escape_is_repeated_until_the_prompt_is_idle() -> None:
    """A script can ask again after each Escape."""
    helper = _function(INTERACTIVE, "PromptCancelResult CancelActivePrompt")
    loop = helper[helper.index("for (;;)") :]
    assert "DispatchEscapeIfActive(" in loop
    assert "PromptReadState::Idle" in loop


def test_no_escape_arrives_after_the_route_gave_up() -> None:
    cancel = _function(INTERACTIVE, "PromptCancelResult CancelActivePrompt")
    send = _function(INTERACTIVE, "std::future<EscapeProbe> DispatchEscapeIfActive")
    assert "session->stop.store(true" in cancel
    assert send.index("session->stop.load(") < send.index("VK_ESCAPE")


def test_a_command_started_after_the_cancelled_one_is_left_alone() -> None:
    send = _function(INTERACTIVE, "std::future<EscapeProbe> DispatchEscapeIfActive")
    assert send.index("CommandRunId()") < send.index("VK_ESCAPE")
    dispatcher = _code(_read(NATIVE / "Threading" / "MainThreadDispatcher.cpp"))
    # Only an outermost command is a new run: one script can run several commands.
    assert dispatcher.count("if (m_commandDepth++ == 0)\n        ++m_commandRunId;") == 2


def test_the_prompt_is_read_once_more_after_the_last_escape() -> None:
    cancel = _function(INTERACTIVE, "PromptCancelResult CancelActivePrompt")
    assert "if (lastLook)" in cancel
    assert cancel.index("session->stop.store(lastLook") < cancel.index("DispatchEscapeIfActive(")
