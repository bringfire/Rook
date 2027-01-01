"""Source-level guards for requests that name a closed document.

A request can name its Rhino document (``documentSerialNumber``). With that
document closed, most routes used the active document instead and changed the
wrong file. Some never looked at the number, because it came in the address.

The refusal text (``ScriptDocument.h``) and the reading of the number
(``RequestDocument.h``) are plain C++. The first tests compile and run them; they
need Visual Studio 2022, as building the plug-in does, and are skipped without
it. The others pin the code around them, which only runs inside Rhino. None of
them need Rhino.
"""

from __future__ import annotations

import re
import subprocess
from pathlib import Path

import pytest

from .test_command_cancel_native_source import _VS, _code, _function, _squeezed
from .test_layer_object_tools_native_source import NATIVE, _read

COMMAND = NATIVE / "Handlers" / "CommandHandler.cpp"
DIRECTOR = NATIVE / "Handlers" / "DirectorHandler.cpp"
OBJECTS = NATIVE / "Handlers" / "ObjectsHandler.cpp"
VISION = NATIVE / "Handlers" / "VisionHandler.cpp"
HELPERS = NATIVE / "Models" / "DocumentHelpers.h"
JSON_HELPERS = NATIVE / "Infrastructure" / "JsonHelpers.h"
SERVER = NATIVE / "RookServer.cpp"

# One program for all cases: the first argument picks the function.
_PROGRAM = r"""
#include "Handlers/ScriptDocument.h"
#include "Infrastructure/RequestDocument.h"
#include <iostream>
using namespace Rook;
using namespace Rook::Handlers;

static httplib::Request Call(const std::string& method, const std::string& address)
{
    httplib::Request req;
    req.method = method;
    httplib::detail::parse_query_text(address, req.params);
    return req;
}

int main(int, char** argv)
{
    const std::string what = argv[1];
    try
    {
        if (what == "text")
        {
            std::cout << ClosedDocumentText(7, ActiveDocument{9, "part.3dm", "C:\\work\\part.3dm"}) << "\n"
                      << ClosedDocumentText(7, ActiveDocument{9, "Untitled", ""}) << "\n"
                      << ClosedDocumentText(7, std::nullopt) << "\n";
        }
        else if (what == "address")
            std::cout << AddressDocSnError(Call(argv[2], argv[3]));
        else if (what == "parse")
        {
            const std::string body = argv[3];
            std::cout << RequestDocSn(
                Call("GET", argv[2]), body.empty() ? nlohmann::json() : nlohmann::json::parse(body));
        }
        else if (what == "commit")
            std::cout << CommitDocSn(std::stoul(argv[2]), std::stoul(argv[3]));
    }
    catch (const std::invalid_argument& ex)
    {
        std::cout << "refused: " << ex.what();
    }
}
"""


@pytest.fixture(scope="module")
def run(tmp_path_factory: pytest.TempPathFactory):
    """Calls one compiled function and returns what it printed."""
    vcvars = next(_VS.glob("*/VC/Auxiliary/Build/vcvarsall.bat"), None)
    if vcvars is None:
        pytest.skip("Visual Studio 2022 is needed to compile RequestDocument.h")
    build = tmp_path_factory.mktemp("closed_document")
    (build / "main.cpp").write_text(_PROGRAM, encoding="utf-8")
    (build / "build.bat").write_text(
        f'@call "{vcvars}" x64 >nul\n'
        f'@cl /nologo /std:c++17 /EHsc /W4 /WX /I "{NATIVE}" '
        f'/external:I "{NATIVE / "vendor"}" /external:W0 main.cpp /Fe:cases.exe\n',
        encoding="utf-8",
    )
    compiled = subprocess.run(
        ["cmd", "/c", str(build / "build.bat")], cwd=build, capture_output=True, text=True, timeout=120
    )
    assert compiled.returncode == 0, compiled.stdout + compiled.stderr

    def call(*arguments: object) -> str:
        return subprocess.run(
            [str(build / "cases.exe"), *map(str, arguments)],
            capture_output=True, text=True, timeout=30, check=True,
        ).stdout

    return call


def _number_or_refused(answer: str) -> int | str:
    return "refused" if answer.startswith("refused: ") else int(answer)


@pytest.fixture(scope="module")
def texts(run) -> list[str]:
    """The refusal with a saved document active, an unsaved one, and none."""
    return run("text").splitlines()


@pytest.fixture(scope="module")
def parse(run):
    return lambda query, body: _number_or_refused(
        run("parse", f"documentSerialNumber={query}" if query else "", body)
    )


@pytest.fixture(scope="module")
def address_error(run):
    return lambda method, address: run("address", method, address)


@pytest.fixture(scope="module")
def commit(run):
    return lambda requested, remembered: _number_or_refused(run("commit", requested, remembered))


START = ("The document that this call names (documentSerialNumber 7) is not open: it was closed or "
         "replaced, or the number is wrong. No open document was changed. ")
NEXT = ("In a RookChat conversation, ask the user to reopen the conversation with the + button in that "
        "document's Rook panel. Otherwise read that document with rhino_document first, then repeat the "
        "call with documentSerialNumber 9.")


def test_the_refusal_names_both_documents_and_the_next_call(texts) -> None:
    saved, unsaved, none = texts
    assert saved == START + "The active document is 'part.3dm' (documentSerialNumber 9). " + NEXT
    assert unsaved == START + "The active document is a new, unsaved one (documentSerialNumber 9). " + NEXT
    assert none == START + "No document is active. Ask the user to open one."


@pytest.mark.parametrize("query, body, expected", [
    ("", "", 0), ("7", "", 7), ("", '{"documentSerialNumber": 7}', 7), ("7", '{"documentSerialNumber": 7}', 7),
    ("0", "", 0), ("7", '{"documentSerialNumber": 8}', "refused"), ("7abc", "", "refused"),
    ("-1", "", "refused"), ("4294967296", "", "refused"), ("", '{"documentSerialNumber": 4294967296}', "refused"),
    ("", '{"documentSerialNumber": "7"}', "refused"),
    # 0 means none, so it does not contradict a number.
    ("0", '{"documentSerialNumber": 7}', 7), ("7", '{"documentSerialNumber": 0}', 7),
    ("4294967295", "", 4294967295), ("", '{"documentSerialNumber": 4294967295}', 4294967295),
    ("", '{"documentSerialNumber": -1}', "refused"), ("", '{"documentSerialNumber": 7.5}', "refused"),
    ("", '{"documentSerialNumber": null}', "refused"), ("", '{"documentSerialNumber": true}', "refused"),
    ("", '{"documentSerialNumber": 18446744073709551615}', "refused"), ("", '{"other": 1}', 0),
])
def test_the_number_is_read_from_the_address_and_the_body(parse, query, body, expected) -> None:
    assert parse(query, body) == expected


@pytest.mark.parametrize("method, address, ok", [
    ("GET", "", True), ("GET", "documentSerialNumber=7", True), ("GET", "documentSerialNumber=7&documentSerialNumber=8", False),
    ("GET", "documentSerialNumber=7abc", False), ("GET", "documentSerialNumber=", False), ("DELETE", "documentSerialNumber=7", False),
    ("POST", "", True), ("POST", "documentSerialNumber=7", False), ("POST", "documentSerialNumber=0", False),
    ("GET", "documentSerialNumber=0", True), ("GET", "documentSerialNumber=4294967296", False),
    ("POST", "layer=Default", True),
])
def test_the_address_is_settled_at_the_entrance(address_error, method, address, ok) -> None:
    assert (address_error(method, address) == "") is ok


def test_the_entrance_says_where_the_number_belongs(address_error) -> None:
    assert address_error("POST", "documentSerialNumber=7") == (
        "Send documentSerialNumber in the JSON body, not in the address. Nothing was done.")
    assert address_error("GET", "documentSerialNumber=7abc") == (
        "documentSerialNumber in the address must be given once, as a whole number from 0 to 4294967295. "
        "Nothing was done.")


def test_the_entrance_checks_every_request() -> None:
    gate = _squeezed(_read(SERVER)).split("set_pre_routing_handler(", 1)[1]
    assert gate.index("browser_request_rejected") < gate.index("AddressDocSnError(req)") < gate.index("HandlerResponse::Unhandled")
    # SendError is the server's envelope with status 400.
    assert "if (!addressError.empty()) { SendError(res, addressError); return httplib::Server::HandlerResponse::Handled; }" in gate


@pytest.mark.parametrize("requested, remembered, expected", [(0, 0, 0), (7, 0, 7), (0, 7, 7), (7, 7, 7), (7, 8, "refused")])
def test_a_commit_keeps_the_callers_document(commit, requested, remembered, expected) -> None:
    assert commit(requested, remembered) == expected


def test_everything_reads_the_number_with_the_one_function() -> None:
    for source, function in [(JSON_HELPERS, "ParseBodyAndDocSn("), (COMMAND, "void HandleCommand("), (COMMAND, "void HandleExecute("),
                             (OBJECTS, "unsigned int ParseDocumentSerialNumber("), (DIRECTOR, "ParseStrictBodyAndDocSn(")]:
        assert "RequestDocSn(" in _function(source, function), function


def test_a_body_that_is_not_an_object_does_not_count_as_empty() -> None:
    body = _squeezed(_function(JSON_HELPERS, "ParseBodyAndDocSn("))
    assert ('if (!body.is_object()) throw std::invalid_argument('
            '"The request body is not a JSON object. Nothing was done.");') in body
    assert "ParseJsonBody(" not in body


def test_a_named_document_is_never_replaced_by_the_active_one() -> None:
    body = _squeezed(_function(HELPERS, "inline CRhinoDoc* ResolveDoc("))
    named = re.search(r"if \(docSn > 0\) \{(.*?)\} CRhinoDoc\*", body)[1]    # the whole block for a named document
    assert "if (pDoc) return pDoc; throw StrictDocError(\"stale_document_serial\"" in named
    assert "Requested documentSerialNumber is not open" not in _read(HELPERS)
    # The strict lookup gives the same refusal.
    assert "FromRuntimeSerialNumber(" not in _function(HELPERS, "inline CRhinoDoc* ResolveDocStrict(")


def test_work_for_the_active_document_only_is_refused_in_another() -> None:
    body = _squeezed(_function(HELPERS, "inline CRhinoDoc* ResolveActiveDoc("))
    assert body.index("ResolveDoc(docSn)") < body.index('if (pDoc != GetDocument()) { throw StrictDocError( "document_not_active"')
    text = re.sub(r'" "', "", body)
    assert ('nothingDone + ": it works only in the active document, and this call names another one '
            '(documentSerialNumber " + std::to_string(docSn) + "). Ask the user to make that document '
            'active, then repeat the call."') in text


def test_a_worker_can_check_the_document_before_it_touches_files() -> None:
    body = _squeezed(_function(HELPERS, "inline void RequireNamedDocument("))
    assert "if (docSn == 0) return;" in body
    assert re.search(r"Dispatch\( ?\[docSn\]\(\) \{ ResolveDoc\(docSn\); \}\)\.get\(\);", body)


def test_no_handler_keeps_a_private_fallback_or_parser() -> None:
    for path in (NATIVE / "Handlers").glob("*.cpp"):
        text = _squeezed(_code(_read(path)))
        assert not re.search(r"FromRuntimeSerialNumber\(docSn\);( \})? if \(!pDoc\) (\{ )?pDoc = GetDocument\(\)", text), path.name
        assert 'stoul(req.get_param_value("documentSerialNumber"' not in text, path.name


def test_the_depth_capture_tells_the_truth_about_a_closed_document() -> None:
    body = _squeezed(_function(VISION, "bool TryPopulateNativeZBufferDepth("))
    assert "CRhinoDoc* pDoc = ResolveDoc(docSn);" in body
    assert "No active Rhino document" not in body
    assert "outFailureDetail = ex.what();" in body


def test_what_a_handler_does_not_catch_is_still_answered_as_a_refusal() -> None:
    """Many handlers read the number, or wait for the lookup, outside a try."""
    handler = _squeezed(_code(_read(SERVER))).split("set_exception_handler(", 1)[1].split("application/json", 1)[0]
    strict, invalid, other = (handler.index(f"catch (const {kind}& e)") for kind in (
        "Rook::StrictDocError", "std::invalid_argument", "std::exception"))
    assert strict < invalid < other  # a later, wider catch would never see them
    assert "int status = 500;" in handler[:strict]
    assert "status = 400;" in handler[strict:invalid]
    assert 'data = {{"errorCode", e.code}, {"errorMessage", e.what()}};' in handler[strict:invalid]
    assert "status = 400; data = e.what();" in handler[invalid:other]
    assert "400" not in handler[other:]
    assert 'envelope["success"] = false; envelope["data"] = data; res.status = status;' in handler[other:]
