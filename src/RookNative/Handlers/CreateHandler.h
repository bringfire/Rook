// CreateHandler.h

#pragma once

#include <string>

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleCreate(const httplib::Request& req, httplib::Response& res);
void HandleCreateWithBody(const httplib::Request& req, const std::string& rawBody, httplib::Response& res);
ON::LengthUnitSystem ParseLengthUnitSystemName(const std::string& raw, bool& isCustomOut);
bool IsConcreteLengthUnitSystem(ON::LengthUnitSystem unit);

} // namespace Handlers
} // namespace Rook
