// SessionHandler.h
//
// Session recording & lineage HTTP endpoint declarations.
// 5 endpoints, 5 route registrations.

#pragma once

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleSessionCurrent(const httplib::Request& req, httplib::Response& res);
void HandleSessionHistory(const httplib::Request& req, httplib::Response& res);
void HandleSessionList(const httplib::Request& req, httplib::Response& res);
void HandleSessionExport(const httplib::Request& req, httplib::Response& res);
void HandleSessionLineage(const httplib::Request& req, httplib::Response& res);

} // namespace Handlers
} // namespace Rook
