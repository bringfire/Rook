// ReconcileOverlayHandler.cpp
//
// POST /reconcile/overlay/show   — Show ghost OBB/AABB boxes, shift lines, badges, optional camera framing.
// POST /reconcile/overlay/clear  — Clear and disable overlay conduit.
// GET  /reconcile/overlay/status — Read overlay active state and element counts.

#include "stdafx.h"
#include "Handlers/ReconcileOverlayHandler.h"
#include "Infrastructure/JsonHelpers.h"
#include "Models/DocumentHelpers.h"
#include "RookServer.h"
#include "SceneGraph/ReconcileOverlayConduit.h"
#include "Threading/MainThreadDispatcher.h"

#include <algorithm>
#include <cmath>
#include <string>
#include <vector>

using json = nlohmann::json;

namespace Rook {
namespace Handlers {

namespace {

constexpr size_t kMaxBoxes = 32;
constexpr size_t kMaxLines = 64;
constexpr size_t kMaxBadges = 64;
constexpr size_t kMaxBadgeUtf8Bytes = 96;
constexpr size_t kMaxItemIdUtf8Bytes = 64;
constexpr double kMinFrameSpan = 0.25;

void SendConflict409(httplib::Response& res, const std::string& errorCode, const std::string& message, unsigned int expectedDocSn, unsigned int actualDocSn)
{
    json payload = {
        {"success", false},
        {"data", {
            {"errorCode", errorCode},
            {"error", message},
            {"expectedDocumentSerialNumber", expectedDocSn},
            {"actualDocumentSerialNumber", actualDocSn},
        }},
    };
    res.status = 409;
    res.set_content(payload.dump(), "application/json");
}

bool ParseFinitePoint3d(const json& arr, ON_3dPoint& out)
{
    if (!arr.is_array() || arr.size() != 3)
        return false;
    if (!arr[0].is_number() || !arr[1].is_number() || !arr[2].is_number())
        return false;
    const double x = arr[0].get<double>();
    const double y = arr[1].get<double>();
    const double z = arr[2].get<double>();
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z))
        return false;
    out.Set(x, y, z);
    return true;
}

bool ParseColor(const json& obj, ON_Color& out, ON_Color defaultColor)
{
    if (!obj.contains("color"))
    {
        out = defaultColor;
        return true;
    }
    const auto& c = obj["color"];
    if (!c.is_array() || c.size() != 3)
        return false;
    int rgb[3] = {0, 0, 0};
    for (int i = 0; i < 3; ++i)
    {
        if (!c[i].is_number_integer())
            return false;
        const int v = c[i].get<int>();
        if (v < 0 || v > 255)
            return false;
        rgb[i] = v;
    }
    out = ON_Color(rgb[0], rgb[1], rgb[2]);
    return true;
}

bool ParseThickness(const json& obj, int& out, int defaultThickness)
{
    if (!obj.contains("thickness"))
    {
        out = defaultThickness;
        return true;
    }
    if (!obj["thickness"].is_number_integer())
        return false;
    const int t = obj["thickness"].get<int>();
    if (t < 1 || t > 8)
        return false;
    out = t;
    return true;
}

bool FrameActiveViewportToBounds(CRhinoDoc* pDoc, const ON_BoundingBox& rawBox, double paddingFactor)
{
    if (!pDoc || !rawBox.IsValid())
        return false;

    CRhinoView* view = pDoc->ActiveView();
    if (!view)
        view = RhinoApp().ActiveView();
    if (!view)
        return false;

    CRhinoViewport& vp = view->ActiveViewport();
    const ON_Viewport& curVp = vp.m_v.m_vp;

    // Respect presentation/locked views instead of silently overriding them.
    if (vp.m_v.m_bLockedProjection ||
        curVp.CameraLocationIsLocked() ||
        curVp.CameraDirectionIsLocked() ||
        curVp.CameraUpIsLocked())
    {
        return false;
    }

    ON_3dPoint bMin = rawBox.Min();
    ON_3dPoint bMax = rawBox.Max();
    for (int axis = 0; axis < 3; ++axis)
    {
        const double span = bMax[axis] - bMin[axis];
        const double pad = (std::max)(span * paddingFactor, kMinFrameSpan);
        bMin[axis] -= pad;
        bMax[axis] += pad;
    }
    const ON_BoundingBox paddedBox(bMin, bMax);
    const ON_3dPoint center = paddedBox.Center();

    ON_3dVector dir = curVp.CameraDirection();
    ON_3dVector up = curVp.CameraUp();
    if (!dir.Unitize() || !up.Unitize())
        return false;

    ON_3dVector right = ON_CrossProduct(dir, up);
    if (!right.Unitize())
    {
        // Degenerate basis fallback.
        ON_3dVector fallbackUp(0.0, 0.0, 1.0);
        if (std::fabs(ON_DotProduct(dir, fallbackUp)) > 0.99)
            fallbackUp.Set(0.0, 1.0, 0.0);
        right = ON_CrossProduct(dir, fallbackUp);
        if (!right.Unitize())
            return false;
        up = ON_CrossProduct(right, dir);
        if (!up.Unitize())
            return false;
    }
    else
    {
        up = ON_CrossProduct(right, dir);
        if (!up.Unitize())
            return false;
    }

    ON_3dPoint corners[8];
    paddedBox.GetCorners(corners);
    double halfW = 0.0;
    double halfH = 0.0;
    double halfDepth = 0.0;
    for (int i = 0; i < 8; ++i)
    {
        const ON_3dVector rel = corners[i] - center;
        halfW = (std::max)(halfW, std::fabs(ON_DotProduct(rel, right)));
        halfH = (std::max)(halfH, std::fabs(ON_DotProduct(rel, up)));
        halfDepth = (std::max)(halfDepth, std::fabs(ON_DotProduct(rel, dir)));
    }
    halfW = (std::max)(halfW, kMinFrameSpan);
    halfH = (std::max)(halfH, kMinFrameSpan);
    halfDepth = (std::max)(halfDepth, kMinFrameSpan);

    double fl = -1.0, fr = 1.0, fb = -1.0, ft = 1.0, fn = 0.1, ff = 100.0;
    if (!curVp.GetFrustum(&fl, &fr, &fb, &ft, &fn, &ff) || fn <= 0.0 || ff <= fn)
        return false;

    const double frustumW = std::fabs(fr - fl);
    const double frustumH = std::fabs(ft - fb);
    if (frustumW <= 1e-12 || frustumH <= 1e-12)
        return false;
    const double aspect = frustumW / frustumH;

    ON_Viewport onVp = curVp;
    if (curVp.IsParallelProjection())
    {
        double fitHalfH = (std::max)(halfH, halfW / aspect);
        double fitHalfW = fitHalfH * aspect;
        const double dist = (std::max)(halfDepth * 4.0, (std::max)(fitHalfW, fitHalfH) * 2.0);
        const ON_3dPoint camLoc = center - dir * dist;
        const double nearDist = (std::max)(0.01, dist - halfDepth * 2.5);
        const double farDist = dist + halfDepth * 2.5;
        if (!onVp.SetCameraLocation(camLoc) ||
            !onVp.SetCameraDirection(dir) ||
            !onVp.SetCameraUp(up) ||
            !onVp.SetFrustum(-fitHalfW, fitHalfW, -fitHalfH, fitHalfH, nearDist, farDist))
        {
            return false;
        }
    }
    else
    {
        const double tanHalfX = (0.5 * frustumW) / fn;
        const double tanHalfY = (0.5 * frustumH) / fn;
        if (tanHalfX <= 1e-9 || tanHalfY <= 1e-9)
            return false;
        const double distX = halfW / tanHalfX;
        const double distY = halfH / tanHalfY;
        const double dist = (std::max)(distX, distY) + halfDepth;
        const ON_3dPoint camLoc = center - dir * dist;
        const double nearDist = (std::max)(0.01, (std::min)(fn, dist - halfDepth * 2.0));
        const double farDist = (std::max)(ff, dist + halfDepth * 4.0);
        const double scaledHalfH = tanHalfY * nearDist;
        const double scaledHalfW = tanHalfX * nearDist;
        if (!onVp.SetCameraLocation(camLoc) ||
            !onVp.SetCameraDirection(dir) ||
            !onVp.SetCameraUp(up) ||
            !onVp.SetFrustum(-scaledHalfW, scaledHalfW, -scaledHalfH, scaledHalfH, nearDist, farDist))
        {
            return false;
        }
    }

    if (!onVp.IsValidCamera() || !onVp.IsValidFrustum())
        return false;

    if (!vp.SetVP(onVp, FALSE, FALSE))
        return false;
    vp.SetTarget(center, FALSE);
    view->Redraw();
    return true;
}

} // namespace

void HandleReconcileOverlayShow(const httplib::Request& req, httplib::Response& res)
{
    unsigned int docSn = 0;
    json body;
    std::string itemId;
    bool frameCamera = true;
    double paddingFactor = 0.25;
    try
    {
        std::tie(docSn, body) = ParseBodyAndDocSn(req);
        if (!body.is_object())
        {
            CRookServer::SendError(res, "invalid_input: JSON body must be an object");
            return;
        }
        if (body.contains("itemId"))
        {
            if (!body["itemId"].is_string())
            {
                CRookServer::SendError(res, "invalid_input: itemId must be a string");
                return;
            }
            itemId = body["itemId"].get<std::string>();
            if (itemId.size() > kMaxItemIdUtf8Bytes)
            {
                CRookServer::SendError(res, "invalid_input: itemId exceeds 64 UTF-8 bytes");
                return;
            }
        }
        if (body.contains("frameCamera"))
        {
            if (!body["frameCamera"].is_boolean())
            {
                CRookServer::SendError(res, "invalid_input: frameCamera must be a boolean");
                return;
            }
            frameCamera = body["frameCamera"].get<bool>();
        }
        if (body.contains("paddingFactor"))
        {
            if (!body["paddingFactor"].is_number())
            {
                CRookServer::SendError(res, "invalid_input: paddingFactor must be a number");
                return;
            }
            paddingFactor = body["paddingFactor"].get<double>();
        }
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("invalid_input: ") + ex.what());
        return;
    }

    if (!std::isfinite(paddingFactor) || paddingFactor < 0.0 || paddingFactor > 2.0)
    {
        CRookServer::SendError(res, "invalid_input: paddingFactor must be finite in [0.0, 2.0]");
        return;
    }

    std::vector<CReconcileOverlayConduit::OverlayBox> boxes;
    std::vector<CReconcileOverlayConduit::OverlayLine> lines;
    std::vector<CReconcileOverlayConduit::OverlayBadge> badges;
    ON_BoundingBox unionBox;

    if (body.contains("boxes"))
    {
        if (!body["boxes"].is_array() || body["boxes"].size() > kMaxBoxes)
        {
            CRookServer::SendError(res, "invalid_input: boxes must be an array of at most 32 items");
            return;
        }
        boxes.reserve(body["boxes"].size());
        for (const auto& jb : body["boxes"])
        {
            if (!jb.is_object() || !jb.contains("corners") || !jb["corners"].is_array() || jb["corners"].size() != 8)
            {
                CRookServer::SendError(res, "invalid_input: each box must have exactly 8 corners");
                return;
            }
            CReconcileOverlayConduit::OverlayBox ob;
            for (size_t i = 0; i < 8; ++i)
            {
                if (!ParseFinitePoint3d(jb["corners"][i], ob.corners[i]))
                {
                    CRookServer::SendError(res, "invalid_input: box corner must be 3 finite numbers");
                    return;
                }
                unionBox.Set(ob.corners[i], true);
            }
            if (!ParseColor(jb, ob.color, ON_Color(220, 70, 50)))
            {
                CRookServer::SendError(res, "invalid_input: box color must be [r,g,b] ints in 0..255");
                return;
            }
            if (!ParseThickness(jb, ob.thickness, 2))
            {
                CRookServer::SendError(res, "invalid_input: box thickness must be int in 1..8");
                return;
            }
            boxes.push_back(ob);
        }
    }

    if (body.contains("lines"))
    {
        if (!body["lines"].is_array() || body["lines"].size() > kMaxLines)
        {
            CRookServer::SendError(res, "invalid_input: lines must be an array of at most 64 items");
            return;
        }
        lines.reserve(body["lines"].size());
        for (const auto& jl : body["lines"])
        {
            if (!jl.is_object() || !jl.contains("from") || !jl.contains("to"))
            {
                CRookServer::SendError(res, "invalid_input: each line must have from and to points");
                return;
            }
            CReconcileOverlayConduit::OverlayLine ol;
            if (!ParseFinitePoint3d(jl["from"], ol.from) || !ParseFinitePoint3d(jl["to"], ol.to))
            {
                CRookServer::SendError(res, "invalid_input: line endpoints must be 3 finite numbers");
                return;
            }
            ol.midpoint = ON_3dPoint(
                0.5 * (ol.from.x + ol.to.x),
                0.5 * (ol.from.y + ol.to.y),
                0.5 * (ol.from.z + ol.to.z));
            unionBox.Set(ol.from, true);
            unionBox.Set(ol.to, true);
            if (!ParseColor(jl, ol.color, ON_Color(245, 158, 11)))
            {
                CRookServer::SendError(res, "invalid_input: line color must be [r,g,b] ints in 0..255");
                return;
            }
            if (!ParseThickness(jl, ol.thickness, 2))
            {
                CRookServer::SendError(res, "invalid_input: line thickness must be int in 1..8");
                return;
            }
            lines.push_back(ol);
        }
    }

    if (body.contains("badges"))
    {
        if (!body["badges"].is_array() || body["badges"].size() > kMaxBadges)
        {
            CRookServer::SendError(res, "invalid_input: badges must be an array of at most 64 items");
            return;
        }
        badges.reserve(body["badges"].size());
        for (const auto& jd : body["badges"])
        {
            if (!jd.is_object() || !jd.contains("position") || !jd.contains("text") || !jd["text"].is_string())
            {
                CRookServer::SendError(res, "invalid_input: each badge must have position and text");
                return;
            }
            const std::string textUtf8 = jd["text"].get<std::string>();
            if (textUtf8.size() > kMaxBadgeUtf8Bytes)
            {
                CRookServer::SendError(res, "invalid_input: badge text exceeds 96 UTF-8 bytes");
                return;
            }
            CReconcileOverlayConduit::OverlayBadge bd;
            if (!ParseFinitePoint3d(jd["position"], bd.position))
            {
                CRookServer::SendError(res, "invalid_input: badge position must be 3 finite numbers");
                return;
            }
            bd.text = Utf8ToWide(textUtf8);
            if (!ParseColor(jd, bd.fillColor, ON_Color(200, 50, 50)))
            {
                CRookServer::SendError(res, "invalid_input: badge color must be [r,g,b] ints in 0..255");
                return;
            }
            badges.push_back(bd);
        }
    }

    if (body.contains("targetBounds"))
    {
        if (!body["targetBounds"].is_object())
        {
            CRookServer::SendError(res, "invalid_input: targetBounds must be an object");
            return;
        }
        const auto& tb = body["targetBounds"];
        ON_3dPoint tMin, tMax;
        if (!tb.contains("min") || !tb.contains("max") ||
            !ParseFinitePoint3d(tb["min"], tMin) || !ParseFinitePoint3d(tb["max"], tMax))
        {
            CRookServer::SendError(res, "invalid_input: targetBounds must have finite min and max");
            return;
        }
        unionBox.Set(tMin, true);
        unionBox.Set(tMax, true);
    }

    struct ShowResult
    {
        bool ok = false;
        bool conflict = false;
        unsigned int expectedDocSn = 0;
        unsigned int actualDocSn = 0;
        bool cameraFramed = false;
        ON_2iSize viewportSize = ON_2iSize::Zero;
        std::string error;
    };

    const size_t boxCount = boxes.size();
    const size_t lineCount = lines.size();
    const size_t badgeCount = badges.size();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, itemId, frameCamera, paddingFactor, unionBox,
         boxes = std::move(boxes), lines = std::move(lines), badges = std::move(badges)]() mutable -> ShowResult
        {
            ShowResult r;
            r.expectedDocSn = docSn;
            CRhinoDoc* activeDoc = RhinoApp().ActiveDoc();
            const unsigned int activeSn = activeDoc ? activeDoc->RuntimeSerialNumber() : 0;
            r.actualDocSn = activeSn;

            CRhinoDoc* targetDoc = nullptr;
            if (docSn != 0)
            {
                targetDoc = CRhinoDoc::FromRuntimeSerialNumber(docSn);
                if (!targetDoc || (activeDoc && activeSn != docSn))
                {
                    r.conflict = true;
                    r.error = "Requested documentSerialNumber does not match the active Rhino document";
                    return r;
                }
            }
            else
            {
                targetDoc = activeDoc;
            }

            if (!targetDoc)
            {
                r.error = "No active Rhino document available";
                return r;
            }

            const unsigned int actualSn = targetDoc->RuntimeSerialNumber();
            r.actualDocSn = actualSn;
            CReconcileOverlayConduit::Instance().Show(
                actualSn,
                itemId,
                std::move(boxes),
                std::move(lines),
                std::move(badges));

            if (frameCamera && unionBox.IsValid())
            {
                r.cameraFramed = FrameActiveViewportToBounds(targetDoc, unionBox, paddingFactor);
            }
            // POST /viewport captures this view. Only a picture of its shape shows all of it.
            if (CRhinoView* view = targetDoc->ActiveView())
                r.viewportSize = view->MainViewport().m_v.m_vp.ScreenPortSize();
            r.ok = true;
            return r;
        });

    ShowResult r = future.get();
    if (r.conflict)
    {
        SendConflict409(res, "document_serial_mismatch", r.error, r.expectedDocSn, r.actualDocSn);
        return;
    }
    if (!r.ok)
    {
        CRookServer::SendError(res, r.error.empty() ? "Failed to show reconcile overlay" : r.error);
        return;
    }

    CRookServer::SendSuccess(res, json{
        {"active", true},
        {"documentSerialNumber", r.actualDocSn},
        {"itemId", itemId},
        {"boxCount", boxCount},
        {"lineCount", lineCount},
        {"badgeCount", badgeCount},
        {"cameraFramed", r.cameraFramed},
        {"viewportSize", {{"width", r.viewportSize.cx}, {"height", r.viewportSize.cy}}},
    });
}

void HandleReconcileOverlayClear(const httplib::Request& req, httplib::Response& res)
{
    unsigned int docSn = 0;
    try
    {
        auto parsed = ParseBodyAndDocSn(req);
        docSn = parsed.first;
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("invalid_input: ") + ex.what());
        return;
    }

    struct ClearResult
    {
        bool conflict = false;
        unsigned int expectedDocSn = 0;
        unsigned int actualDocSn = 0;
    };

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> ClearResult
        {
            ClearResult r;
            r.expectedDocSn = docSn;
            auto status = CReconcileOverlayConduit::Instance().GetStatus();
            r.actualDocSn = status.documentSerialNumber;
            if (docSn != 0 && status.active && status.documentSerialNumber != docSn)
            {
                r.conflict = true;
                return r;
            }
            CReconcileOverlayConduit::Instance().Clear(/*redrawDoc=*/true);
            return r;
        });

    ClearResult r = future.get();
    if (r.conflict)
    {
        SendConflict409(
            res,
            "document_serial_mismatch",
            "Overlay is bound to a different Rhino documentSerialNumber",
            r.expectedDocSn,
            r.actualDocSn);
        return;
    }

    CRookServer::SendSuccess(res, json{
        {"active", false},
        {"documentSerialNumber", 0},
        {"itemId", ""},
        {"boxCount", 0},
        {"lineCount", 0},
        {"badgeCount", 0},
    });
}

void HandleReconcileOverlayStatus(const httplib::Request& /*req*/, httplib::Response& res)
{
    const auto st = CReconcileOverlayConduit::Instance().GetStatus();
    CRookServer::SendSuccess(res, json{
        {"active", st.active},
        {"documentSerialNumber", st.documentSerialNumber},
        {"itemId", st.itemId},
        {"boxCount", st.boxCount},
        {"lineCount", st.lineCount},
        {"badgeCount", st.badgeCount},
    });
}

} // namespace Handlers
} // namespace Rook
