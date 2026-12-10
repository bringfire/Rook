// CreateHandler.h

#pragma once

#include <string>

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleCreate(const httplib::Request& req, httplib::Response& res);
void HandleCreateWithBody(const httplib::Request& req, const std::string& rawBody, httplib::Response& res);

} // namespace Handlers
} // namespace Rook
