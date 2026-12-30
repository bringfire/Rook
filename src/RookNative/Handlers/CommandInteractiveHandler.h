// CommandInteractiveHandler.h
//
// Interactive command endpoints: prompt reading, command start, input, cancel.
// Enables step-by-step command interaction for AI-driven workflows.

#pragma once

#include <string>

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleCommandPrompt(const httplib::Request& req, httplib::Response& res);
void HandleCommandStart(const httplib::Request& req, httplib::Response& res);
void HandleCommandInput(const httplib::Request& req, httplib::Response& res);
void HandleCommandCancel(const httplib::Request& req, httplib::Response& res);

struct PromptCancelResult
{
    bool idle = false;          // No command is active any more.
    bool reachedRhino = false;  // Rhino's UI thread answered at least once.
    bool anotherStarted = false;  // The command ended, but a new one is active.
    std::string prompt;         // The last prompt read.
};

// Press Escape until the active Rhino command has ended, for up to two seconds.
// Does nothing if none is. Call from an HTTP worker thread, not the UI thread.
PromptCancelResult CancelActivePrompt();

} // namespace Handlers
} // namespace Rook
