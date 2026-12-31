// CommandInteractiveHandler.h
//
// Interactive command endpoints: prompt reading, command start, input, cancel.
// Enables step-by-step command interaction for AI-driven workflows.

#pragma once

#include "Handlers/CommandCancelPolicy.h"

#include <cstdint>
#include <optional>

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleCommandPrompt(const httplib::Request& req, httplib::Response& res);
void HandleCommandStart(const httplib::Request& req, httplib::Response& res);
void HandleCommandInput(const httplib::Request& req, httplib::Response& res);
void HandleCommandCancel(const httplib::Request& req, httplib::Response& res);

// Press Escape until the active Rhino command has ended, for up to two seconds.
// Does nothing if none is. commandRunId, from CMainThreadDispatcher, names the
// command to cancel; without it that is the one active when Rhino first answers.
// Call from an HTTP worker thread, not the UI thread.
PromptCancelResult CancelActivePrompt(std::optional<uint64_t> commandRunId = std::nullopt);

} // namespace Handlers
} // namespace Rook
