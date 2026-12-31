"""Source-level guards for cancelling a Rhino prompt.

``POST /command/cancel`` typed ``_Cancel``. A prompt that takes text reads that
as its answer: "Select a display mode" rejected it and kept waiting, and a
free-text prompt accepted it while the route reported a cancel. Typing ``!``
does nothing at a prompt opened by a script. Escape worked at every prompt
tried.

The rules (when to press Escape, when to stop, what to answer) are plain C++ in
``CommandCancelPolicy.h``. The first tests compile that header and run it; they
need Visual Studio 2022, as building the plug-in does, and are skipped without
it. The plug-in around it only runs inside Rhino, so the other tests pin the
code. None of them need Rhino.

The behavioural counterparts are in ``test_command_cancel_live.py``.
"""

from __future__ import annotations

import re
import subprocess
from pathlib import Path

import pytest

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _read

INTERACTIVE = NATIVE / "Handlers" / "CommandInteractiveHandler.cpp"
COMMAND = NATIVE / "Handlers" / "CommandHandler.cpp"


_VS = Path("C:/Program Files/Microsoft Visual Studio/2022")

# lastPress is at 2000 ms; run 7 is the command to cancel.
_PROGRAM = r"""
#include "Handlers/CommandCancelPolicy.h"
#include <iostream>
using namespace Rook::Handlers;
using std::chrono::milliseconds;

static CancelTime At(int ms) { return CancelTime(milliseconds(ms)); }

static void Step(const char* name, bool active, uint64_t run, int now)
{
    const char* names[] = {"Ended", "AnotherStarted", "PressEscape", "OnlyLook"};
    const CancelStep step = NextCancelStep(active, run, 7, At(now), At(2000));
    std::cout << name << "=" << names[static_cast<int>(step)] << "\n";
}

static void Deadline(const char* name, int now)
{
    const auto left = CancelReadDeadline(At(now), At(2000)) - At(0);
    std::cout << name << "=" << std::chrono::duration_cast<milliseconds>(left).count() << "\n";
}

static void Recovery(const char* name, bool known, bool another, int escapes)
{
    PromptCancelResult result;
    result.stateKnown = known;
    result.anotherStarted = another;
    result.escapesSent = escapes;
    std::cout << name << "=" << CancelRecovery(result) << "\n";
}

int main()
{
    Step("same run", true, 7, 100);
    Step("just in time", true, 7, 1999);
    Step("at the deadline", true, 7, 2000);
    Step("late", true, 7, 2200);
    Step("another run", true, 8, 100);
    Step("another run, late", true, 8, 2200);
    Step("idle", false, 7, 100);
    Step("idle, late", false, 7, 2200);
    Step("idle after another run", false, 8, 100);
    Deadline("first read", 0);
    Deadline("read after a late Escape", 2199);
    Recovery("active", true, false, 9);
    Recovery("active, one Escape", true, false, 1);
    Recovery("active, no Escape", true, false, 0);
    Recovery("another", true, true, 1);
    Recovery("unknown", false, false, 0);
    Recovery("unknown after Escape", false, false, 3);
}
"""


@pytest.fixture(scope="module")
def policy(tmp_path_factory: pytest.TempPathFactory) -> dict[str, str]:
    """What the compiled rules answer, by case name."""
    vcvars = next(_VS.glob("*/VC/Auxiliary/Build/vcvarsall.bat"), None)
    if vcvars is None:
        pytest.skip("Visual Studio 2022 is needed to compile CommandCancelPolicy.h")
    build = tmp_path_factory.mktemp("cancel_policy")
    (build / "main.cpp").write_text(_PROGRAM, encoding="utf-8")
    (build / "build.bat").write_text(
        f'@call "{vcvars}" x64 >nul\n'
        f'@cl /nologo /std:c++17 /EHsc /W4 /WX /I "{NATIVE}" main.cpp /Fe:policy.exe\n',
        encoding="utf-8",
    )
    compiled = subprocess.run(
        ["cmd", "/c", str(build / "build.bat")], cwd=build, capture_output=True, text=True, timeout=120
    )
    assert compiled.returncode == 0, compiled.stdout + compiled.stderr
    ran = subprocess.run(
        [str(build / "policy.exe")], capture_output=True, text=True, timeout=30, check=True
    )
    return dict(line.split("=", 1) for line in ran.stdout.splitlines())


def test_escape_is_pressed_only_for_the_command_to_cancel_and_only_in_time(policy) -> None:
    assert policy["same run"] == "PressEscape"
    assert policy["just in time"] == "PressEscape"
    # A read that Rhino answers late presses nothing: nobody would check the result.
    assert policy["at the deadline"] == "OnlyLook"
    assert policy["late"] == "OnlyLook"
    # A command that started after the one to cancel is left alone.
    assert policy["another run"] == "AnotherStarted"
    assert policy["another run, late"] == "AnotherStarted"
    # At an idle command line Escape clears the user's selection.
    assert policy["idle"] == "Ended"
    assert policy["idle, late"] == "Ended"
    assert policy["idle after another run"] == "Ended"


def test_the_last_read_always_gets_its_full_time(policy) -> None:
    assert policy["first read"] == "2250"
    # Escape at 1999 ms, then the 200 ms pause.
    assert policy["read after a late Escape"] == "2449"


def test_the_answer_claims_only_what_happened(policy) -> None:
    assert "sent Escape 9 times and a Rhino command is still active" in policy["active"]
    assert "sent Escape once and" in policy["active, one Escape"]
    assert "could not send Escape" in policy["active, no Escape"]
    assert "another one has started and was left alone" in policy["another"]
    assert "could not send Escape" in policy["unknown"]
    assert "sent Escape 3 times" in policy["unknown after Escape"]
    for case in ("unknown", "unknown after Escape"):
        assert "does not know whether" in policy[case]
        assert "still active" not in policy[case]
    for case in ("active", "active, no Escape", "another", "unknown", "unknown after Escape"):
        assert "/command/cancel" in policy[case]


def _code(source: str) -> str:
    """The source without // comments."""
    return re.sub(r"//[^\n]*", "", source)


def _function(path, signature: str) -> str:
    return _code(_extract_function(_read(path), signature))


def _squeezed(text: str) -> str:
    return " ".join(text.split())


def test_cancel_route_types_nothing_at_the_prompt() -> None:
    route = _function(INTERACTIVE, "void HandleCommandCancel")
    assert "RunScript(" not in route
    assert "CancelActivePrompt()" in route


def test_execute_types_nothing_at_a_prompt_its_script_left_open() -> None:
    route = _function(COMMAND, "void HandleExecute")
    assert "_Cancel" not in route
    assert route.count("RunScript(") == 1  # the script itself


def test_execute_cancels_only_the_command_its_script_left_open() -> None:
    """The cancel runs later, from the worker; another command can be active by then."""
    route = _squeezed(_function(COMMAND, "void HandleExecute"))
    noted = (
        "if (isInteractive) "
        "wr.promptLeftOpenBy = CMainThreadDispatcher::Instance().CommandRunId();"
    )
    # Noted in the UI task that saw the prompt, not after it.
    assert route.index("GetCommandPrompt(prompt)") < route.index(noted)
    assert route.index(noted) < route.index("future.get()")
    assert "CancelActivePrompt(result.promptLeftOpenBy)" in route


def test_both_routes_call_it_cancelled_only_when_rhino_is_idle() -> None:
    execute = _squeezed(_function(COMMAND, "void HandleExecute"))
    assert 'result.data["cancelled"] = cancel.idle; if (!cancel.idle)' in execute
    assert 'result.data["recovery"] = CancelRecovery(cancel);' in execute
    route = _squeezed(_function(INTERACTIVE, "void HandleCommandCancel"))
    assert route.index("if (!cancel.idle)") < route.index('result["cancelled"] = true')
    refused = _squeezed(_function(INTERACTIVE, "nlohmann::json BuildCancelUnverifiedResult"))
    assert 'data["cancelled"] = false;' in refused
    assert "CancelRecovery(cancel)" in refused
    # Unknown is null, not false.
    assert (
        'data["is_active"] = cancel.stateKnown ? nlohmann::json(true) : nlohmann::json(nullptr);'
        in refused
    )


def test_the_rules_decide_on_the_ui_thread_whether_escape_is_pressed() -> None:
    send = _squeezed(_function(INTERACTIVE, "std::future<EscapeProbe> DispatchEscapeIfActive"))
    # The dispatcher's own check also asks Rhino, for commands older than the plug-in.
    assert "dispatcher.IsCommandActive() || RhinoApp().InCommand(false) > 0" in send
    assert (
        "const uint64_t runId = dispatcher.CommandRunId(); "
        "if (!session->commandRunId) session->commandRunId = runId; "
        "probe.step = NextCancelStep(probe.state == PromptReadState::Active, "
        "runId, *session->commandRunId, std::chrono::steady_clock::now(), session->lastPress); "
        "if (probe.step != CancelStep::PressEscape) return probe;"
    ) in send
    assert send.index("return probe;") < send.index("VK_ESCAPE")
    assert "probe.sent = hWnd && ::PostMessage(hWnd, WM_KEYDOWN, VK_ESCAPE, 0);" in send
    assert "DispatchPolicy::CommandControl" in send


def test_escape_is_repeated_until_a_read_that_pressed_nothing() -> None:
    """A script can ask again after each Escape, and the last one needs a read after it."""
    cancel = _squeezed(_function(INTERACTIVE, "PromptCancelResult CancelActivePrompt"))
    assert "EscapeSession{ commandRunId, std::chrono::steady_clock::now() + kCancelWindow" in cancel
    loop = cancel[cancel.index("for (;;)") :]
    assert (
        "future.wait_until(CancelReadDeadline( "
        "std::chrono::steady_clock::now(), session->lastPress)) != std::future_status::ready"
    ) in loop
    assert "result.stateKnown = false; break;" in loop
    assert loop.count("break;") == 2
    assert loop.index("if (probe.step != CancelStep::PressEscape) break;") < loop.index("sleep_for(")


def test_a_command_run_is_an_outermost_command() -> None:
    dispatcher = _code(_read(NATIVE / "Threading" / "MainThreadDispatcher.cpp"))
    # One script can run several commands.
    assert dispatcher.count("if (m_commandDepth++ == 0)\n        ++m_commandRunId;") == 2
