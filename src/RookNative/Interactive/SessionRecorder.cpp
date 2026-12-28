// SessionRecorder.cpp
//
// Records all commands (MCP + user) for session history.
// CRhinoEventWatcher captures OnBeginCommand/OnEndCommand on the main thread.
// Sessions are persisted to %APPDATA%/Rook/sessions/ as JSON files.

#include "stdafx.h"
#include "Interactive/SessionRecorder.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <iomanip>
#include <random>

namespace fs = std::filesystem;

namespace Rook {

// ════════════════════════════════════════════════════════════════════
// Singleton
// ════════════════════════════════════════════════════════════════════

CSessionRecorder::CSessionRecorder() = default;
CSessionRecorder::~CSessionRecorder() { Stop(); }

CSessionRecorder& CSessionRecorder::Instance()
{
    static CSessionRecorder instance;
    return instance;
}

// ════════════════════════════════════════════════════════════════════
// Helpers
// ════════════════════════════════════════════════════════════════════

std::string CSessionRecorder::NowIso8601()
{
    auto now = std::chrono::system_clock::now();
    auto tt = std::chrono::system_clock::to_time_t(now);
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(
        now.time_since_epoch()) % 1000;
    struct tm utc;
    gmtime_s(&utc, &tt);

    std::ostringstream oss;
    oss << std::put_time(&utc, "%Y-%m-%dT%H:%M:%S")
        << '.' << std::setfill('0') << std::setw(3) << ms.count() << 'Z';
    return oss.str();
}

std::string CSessionRecorder::GetSessionsBasePath()
{
    // %APPDATA%/Rook/sessions/
    const char* appdata = std::getenv("APPDATA");
    if (!appdata) appdata = "C:\\Users\\Default\\AppData\\Roaming";
    return std::string(appdata) + "\\Rook\\sessions";
}

std::string CSessionRecorder::MakeSessionId()
{
    // 8 hex chars from random generator — unique enough for sessions
    static std::mt19937 rng(std::random_device{}());
    std::uniform_int_distribution<uint32_t> dist;
    std::ostringstream oss;
    oss << std::hex << std::setfill('0') << std::setw(8) << dist(rng);
    return oss.str();
}

// ════════════════════════════════════════════════════════════════════
// Lifecycle
// ════════════════════════════════════════════════════════════════════

void CSessionRecorder::Start(ON_UUID pluginId)
{
    if (m_running.load()) return;

    // Ensure sessions directory exists
    try
    {
        fs::create_directories(GetSessionsBasePath());
    }
    catch (...) {}

    m_watcher = std::make_unique<CSessionWatcher>(*this);
    m_watcher->Register();
    m_watcher->Enable(true);
    m_running.store(true);

    // Start session for current document if one is open
    CRhinoDoc* pDoc = GetDocument();
    if (pDoc)
        StartSession(*pDoc);
}

void CSessionRecorder::Stop()
{
    if (!m_running.load()) return;
    m_running.store(false);

    if (m_watcher)
    {
        m_watcher->Enable(false);
        m_watcher->UnRegister();
        m_watcher.reset();
    }

    EndSession("shutdown");
}

// ════════════════════════════════════════════════════════════════════
// Session Lifecycle
// ════════════════════════════════════════════════════════════════════

void CSessionRecorder::StartSession(CRhinoDoc& doc)
{
    // C18 fix: Collect serialized JSON under lock, write outside.
    std::string oldJson, oldPath, newJson, newPath;
    {
        std::lock_guard<std::mutex> lock(m_mutex);

        // End any existing session
        if (m_session)
        {
            m_session->endedAt = NowIso8601();
            m_session->endReason = "new_document";
            oldJson = SerializeSessionLocked();
            oldPath = m_sessionFilePath;
            m_session.reset();
        }

        auto session = std::make_shared<SessionData>();
        session->id = MakeSessionId();
        session->startedAt = NowIso8601();

        // Document info
        ON_wString wName(doc.GetPathName());
        if (wName.IsEmpty())
            session->document.name = "Untitled";
        else
        {
            session->document.path = WideToUtf8(wName);
            auto pos = session->document.path.find_last_of("\\/");
            session->document.name = (pos != std::string::npos)
                ? session->document.path.substr(pos + 1)
                : session->document.path;
        }

        const auto& ut = doc.Properties().ModelUnitsAndTolerances();
        ON_wString unitName = ut.m_unit_system.ToString();
        session->document.units = WideToUtf8(unitName);

        m_session = session;
        m_sequenceNumber = 0;
        m_sessionFilePath = GetSessionsBasePath() + "\\" + session->id + ".json";

        newJson = SerializeSessionLocked();
        newPath = m_sessionFilePath;
    }

    // Disk I/O outside the lock
    if (!oldPath.empty()) WriteSessionFile(oldPath, oldJson);
    if (!newPath.empty()) WriteSessionFile(newPath, newJson);
}

void CSessionRecorder::EndSession(const std::string& reason)
{
    std::string json, path;
    {
        std::lock_guard<std::mutex> lock(m_mutex);
        if (!m_session) return;

        m_session->endedAt = NowIso8601();
        m_session->endReason = reason;
        json = SerializeSessionLocked();
        path = m_sessionFilePath;
        m_session.reset();
        m_sessionFilePath.clear();
    }

    // Disk I/O outside the lock
    WriteSessionFile(path, json);
}

std::string CSessionRecorder::SerializeSessionLocked() const
{
    // Must be called with m_mutex held.
    if (!m_session) return {};

    nlohmann::json j;
    j["id"] = m_session->id;
    j["startedAt"] = m_session->startedAt;
    j["endedAt"] = m_session->endedAt;
    j["endReason"] = m_session->endReason;
    j["document"] = {
        {"name", m_session->document.name},
        {"path", m_session->document.path},
        {"units", m_session->document.units}
    };

    auto cmds = nlohmann::json::array();
    for (const auto& cmd : m_session->commands)
    {
        nlohmann::json c;
        c["id"] = cmd.id;
        c["sequenceNumber"] = cmd.sequenceNumber;
        c["timestamp"] = cmd.timestamp;
        c["source"] = cmd.source == CommandSource::Mcp ? "mcp"
                    : cmd.source == CommandSource::Script ? "script" : "user";
        c["commandName"] = cmd.commandName;
        c["success"] = cmd.success;
        c["durationMs"] = cmd.durationMs;
        c["objectsCreatedCount"] = cmd.objectsCreatedCount;
        if (!cmd.errorMessage.empty())
            c["errorMessage"] = cmd.errorMessage;
        if (!cmd.endpoint.empty())
            c["endpoint"] = cmd.endpoint;
        if (!cmd.objectIdsCreated.empty())
            c["objectIdsCreated"] = cmd.objectIdsCreated;
        cmds.push_back(c);
    }
    j["commands"] = cmds;

    return j.dump(2);
}

void CSessionRecorder::WriteSessionFile(const std::string& path,
                                         const std::string& json)
{
    // C18 fix: Pure I/O helper — no lock needed.
    if (path.empty() || json.empty()) return;
    try
    {
        std::ofstream out(path);
        if (out.is_open())
            out << json;
    }
    catch (...) {}
}

// ════════════════════════════════════════════════════════════════════
// MCP Recording
// ════════════════════════════════════════════════════════════════════

void CSessionRecorder::BeginMcpRequest()
{
    // C12 fix: Atomic increment — safe for concurrent HTTP requests.
    m_mcpRequestDepth.fetch_add(1, std::memory_order_acq_rel);
}

void CSessionRecorder::EndMcpRequest()
{
    // C12 fix: Atomic decrement.
    m_mcpRequestDepth.fetch_sub(1, std::memory_order_acq_rel);
}

void CSessionRecorder::RecordMcpCommand(const std::string& endpoint,
                                         const std::string& method,
                                         bool success,
                                         double durationMs,
                                         int objectsCreated)
{
    std::string json, path;
    {
        std::lock_guard<std::mutex> lock(m_mutex);
        if (!m_session) return;

        m_sequenceNumber++;
        CommandRecord rec;
        rec.id = "cmd_" + std::to_string(m_sequenceNumber);
        rec.sequenceNumber = m_sequenceNumber;
        rec.timestamp = NowIso8601();
        rec.source = CommandSource::Mcp;
        rec.commandName = method + " " + endpoint;
        rec.endpoint = endpoint;
        rec.success = success;
        rec.durationMs = durationMs;
        rec.objectsCreatedCount = objectsCreated;

        m_session->commands.push_back(std::move(rec));

        // Auto-save every 10 commands
        if (m_session->commands.size() % 10 == 0)
        {
            json = SerializeSessionLocked();
            path = m_sessionFilePath;
        }
    }

    // Disk I/O outside the lock
    WriteSessionFile(path, json);
}

// ════════════════════════════════════════════════════════════════════
// Queries (HTTP thread safe)
// ════════════════════════════════════════════════════════════════════

std::shared_ptr<const SessionData> CSessionRecorder::GetCurrentSession() const
{
    std::lock_guard<std::mutex> lock(m_mutex);
    if (!m_session) return nullptr;
    // C7 fix: Return a deep copy so HTTP threads can iterate commands
    // without holding the mutex. The original code returned a shared_ptr
    // to the LIVE session — the main thread could push_back() to commands
    // (triggering vector reallocation) while an HTTP thread iterated,
    // causing a data race and potential crash.
    return std::make_shared<const SessionData>(*m_session);
}

std::vector<CommandRecord> CSessionRecorder::GetHistory(
    int limit, int offset, const std::string& sourceFilter) const
{
    std::lock_guard<std::mutex> lock(m_mutex);
    std::vector<CommandRecord> result;
    if (!m_session) return result;

    const auto& cmds = m_session->commands;
    int count = 0;
    int skipped = 0;

    for (auto it = cmds.rbegin(); it != cmds.rend() && count < limit; ++it)
    {
        // Apply source filter
        if (!sourceFilter.empty() && sourceFilter != "all")
        {
            if (sourceFilter == "mcp" && it->source != CommandSource::Mcp) continue;
            if (sourceFilter == "user" && it->source != CommandSource::User) continue;
            if (sourceFilter == "script" && it->source != CommandSource::Script) continue;
        }

        if (skipped < offset) { skipped++; continue; }

        result.push_back(*it);
        count++;
    }

    return result;
}

std::vector<SessionSummary> CSessionRecorder::ListSessions(int limit) const
{
    std::vector<SessionSummary> result;
    std::string basePath = GetSessionsBasePath();

    try
    {
        if (!fs::exists(basePath)) return result;

        // Collect session files sorted by modification time (newest first)
        std::vector<fs::directory_entry> entries;
        for (const auto& entry : fs::directory_iterator(basePath))
        {
            if (entry.path().extension() == ".json")
                entries.push_back(entry);
        }

        std::sort(entries.begin(), entries.end(),
            [](const fs::directory_entry& a, const fs::directory_entry& b) {
                return a.last_write_time() > b.last_write_time();
            });

        for (const auto& entry : entries)
        {
            if (static_cast<int>(result.size()) >= limit) break;

            try
            {
                std::ifstream in(entry.path());
                if (!in.is_open()) continue;

                auto j = nlohmann::json::parse(in, nullptr, false);
                if (j.is_discarded()) continue;

                SessionSummary s;
                s.id = j.value("id", "");
                s.startedAt = j.value("startedAt", "");
                s.endedAt = j.value("endedAt", "");
                if (j.contains("document") && j["document"].contains("name"))
                    s.documentName = j["document"]["name"].get<std::string>();
                if (j.contains("commands"))
                    s.commandCount = static_cast<int>(j["commands"].size());
                result.push_back(std::move(s));
            }
            catch (...) { continue; }
        }
    }
    catch (...) {}

    return result;
}

// ════════════════════════════════════════════════════════════════════
// CSessionWatcher — CRhinoEventWatcher subclass
// ════════════════════════════════════════════════════════════════════

CSessionRecorder::CSessionWatcher::CSessionWatcher(CSessionRecorder& owner)
    : m_owner(owner)
{
}

// Save commands that must suppress HTTP dispatch during execution.
// Rhino serializes to a temp file then renames — any doc.Objects access
// from a dispatched HTTP handler during that window can prevent the rename.
static bool IsSaveCommand(const wchar_t* name)
{
    return (_wcsicmp(name, L"Save") == 0
         || _wcsicmp(name, L"SaveSmall") == 0
         || _wcsicmp(name, L"SaveAs") == 0
         || _wcsicmp(name, L"IncrementalSave") == 0);
}

void CSessionRecorder::CSessionWatcher::OnBeginCommand(
    const CRhinoCommand& command, const CRhinoCommandContext& /*context*/)
{
    // Save-guard: suppress HTTP dispatch during save commands.
    if (IsSaveCommand(command.EnglishCommandName()))
        CMainThreadDispatcher::Instance().BeginSaveGuard();

    if (!m_owner.m_running.load()) return;

    // Skip if this is triggered by an MCP request (recorded separately via RecordMcpCommand)
    if (m_owner.m_mcpRequestDepth.load(std::memory_order_acquire) > 0) return;

    // C11 fix: Push onto command stack instead of overwriting single slot.
    // Nested commands (e.g., _Delete triggering _SelAll) push additional
    // entries; only when the stack goes 1→0 in OnEndCommand do we record.
    CSessionRecorder::PendingCommand pending;
    pending.name = WideToUtf8(command.EnglishCommandName());
    pending.startTime = std::chrono::steady_clock::now();
    m_owner.m_commandStack.push_back(std::move(pending));
}

void CSessionRecorder::CSessionWatcher::OnEndCommand(
    const CRhinoCommand& command,
    const CRhinoCommandContext& /*context*/,
    CRhinoCommand::result rc)
{
    // Save-guard: release the dispatch suppression.
    if (IsSaveCommand(command.EnglishCommandName()))
        CMainThreadDispatcher::Instance().EndSaveGuard();

    if (!m_owner.m_running.load()) return;
    if (m_owner.m_mcpRequestDepth.load(std::memory_order_acquire) > 0) return;

    // C11 fix: Pop from command stack. Only record when the outermost
    // command completes (stack goes from 1 → 0).
    if (m_owner.m_commandStack.empty()) return;

    auto top = std::move(m_owner.m_commandStack.back());
    m_owner.m_commandStack.pop_back();

    // Only record the outermost command — nested commands are internal
    if (!m_owner.m_commandStack.empty()) return;

    auto elapsed = std::chrono::steady_clock::now() - top.startTime;
    double durationMs = std::chrono::duration<double, std::milli>(elapsed).count();

    std::string json, path;
    {
        std::lock_guard<std::mutex> lock(m_owner.m_mutex);
        if (!m_owner.m_session) return;

        m_owner.m_sequenceNumber++;
        CommandRecord rec;
        rec.id = "cmd_" + std::to_string(m_owner.m_sequenceNumber);
        rec.sequenceNumber = m_owner.m_sequenceNumber;
        rec.timestamp = NowIso8601();
        rec.source = CommandSource::User;
        rec.commandName = top.name;
        rec.success = (rc == CRhinoCommand::success);
        rec.durationMs = durationMs;

        m_owner.m_session->commands.push_back(std::move(rec));

        // Auto-save every 10 commands
        if (m_owner.m_session->commands.size() % 10 == 0)
        {
            json = m_owner.SerializeSessionLocked();
            path = m_owner.m_sessionFilePath;
        }
    }

    // Disk I/O outside the lock
    CSessionRecorder::WriteSessionFile(path, json);
}

void CSessionRecorder::CSessionWatcher::OnCloseDocument(CRhinoDoc& /*doc*/)
{
    if (!m_owner.m_running.load()) return;
    m_owner.EndSession("document_closed");
}

void CSessionRecorder::CSessionWatcher::OnEndOpenDocument(
    CRhinoDoc& doc, const wchar_t* /*filename*/, BOOL bMerge, BOOL bReference)
{
    if (bMerge || bReference) return;
    if (!m_owner.m_running.load()) return;
    m_owner.StartSession(doc);
}

// ════════════════════════════════════════════════════════════════════
// CLineageObserver — Lightweight Object Lineage Ring Buffer
// ════════════════════════════════════════════════════════════════════

namespace {

bool IsUndoOrRedoCmdName(const wchar_t* name)
{
    if (!name || !*name) return false;
    return (_wcsicmp(name, L"Undo") == 0
         || _wcsicmp(name, L"Redo") == 0
         || _wcsicmp(name, L"UndoMultiple") == 0);
}

std::string ToLowerAscii(std::string s)
{
    for (char& ch : s)
    {
        if (ch >= 'A' && ch <= 'Z')
            ch = static_cast<char>(ch - 'A' + 'a');
    }
    return s;
}

bool IsAllowlistedLineageKey(const std::string& key)
{
    static const char* const kAllowlist[] = {
        "rook:canonical_id",
        "rook:derived_from",
        "rook:identity_source",
        "rook:identity_epoch",
        "field_note",
        "subsystem",
        "role",
        "category",
        "material_intent",
        "clearance_rule",
        "design_option"
    };
    for (const char* k : kAllowlist)
    {
        if (key == k)
            return true;
    }
    return false;
}

std::string CurrentUtcIso8601()
{
    auto now = std::chrono::system_clock::now();
    auto tt = std::chrono::system_clock::to_time_t(now);
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(
        now.time_since_epoch()) % 1000;
    struct tm utc{};
    gmtime_s(&utc, &tt);

    std::ostringstream oss;
    oss << std::put_time(&utc, "%Y-%m-%dT%H:%M:%S")
        << '.' << std::setfill('0') << std::setw(3) << ms.count() << 'Z';
    return oss.str();
}

size_t FrameEntryCount(const LineageFrame& f)
{
    return f.deleted.size() + f.added.size() + f.undeleted.size() + f.replaced.size();
}

bool FrameHasAnyMutation(const LineageFrame& f)
{
    return f.totalDeletedCount > 0
        || f.totalAddedCount > 0
        || f.totalUndeletedCount > 0
        || f.totalReplacedCount > 0;
}

} // anonymous namespace

CLineageObserver::~CLineageObserver()
{
    Stop();
}

CLineageObserver& CLineageObserver::Instance()
{
    static CLineageObserver instance;
    return instance;
}

void CLineageObserver::Start(ON_UUID /*pluginId*/)
{
    if (m_running.load(std::memory_order_acquire))
        return;

    m_watcher = std::make_unique<CLineageWatcher>(*this);
    m_watcher->Register();
    m_watcher->Enable(TRUE);
    m_running.store(true, std::memory_order_release);

    if (CRhinoDoc* pDoc = GetDocument())
        m_lastActiveDocSn = pDoc->RuntimeSerialNumber();
}

void CLineageObserver::Stop()
{
    if (!m_running.load(std::memory_order_acquire))
        return;

    m_running.store(false, std::memory_order_release);

    if (m_watcher)
    {
        m_watcher->Enable(FALSE);
        m_watcher->UnRegister();
        m_watcher.reset();
    }

    m_pendingByDoc.clear();
    m_replaceToken = TransientReplaceToken{};
    m_lastActiveDocSn = 0;

    std::lock_guard<std::mutex> lock(m_mutex);
    m_docBuffers.clear();
    m_undoSnToDocSn.clear();
}

LineageQueryResult CLineageObserver::QueryLineage(
    unsigned int docSn, uint64_t sinceSeq, bool includeReverted) const
{
    LineageQueryResult res;
    res.documentSerialNumber = docSn;

    std::lock_guard<std::mutex> lock(m_mutex);
    auto it = m_docBuffers.find(docSn);
    if (it == m_docBuffers.end())
        return res;

    const DocLineageBuffer& buf = it->second;
    res.latestSeq = buf.latestSeq;
    res.oldestSeq = buf.oldestSeq;
    res.evictedFrameCount = buf.evictedFrameCount;
    res.truncatedCursor = (sinceSeq > 0 && buf.oldestSeq > 0 && (sinceSeq + 1) < buf.oldestSeq);

    for (const auto& frame : buf.frames)
    {
        if (frame.seq <= sinceSeq)
            continue;
        if (!includeReverted && frame.revertedByUndo)
            continue;
        res.frames.push_back(frame);
    }
    return res;
}

CLineageObserver::PendingLineageState& CLineageObserver::EnsurePendingFrameForObjectEvent(
    unsigned int docSn)
{
    auto& pending = m_pendingByDoc[docSn];
    if (!pending.active)
    {
        pending = PendingLineageState{};
        pending.active = true;
        pending.openedByUndoOnly = false;
        pending.commandDepth = 0;
        pending.docSn = docSn;
        pending.frame.docSn = docSn;
        pending.frame.timestamp = CurrentUtcIso8601();
        pending.frame.source = CSessionRecorder::Instance().IsMcpRequest()
            ? CommandSource::Mcp
            : CommandSource::User;
        pending.frame.commandName = pending.frame.source == CommandSource::Mcp
            ? "mcp_implicit"
            : "implicit";
    }
    return pending;
}

void CLineageObserver::CommitPendingFrameLocked(PendingLineageState& pending)
{
    if (!pending.active)
        return;

    if (FrameHasAnyMutation(pending.frame))
        AppendFrameToDocBuffer(std::move(pending.frame));

    pending = PendingLineageState{};
}

void CLineageObserver::AppendFrameToDocBuffer(LineageFrame&& frame)
{
    std::lock_guard<std::mutex> lock(m_mutex);
    DocLineageBuffer& buf = m_docBuffers[frame.docSn];
    const uint64_t seq = buf.nextSeq++;
    frame.seq = seq;

    for (unsigned int undoSn : frame.undoRecordSerials)
    {
        if (undoSn == 0)
            continue;
        buf.undoSnToSeqs[undoSn].push_back(seq);
        m_undoSnToDocSn[undoSn] = frame.docSn;
    }

    buf.frames.push_back(std::move(frame));
    buf.latestSeq = seq;
    if (buf.oldestSeq == 0)
        buf.oldestSeq = seq;

    while (buf.frames.size() > kMaxFramesPerDoc)
    {
        LineageFrame evicted = std::move(buf.frames.front());
        buf.frames.erase(buf.frames.begin());
        buf.evictedFrameCount++;

        for (unsigned int undoSn : evicted.undoRecordSerials)
        {
            auto mapIt = buf.undoSnToSeqs.find(undoSn);
            if (mapIt == buf.undoSnToSeqs.end())
                continue;
            auto& seqs = mapIt->second;
            seqs.erase(std::remove(seqs.begin(), seqs.end(), evicted.seq), seqs.end());
            if (seqs.empty())
            {
                buf.undoSnToSeqs.erase(mapIt);
                auto docIt = m_undoSnToDocSn.find(undoSn);
                if (docIt != m_undoSnToDocSn.end() && docIt->second == evicted.docSn)
                    m_undoSnToDocSn.erase(docIt);
            }
        }
    }

    buf.oldestSeq = buf.frames.empty() ? 0 : buf.frames.front().seq;
}

LineageObjectSummary CLineageObserver::CaptureSummary(CRhinoDoc& doc, const CRhinoObject& obj)
{
    LineageObjectSummary s;
    s.uuid = ToLowerAscii(UuidToString(obj.Attributes().m_uuid));
    s.geometryType = ObjectTypeToString(obj.ObjectType());

    const int layerIdx = obj.Attributes().m_layer_index;
    if (layerIdx >= 0 && layerIdx < doc.m_layer_table.LayerCount())
    {
        ON_wString wPath;
        doc.m_layer_table.GetLayerPathName(layerIdx, wPath);
        if (!wPath.IsEmpty())
            s.layerPath = WideToUtf8(wPath);
    }

    // Runs for every object a command adds, deletes or replaces, so it takes the
    // object's own box and says that it may be too large.
    const ON_BoundingBox bb = obj.BoundingBox();
    if (bb.IsValid())
    {
        s.bboxMethod = CRhinoInstanceObject::Cast(&obj) ? "loose_block" : "loose_fallback";
        s.bbox = {
            bb.m_min.x, bb.m_min.y, bb.m_min.z,
            bb.m_max.x, bb.m_max.y, bb.m_max.z
        };
        s.bboxValid = true;
    }

    ON_ClassArray<ON_wString> keys;
    obj.Attributes().GetUserStringKeys(keys);
    for (int i = 0; i < keys.Count() && s.userStrings.size() < kMaxAllowlistedUserStrings; ++i)
    {
        const std::string keyUtf8 = WideToUtf8(keys[i]);
        if (!IsAllowlistedLineageKey(keyUtf8))
            continue;
        ON_wString val;
        if (obj.Attributes().GetUserString(keys[i], val))
        {
            std::string valUtf8 = WideToUtf8(val);
            if (valUtf8.size() <= kMaxUserStringValueBytes)
                s.userStrings.emplace(keyUtf8, std::move(valUtf8));
        }
    }

    return s;
}

void CLineageObserver::HandleBeginCommand(
    const CRhinoCommand& command, const CRhinoCommandContext& context)
{
    if (!m_running.load(std::memory_order_acquire))
        return;

    const wchar_t* wName = command.EnglishCommandName();
    if (IsUndoOrRedoCmdName(wName))
        return;

    CRhinoDoc* pDoc = context.Document();
    const unsigned int docSn = pDoc ? pDoc->RuntimeSerialNumber() : 0;
    if (docSn == 0)
        return;

    m_lastActiveDocSn = docSn;
    auto& pending = m_pendingByDoc[docSn];
    if (pending.commandDepth == 0)
    {
        if (pending.active && pending.openedByUndoOnly)
            CommitPendingFrameLocked(pending);

        pending = PendingLineageState{};
        pending.active = true;
        pending.openedByUndoOnly = false;
        pending.commandDepth = 1;
        pending.docSn = docSn;
        pending.frame.docSn = docSn;
        pending.frame.timestamp = CurrentUtcIso8601();
        pending.frame.source = CSessionRecorder::Instance().IsMcpRequest()
            ? CommandSource::Mcp
            : CommandSource::User;
        pending.frame.commandName = WideToUtf8(wName);
    }
    else
    {
        pending.commandDepth++;
    }
}

void CLineageObserver::HandleEndCommand(
    const CRhinoCommand& command, const CRhinoCommandContext& context, CRhinoCommand::result rc)
{
    if (!m_running.load(std::memory_order_acquire))
        return;

    const wchar_t* wName = command.EnglishCommandName();
    if (IsUndoOrRedoCmdName(wName))
        return;

    CRhinoDoc* pDoc = context.Document();
    const unsigned int docSn = pDoc ? pDoc->RuntimeSerialNumber() : m_lastActiveDocSn;
    if (docSn == 0)
        return;

    auto it = m_pendingByDoc.find(docSn);
    if (it == m_pendingByDoc.end())
        return;

    PendingLineageState& pending = it->second;
    if (!pending.active || pending.openedByUndoOnly || pending.commandDepth <= 0)
        return;

    pending.commandDepth--;
    if (pending.commandDepth == 0)
    {
        if (m_replaceToken.active && m_replaceToken.docSn == docSn)
            m_replaceToken = TransientReplaceToken{};
        if (rc == CRhinoCommand::cancel)
            pending.frame.revertedByUndo = true;
        CommitPendingFrameLocked(pending);
    }
}

void CLineageObserver::HandleUndoEvent(
    CRhinoEventWatcher::undo_event event, unsigned int undoSn, const CRhinoCommand* cmd)
{
    if (!m_running.load(std::memory_order_acquire))
        return;

    auto resolveRecordingDocSn = [&]() -> unsigned int {
        for (const auto& kv : m_pendingByDoc)
        {
            if (kv.second.active && kv.second.commandDepth > 0)
                return kv.first;
        }
        if (CRhinoDoc* pReqDoc = GetDocument())
            return pReqDoc->RuntimeSerialNumber();
        if (CRhinoDoc* pActive = RhinoApp().ActiveDoc())
            return pActive->RuntimeSerialNumber();
        return m_lastActiveDocSn;
    };

    switch (event)
    {
    case CRhinoEventWatcher::begin_recording:
    {
        const unsigned int docSn = resolveRecordingDocSn();
        if (docSn == 0)
            return;

        m_lastActiveDocSn = docSn;
        auto& pending = m_pendingByDoc[docSn];
        if (!pending.active)
        {
            pending = PendingLineageState{};
            pending.active = true;
            pending.openedByUndoOnly = true;
            pending.undoNestDepth = 1;
            pending.docSn = docSn;
            pending.frame.docSn = docSn;
            pending.frame.timestamp = CurrentUtcIso8601();
            pending.frame.source = CSessionRecorder::Instance().IsMcpRequest()
                ? CommandSource::Mcp
                : CommandSource::User;
            if (cmd && cmd->EnglishCommandName() && *cmd->EnglishCommandName())
                pending.frame.commandName = WideToUtf8(cmd->EnglishCommandName());
            else
                pending.frame.commandName = (pending.frame.source == CommandSource::Mcp)
                    ? "mcp_undo_record"
                    : "undo_record";
        }
        else if (pending.openedByUndoOnly)
        {
            pending.undoNestDepth++;
        }

        if (undoSn != 0 &&
            std::find(pending.frame.undoRecordSerials.begin(),
                      pending.frame.undoRecordSerials.end(),
                      undoSn) == pending.frame.undoRecordSerials.end())
        {
            pending.frame.undoRecordSerials.push_back(undoSn);
        }
        break;
    }

    case CRhinoEventWatcher::end_recording:
    {
        unsigned int targetDocSn = 0;
        for (const auto& kv : m_pendingByDoc)
        {
            if (kv.second.active && kv.second.openedByUndoOnly)
            {
                const auto& sns = kv.second.frame.undoRecordSerials;
                if (undoSn != 0 && std::find(sns.begin(), sns.end(), undoSn) != sns.end())
                {
                    targetDocSn = kv.first;
                    break;
                }
                if (targetDocSn == 0)
                    targetDocSn = kv.first;
            }
        }
        if (targetDocSn == 0)
            targetDocSn = resolveRecordingDocSn();
        if (targetDocSn == 0)
            return;

        auto it = m_pendingByDoc.find(targetDocSn);
        if (it == m_pendingByDoc.end())
            return;

        PendingLineageState& pending = it->second;
        if (!pending.active || !pending.openedByUndoOnly)
            return;

        if (pending.undoNestDepth > 0)
            pending.undoNestDepth--;

        if (pending.undoNestDepth == 0)
        {
            if (m_replaceToken.active && m_replaceToken.docSn == targetDocSn)
                m_replaceToken = TransientReplaceToken{};
            CommitPendingFrameLocked(pending);
        }
        break;
    }

    case CRhinoEventWatcher::begin_undo:
    case CRhinoEventWatcher::end_undo:
    case CRhinoEventWatcher::begin_redo:
    case CRhinoEventWatcher::end_redo:
    {
        if (undoSn == 0)
            return;
        const bool reverted = (event == CRhinoEventWatcher::begin_undo ||
                               event == CRhinoEventWatcher::end_undo);
        for (auto& kv : m_pendingByDoc)
        {
            if (!kv.second.active)
                continue;
            const auto& sns = kv.second.frame.undoRecordSerials;
            if (std::find(sns.begin(), sns.end(), undoSn) != sns.end())
                kv.second.frame.revertedByUndo = reverted;
        }
        std::lock_guard<std::mutex> lock(m_mutex);
        auto docIt = m_undoSnToDocSn.find(undoSn);
        if (docIt == m_undoSnToDocSn.end())
            return;
        auto bufIt = m_docBuffers.find(docIt->second);
        if (bufIt == m_docBuffers.end())
            return;
        auto seqIt = bufIt->second.undoSnToSeqs.find(undoSn);
        if (seqIt == bufIt->second.undoSnToSeqs.end())
            return;
        for (uint64_t seq : seqIt->second)
        {
            for (auto& frame : bufIt->second.frames)
            {
                if (frame.seq == seq)
                    frame.revertedByUndo = reverted;
            }
        }
        break;
    }

    case CRhinoEventWatcher::purge_record:
    {
        if (undoSn == 0)
            return;
        std::lock_guard<std::mutex> lock(m_mutex);
        auto docIt = m_undoSnToDocSn.find(undoSn);
        if (docIt != m_undoSnToDocSn.end())
        {
            auto bufIt = m_docBuffers.find(docIt->second);
            if (bufIt != m_docBuffers.end())
                bufIt->second.undoSnToSeqs.erase(undoSn);
            m_undoSnToDocSn.erase(docIt);
        }
        break;
    }

    default:
        break;
    }
}

void CLineageObserver::HandleAddObject(
    CRhinoDoc& doc, CRhinoObject& object, bool isUndelete)
{
    if (!m_running.load(std::memory_order_acquire))
        return;
    if (doc.UndoActive() || doc.RedoActive())
        return;

    const unsigned int docSn = doc.RuntimeSerialNumber();
    m_lastActiveDocSn = docSn;

    const bool hadActiveFrame = (m_pendingByDoc.count(docSn) && m_pendingByDoc[docSn].active);
    PendingLineageState& pending = EnsurePendingFrameForObjectEvent(docSn);

    if (m_replaceToken.active &&
        m_replaceToken.expectAddOrUndelete &&
        m_replaceToken.docSn == docSn &&
        ON_UuidCompare(object.Attributes().m_uuid, m_replaceToken.newUuid) == 0)
    {
        if (m_replaceToken.replaceRecordIndex < pending.frame.replaced.size())
            pending.frame.replaced[m_replaceToken.replaceRecordIndex].newObject = CaptureSummary(doc, object);
        m_replaceToken.expectAddOrUndelete = false;
        if (!m_replaceToken.expectDelete)
            m_replaceToken.active = false;
        if (!hadActiveFrame && !pending.openedByUndoOnly && pending.commandDepth == 0 && !m_replaceToken.active)
            CommitPendingFrameLocked(pending);
        return;
    }

    if (isUndelete)
        pending.frame.totalUndeletedCount++;
    else
        pending.frame.totalAddedCount++;

    if (FrameEntryCount(pending.frame) < kMaxEntriesPerFrame)
    {
        auto summary = CaptureSummary(doc, object);
        if (isUndelete)
            pending.frame.undeleted.push_back(std::move(summary));
        else
            pending.frame.added.push_back(std::move(summary));
    }
    else
    {
        pending.frame.truncated = true;
    }

    if (!hadActiveFrame && !pending.openedByUndoOnly && pending.commandDepth == 0)
        CommitPendingFrameLocked(pending);
}

void CLineageObserver::HandleDeleteObject(CRhinoDoc& doc, CRhinoObject& object)
{
    if (!m_running.load(std::memory_order_acquire))
        return;
    if (doc.UndoActive() || doc.RedoActive())
        return;

    const unsigned int docSn = doc.RuntimeSerialNumber();
    m_lastActiveDocSn = docSn;

    const bool hadActiveFrame = (m_pendingByDoc.count(docSn) && m_pendingByDoc[docSn].active);
    PendingLineageState& pending = EnsurePendingFrameForObjectEvent(docSn);

    if (m_replaceToken.active &&
        m_replaceToken.expectDelete &&
        m_replaceToken.docSn == docSn &&
        ON_UuidCompare(object.Attributes().m_uuid, m_replaceToken.oldUuid) == 0)
    {
        m_replaceToken.expectDelete = false;
        if (!m_replaceToken.expectAddOrUndelete)
            m_replaceToken.active = false;
        return;
    }

    pending.frame.totalDeletedCount++;
    if (FrameEntryCount(pending.frame) < kMaxEntriesPerFrame)
        pending.frame.deleted.push_back(CaptureSummary(doc, object));
    else
        pending.frame.truncated = true;

    if (!hadActiveFrame && !pending.openedByUndoOnly && pending.commandDepth == 0)
        CommitPendingFrameLocked(pending);
}

void CLineageObserver::HandleReplaceObject(
    CRhinoDoc& doc, CRhinoObject& oldObject, CRhinoObject& newObject)
{
    if (!m_running.load(std::memory_order_acquire))
        return;
    if (doc.UndoActive() || doc.RedoActive())
        return;

    const unsigned int docSn = doc.RuntimeSerialNumber();
    m_lastActiveDocSn = docSn;

    PendingLineageState& pending = EnsurePendingFrameForObjectEvent(docSn);
    pending.frame.totalReplacedCount++;

    size_t recordIndex = pending.frame.replaced.size();
    if (FrameEntryCount(pending.frame) < kMaxEntriesPerFrame)
    {
        LineageReplaceSummary rec;
        rec.oldObject = CaptureSummary(doc, oldObject);
        rec.newObject = CaptureSummary(doc, newObject);
        pending.frame.replaced.push_back(std::move(rec));
    }
    else
    {
        pending.frame.truncated = true;
    }

    m_replaceToken = TransientReplaceToken{};
    m_replaceToken.active = true;
    m_replaceToken.docSn = docSn;
    m_replaceToken.oldUuid = oldObject.Attributes().m_uuid;
    m_replaceToken.newUuid = newObject.Attributes().m_uuid;
    m_replaceToken.expectDelete = true;
    m_replaceToken.expectAddOrUndelete = true;
    m_replaceToken.replaceRecordIndex = recordIndex;
}

void CLineageObserver::HandleObjectReplaced(
    unsigned int docSn, unsigned int /*deletedSn*/, unsigned int /*addedSn*/)
{
    if (!m_running.load(std::memory_order_acquire))
        return;

    if (m_replaceToken.active && m_replaceToken.docSn == docSn)
        m_replaceToken = TransientReplaceToken{};

    auto it = m_pendingByDoc.find(docSn);
    if (it != m_pendingByDoc.end() &&
        it->second.active &&
        !it->second.openedByUndoOnly &&
        it->second.commandDepth == 0 &&
        (it->second.frame.commandName == "implicit" || it->second.frame.commandName == "mcp_implicit"))
    {
        CommitPendingFrameLocked(it->second);
    }
}

void CLineageObserver::HandleCloseDocument(unsigned int docSn)
{
    m_pendingByDoc.erase(docSn);
    if (m_replaceToken.active && m_replaceToken.docSn == docSn)
        m_replaceToken = TransientReplaceToken{};
    if (m_lastActiveDocSn == docSn)
        m_lastActiveDocSn = 0;

    std::lock_guard<std::mutex> lock(m_mutex);
    m_docBuffers.erase(docSn);
    for (auto it = m_undoSnToDocSn.begin(); it != m_undoSnToDocSn.end(); )
    {
        if (it->second == docSn)
            it = m_undoSnToDocSn.erase(it);
        else
            ++it;
    }
}

// ─── CLineageWatcher overrides ──────────────────────────────────────

CLineageObserver::CLineageWatcher::CLineageWatcher(CLineageObserver& owner)
    : m_owner(owner)
{
}

void CLineageObserver::CLineageWatcher::OnBeginCommand(
    const CRhinoCommand& command, const CRhinoCommandContext& context)
{
    m_owner.HandleBeginCommand(command, context);
}

void CLineageObserver::CLineageWatcher::OnEndCommand(
    const CRhinoCommand& command, const CRhinoCommandContext& context, CRhinoCommand::result rc)
{
    m_owner.HandleEndCommand(command, context, rc);
}

void CLineageObserver::CLineageWatcher::UndoEvent(
#ifdef ON_RUNTIME_APPLE
    const CRhinoDoc& /*doc*/,
#endif
    CRhinoEventWatcher::undo_event event,
    unsigned int undo_record_serialnumber,
    const CRhinoCommand* cmd)
{
    m_owner.HandleUndoEvent(event, undo_record_serialnumber, cmd);
}

void CLineageObserver::CLineageWatcher::OnAddObject(CRhinoDoc& doc, CRhinoObject& object)
{
    m_owner.HandleAddObject(doc, object, false);
}

void CLineageObserver::CLineageWatcher::OnDeleteObject(CRhinoDoc& doc, CRhinoObject& object)
{
    m_owner.HandleDeleteObject(doc, object);
}

void CLineageObserver::CLineageWatcher::OnUnDeleteObject(CRhinoDoc& doc, CRhinoObject& object)
{
    m_owner.HandleAddObject(doc, object, true);
}

void CLineageObserver::CLineageWatcher::OnReplaceObject(
    CRhinoDoc& doc, CRhinoObject& old_object, CRhinoObject& new_object)
{
    m_owner.HandleReplaceObject(doc, old_object, new_object);
}

void CLineageObserver::CLineageWatcher::OnObjectReplaced(
    unsigned int rhino_doc_serial_number,
    unsigned int deleted_object_sn,
    unsigned int added_object_sn)
{
    m_owner.HandleObjectReplaced(rhino_doc_serial_number, deleted_object_sn, added_object_sn);
}

void CLineageObserver::CLineageWatcher::OnEndOpenDocument(
    CRhinoDoc& doc, const wchar_t* /*filename*/, BOOL bMerge, BOOL bReference)
{
    if (bMerge || bReference)
        return;
    m_owner.m_lastActiveDocSn = doc.RuntimeSerialNumber();
}

void CLineageObserver::CLineageWatcher::OnCloseDocument(CRhinoDoc& doc)
{
    m_owner.HandleCloseDocument(doc.RuntimeSerialNumber());
}

} // namespace Rook
