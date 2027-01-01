// SessionHandler.cpp
//
// GET  /session         — Current session info + stats
// GET  /session/history — Command history (limit/offset/source filter)
// GET  /session/list    — List all saved sessions
// POST /session/export  — Export session as JSON or Markdown

// ─── Includes & Helpers ─────────────────────────────────────────────

#include "stdafx.h"
#include "Handlers/SessionHandler.h"
#include "Infrastructure/RequestDocument.h"
#include "Interactive/SessionRecorder.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

namespace Rook {
namespace Handlers {

// ─── Helpers ────────────────────────────────────────────────────────

namespace {

std::string SourceToString(CommandSource src)
{
    switch (src) {
    case CommandSource::Mcp:    return "mcp";
    case CommandSource::Script: return "script";
    default:                    return "user";
    }
}

nlohmann::json SerializeCommandRecord(const CommandRecord& cmd)
{
    nlohmann::json c;
    c["id"]                = cmd.id;
    c["sequenceNumber"]    = cmd.sequenceNumber;
    c["timestamp"]         = cmd.timestamp;
    c["source"]            = SourceToString(cmd.source);
    c["commandName"]       = cmd.commandName;
    c["success"]           = cmd.success;
    c["durationMs"]        = cmd.durationMs;
    c["objectsCreatedCount"] = cmd.objectsCreatedCount;
    if (!cmd.errorMessage.empty())
        c["errorMessage"] = cmd.errorMessage;
    if (!cmd.endpoint.empty())
        c["endpoint"] = cmd.endpoint;
    if (!cmd.objectIdsCreated.empty())
        c["objectIdsCreated"] = cmd.objectIdsCreated;
    return c;
}

} // anonymous namespace

// ─── GET /session ───────────────────────────────────────────────────

void HandleSessionCurrent(const httplib::Request& /*req*/, httplib::Response& res)
{
    auto session = CSessionRecorder::Instance().GetCurrentSession();
    if (!session)
    {
        CRookServer::SendError(res, "No active session");
        return;
    }

    // Compute stats on-demand
    int mcpCount = 0, userCount = 0, scriptCount = 0;
    int successCount = 0, failCount = 0;
    int objectsCreated = 0;
    for (const auto& cmd : session->commands)
    {
        switch (cmd.source) {
        case CommandSource::Mcp:    mcpCount++; break;
        case CommandSource::Script: scriptCount++; break;
        default:                    userCount++; break;
        }
        if (cmd.success) successCount++; else failCount++;
        objectsCreated += cmd.objectsCreatedCount;
    }

    nlohmann::json stats;
    stats["totalCommands"]      = static_cast<int>(session->commands.size());
    stats["mcpCommands"]        = mcpCount;
    stats["userCommands"]       = userCount;
    stats["scriptCommands"]     = scriptCount;
    stats["successfulCommands"] = successCount;
    stats["failedCommands"]     = failCount;
    stats["objectsCreated"]     = objectsCreated;

    nlohmann::json result;
    result["id"]           = session->id;
    result["startedAt"]    = session->startedAt;
    result["endedAt"]      = session->endedAt;
    result["document"]     = {
        {"name", session->document.name},
        {"path", session->document.path},
        {"units", session->document.units}
    };
    result["commandCount"] = static_cast<int>(session->commands.size());
    result["stats"]        = stats;

    CRookServer::SendSuccess(res, result);
}

// ─── GET /session/history ───────────────────────────────────────────

void HandleSessionHistory(const httplib::Request& req, httplib::Response& res)
{
    int limit = 100;
    int offset = 0;
    std::string sourceFilter;

    // Parse query params
    if (req.has_param("limit"))
    {
        try { limit = std::stoi(req.get_param_value("limit")); }
        catch (...) {}
    }
    if (req.has_param("offset"))
    {
        try { offset = std::stoi(req.get_param_value("offset")); }
        catch (...) {}
    }
    if (req.has_param("source"))
        sourceFilter = req.get_param_value("source");

    auto history = CSessionRecorder::Instance().GetHistory(limit, offset, sourceFilter);

    auto cmds = nlohmann::json::array();
    for (const auto& cmd : history)
        cmds.push_back(SerializeCommandRecord(cmd));

    nlohmann::json result;
    result["count"]    = static_cast<int>(history.size());
    result["offset"]   = offset;
    result["commands"] = cmds;

    CRookServer::SendSuccess(res, result);
}

// ─── GET /session/list ──────────────────────────────────────────────

void HandleSessionList(const httplib::Request& req, httplib::Response& res)
{
    int limit = 50;
    if (req.has_param("limit"))
    {
        try { limit = std::stoi(req.get_param_value("limit")); }
        catch (...) {}
    }

    auto sessions = CSessionRecorder::Instance().ListSessions(limit);

    auto arr = nlohmann::json::array();
    for (const auto& s : sessions)
    {
        nlohmann::json entry;
        entry["id"]           = s.id;
        entry["documentName"] = s.documentName;
        entry["startedAt"]    = s.startedAt;
        entry["endedAt"]      = s.endedAt;
        entry["commandCount"] = s.commandCount;
        arr.push_back(entry);
    }

    nlohmann::json result;
    result["count"]    = static_cast<int>(sessions.size());
    result["sessions"] = arr;

    CRookServer::SendSuccess(res, result);
}

// ─── POST /session/export ───────────────────────────────────────────

void HandleSessionExport(const httplib::Request& req, httplib::Response& res)
{
    auto session = CSessionRecorder::Instance().GetCurrentSession();
    if (!session)
    {
        CRookServer::SendError(res, "No active session to export");
        return;
    }

    std::string format = "json";
    if (!req.body.empty())
    {
        auto body = nlohmann::json::parse(req.body, nullptr, false);
        if (!body.is_discarded() && body.contains("format"))
            format = body.value("format", "json");
    }

    if (format == "markdown")
    {
        std::ostringstream md;
        md << "# Session: " << session->document.name << "\n\n";
        md << "- **ID**: " << session->id << "\n";
        md << "- **Started**: " << session->startedAt << "\n";
        if (!session->endedAt.empty())
            md << "- **Ended**: " << session->endedAt << "\n";
        md << "- **Commands**: " << session->commands.size() << "\n\n";
        md << "## Command History\n\n";

        for (const auto& cmd : session->commands)
        {
            const char* status = cmd.success ? "+" : "x";
            std::string source = SourceToString(cmd.source);
            for (auto& ch : source) ch = static_cast<char>(toupper(static_cast<unsigned char>(ch)));
            md << "- [" << status << "] **" << cmd.commandName
               << "** (" << source << ") - " << cmd.timestamp << "\n";
            if (cmd.objectsCreatedCount > 0)
                md << "  - Created " << cmd.objectsCreatedCount << " object(s)\n";
            if (!cmd.errorMessage.empty())
                md << "  - Error: " << cmd.errorMessage << "\n";
        }

        nlohmann::json result;
        result["markdown"] = md.str();
        CRookServer::SendSuccess(res, result);
    }
    else if (format == "json")
    {
        // Return full session as JSON
        nlohmann::json j;
        j["id"] = session->id;
        j["startedAt"] = session->startedAt;
        j["endedAt"] = session->endedAt;
        j["document"] = {
            {"name", session->document.name},
            {"path", session->document.path},
            {"units", session->document.units}
        };

        auto cmds = nlohmann::json::array();
        for (const auto& cmd : session->commands)
            cmds.push_back(SerializeCommandRecord(cmd));
        j["commands"] = cmds;

        CRookServer::SendSuccess(res, j);
    }
    else
    {
        CRookServer::SendError(res, "Unknown format: " + format);
    }
}

// ─── GET /session/lineage ───────────────────────────────────────────

namespace {

nlohmann::json SerializeLineageObjectSummary(const LineageObjectSummary& obj)
{
    nlohmann::json j = {
        {"uuid", obj.uuid},
        {"geometryType", obj.geometryType},
        {"bboxValid", obj.bboxValid},
        {"layerPath", obj.layerPath},
        {"userStrings", obj.userStrings}
    };
    if (obj.bboxValid)
    {
        j["bboxMin"] = { obj.bbox[0], obj.bbox[1], obj.bbox[2] };
        j["bboxMax"] = { obj.bbox[3], obj.bbox[4], obj.bbox[5] };
        j["bboxMethod"] = obj.bboxMethod;
    }
    else
    {
        j["bboxMin"] = nlohmann::json::array();
        j["bboxMax"] = nlohmann::json::array();
    }
    return j;
}

std::string LineageSourceToString(CommandSource src)
{
    switch (src)
    {
    case CommandSource::Mcp:    return "mcp";
    case CommandSource::Script: return "script";
    default:                    return "user";
    }
}

} // anonymous namespace

void HandleSessionLineage(const httplib::Request& req, httplib::Response& res)
{
    unsigned int requestedDocSn = 0;
    if (req.has_param("docSn"))
    {
        const std::string raw = req.get_param_value("docSn");
        try
        {
            size_t idx = 0;
            unsigned long parsed = std::stoul(raw, &idx, 10);
            if (idx != raw.size() || parsed == 0)
                throw std::invalid_argument("invalid");
            requestedDocSn = static_cast<unsigned int>(parsed);
        }
        catch (...)
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "Query parameter 'docSn' must be a positive integer"}
            });
            return;
        }
    }

    // All other routes call it documentSerialNumber.
    const unsigned int namedDocSn = RequestDocSn(req, nlohmann::json::object());
    if (requestedDocSn > 0 && namedDocSn > 0 && requestedDocSn != namedDocSn)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", "invalid_input"},
            {"errorMessage", "docSn is " + std::to_string(requestedDocSn) +
                " and documentSerialNumber is " + std::to_string(namedDocSn) + ". Send one of them."}
        });
        return;
    }
    const unsigned int docSn = requestedDocSn > 0 ? requestedDocSn : namedDocSn;

    uint64_t sinceSeq = 0;
    if (req.has_param("sinceSeq"))
    {
        const std::string raw = req.get_param_value("sinceSeq");
        try
        {
            size_t idx = 0;
            sinceSeq = std::stoull(raw, &idx, 10);
            if (idx != raw.size())
                throw std::invalid_argument("invalid");
        }
        catch (...)
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "Query parameter 'sinceSeq' must be a non-negative integer"}
            });
            return;
        }
    }

    bool includeReverted = true;
    if (req.has_param("includeReverted"))
    {
        const std::string raw = req.get_param_value("includeReverted");
        if (raw == "false" || raw == "0")
            includeReverted = false;
        else if (raw != "true" && raw != "1")
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "Query parameter 'includeReverted' must be true/false or 1/0"}
            });
            return;
        }
    }

    // Resolve and validate live document custody on the main thread.
    unsigned int resolvedDocSn = 0;
    try
    {
        auto future = CMainThreadDispatcher::Instance().Dispatch(
            [docSn]() -> unsigned int
        {
            if (docSn > 0)
                return ResolveDoc(docSn)->RuntimeSerialNumber();
            CRhinoDoc* pDoc = GetDocument();
            if (!pDoc)
                throw StrictDocError("no_active_document", "No active Rhino document");
            return pDoc->RuntimeSerialNumber();
        });
        resolvedDocSn = future.get();
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"errorMessage", ex.what()}
        });
        return;
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", "operation_failed"},
            {"errorMessage", ex.what()}
        });
        return;
    }

    const LineageQueryResult lineage = CLineageObserver::Instance().QueryLineage(
        resolvedDocSn, sinceSeq, includeReverted);

    nlohmann::json framesJson = nlohmann::json::array();
    for (const auto& f : lineage.frames)
    {
        nlohmann::json deletedArr = nlohmann::json::array();
        for (const auto& o : f.deleted)
            deletedArr.push_back(SerializeLineageObjectSummary(o));

        nlohmann::json addedArr = nlohmann::json::array();
        for (const auto& o : f.added)
            addedArr.push_back(SerializeLineageObjectSummary(o));

        nlohmann::json undeletedArr = nlohmann::json::array();
        for (const auto& o : f.undeleted)
            undeletedArr.push_back(SerializeLineageObjectSummary(o));

        nlohmann::json replacedArr = nlohmann::json::array();
        for (const auto& r : f.replaced)
        {
            replacedArr.push_back({
                {"oldObject", SerializeLineageObjectSummary(r.oldObject)},
                {"newObject", SerializeLineageObjectSummary(r.newObject)}
            });
        }

        framesJson.push_back({
            {"seq", f.seq},
            {"documentSerialNumber", f.docSn},
            {"timestamp", f.timestamp},
            {"source", LineageSourceToString(f.source)},
            {"commandName", f.commandName},
            {"undoRecordSerials", f.undoRecordSerials},
            {"revertedByUndo", f.revertedByUndo},
            {"truncated", f.truncated},
            {"totalDeletedCount", f.totalDeletedCount},
            {"totalAddedCount", f.totalAddedCount},
            {"totalUndeletedCount", f.totalUndeletedCount},
            {"totalReplacedCount", f.totalReplacedCount},
            {"deleted", std::move(deletedArr)},
            {"added", std::move(addedArr)},
            {"undeleted", std::move(undeletedArr)},
            {"replaced", std::move(replacedArr)}
        });
    }

    nlohmann::json result = {
        {"documentSerialNumber", lineage.documentSerialNumber},
        {"latestSeq", lineage.latestSeq},
        {"oldestSeq", lineage.oldestSeq},
        {"evictedFrameCount", lineage.evictedFrameCount},
        {"truncatedCursor", lineage.truncatedCursor},
        {"frames", std::move(framesJson)}
    };
    CRookServer::SendSuccess(res, result);
}

} // namespace Handlers
} // namespace Rook
