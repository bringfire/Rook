// CommandCancelPolicy.h
//
// The rules for cancelling a Rhino command with Escape: when to press it, when
// to stop, and what to tell the caller. No Rhino types, so that
// mcp_server/tests/test_command_cancel_native_source.py can compile and run them.

#pragma once

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <string>

namespace Rook {
namespace Handlers {

using CancelTime = std::chrono::steady_clock::time_point;

constexpr auto kCancelReadTimeout = std::chrono::milliseconds(250);

enum class CancelStep
{
    Ended,           // Rhino is idle.
    AnotherStarted,  // The command ended and a new one is active: leave it alone.
    PressEscape,
    OnlyLook         // Still active, but too late to press Escape again.
};

// Decide on Rhino's UI thread, right before pressing: a read can wait in the
// queue until after the last moment to press.
inline CancelStep NextCancelStep(
    bool commandActive,
    uint64_t commandRunId,
    uint64_t runIdToCancel,
    CancelTime now,
    CancelTime lastPress)
{
    if (!commandActive)
        return CancelStep::Ended;
    if (commandRunId != runIdToCancel)
        return CancelStep::AnotherStarted;
    return now < lastPress ? CancelStep::PressEscape : CancelStep::OnlyLook;
}

// How long the caller waits for a read. Never before lastPress, so a read it
// gave up on cannot press Escape any more.
inline CancelTime CancelReadDeadline(CancelTime now, CancelTime lastPress)
{
    return (std::max)(now, lastPress) + kCancelReadTimeout;
}

struct PromptCancelResult
{
    bool idle = false;            // No command is active any more.
    bool stateKnown = false;      // Rhino answered the last read.
    bool anotherStarted = false;  // The command ended, but a new one is active.
    int escapesSent = 0;
    std::string prompt;           // The last prompt read.
};

// Cause and next call for a cancel that did not end with an idle Rhino.
inline std::string CancelRecovery(const PromptCancelResult& cancel)
{
    if (cancel.stateKnown && cancel.anotherStarted)
        return "The command Rook was cancelling has ended, but another one has started and was "
               "left alone. Read /command/prompt. To cancel that one too, call "
               "/command/cancel.";

    const std::string sent = cancel.escapesSent == 1
        ? "Rook sent Escape once"
        : "Rook sent Escape " + std::to_string(cancel.escapesSent) + " times";

    if (!cancel.stateKnown)
        return (cancel.escapesSent > 0
            ? sent + ", then Rhino stopped responding"
            : std::string("Rhino did not respond and Rook could not send Escape"))
            + ", so Rook does not know whether a command is active. Rhino may be busy or "
              "showing a dialog that the user has to close. Then retry /command/cancel.";

    if (cancel.escapesSent == 0)
        return "A Rhino command is still active and Rook could not send Escape: Rhino "
               "answered too late, or its main window did not take the key. Read "
               "/command/prompt, then retry /command/cancel. If it stays active, the user "
               "has to end it in Rhino.";

    return sent + " and a Rhino command is still active. It may be busy, or a script that "
                  "asks again after each Escape. Read /command/prompt, then retry "
                  "/command/cancel. If it stays active, the user has to end it in Rhino.";
}

} // namespace Handlers
} // namespace Rook
