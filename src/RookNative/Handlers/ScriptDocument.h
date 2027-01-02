// ScriptDocument.h
//
// What /execute and /command answer when the script or command closed the
// document it started in, by opening a file or making a new one, and what every
// route answers when the document it is asked to work in is closed. No Rhino
// types, so that test_script_document_closed_native_source.py and
// test_closed_document_native_source.py in mcp_server/tests can compile and run it.

#pragma once

#include <nlohmann/json.hpp>

#include <optional>
#include <string>

namespace Rook {
namespace Handlers {

struct ActiveDocument
{
    unsigned int serialNumber = 0;
    std::string name;
    std::string path;  // Empty when it was never saved.
};

inline std::string DescribeActiveDocument(const ActiveDocument& active)
{
    return (active.path.empty() ? std::string("a new, unsaved one") : "'" + active.name + "'") +
        " (documentSerialNumber " + std::to_string(active.serialNumber) + ")";
}

// The refusal of a call that names a document that is not open. Most handlers
// send the text alone, without a code, so it has to carry everything.
inline std::string ClosedDocumentFact(
    unsigned int requested,
    const std::optional<ActiveDocument>& active)
{
    return "The document that this call names (documentSerialNumber " + std::to_string(requested) +
        ") is not open: it was closed or replaced, or the number is wrong. "
        "No open document was changed. " +
        (active ? "The active document is " + DescribeActiveDocument(*active) + "."
                : std::string("No document is active."));
}

// Comes before any other next step: a RookChat conversation is locked to its
// document, so a call with another number is refused there.
inline constexpr const char* kReopenRookChat =
    "In a RookChat conversation, ask the user to reopen the conversation with the + button "
    "in that document's Rook panel. Otherwise ";

inline std::string ClosedDocumentNextStep(const std::optional<ActiveDocument>& active)
{
    if (!active)
        return "Ask the user to open one.";
    return std::string(kReopenRookChat) + "read that document with rhino_document first, "
        "then repeat the call with documentSerialNumber " + std::to_string(active->serialNumber) + ".";
}

inline std::string ClosedDocumentText(
    unsigned int requested,
    const std::optional<ActiveDocument>& active)
{
    return ClosedDocumentFact(requested, active) + " " + ClosedDocumentNextStep(active);
}

// Object counts are left out: the objects from before are gone with their
// document, and a 0 would read as "nothing was created".
inline void ReportClosedDocument(
    nlohmann::json& data,
    unsigned int closedSerialNumber,
    const std::optional<ActiveDocument>& active)
{
    data["documentClosed"] = true;
    data["closedDocumentSerialNumber"] = closedSerialNumber;
    data["activeDocument"] = nullptr;

    std::string now = "No document is active now.";
    std::string next = ClosedDocumentNextStep(active);
    if (active)
    {
        data["activeDocument"] = {
            {"documentSerialNumber", active->serialNumber},
            {"name", active->name},
            {"path", active->path},
        };
        now = "The active document is now " + DescribeActiveDocument(*active) + ".";
        next = std::string(kReopenRookChat) + "read the active document with rhino_document or rhino_objects.";
    }
    data["documentNote"] =
        "The document this ran in was closed. " + now +
        " Its objects could not be compared with those of the closed document, so no object "
        "counts or IDs are given. " + next;
}

} // namespace Handlers
} // namespace Rook
