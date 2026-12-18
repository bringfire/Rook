// ReconcileOverlayHandler.h
//
// HTTP route handlers for the native 3D reconciliation ghost overlay conduit.

#pragma once

namespace httplib { struct Request; struct Response; }

namespace Rook {
namespace Handlers {

void HandleReconcileOverlayShow(const httplib::Request& req, httplib::Response& res);
void HandleReconcileOverlayClear(const httplib::Request& req, httplib::Response& res);
void HandleReconcileOverlayStatus(const httplib::Request& req, httplib::Response& res);

} // namespace Handlers
} // namespace Rook
