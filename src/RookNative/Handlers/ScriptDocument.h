// ScriptDocument.h
//
// What /execute and /command answer when the script or command closed the
// document it started in, by opening a file or making a new one. No Rhino types,
// so that mcp_server/tests/test_script_document_closed_native_source.py can
// compile and run it.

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
    if (active)
    {
        data["activeDocument"] = {
            {"documentSerialNumber", active->serialNumber},
            {"name", active->name},
            {"path", active->path},
        };
        now = "The active document is now " +
            (active->path.empty() ? std::string("a new, unsaved one") : "'" + active->name + "'") +
            " (documentSerialNumber " + std::to_string(active->serialNumber) + ").";
    }
    data["documentNote"] =
        "The document this ran in was closed. " + now +
        " Its objects could not be compared with those of the closed document, so no object "
        "counts or IDs are given. Read the active document with rhino_document or rhino_objects.";
}

} // namespace Handlers
} // namespace Rook
