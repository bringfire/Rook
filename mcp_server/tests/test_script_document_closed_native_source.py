"""Source-level guards for scripts and commands that replace the document.

``/execute`` and ``/command`` kept a ``CRhinoDoc*`` across ``RunScript``. A
script that opens a file or makes a new document closes the one it started in,
and Rhino then deletes it. Rook went on to count its objects, redraw it and end
an undo record in it: a false count of 0, and sometimes a crash of Rhino.

The answer for that case is plain C++ in ``ScriptDocument.h``. The first tests
compile that header and run it; they need Visual Studio 2022, as building the
plug-in does, and are skipped without it. The others pin the code around it,
which only runs inside Rhino. None of them need Rhino.

The behavioural counterparts are in ``test_script_document_closed_live.py``.
"""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from .test_command_cancel_native_source import _VS, _function, _squeezed
from .test_layer_object_tools_native_source import NATIVE, _read

COMMAND = NATIVE / "Handlers" / "CommandHandler.cpp"

_PROGRAM = r"""
#include "Handlers/ScriptDocument.h"
#include <iostream>
using namespace Rook::Handlers;

int main()
{
    nlohmann::json data = {{"output", "hello"}, {"stderr", "careful"}, {"error", "ValueError: x"}};
    ReportClosedDocument(data, 7, ActiveDocument{9, "part.3dm", "C:\\work\\part.3dm"});
    std::cout << data.dump() << "\n";
    nlohmann::json unsaved;
    ReportClosedDocument(unsaved, 7, ActiveDocument{9, "Untitled", ""});
    std::cout << unsaved.dump() << "\n";
    nlohmann::json none;
    ReportClosedDocument(none, 7, std::nullopt);
    std::cout << none.dump() << "\n";
}
"""


@pytest.fixture(scope="module")
def answers(tmp_path_factory: pytest.TempPathFactory) -> list[dict]:
    """The compiled answers: a file is active, an unsaved document, and none."""
    vcvars = next(_VS.glob("*/VC/Auxiliary/Build/vcvarsall.bat"), None)
    if vcvars is None:
        pytest.skip("Visual Studio 2022 is needed to compile ScriptDocument.h")
    build = tmp_path_factory.mktemp("script_document")
    (build / "main.cpp").write_text(_PROGRAM, encoding="utf-8")
    (build / "build.bat").write_text(
        f'@call "{vcvars}" x64 >nul\n'
        f'@cl /nologo /std:c++17 /EHsc /W4 /WX /I "{NATIVE}" /I "{NATIVE / "vendor"}" '
        "main.cpp /Fe:answers.exe\n",
        encoding="utf-8",
    )
    compiled = subprocess.run(
        ["cmd", "/c", str(build / "build.bat")], cwd=build, capture_output=True, text=True, timeout=120
    )
    assert compiled.returncode == 0, compiled.stdout + compiled.stderr
    ran = subprocess.run(
        [str(build / "answers.exe")], capture_output=True, text=True, timeout=30, check=True
    )
    return [json.loads(line) for line in ran.stdout.splitlines()]


def test_the_answer_names_the_active_document(answers) -> None:
    replaced, unsaved, none = answers
    assert replaced["activeDocument"] == {
        "documentSerialNumber": 9, "name": "part.3dm", "path": "C:\\work\\part.3dm",
    }
    assert "The active document is now 'part.3dm' (documentSerialNumber 9)." in replaced["documentNote"]
    assert "now a new, unsaved one (documentSerialNumber 9)." in unsaved["documentNote"]
    assert none["activeDocument"] is None
    assert "No document is active now." in none["documentNote"]


def test_the_answer_says_what_to_do_next(answers) -> None:
    """A RookChat conversation stays locked to the closed document: reading the active one is refused there."""
    start = "so no object counts or IDs are given. "
    replaced, unsaved, none = (answer["documentNote"].split(start, 1)[1] for answer in answers)
    assert replaced == unsaved == (
        "In a RookChat conversation, ask the user to reopen the conversation with the + button in that document's "
        "Rook panel. Otherwise read the active document with rhino_document or rhino_objects.")
    assert none == "Ask the user to open one."
    assert _read(NATIVE / "Handlers" / "ScriptDocument.h").count("In a RookChat conversation") == 1


def test_the_answer_leaves_counts_out_and_says_so(answers) -> None:
    for answer in answers:
        assert answer["documentClosed"] is True
        assert answer["closedDocumentSerialNumber"] == 7
        assert "could not be compared" in answer["documentNote"]
        # A 0 or an empty list would read as "nothing was created".
        assert not {"objectCount", "objectsCreated", "objectIds"} & set(answer)


def test_the_answer_keeps_what_the_script_said(answers) -> None:
    assert answers[0]["output"] == "hello"
    assert answers[0]["stderr"] == "careful"
    assert answers[0]["error"] == "ValueError: x"


@pytest.mark.parametrize("route", ["void HandleExecute", "void HandleCommand("])
def test_the_old_pointer_is_not_used_after_the_script(route: str) -> None:
    body = _function(COMMAND, route)
    assert body.count("RunScript(") == 1
    after = body[body.index("RunScript(") :]
    assert not re.search(r"\bpDoc\b", after)
    code = _squeezed(after)
    assert "CRhinoDoc* docNow = CRhinoDoc::FromRuntimeSerialNumber(docRuntimeSn);" in code
    # The tracker holds the old pointer too, so it is read only while that document is open.
    assert code.index("if (docNow)") < code.index("tracker.GetNewObjects()")
    assert code.index("tracker.GetNewObjects()") < code.index("ReportClosedDocument(")
    assert "if (docNow) docNow->Redraw();" in code


def test_the_undo_record_finds_its_document_again() -> None:
    route = _squeezed(_function(COMMAND, "void HandleExecute"))
    # UndoScope ends its record through the pointer it was given.
    assert "UndoScope" not in route
    assert 'ScriptUndoRecord undo(*pDoc, L"Execute Script");' in route
    end = _squeezed(_function(COMMAND, "~ScriptUndoRecord()"))
    assert "CRhinoDoc::FromRuntimeSerialNumber(m_docSn)" in end
    assert "if (m_recordSn > 0 && pDoc) pDoc->EndUndoRecord(m_recordSn);" in end


def test_a_command_that_replaced_the_document_had_an_effect() -> None:
    """Without counts it would pass for a bare command that did nothing, and block the next one."""
    route = _squeezed(_function(COMMAND, "void HandleCommand("))
    assert "!documentClosed && IsUnsafeBareNoEffectCommand(command, objectsCreated)" in route


def test_a_command_with_an_unknown_end_still_reports_the_closed_document() -> None:
    """Rhino can be too busy after an open to answer the prompt check."""
    route = _squeezed(_function(COMMAND, "void HandleCommand("))
    assert "if (documentClosed) error.update(result.closedDocument);" in route
    for error in ("InteractiveError", "PromptUnknownError", "BareNoEffectUnverifiedError"):
        assert f"sendUncertain(BuildCommand{error}(" in route
