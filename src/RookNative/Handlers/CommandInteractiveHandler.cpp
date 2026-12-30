// CommandInteractiveHandler.cpp
//
// GET  /command/prompt  — Read current command prompt text + parse options
// POST /command/start   — Start a command via keystrokes
// POST /command/send    — Send input to an active command
// POST /command/cancel  — Cancel active command (Escape)
//
// Prompt reads and command-control keystrokes use CommandControl dispatch;
// command start remains normal dispatch because it mutates document command state.
// RunScript acts as if each character were typed into the command prompt;
// when called outside a command it returns immediately and the script runs
// after control returns to Rhino's message loop.
//
// C27 note: POST /command vs POST /command/start
//
// POST /command (in CommandHandler.cpp) is fire-and-forget script execution.
// It runs the command string synchronously via RunScript and returns the
// result. Use for simple, non-interactive commands (e.g., _Box 0,0,0 10,10,10).
//
// POST /command/start (this file) is for interactive command sessions.
// It atomically cancels any active command, then starts the new one. The
// client should then poll GET /command/prompt for prompts and use
// POST /command/input to provide responses. Use for multi-step commands
// (e.g., _Line, _Polyline) where the user or AI provides input iteratively.

#include "stdafx.h"
#include "Handlers/CommandHandler.h"
#include "Handlers/CommandInteractiveHandler.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdlib>
#include <future>
#include <memory>
#include <thread>

namespace Rook {
namespace Handlers {

// ─── Prompt Parsing Helpers ─────────────────────────────────────────

namespace {

constexpr auto kPromptDispatchTimeout = std::chrono::milliseconds(250);
constexpr auto kEscapeInterval = std::chrono::milliseconds(200);
constexpr auto kCancelWindow = std::chrono::seconds(2);

enum class PromptReadState
{
    Idle,
    Active,
    Unknown
};

struct PromptRead
{
    PromptReadState state = PromptReadState::Unknown;
    std::string prompt;
};

bool InteractiveCommandLearningEnabled()
{
    const char* env = std::getenv("ROOK_ENABLE_INTERACTIVE_COMMAND_LEARNING");
    return env != nullptr && std::string(env) == "1";
}

bool IsIdleCommandPrompt(const std::string& prompt)
{
    return prompt.empty() || prompt == "Command" || prompt.rfind("Command:", 0) == 0;
}

PromptRead ClassifyPrompt(const std::string& prompt)
{
    return {
        IsIdleCommandPrompt(prompt) ? PromptReadState::Idle : PromptReadState::Active,
        prompt,
    };
}

void SendInteractiveCommandDeprecated(httplib::Response& res, const char* route)
{
    nlohmann::json data;
    data["error"] = "interactive_command_deprecated";
    data["route"] = route;
    data["verified"] = false;
    data["recovery"] = "Autonomous Rhino prompt driving is disabled. Use typed Rook tools, a known-safe fully scripted command, /command/prompt to inspect state, or /command/cancel to recover.";
    CRookServer::SendErrorData(res, data);
}

// Extract options from parenthesized groups in the prompt.
// e.g. "Center of circle ( Diameter Circumference )" → ["Diameter","Circumference"]
nlohmann::json ParseOptionsFromPrompt(const std::string& prompt)
{
    auto options = nlohmann::json::array();
    auto start = prompt.find('(');
    auto end = prompt.rfind(')');
    if (start == std::string::npos || end == std::string::npos || end <= start)
        return options;

    std::string inner = prompt.substr(start + 1, end - start - 1);
    std::istringstream iss(inner);
    std::string token;
    while (iss >> token)
    {
        if (!token.empty())
            options.push_back(token);
    }
    return options;
}

// Extract default value from angle brackets.
// e.g. "Radius <5.00>" → "5.00"
nlohmann::json ParseDefaultFromPrompt(const std::string& prompt)
{
    auto start = prompt.find('<');
    auto end = prompt.rfind('>');
    if (start == std::string::npos || end == std::string::npos || end <= start)
        return nullptr;

    return prompt.substr(start + 1, end - start - 1);
}

PromptRead TryReadPromptOnMain(std::chrono::milliseconds timeout)
{
    try
    {
        auto future = CMainThreadDispatcher::Instance().Dispatch([]() -> std::string {
            ON_wString prompt;
            RhinoApp().GetCommandPrompt(prompt);
            return WideToUtf8(prompt);
        }, DispatchPolicy::CommandControl);

        if (future.wait_for(timeout) != std::future_status::ready)
            return {PromptReadState::Unknown, ""};

        return ClassifyPrompt(future.get());
    }
    catch (...)
    {
        return {PromptReadState::Unknown, ""};
    }
}

struct EscapeSession
{
    std::atomic<bool> stop{false};  // Read only, press nothing more.
    // UI thread only: the command run to end.
    bool started = false;
    uint64_t commandRunId = 0;
};

struct EscapeProbe : PromptRead
{
    bool anotherStarted = false;
};

// Read the prompt and, if a command is active, press Escape in Rhino's window.
//
// Escape, not text: a prompt that takes text reads "_Cancel" as its answer, and
// "!" does nothing at a prompt opened by a script.
//
// Never at an idle command line, where Escape clears the user's selection, and
// never at a command that started after the one to cancel had ended.
std::future<EscapeProbe> DispatchEscapeIfActive(std::shared_ptr<EscapeSession> session)
{
    return CMainThreadDispatcher::Instance().Dispatch([session]() -> EscapeProbe {
        auto& dispatcher = CMainThreadDispatcher::Instance();
        ON_wString prompt;
        RhinoApp().GetCommandPrompt(prompt);
        EscapeProbe probe{ClassifyPrompt(WideToUtf8(prompt))};
        // A command can be running without a prompt. Rook refuses other calls then too.
        if (dispatcher.IsCommandActive() || RhinoApp().InCommand(false) > 0)
            probe.state = PromptReadState::Active;

        const uint64_t runId = dispatcher.CommandRunId();
        if (!session->started)
        {
            session->started = true;
            session->commandRunId = runId;
        }
        probe.anotherStarted = probe.state == PromptReadState::Active
            && runId != session->commandRunId;

        if (probe.state == PromptReadState::Idle || probe.anotherStarted
            || session->stop.load(std::memory_order_acquire))
            return probe;

        if (HWND hWnd = RhinoApp().MainWnd())
            ::PostMessage(hWnd, WM_KEYDOWN, VK_ESCAPE, 0);
        return probe;
    }, DispatchPolicy::CommandControl);
}

nlohmann::json BuildCancelUnverifiedResult(
    const std::string& error,
    const PromptCancelResult& cancel)
{
    nlohmann::json data;
    data["cancelled"] = false;
    data["verified"] = false;
    data["state_uncertain"] = true;
    data["error"] = error;
    data["prompt"] = cancel.prompt;
    data["is_active"] = cancel.reachedRhino;
    data["recovery"] = cancel.anotherStarted
        ? "The command Rook was cancelling has ended, but another one has started and was "
          "left alone. Read /command/prompt. To cancel that one too, call "
          "/command/cancel again. /command remains blocked while state is uncertain."
        : cancel.reachedRhino
        ? "Rook pressed Escape for two seconds and a Rhino command is still active. "
          "It may be busy, or a script that asks again after each Escape. Read "
          "/command/prompt, then retry /command/cancel. If it stays active, the user "
          "has to end it in Rhino. /command remains blocked while state is uncertain."
        : "Rhino did not respond, so Rook could not cancel anything. It may be busy or "
          "showing a dialog that the user has to close. Then retry /command/cancel. "
          "/command remains blocked while state is uncertain.";
    return data;
}

} // anonymous namespace

PromptCancelResult CancelActivePrompt()
{
    const auto lastPress = std::chrono::steady_clock::now() + kCancelWindow;
    auto session = std::make_shared<EscapeSession>();
    PromptCancelResult result;

    // One Escape ends one prompt, and a script can open another one after it.
    for (;;)
    {
        // Read once more after the last Escape, without pressing again.
        const bool lastLook = std::chrono::steady_clock::now() >= lastPress;
        session->stop.store(lastLook, std::memory_order_release);

        auto future = DispatchEscapeIfActive(session);
        if (future.wait_until(lastPress + kPromptDispatchTimeout) != std::future_status::ready)
        {
            // Still queued: do not let it cancel something the user starts later.
            session->stop.store(true, std::memory_order_release);
            break;
        }

        const EscapeProbe probe = future.get();
        result.reachedRhino = true;
        result.prompt = probe.prompt;
        result.idle = probe.state == PromptReadState::Idle;
        result.anotherStarted = probe.anotherStarted;
        if (result.idle || result.anotherStarted)
            break;
        if (lastLook)
            break;
        std::this_thread::sleep_for(kEscapeInterval);
    }

    return result;
}

// ─── GET /command/prompt ────────────────────────────────────────────

void HandleCommandPrompt(const httplib::Request& /*req*/, httplib::Response& res)
{
    try
    {
        PromptRead promptState = TryReadPromptOnMain(kPromptDispatchTimeout);
        if (promptState.state == PromptReadState::Unknown)
        {
            nlohmann::json data;
            data["error"] = "Could not read Rhino command prompt";
            data["verified"] = false;
            data["state_uncertain"] = true;
            CRookServer::SendErrorData(res, data);
            return;
        }

        nlohmann::json result;
        result["prompt"]        = promptState.prompt;
        result["is_active"]     = promptState.state == PromptReadState::Active;
        result["options"]       = ParseOptionsFromPrompt(promptState.prompt);
        result["default_value"] = ParseDefaultFromPrompt(promptState.prompt);

        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("Error getting prompt: ") + ex.what());
    }
}

// ─── POST /command/start ────────────────────────────────────────────

void HandleCommandStart(const httplib::Request& req, httplib::Response& res)
{
    if (!InteractiveCommandLearningEnabled())
    {
        SendInteractiveCommandDeprecated(res, "/command/start");
        return;
    }

    // Parse body on worker thread
    nlohmann::json body;
    if (!req.body.empty())
    {
        body = nlohmann::json::parse(req.body, nullptr, false);
        if (body.is_discarded() || !body.is_object())
        {
            CRookServer::SendError(res, "Invalid JSON body");
            return;
        }
    }

    if (!body.contains("command") || !body["command"].is_string())
    {
        CRookServer::SendError(res, "Missing required field: command");
        return;
    }

    std::string command = body["command"].get<std::string>();

    try
    {
        // C15 fix: Combine _Cancel and the new command into a single RunScript
        // call. Two separate RunScript calls are non-atomic — other events
        // (mouse messages, script injections) can interleave between them.
        // A single script string ensures Rhino processes both as one unit.
        auto future = CMainThreadDispatcher::Instance().Dispatch([&]() -> int {
            CRhinoDoc* pDoc = GetDocument();
            unsigned int docSn = pDoc ? pDoc->RuntimeSerialNumber() : 0;

            // Count objects before command
            int count = 0;
            if (pDoc) {
                CRhinoObjectIterator iter(*pDoc,
                    CRhinoObjectIterator::normal_or_locked_objects,
                    CRhinoObjectIterator::active_objects);
                for (const CRhinoObject* obj = iter.First(); obj; obj = iter.Next())
                    ++count;
            }

            // Atomic cancel + start: single script with both commands
            ON_wString combined(L"_Cancel ");
            combined += Utf8ToWide(command);
            combined += L"\n";
            RhinoApp().RunScript(docSn, static_cast<const wchar_t*>(combined), 0);

            return count;
        });

        int objectsBefore = future.get();

        nlohmann::json result;
        result["command"]        = command;
        result["started"]        = true;
        result["objects_before"] = objectsBefore;
        result["note"]           = "Poll /command/prompt to get actual prompt after ~100ms";

        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("Error starting command: ") + ex.what());
    }
}

// ─── POST /command/send ─────────────────────────────────────────────

void HandleCommandInput(const httplib::Request& req, httplib::Response& res)
{
    if (!InteractiveCommandLearningEnabled())
    {
        SendInteractiveCommandDeprecated(res, "/command/send");
        return;
    }

    nlohmann::json body;
    if (!req.body.empty())
    {
        body = nlohmann::json::parse(req.body, nullptr, false);
        if (body.is_discarded() || !body.is_object())
        {
            CRookServer::SendError(res, "Invalid JSON body");
            return;
        }
    }

    if (!body.contains("input") || !body["input"].is_string())
    {
        CRookServer::SendError(res, "Missing required field: input");
        return;
    }

    std::string input = body["input"].get<std::string>();

    try
    {
        auto future = CMainThreadDispatcher::Instance().Dispatch([&]() {
            CRhinoDoc* pDoc = GetDocument();
            unsigned int docSn = pDoc ? pDoc->RuntimeSerialNumber() : 0;

            ON_wString wInput = Utf8ToWide(input);
            wInput += L"\n";
            RhinoApp().RunScript(docSn, static_cast<const wchar_t*>(wInput), 0);
        }, DispatchPolicy::CommandControl);

        future.get();

        nlohmann::json result;
        result["input_sent"] = input;
        result["sent"]       = true;
        result["note"]       = "Poll /command/prompt to get actual prompt after ~100ms";

        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("Error sending input: ") + ex.what());
    }
}

// ─── POST /command/cancel ───────────────────────────────────────────

void HandleCommandCancel(const httplib::Request& /*req*/, httplib::Response& res)
{
    try
    {
        auto commandRunLock = AcquireCommandRunLifecycleLock();

        PromptCancelResult cancel = CancelActivePrompt();
        if (ConsumeRunScriptSafetyTestHook("cancel_prompt_active"))
        {
            cancel.idle = false;
            cancel.prompt = "test_hook_cancel_prompt_active";
        }

        if (!cancel.reachedRhino)
        {
            CRookServer::SendErrorData(
                res,
                BuildCancelUnverifiedResult(
                    "Cancel dispatch did not complete before timeout.",
                    cancel));
            return;
        }
        if (!cancel.idle)
        {
            CRookServer::SendErrorData(
                res,
                BuildCancelUnverifiedResult(
                    "Cancel did not verify an idle Rhino command prompt.",
                    cancel));
            return;
        }

        nlohmann::json result;
        result["cancelled"] = true;
        result["verified"]  = true;
        result["is_active"] = false;
        result["prompt"]    = cancel.prompt;

        ClearCommandStateUncertain();

        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("Error cancelling: ") + ex.what());
    }
}

} // namespace Handlers
} // namespace Rook
