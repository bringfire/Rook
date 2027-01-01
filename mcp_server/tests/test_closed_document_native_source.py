"""Source-level guards for requests that name a closed document.

A request can name its Rhino document (``documentSerialNumber``). With that
document closed, most routes used the active document instead and changed the
wrong file. Some never looked at the number, because it came in the address.

The refusal text (``ScriptDocument.h``) and the reading of the number
(``RequestDocument.h``) are plain C++. The first tests compile and run them, with
the strict reading and lookup copied out of their headers; they need Visual
Studio 2022, as building the plug-in does, and are skipped without it. The others
pin the code around them, which only runs inside Rhino. The route inventory
says for every route where the document is checked, or why it need not be. None of
them need Rhino.
"""

from __future__ import annotations

import re
import subprocess
from pathlib import Path

import pytest

from .test_command_cancel_native_source import _VS, _code, _function, _squeezed
from .test_layer_object_tools_native_source import NATIVE, _extract_function, _read

ANNOTATION = NATIVE / "Handlers" / "AnnotationHandler.cpp"
ARRAY = NATIVE / "Handlers" / "ArrayHandler.cpp"
COMMAND = NATIVE / "Handlers" / "CommandHandler.cpp"
CREATE = NATIVE / "Handlers" / "CreateHandler.cpp"
DIRECTOR = NATIVE / "Handlers" / "DirectorHandler.cpp"
DOCUMENT_OPS = NATIVE / "Handlers" / "DocumentOpsHandler.cpp"
GAME = NATIVE / "Handlers" / "GameExportHandler.cpp"
GUMBALL = NATIVE / "Handlers" / "GumballHandler.cpp"
IMPORT = NATIVE / "Handlers" / "ImportExportHandler.cpp"
INTERACTIVE = NATIVE / "Handlers" / "CommandInteractiveHandler.cpp"
INTERSECTION = NATIVE / "Handlers" / "IntersectionHandler.cpp"
OBJECTS = NATIVE / "Handlers" / "ObjectsHandler.cpp"
OVERLAY = NATIVE / "Handlers" / "ReconcileOverlayHandler.cpp"
PROXY = NATIVE / "Handlers" / "GrasshopperProxyHandler.cpp"
SCENE = NATIVE / "Handlers" / "SceneGraphHandler.cpp"
SESSION = NATIVE / "Handlers" / "SessionHandler.cpp"
VISION = NATIVE / "Handlers" / "VisionHandler.cpp"
EXACT = NATIVE / "SceneGraph" / "ExactAdjacencyService.cpp"
FEATURES = NATIVE / "SceneGraph" / "GeometryFeaturesService.h"
SCENE_GRAPH = NATIVE / "SceneGraph" / "SceneGraph.cpp"
HELPERS = NATIVE / "Models" / "DocumentHelpers.h"
JSON_HELPERS = NATIVE / "Infrastructure" / "JsonHelpers.h"
SERVER = NATIVE / "RookServer.cpp"

# One program for all cases: the first argument picks the function.
_PROGRAM = r"""
#include "Handlers/ScriptDocument.h"
#include "Infrastructure/RequestDocument.h"
#include <cctype>
#include <cerrno>
#include <cstdlib>
#include <iostream>
#include <limits>
namespace Rook {
struct CRhinoDoc { unsigned int serialNumber; };
static CRhinoDoc* ResolveDoc(unsigned int docSn) { static CRhinoDoc doc; doc.serialNumber = docSn; return &doc; }
static CRhinoDoc* g_active = nullptr;
static CRhinoDoc* GetDocument() { return g_active; }
inline std::optional<Handlers::ActiveDocument> DescribeDocument(const CRhinoDoc* pDoc)
{
    if (!pDoc) return std::nullopt;
    return Handlers::ActiveDocument{pDoc->serialNumber, "part.3dm", "C:\\work\\part.3dm"};
}
//STRICT//
}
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
        else if (what == "strict")
        {
            httplib::Request req = Call("POST", argv[2]);
            req.body = argv[3];
            std::cout << ResolveDocStrict(ParseStrictDocRequest(req), "host")->serialNumber;
        }
        else if (what == "vision")
        {
            nlohmann::json body = nlohmann::json::parse(argv[2]);
            uint32_t docSn = 99;
            std::string error;
            if (ValidateAndCanonicalizeDocumentSerial(body, docSn, error))
                std::cout << docSn << " " << body.dump();
            else
                std::cout << "refused: " << error;
        }
        else if (what == "proxy")
            std::cout << BuildRequestJson(Call("GET", argv[2]));
        else if (what == "active")
        {
            static CRhinoDoc active{static_cast<unsigned int>(std::stoul(argv[2]))};
            g_active = active.serialNumber > 0 ? &active : nullptr;
            ResolveActiveDoc(7, "Nothing was drawn");
        }
    }
    catch (const StrictDocError& ex)
    {
        std::cout << ex.code;
        if (what == "active")
            std::cout << "\n" << ex.what();
    }
    catch (const std::invalid_argument& ex)
    {
        std::cout << "refused: " << ex.what();
    }
}
"""


def _program() -> str:
    """The cases, with the strict lookup copied in: its headers need Rhino."""
    strict = [
        _extract_function(_read(HELPERS), "struct StrictDocError ") + ";",
        _extract_function(_read(HELPERS), "inline CRhinoDoc* ResolveActiveDoc("),
        _extract_function(_read(HELPERS), "struct StrictDocRequest") + ";",
        _extract_function(_read(HELPERS), "inline CRhinoDoc* ResolveDocStrict("),
        _extract_function(_read(JSON_HELPERS), "inline bool IEquals("),
        _extract_function(_read(JSON_HELPERS), "inline StrictDocRequest ParseStrictDocRequest("),
        _extract_function(_read(VISION), "bool ValidateAndCanonicalizeDocumentSerial("),
        _extract_function(_read(PROXY), "std::string BuildRequestJson("),
    ]
    return _PROGRAM.replace("//STRICT//", "\n".join(strict))


@pytest.fixture(scope="module")
def run(tmp_path_factory: pytest.TempPathFactory):
    """Calls one compiled function and returns what it printed."""
    vcvars = next(_VS.glob("*/VC/Auxiliary/Build/vcvarsall.bat"), None)
    if vcvars is None:
        pytest.skip("Visual Studio 2022 is needed to compile RequestDocument.h")
    build = tmp_path_factory.mktemp("closed_document")
    (build / "main.cpp").write_text(_program(), encoding="utf-8")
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


def test_a_commit_for_another_document_says_what_to_do(run) -> None:
    assert run("commit", 7, 8) == (
        "refused: This analysisToken belongs to another document (documentSerialNumber 8) than the one this call "
        "names (documentSerialNumber 7). Nothing was written. Run /road/intersection/analyze again in that document.")


@pytest.mark.parametrize("address, body, expected", [
    ("documentSerialNumber=7", "", "7"), ("", '{"documentSerialNumber": 7}', "7"), ("", "", "0"),
    # 0 means none, in the address as in the body.
    ("documentSerialNumber=0", "", "0"), ("", '{"documentSerialNumber": 0}', "0"),
    ("documentSerialNumber=0", '{"documentSerialNumber": 7}', "7"), ("documentSerialNumber=7", '{"documentSerialNumber": 0}', "7"),
    ("documentSerialNumber=7", '{"documentSerialNumber": 8}', "custody_conflict"),
    ("documentSerialNumber=7&strictDocumentSerial=true", "", "7"),
    # A caller that insists on its document has to name one.
    ("documentSerialNumber=0&strictDocumentSerial=true", "", "stale_document_serial"),
    ("", '{"documentSerialNumber": 0, "strictDocumentSerial": true}', "stale_document_serial"),
    ("strictDocumentSerial=true", "", "stale_document_serial"),
    ("documentSerialNumber=", "", "invalid_input"), ("documentSerialNumber=7abc", "", "invalid_input"),
    ("documentSerialNumber=-1", "", "invalid_input"), ("documentSerialNumber=4294967296", "", "invalid_input"),
])
def test_the_strict_reading_takes_0_as_none_too(run, address, body, expected) -> None:
    assert run("strict", address, body) == expected


@pytest.mark.parametrize("body, expected", [
    ("{}", "0 {}"), ('{"documentSerialNumber":null}', '0 {"documentSerialNumber":null}'),
    # 0 means none, in either spelling.
    ('{"documentSerialNumber":0}', '0 {"documentSerialNumber":0}'),
    ('{"document_serial_number":0}', '0 {"document_serial_number":0}'),
    ('{"documentSerialNumber":7}', '7 {"documentSerialNumber":7}'),
    # The companion gets the number under the first name.
    ('{"documentSerialNumber":0,"document_serial_number":7}', '7 {"documentSerialNumber":7,"document_serial_number":7}'),
    ('{"documentSerialNumber":7,"document_serial_number":0}', '7 {"documentSerialNumber":7,"document_serial_number":0}'),
])
def test_the_depth_capture_takes_0_as_none_too(run, body, expected) -> None:
    assert run("vision", body) == expected


@pytest.mark.parametrize("number", ["-1", "4294967296", "18446744073709551615", "7.5", "0.0", "true", '"7"'])
@pytest.mark.parametrize("name", ["documentSerialNumber", "document_serial_number"])
def test_the_depth_capture_refuses_what_is_not_a_serial_number(run, name, number) -> None:
    assert run("vision", f'{{"{name}":{number}}}') == (
        f"refused: Invalid {name}: expected a whole number from 0 to 4294967295.")


def test_the_depth_capture_refuses_two_different_numbers(run) -> None:
    assert run("vision", '{"documentSerialNumber":7,"document_serial_number":8}').startswith("refused: Conflicting")


@pytest.mark.parametrize("address, expected", [
    ("", "{}"), ("documentSerialNumber=7", '{"documentSerialNumber":7}'),
    ("documentSerialNumber=0", '{"documentSerialNumber":0}'),
    ("documentSerialNumber=4294967295", '{"documentSerialNumber":4294967295}'),
    # Only the serial number is a number for the companion.
    ("limit=0", '{"limit":"0"}'),
])
def test_the_companion_gets_the_number_in_the_address_as_a_number(run, address, expected) -> None:
    assert run("proxy", address) == expected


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


@pytest.mark.parametrize("active, now", [
    (9, "The active document is 'part.3dm' (documentSerialNumber 9)."), (0, "No document is active."),
])
def test_work_for_the_active_document_only_is_refused_in_another(run, active, now) -> None:
    assert run("active", active).splitlines() == ["document_not_active", (
        "Nothing was drawn: it works only in the active document, and this call names another one "
        "(documentSerialNumber 7). Ask the user to make that document active, then repeat the call. " + now)]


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


# --- Every route --------------------------------------------------------------

_SERVER_CODE = _code(_read(SERVER))

# Registered on the server itself, or through one of its small helper functions.
_REGISTRATION = re.compile(
    r'(?:m_server->(Get|Post|Delete|Put|Patch)|\b(?:gh|cgp|nav)(Get|Post))\(\s*(?:R"\((.*?)\)"|"([^"]*)")\s*,\s*')

# What a handler has to call itself. ResolveDoc(0) names no document. The last
# three hand the request, with its number, to the companion plug-in, which looks
# the document up by that number (DocumentContext) and has no fallback.
CHECKS = re.compile(
    r"\b(?:ResolveDoc\((?!0\))|(?:ResolveDocStrict|ResolveActiveDoc|RequireNamedDocument"
    r"|DispatchGrasshopperRoute|DispatchManagedCompanionRouteOrProxy|DispatchToManagedCreate)\()")

# The handler calls this function, and there the document is checked.
DELEGATED_NATIVE = {
    "HandleCreateWithBody": (CREATE, "static CRhinoDoc* ResolveCreateDocOrThrow(", "ResolveDocStrict("),
    "HandleDimDiameter": (ANNOTATION, "void DispatchRadialDim(", "ResolveDoc(docSn)"),
    "HandleDimRadius": (ANNOTATION, "void DispatchRadialDim(", "ResolveDoc(docSn)"),
    "HandleDocumentNew": (DOCUMENT_OPS, "static bool IsNotActive(", '"stale_document_serial"'),
    "HandleDocumentOpen": (DOCUMENT_OPS, "static bool IsNotActive(", '"stale_document_serial"'),
    "HandleSceneGraphExactAdjacency": (EXACT, "ExactAdjacencyService::Compute(", "ResolveActiveDoc(docSn"),
    "HandleSceneGraphGeometryFeatures": (FEATURES, "GeometryFeaturesBatchResult ComputeBatch(", "ResolveDocStrict("),
    "HandleSceneGraphReconcile": (SCENE_GRAPH, "int CSceneGraph::Reconcile(", "ResolveActiveDoc(docSn"),
    "HandleVisionCaptureDepth": (VISION, "bool TryPopulateNativeZBufferDepth(", "ResolveDoc(docSn)"),
    # Refuses in its own words, also a document that is open but not active.
    "HandleReconcileOverlayShow": (OVERLAY, "void HandleReconcileOverlayShow(", "FromRuntimeSerialNumber(docSn)"),
}

_GH2 = "Rook.Gh2: compares the number with the active document and answers rhino_doc_serial_mismatch"
_CAD = "RookCad: refuses a number that is not open"

DELEGATED = {
    **{handler: f"{source.name}: {check}" for handler, (source, _, check) in DELEGATED_NATIVE.items()},
    "HandleVisionCaptureViewport": "VisionHandler.cs: DocumentContext, which has no fallback for a named document",
    **dict.fromkeys(["HandleCadImportToRhino", "HandleCadWriteDwg", "HandleCadDiff"], _CAD),
    **dict.fromkeys([
        "HandleGh2Bake", "HandleGh2Cluster", "HandleGh2CreateScript", "HandleGh2Document", "HandleGh2Edit",
        "HandleGh2Errors", "HandleGh2GraphRootsSnapshot", "HandleGh2InspectOutput", "HandleGh2Library",
        "HandleGh2ProvenanceCheck", "HandleGh2Reference", "HandleGh2Snapshot", "HandleGh2Undo", "HandleGh2UpdateScript",
    ], _GH2),
}

NO_DOCUMENT = {
    "HandlePing": "says that the server answers",
    "HandleCapabilities": "describes the server",
    "HandleGh2Status": "reports on Grasshopper 2 itself and names the active document",
    "HandleDirectorReplay": "ignores the number by documented design",
    "HandleDirectorReplayCancel": "stops the running replay",
    "HandleDirectorVideoAssemble": "makes a video from image files",
    "HandleDirectorCanvasExtract": "reads the Grasshopper canvas",
    "HandleReconcileOverlayClear": "removes only Rook's own overlay",
    "HandleReconcileOverlayStatus": "reports on Rook's own overlay",
    **dict.fromkeys(["HandleCommandPrompt", "HandleCommandInput", "HandleCommandCancel"],
                    "acts on whatever Rhino is asking now; refused, it could leave Rhino stuck"),
    **dict.fromkeys(["HandlePromptDistance", "HandlePromptObject", "HandlePromptObjects", "HandlePromptPoint",
                     "HandlePromptSubObject"], "asks the user in Rhino's active window"),
    **dict.fromkeys(["HandleGumballDeactivate", "HandleGumballStatus", "HandleGumballHistory", "HandleGumballSettings",
                     "HandleGumballContext", "HandleGumballAlign", "HandleGumballAppearance"],
                    "state and settings of the gumball tool"),
    **dict.fromkeys(["HandleSceneGraph", "HandleSceneGraphNode", "HandleSceneGraphQuery", "HandleSceneGraphStats",
                     "HandleSceneGraphDiff"],
                    "reads the cached graph without the main thread, so it works while a command runs"),
    **dict.fromkeys(["HandleSessionCurrent", "HandleSessionHistory", "HandleSessionList", "HandleSessionExport"],
                    "the session recorder's own records"),
    **dict.fromkeys(["HandleDebugFailNextCopy", "HandleBlockDebugFailNextInstance", "HandleRunScriptSafetyTestHook"],
                    "test hook, off unless an environment variable is set"),
    **dict.fromkeys([
        "HandleBimActiveDocument", "HandleBimCategories", "HandleBimClearSelection", "HandleBimDocumentCatalog",
        "HandleBimElementInfo", "HandleBimElementParameters", "HandleBimExportElements", "HandleBimExportPreset",
        "HandleBimQueryElements", "HandleBimRunTransaction", "HandleBimSelectElements", "HandleBimStatus",
        "HandleBimTransactionReceipt",
    ], "works in the Revit document"),
    **dict.fromkeys([
        "HandleCadActiveDocument", "HandleCadCapture", "HandleCadClearSelection", "HandleCadDwgHealth", "HandleCadEditDwg",
        "HandleCadEntityInfo", "HandleCadManageXref", "HandleCadOperationReceipt", "HandleCadQueryEntities",
        "HandleCadRecoverDwg", "HandleCadSelectEntities", "HandleCadStatus", "HandleCadXrefs", "HandleCadZoom",
    ], "works in the AutoCAD drawing"),
    **dict.fromkeys([
        "HandleReconstructionAssembleViewSet", "HandleReconstructionBalance", "HandleReconstructionCancel",
        "HandleReconstructionJobsList", "HandleReconstructionModels", "HandleReconstructionPostprocess",
        "HandleReconstructionRemoveBackground", "HandleReconstructionResult", "HandleReconstructionStatus",
        "HandleReconstructionSubmit",
    ], "jobs of the 2D-to-3D service and their files; only the import touches a document"),
    **dict.fromkeys([
        "HandleVisionApproveArtifact", "HandleVisionConsumeApproved", "HandleVisionDeleteArtifact", "HandleVisionGetArtifact",
        "HandleVisionImportImage", "HandleVisionImportImageArtifact", "HandleVisionListArtifacts", "HandleVisionPresentation",
        "HandleVisionDirectorPublishVideo",
    ], "Rook's artifact store"),
    **dict.fromkeys([
        "HandleVisionEnhancePrompt", "HandleVisionGenerate", "HandleVisionImageCancel", "HandleVisionImageEstimate",
        "HandleVisionImageJobsList", "HandleVisionImageModelsList", "HandleVisionImageResult", "HandleVisionImageStatus",
        "HandleVisionImageSubmit", "HandleVisionVideoCancel", "HandleVisionVideoEstimate", "HandleVisionVideoJobsList",
        "HandleVisionVideoModelsList", "HandleVisionVideoResult", "HandleVisionVideoStatus", "HandleVisionVideoSubmit",
    ], "models and jobs of the image and video services"),
}


def _handler_bodies() -> dict[str, str]:
    """The body of every handler. Two with one name would hide each other."""
    bodies = {}
    for path in (NATIVE / "Handlers").glob("*.cpp"):
        source = _code(_read(path))
        for match in re.finditer(r"^void (Handle\w+)\s*\([^)]*\)\s*\{", source, re.M):
            assert match[1] not in bodies, match[1]
            bodies[match[1]] = _extract_function(source[match.start():], match[0])
    return bodies


def _registrations(bodies: dict[str, str]) -> list[tuple[str, str, str]]:
    """Every route as (method, path, handler)."""
    routes = []
    for match in _REGISTRATION.finditer(_SERVER_CODE):
        target = _SERVER_CODE[match.end():]
        if target.startswith("["):
            handler = re.findall(r"\b(Handle\w+)\(", _extract_function(target, "["))[-1]
        else:
            handler = re.match(r"(?:\w+::)*(\w+)", target)[1]
        # A member of the server with nothing but a call of the real handler.
        member = re.search(rf"^void CRookServer::{handler}\s*\(", _SERVER_CODE, re.M)
        if member:
            body = _extract_function(_SERVER_CODE[member.start():], member[0])
            called = re.findall(r"Handlers::(Handle\w+)\(", body)
            handler = called[-1] if called else handler
            if not called:
                bodies.setdefault(handler, body)
        routes.append((match[1] or match[2], match[3] or match[4], handler))
    return routes


def test_every_route_checks_the_named_document_or_is_listed() -> None:
    bodies = _handler_bodies()
    routes = _registrations(bodies)
    # No registration is missed: this counts them without reading them.
    direct = len(re.findall(r"m_server->(?:Get|Post|Delete|Put|Patch)\(", _SERVER_CODE))
    helpers = len(re.findall(r'\b(?:gh|cgp|nav)(?:Get|Post)\(\s*(?:R"|")', _SERVER_CODE))
    forwarding = len(re.findall(r"m_server->(?:Get|Post)\(path,", _SERVER_CODE))    # the helpers themselves
    assert len(routes) == direct + helpers - forwarding > 250

    unchecked = {handler for _, _, handler in routes if not CHECKS.search(bodies[handler])}
    assert unchecked == DELEGATED.keys() | NO_DOCUMENT.keys()
    assert not DELEGATED.keys() & NO_DOCUMENT.keys()


@pytest.mark.parametrize("handler", DELEGATED_NATIVE)
def test_a_delegated_check_is_really_made(handler) -> None:
    source, function, check = DELEGATED_NATIVE[handler]
    name = re.search(r"(\w+)\($", function)[1]
    assert f"{name}(" in _handler_bodies()[handler]
    assert check in _function(source, function)


@pytest.mark.parametrize("source, function, check, change", [
    (GUMBALL, "HandleGumballActivate", "ResolveActiveDoc(", ".Activate("),
    (GUMBALL, "HandleGumballExtrude", "ResolveDoc(", "UndoScope"),
    (GUMBALL, "HandleGumballCut", "ResolveDoc(", "UndoScope"),
    (INTERACTIVE, "HandleCommandStart", "ResolveDoc(", "RunScript("),
    (SCENE, "HandleSceneGraphClassify", "ResolveActiveDoc(", "SetProfile("),
    (SCENE, "HandleSceneGraphOverlay", "ResolveActiveDoc(", "GetOrCreateConduit("),
    (GAME, "HandleGameExportExport", "RequireNamedDocument(", "create_directories("),
    (GAME, "HandleGameExportPrepare", "RequireNamedDocument(", "create_directories("),
    (IMPORT, "HandleReconstructionImport", "RequireNamedDocument(", "TryPrepareReconstructionImport("),
    (IMPORT, "HandleReconstructionImport", "RequireNamedDocument(", "RecordReconstructionImportHistory("),
])
def test_the_document_is_checked_before_the_change(source, function, check, change) -> None:
    body = _function(source, f"void {function}")
    assert 0 <= body.find(check) < body.find(change)
    assert re.search(r"\[docSn, body\] = ParseBodyAndDocSn\(req\)", body)


@pytest.mark.parametrize("source, function, check, change", [
    (GUMBALL, "HandleGumballActivate", "ResolveActiveDoc(docSn", ".Activate("),
    (GUMBALL, "HandleGumballExtrude", "ResolveDoc(docSn)", "UndoScope"),
    (GUMBALL, "HandleGumballCut", "ResolveDoc(docSn)", "UndoScope"),
    (INTERACTIVE, "HandleCommandStart", "ResolveDoc(docSn)", "RunScript("),
    (COMMAND, "HandleExecute", "ResolveActiveDoc(docSn", "RunScript("),
    (SCENE, "HandleSceneGraphOverlay", "ResolveActiveDoc(docSn", "GetOrCreateConduit("),
])
def test_nothing_can_close_the_document_between_the_check_and_the_work(source, function, check, change) -> None:
    body = _function(source, f"void {function}")
    visit = body[body.rindex("Dispatch(", 0, body.index(change)):]
    assert visit.index(check) < visit.index(change)
    assert "GetDocument()" not in body


def test_the_gumball_says_why_it_was_not_activated() -> None:
    body = _squeezed(_function(GUMBALL, "void HandleGumballActivate"))
    assert 'ResolveActiveDoc(docSn, "The gumball was not activated");' in body
    assert ('catch (const StrictDocError& ex) { CRookServer::SendErrorData(res, { {"errorCode", ex.code}, '
            '{"errorMessage", ex.what()} }); } catch (const std::exception& ex)') in body


def test_a_script_for_a_document_that_is_not_active_is_refused_before_anything_is_made() -> None:
    """Rhino gives a Python script the active document, whatever document it was started for."""
    body = _squeezed(_function(COMMAND, "void HandleExecute"))
    visit = body.split("Dispatch(", 1)[1]
    assert 'CRhinoDoc* pDoc = ResolveActiveDoc(docSn, "The script was not run");' in visit
    assert body.count("Dispatch(") == 1 and "ResolveDoc(" not in body
    for change in ("ScriptUndoRecord undo", "create_directories(", "WriteUtf8File("):
        assert visit.index("ResolveActiveDoc(") < visit.index(change), change
    assert ('catch (const StrictDocError& ex) { CRookServer::SendErrorData(res, { {"errorCode", ex.code}, '
            '{"error", ex.what()} }); } catch (const std::exception& ex)') in body


def test_the_scene_graph_checks_in_the_visit_that_reads_the_document() -> None:
    reconcile = _squeezed(_function(SCENE_GRAPH, "int CSceneGraph::Reconcile(unsigned int docSn)"))
    assert reconcile.index("Dispatch(") < reconcile.index("ResolveActiveDoc(docSn") < reconcile.index("CaptureReconcileData(")
    assert reconcile.count("Dispatch(") == 1
    compute = _squeezed(_function(EXACT, "ExactAdjacencyService::Compute("))
    first, extraction = compute.split("Dispatch(")
    assert "if (!CheckActiveDoc(docSn, core, activeDocSn)) return core;" in first
    assert "ResolveActiveDoc(docSn" in _function(EXACT, "static bool CheckActiveDoc(")
    assert extraction.index("ResolveActiveDoc(docSn") < extraction.index("ExtractObjectBrepPayload(")
    assert "TargetDocSerialNumber" not in compute
    handlers = _squeezed(_code(_read(SCENE)))
    assert ".Reconcile(docSn)" in handlers and ".Compute(docSn, objectId" in handlers
    assert 'kSceneGraphNotUsed = "The scene graph was not used";' in _read(NATIVE / "SceneGraph" / "SceneGraph.h")


def test_an_object_that_went_with_its_document_is_not_just_missing() -> None:
    compute = _squeezed(_function(EXACT, "ExactAdjacencyService::Compute("))
    missing = compute.split("if (!q.sourceFound) {", 1)[1].split("source_not_found:", 1)[0]
    assert "if (docSn > 0 && !CheckActiveDoc(docSn, core, activeDocSn)) return core;" in missing


def test_the_exact_cache_keeps_documents_apart() -> None:
    key = _function(EXACT, "std::string ExactAdjacencyService::CacheKey(")
    assert "docSn" in key[key.index("{"):]
    compute = _squeezed(_function(EXACT, "ExactAdjacencyService::Compute("))
    # The document that was there, so that a call without a number is kept apart too.
    assert "= CacheKey(activeDocSn, objectId" in compute
    assert compute.index("CheckActiveDoc(docSn") < compute.index("m_cache.find(key)")
    # An answer taken from a document that became active since is not stored under the first one.
    assert re.search(r"ex\.docSn == activeDocSn[^;]*\) \{ m_cache\[key\] = evaluated;", compute)


@pytest.mark.parametrize("name", ["HandleGameExportExport", "HandleGameExportPrepare", "HandleReconstructionImport"])
def test_files_are_checked_first_and_the_document_again_at_the_work(name) -> None:
    body = _function(GAME if "Game" in name else IMPORT, f"void {name}")
    assert body.index("RequireNamedDocument(docSn)") < body.rindex("ResolveDoc(docSn)")


@pytest.mark.parametrize("name", ["HandleGameExportExport", "HandleGameExportPrepare"])
def test_a_busy_rhino_gets_one_answer_from_the_game_export(name) -> None:
    """The first visit answers like the later one. A closed document goes on to the server, which sends its code."""
    body = _squeezed(_function(GAME, f"void {name}"))
    general = "catch (const std::exception& ex) { CRookServer::SendError(res, ex.what());"
    assert ("try { RequireNamedDocument(docSn); } catch (const StrictDocError&) { throw; } " + general + " return; }") in body
    assert body.count(general) == 2


def test_the_reconstruction_import_refuses_in_its_own_shape() -> None:
    body = _squeezed(_function(IMPORT, "void HandleReconstructionImport"))
    assert ("RequireNamedDocument(docSn); } catch (const StrictDocError& ex) { SendReconstructionImportFailure( "
            'res, 400, ex.code, ex.what(), false, "documentSerialNumber"); return; }') in body


def test_a_reconstruction_import_says_so_when_the_document_closes_meanwhile() -> None:
    body = _squeezed(_function(IMPORT, "void HandleReconstructionImport"))
    repair = body.split("repairResult = repairFuture.get(); }", 1)[1]
    assert re.match(
        r' catch \(const StrictDocError& ex\) \{ SendReconstructionImportFailure\( res, 400, ex\.code, '
        r'std::string\("No imported object was repaired and no import history was recorded\. "\) \+ ex\.what\(\), '
        r'false, "documentSerialNumber", \{\{"package_id", packageId\}, \{"import_id", importId\}, '
        r'\{"associated", false\}\}\); return; \} catch \(const std::exception& ex\)', repair)
    visit, later = body.split("importResult = future.get(); }", 1)
    assert re.match(
        r' catch \(const StrictDocError& ex\) \{ CleanupPreparedReconstructionImport\(plan\); '
        r'SendReconstructionImportFailure\( res, 400, ex\.code, ex\.what\(\), false, "documentSerialNumber", '
        r'\{\{"package_id", packageId\}, \{"import_id", importId\}\}\); return; \} catch \(const std::exception& ex\)', later)
    # The files can go: the document is looked up only once there, before Rhino reads them.
    visit = visit[visit.rindex("CMainThreadDispatcher::Instance().Dispatch("):]
    assert visit.count("ResolveDoc(") == 1
    assert visit.index("ResolveDoc(docSn)") < visit.index("importScriptStarted->store(true)")


def test_the_lineage_takes_either_name_for_the_number() -> None:
    body = _squeezed(_function(SESSION, "void HandleSessionLineage"))
    assert "RequestDocSn(req, nlohmann::json::object())" in body
    differ = body.index("requestedDocSn > 0 && namedDocSn > 0 && requestedDocSn != namedDocSn")
    assert differ < body.index("Dispatch(") < body.index("ResolveDoc(")
    assert "FromRuntimeSerialNumber(" not in body


def test_a_road_commit_uses_the_common_rule() -> None:
    body = _squeezed(_function(INTERSECTION, "void HandleRoadIntersectionCommit"))
    assert "analysisDocSn = CommitDocSn(docSn, cachedRequest.docSn);" in body


def test_roadcreator_is_neither_loaded_nor_asked_for_a_document_that_is_not_active() -> None:
    """Finding the port can load a plug-in, write to the registry and wait."""
    body = _function(INTERSECTION, "static bool TryCommitRoadIntersectionViaRoadCreator(")
    steps = re.findall(
        r"\b(TryRoadCreatorRealizationForActiveDoc|TryEnsureRoadCreatorPortForCurrentProcess"
        r"|BuildRoadCreatorIntersectionRealizationRequest|TryPostRoadCreatorJson)\(", body)
    assert steps == ["TryRoadCreatorRealizationForActiveDoc", "TryEnsureRoadCreatorPortForCurrentProcess",
                     "BuildRoadCreatorIntersectionRealizationRequest", "TryRoadCreatorRealizationForActiveDoc",
                     "TryPostRoadCreatorJson"]
    assert body.count("if (!TryRoadCreatorRealizationForActiveDoc(analysisDocSn, error))") == 2


def test_a_closed_document_is_not_taken_for_something_else() -> None:
    for source, function in [(INTERSECTION, "void HandleRoadIntersectionResolve"),
                             (INTERSECTION, "static bool TryRoadCreatorRealizationForActiveDoc"),
                             (INTERSECTION, "static bool TryCommitRoadIntersectionViaRoadCreator"),
                             (EXACT, "static bool CheckActiveDoc("), (EXACT, "ExactAdjacencyService::Compute(")]:
        body = _squeezed(_function(source, function))
        assert re.search(r"catch \(const (Rook::)?StrictDocError&\) \{ throw; \} catch", body), function
        if source == EXACT:    # each has one visit
            assert body.count("StrictDocError&) { throw; }") == body.count("catch (const std::exception&") == 1, function


def _block(source: str, start: int) -> tuple[str, int]:
    """The block whose brace is the next one after start, and where it ends."""
    block = _extract_function(source[start:], source[start])
    return block, start + len(block)


def _general_codes() -> dict[str, list[tuple[str, str]]]:
    """Every function that looks a named document up and has a general catch with an error code of its own.

    With each such catch comes the one for StrictDocError before it, or "".
    """
    found: dict[str, list[tuple[str, str]]] = {}
    for path in [*(NATIVE / "Handlers").glob("*.cpp"), *(NATIVE / "SceneGraph").glob("*.cpp")]:
        for part in _code(_read(path)).split("\n}"):    # one function each: only its end is not indented
            names = re.findall(r"^\w[^\n;{}=]*?\b(\w+)\(", part, re.M)
            if not names or not CHECKS.search(part):
                continue
            for match in re.finditer(r"\btry\b", part):
                tried, end = _block(part, match.start())
                if ".get()" not in tried and not CHECKS.search(tried):
                    continue
                strict = ""
                while clause := re.match(r"\s*(catch \(([^)]*)\))", part[end:]):
                    handled, end = _block(part, end + clause.start(1))
                    if "StrictDocError" in clause[2]:
                        strict = _squeezed(handled)
                    elif re.search(r"std::exception|std::runtime_error|^\.\.\.$", clause[2]):
                        if re.search(r'"[a-z]+(?:_[a-z]+)+"|"(?:errorCode|code)"', handled):
                            found.setdefault(names[-1], []).append((_squeezed(handled), strict))
    return found


def test_a_closed_document_keeps_its_code() -> None:
    """A general error code would hide which error it was."""
    found = _general_codes()
    # The search finds them: these have such a catch.
    for name in ("DispatchRadialDim", "HandleText", "HandleTextDot", "HandleLeader", "HandleDimAngle", "HandleDimAligned",
                 "HandleDimLinear", "HandleLinear", "HandleDirectorFrameCapture", "HandleUserTextDocumentGet",
                 "HandleReconstructionImport", "HandleBlockDistributeAlongCurve"):
        assert name in found, name
    hidden = {name for name, catches in found.items()
              if not all("ex.code" in strict and "ex.what()" in strict for _, strict in catches)}
    assert hidden == set()


def test_an_annotation_answers_a_closed_document_like_its_other_errors() -> None:
    source = _squeezed(_code(_read(ANNOTATION)))
    answer = ('catch (const StrictDocError& ex) { nlohmann::json err = { {"errorCode", ex.code}, '
              '{"errorMessage", ex.what()}, }; CRookServer::SendErrorData(res, err); } catch (const std::exception& ex)')
    assert source.count(answer) == source.count("catch (const std::exception& ex)") == 7


def test_replacing_routes_tell_closed_from_not_active() -> None:
    body = _squeezed(_function(DOCUMENT_OPS, "static bool IsNotActive"))
    assert body.index('"stale_document_serial"') < body.index('"document_not_active"')
    assert 'nothingDone + ". " + ClosedDocumentFact(docSn, active), ClosedDocumentNextStep(active)' in body
    text = re.sub(r'" "', "", body)
    assert "reopen this conversation with the + button in its Rook panel, or send its documentSerialNumber" in text
    assert "no longer open" not in text
    # Both refusals name both documents.
    assert body.rindex("OpFailure(") < body.index('failure.data["documentSerialNumber"] = docSn;')


def test_a_new_document_is_refused_before_the_active_one_is_looked_up() -> None:
    body = _function(DOCUMENT_OPS, "void HandleDocumentNew")
    assert body.index("IsNotActive(docSn, RhinoApp().ActiveDoc()") < body.index("ResolveDoc(0)")
