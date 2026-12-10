// VisionHandler.cpp
//
// Native HTTP routes for /vision/*. All handlers are thin: parse body,
// inject the op discriminator (and a path id field where applicable),
// forward to the managed vision_dispatch bridge callback (ABI v14).
// Native owns transport only; managed handlers are the validation
// boundary — image ops dispatch to VisionHandler.cs (the original
// single boundary for the image domain, PR-5a/5b), and the V2 video
// ops dispatch to VideoOpHandler.cs (validates VideoGenerationRequest
// shape, rejects kind:"path" media refs, maps VideoErrorCode → typed
// HTTP status via ApiResponse.HttpStatus).
//
// Single-callback shape rationale: keeps ABI stable as new vision
// routes land (list/get/approve/delete/consume in PR-5b; submit/
// status/cancel/result/estimate in V2) without requiring a per-route
// callback slot. The op discriminator lives in the request JSON; the
// managed trampoline (NativeGhBridgeRegistrar.HandleVisionDispatch)
// peeks the op and routes to the right managed handler.

#include "stdafx.h"
#include "Handlers/VisionHandler.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/RouteDiagnostics.h"
#include "Models/DocumentHelpers.h"
#include "RookServer.h"
#include "Threading/MainThreadDispatcher.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

namespace Rook {
namespace Handlers {

namespace {

// Parse the request body as a JSON object, or start from {}.  Returns
// true on success; on failure, writes the error response + 400 and
// returns false.
bool ParseBodyAsObject(
    const httplib::Request& req,
    httplib::Response& res,
    const char* op,
    nlohmann::json& out)
{
    if (!req.body.empty())
    {
        try
        {
            out = nlohmann::json::parse(req.body);
        }
        catch (const std::exception& ex)
        {
            CRookServer::SendError(
                res,
                std::string("Invalid JSON body for /vision/") + op + ": " + ex.what());
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", op);
            return false;
        }
        if (!out.is_object())
        {
            CRookServer::SendError(
                res,
                std::string("Vision request body must be a JSON object (got ") +
                    out.type_name() + ").");
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", op);
            return false;
        }
    }
    else
    {
        out = nlohmann::json::object();
    }
    return true;
}

// Core dispatch helper: forward a pre-built body with an injected op
// through the vision_dispatch bridge callback and forward the response
// as-is.
void ForwardVisionDispatch(
    httplib::Response& res,
    const char* op,
    nlohmann::json& body,
    const nlohmann::json* unavailableDiagnostic = nullptr)
{
    // Inject op. Native owns the op string — callers cannot override it
    // by sending their own op field, because we always overwrite.
    body["op"] = op;

    const std::string requestJson = body.dump();

    std::string responseJson;
    int statusCode = 0;
    std::string invokeError;
    const auto result = InvokeVisionDispatchWithBody(
        requestJson,
        responseJson,
        statusCode,
        invokeError);

    switch (result)
    {
    case ManagedCreateInvokeResult::Ok:
        res.status = statusCode == 0 ? 200 : statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Vision-Op", op);
        return;
    case ManagedCreateInvokeResult::Unavailable:
    {
        const std::string message =
            "Vision routes require the Rook companion plugin. "
            "Ensure Rook.rhp is loaded in Rhino, then retry.";
        if (unavailableDiagnostic != nullptr)
        {
            CRookServer::SendErrorWithDiagnostic(res, message, *unavailableDiagnostic);
        }
        else
        {
            CRookServer::SendError(res, message);
        }
        res.status = 503;
        res.set_header("X-Rook-Vision-Op", op);
        return;
    }
    case ManagedCreateInvokeResult::Failed:
    default:
        CRookServer::SendError(
            res,
            std::string("Vision dispatch failed for /vision/") + op + ": " + invokeError);
        res.status = 500;
        res.set_header("X-Rook-Vision-Op", op);
        return;
    }
}

void ForwardVisionDispatchWithUnavailableDiagnostic(
    httplib::Response& res,
    const char* route,
    const char* op,
    nlohmann::json& body)
{
    const auto unavailableDiagnostic =
        Rook::Diagnostics::BuildVisionDispatchCallbackUnavailable(route, op);
    ForwardVisionDispatch(res, op, body, &unavailableDiagnostic);
}

// Body-forwarding dispatch: parse body, inject op, forward. Used by
// routes that carry their payload in the request body (POST generate /
// enhance-prompt / capture-depth / consume-approved).
void DispatchVisionOp(
    const httplib::Request& req,
    httplib::Response& res,
    const char* route,
    const char* op)
{
    nlohmann::json body;
    if (!ParseBodyAsObject(req, res, op, body)) return;
    ForwardVisionDispatchWithUnavailableDiagnostic(res, route, op, body);
}

// Path-param dispatch: extract {id} from req.matches[1], inject into
// body under the supplied field name, then forward. Used by GET/
// DELETE/POST routes where the id is a path segment and any request
// body is also merged.
//
// V2 (Codex review of step 2 follow-ups): the field name was previously
// hardcoded to "artifact_id". Image-side artifact routes still pass
// "artifact_id"; video-side routes pass "job_id". The helper stays in
// this anonymous namespace to avoid project-file churn; source-level
// regression tests pin the route wiring and the parameterized body field.
void DispatchVisionOpWithPathId(
    const httplib::Request& req,
    httplib::Response& res,
    const char* route,
    const char* op,
    const char* path_id_field)
{
    nlohmann::json body;
    if (!ParseBodyAsObject(req, res, op, body)) return;

    if (req.matches.size() < 2)
    {
        CRookServer::SendError(
            res,
            std::string("/vision/.../") + op +
                ": path id match missing.");
        res.status = 500;
        res.set_header("X-Rook-Vision-Op", op);
        return;
    }

    // Path id takes precedence over any body-supplied id field —
    // native owns both the op discriminator and the primary identity
    // the route URL claimed. Callers cannot smuggle a different id
    // through the body.
    body[path_id_field] = req.matches[1].str();

    ForwardVisionDispatchWithUnavailableDiagnostic(res, route, op, body);
}

// V4: strict integer-string grammar /^-?[0-9]+$/. Used by the video
// jobs-list query folding to decide whether ?limit=N parses as a JSON
// Number or stays a JSON String.
//
// Stricter than std::stoi — std::stoi accepts leading whitespace, '+',
// and certain locale digit shapes. The V3 contract pins
// VideoOpHandler.TryGetOptionalPositiveInt as the SINGLE validation
// boundary for `limit`. C++ admitting " 5" or "+5" as a Number would
// produce a state managed cannot reproduce on its own, breaking the
// "same envelope whether MCP, agent, or curl" parity. So we only
// promote to Number when the input is unambiguously a canonical
// integer; everything else forwards as a String for managed to reject
// with the typed `field:"limit"` envelope.
//
// Negative values DO match this grammar and forward as Numbers —
// managed's `value < 1` arm rejects with the same `field:"limit"`
// envelope (different message text, same code).
bool IsCanonicalIntegerString(const std::string& s)
{
    if (s.empty()) return false;
    std::size_t i = 0;
    if (s[0] == '-')
    {
        if (s.size() == 1) return false;       // bare "-"
        i = 1;
    }
    for (; i < s.size(); ++i)
    {
        if (s[i] < '0' || s[i] > '9') return false;
    }
    return true;
}

// V4: GET /vision/video/jobs query folding.
//
// Unlike DispatchVisionListWithQuery (image-side artifacts list), this
// helper does NOT pre-reject malformed `limit` at C++. The V3 contract
// pins managed VideoOpHandler.TryGetOptionalPositiveInt as the single
// validation boundary; C++ pre-rejection would lose the typed
// `field:"limit"` discriminator and break agent error handling.
//
// Strategy:
//   - Canonical integer string → forward as JSON Number (managed's
//     TryGetOptionalPositiveInt then handles the value<1 case via the
//     same `field:"limit"` envelope).
//   - Anything else (whitespace, "+5", "0x10", "abc", "", overflow) →
//     forward as raw JSON String so managed's wrong-kind arm rejects
//     with the established envelope.
void DispatchVideoJobsList(
    httplib::Response& res,
    const httplib::Request& req,
    const char* route,
    const char* op)
{
    nlohmann::json body = nlohmann::json::object();

    if (req.has_param("limit"))
    {
        const auto raw = req.get_param_value("limit");
        if (IsCanonicalIntegerString(raw))
        {
            try
            {
                body["limit"] = std::stoi(raw);   // safe: grammar pre-validated
            }
            catch (const std::out_of_range&)
            {
                body["limit"] = raw;              // overflow → forward as String
            }
        }
        else
        {
            body["limit"] = raw;                  // bad shape → forward as String
        }
    }

    ForwardVisionDispatchWithUnavailableDiagnostic(res, route, op, body);
}

// Query-param dispatch: fold whitelisted query parameters into the
// body before forwarding. Used by GET /vision/artifacts (list).
// Only known filter params are forwarded — unknown query strings are
// silently dropped so a malformed request surfaces through managed
// validation, not as a silent bridge-side mismatch.
void DispatchVisionListWithQuery(
    const httplib::Request& req,
    httplib::Response& res,
    const char* route,
    const char* op)
{
    nlohmann::json body = nlohmann::json::object();

    if (req.has_param("kind"))
    {
        body["kind"] = req.get_param_value("kind");
    }

    if (req.has_param("approved"))
    {
        const auto raw = req.get_param_value("approved");
        // Accept common truthy/falsy spellings; managed validation
        // rejects anything else. Canonicalize to a JSON bool here so
        // the dispatcher's GetBoolArg picks it up.
        if (raw == "true" || raw == "1")
        {
            body["approved"] = true;
        }
        else if (raw == "false" || raw == "0")
        {
            body["approved"] = false;
        }
        else
        {
            CRookServer::SendError(
                res,
                std::string("/vision/artifacts: 'approved' must be 'true' or 'false', got '") +
                    raw + "'.");
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", op);
            return;
        }
    }

    if (req.has_param("limit"))
    {
        const auto raw = req.get_param_value("limit");
        // std::stoi silently accepts trailing garbage ("5abc" -> 5).
        // Require the entire string to be consumed so a malformed
        // value is rejected, matching the route's "malformed limits
        // are rejected" contract. Also reject an empty string up
        // front so stoi doesn't throw before we can message it.
        if (raw.empty())
        {
            CRookServer::SendError(
                res,
                std::string("/vision/artifacts: 'limit' must be a non-empty integer."));
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", op);
            return;
        }
        try
        {
            std::size_t consumed = 0;
            const int parsed = std::stoi(raw, &consumed);
            if (consumed != raw.size())
            {
                CRookServer::SendError(
                    res,
                    std::string("/vision/artifacts: 'limit' has trailing non-numeric characters, got '") +
                        raw + "'.");
                res.status = 400;
                res.set_header("X-Rook-Vision-Op", op);
                return;
            }
            body["limit"] = parsed;
        }
        catch (const std::exception&)
        {
            CRookServer::SendError(
                res,
                std::string("/vision/artifacts: 'limit' must be an integer, got '") +
                    raw + "'.");
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", op);
            return;
        }
    }

    ForwardVisionDispatchWithUnavailableDiagnostic(res, route, op, body);
}

std::string EncodeBase64(const std::vector<uint8_t>& bytes)
{
    static constexpr char kAlphabet[] =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve(((bytes.size() + 2) / 3) * 4);
    for (size_t i = 0; i < bytes.size(); i += 3)
    {
        const uint32_t b0 = bytes[i];
        const bool has1 = (i + 1) < bytes.size();
        const bool has2 = (i + 2) < bytes.size();
        const uint32_t b1 = has1 ? bytes[i + 1] : 0u;
        const uint32_t b2 = has2 ? bytes[i + 2] : 0u;
        const uint32_t triple = (b0 << 16) | (b1 << 8) | b2;

        out.push_back(kAlphabet[(triple >> 18) & 0x3F]);
        out.push_back(kAlphabet[(triple >> 12) & 0x3F]);
        out.push_back(has1 ? kAlphabet[(triple >> 6) & 0x3F] : '=');
        out.push_back(has2 ? kAlphabet[triple & 0x3F] : '=');
    }
    return out;
}

std::string ToLowerAscii(std::string s)
{
    for (char& ch : s)
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    return s;
}

void EraseUntrustedNativeDepthFields(nlohmann::json& body)
{
    static constexpr const char* kNativeKeys[] = {
        "native_depth_gray8_base64",
        "native_depth_width",
        "native_depth_height",
        "native_depth_near",
        "native_depth_far",
        "native_depth_valid_pixels",
        "native_depth_resolved_view",
        "native_depth_units",
        "native_depth_invert",
    };
    for (const char* k : kNativeKeys)
        body.erase(k);
}

double PercentileSortedDouble(const std::vector<double>& sorted, double p)
{
    if (sorted.empty()) return 0.0;
    const double idx = p * static_cast<double>(sorted.size() - 1);
    const size_t lo = static_cast<size_t>(std::floor(idx));
    const size_t hi = (std::min)(sorted.size() - 1, static_cast<size_t>(std::ceil(idx)));
    if (lo == hi) return sorted[lo];
    const double frac = idx - static_cast<double>(lo);
    return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
}

bool ValidateAndCanonicalizeDocumentSerial(nlohmann::json& body, uint32_t& outDocSn, std::string& outError)
{
    outDocSn = 0;
    bool hasCamel = false;
    uint32_t camelVal = 0;
    bool hasSnake = false;
    uint32_t snakeVal = 0;

    auto parseField = [&](const char* key, bool& hasVal, uint32_t& parsedVal) -> bool {
        if (!body.contains(key) || body[key].is_null())
            return true;

        const auto& v = body[key];
        if (v.is_number_unsigned())
        {
            const auto n = v.get<uint64_t>();
            if (n > 0 && n <= UINT32_MAX)
            {
                hasVal = true;
                parsedVal = static_cast<uint32_t>(n);
                return true;
            }
        }
        else if (v.is_number_integer())
        {
            const auto n = v.get<int64_t>();
            if (n > 0 && n <= static_cast<int64_t>(UINT32_MAX))
            {
                hasVal = true;
                parsedVal = static_cast<uint32_t>(n);
                return true;
            }
        }

        outError = std::string("Invalid ") + key + ": expected a positive 32-bit unsigned integer.";
        return false;
    };

    if (!parseField("documentSerialNumber", hasCamel, camelVal)
        || !parseField("document_serial_number", hasSnake, snakeVal))
    {
        return false;
    }

    if (hasCamel && hasSnake && camelVal != snakeVal)
    {
        outError = "Conflicting documentSerialNumber and document_serial_number.";
        return false;
    }

    outDocSn = hasCamel ? camelVal : (hasSnake ? snakeVal : 0);
    if (outDocSn > 0)
        body["documentSerialNumber"] = outDocSn;
    return true;
}

bool TryApplyViewForDepth(CRhinoDoc* pDoc, CRhinoViewport& vp, const std::string& requestedView, std::string& resolvedName)
{
    resolvedName = WideToUtf8(vp.Name());
    if (requestedView.empty())
        return true;

    if (ToLowerAscii(resolvedName) == ToLowerAscii(requestedView))
        return true;

    vp.m_v.m_bLockedProjection = false;
    vp.m_v.m_vp.UnlockCamera();
    vp.m_v.m_vp.UnlockFrustumSymmetry();

    const std::string lower = ToLowerAscii(requestedView);
    if (lower == "top") { if (!vp.SetToTopView(nullptr, false)) return false; resolvedName = "Top"; return true; }
    if (lower == "bottom") { if (!vp.SetToBottomView(nullptr, false)) return false; resolvedName = "Bottom"; return true; }
    if (lower == "left") { if (!vp.SetToLeftView(nullptr, false)) return false; resolvedName = "Left"; return true; }
    if (lower == "right") { if (!vp.SetToRightView(nullptr, false)) return false; resolvedName = "Right"; return true; }
    if (lower == "front") { if (!vp.SetToFrontView(nullptr, false)) return false; resolvedName = "Front"; return true; }
    if (lower == "back") { if (!vp.SetToBackView(nullptr, false)) return false; resolvedName = "Back"; return true; }
    if (lower == "perspective") { if (!vp.SetToPerspectiveView(nullptr, false)) return false; resolvedName = "Perspective"; return true; }

    const ON_wString wRequested = Utf8ToWide(requestedView);
    const int namedCount = pDoc->Properties().NamedViewCount();
    for (int i = 0; i < namedCount; ++i)
    {
        const ON_3dmView* pNamed = pDoc->Properties().NamedView(i);
        if (pNamed && pNamed->m_name.CompareNoCase(wRequested) == 0)
        {
            if (!vp.SetVP(pNamed->m_vp, true, false))
                return false;
            resolvedName = WideToUtf8(pNamed->m_name);
            return true;
        }
    }
    return false;
}

void TryPopulateNativeZBufferDepth(nlohmann::json& body, uint32_t docSn)
{
    EraseUntrustedNativeDepthFields(body);

    std::string viewName;
    if (body.contains("view") && body["view"].is_string())
        viewName = body["view"].get<std::string>();
    else if (body.contains("view_name") && body["view_name"].is_string())
        viewName = body["view_name"].get<std::string>();

    int targetW = 0;
    int targetH = 0;
    if (body.contains("width") && body["width"].is_number_integer())
        targetW = body["width"].get<int>();
    if (body.contains("height") && body["height"].is_number_integer())
        targetH = body["height"].get<int>();

    bool invert = true;
    if (body.contains("invert") && body["invert"].is_boolean())
        invert = body["invert"].get<bool>();

    try
    {
        auto future = CMainThreadDispatcher::Instance().Dispatch(
            [docSn, viewName, targetW, targetH, invert]() -> nlohmann::json
        {
            CRhinoDoc* pDoc = (docSn > 0)
                ? CRhinoDoc::FromRuntimeSerialNumber(docSn)
                : RhinoApp().ActiveDoc();
            if (!pDoc)
                return nlohmann::json::object();

            CRhinoView* pView = pDoc->ActiveView();
            if (!pView)
                return nlohmann::json::object();

            CRhinoViewport captureViewport;
            captureViewport.CopyFrom(pView->ActiveViewport(), false, true);
            captureViewport.m_v.m_bLockedProjection = false;
            captureViewport.m_v.m_vp.UnlockCamera();
            captureViewport.m_v.m_vp.UnlockFrustumSymmetry();

            try
            {
                std::string resolvedViewName = WideToUtf8(captureViewport.Name());
                if (!viewName.empty())
                {
                    CRhinoViewport scratchVp;
                    scratchVp.CopyFrom(pView->ActiveViewport(), false, false);
                    std::string candidateName;
                    if (TryApplyViewForDepth(pDoc, scratchVp, viewName, candidateName)
                        && captureViewport.SetVP(scratchVp.VP(), true, false))
                    {
                        resolvedViewName = candidateName;
                    }
                }

                if (targetW >= 100 && targetW <= 4000 && targetH >= 100 && targetH <= 4000)
                {
                    captureViewport.SetScreenSize(targetW, targetH, false);
                    ON_Viewport aspectVp = captureViewport.VP();
                    aspectVp.SetScreenPort(0, targetW, targetH, 0, 0, 1);
                    aspectVp.SetFrustumAspect(static_cast<double>(targetW) / static_cast<double>(targetH));
                    captureViewport.SetVP(aspectVp, false, false);
                }

                CRhinoZBuffer zbuffer(captureViewport);
                zbuffer.SetDisplayMode(CRhinoDisplayAttrsMgr::ShadedModeId());
                zbuffer.EnableShading(true);
                zbuffer.ShowIsocurves(false);
                zbuffer.ShowMeshWires(false);
                zbuffer.ShowCurves(false);
                zbuffer.ShowPoints(false);
                zbuffer.ShowText(false);
                zbuffer.ShowAnnotations(false);
                zbuffer.ShowLights(false);
                zbuffer.ShowClippingPlanes(false);
                zbuffer.ShowGrips(false);
                zbuffer.EnableGroundPlane(false);

                if (!zbuffer.Capture())
                    return nlohmann::json::object();

                const int w = zbuffer.Width();
                const int h = zbuffer.Height();
                constexpr size_t kMaxPixels = 16ull * 1024ull * 1024ull;
                if (w <= 0 || h <= 0 || static_cast<size_t>(w) * static_cast<size_t>(h) > kMaxPixels)
                    return nlohmann::json::object();

                ON_Viewport capVp = captureViewport.VP();
                capVp.SetScreenPort(0, w, h, 0, 0, 1);
                ON_Xform s2w;
                if (!capVp.GetXform(ON::screen_cs, ON::world_cs, s2w))
                    return nlohmann::json::object();

                const ON_3dPoint camLoc = capVp.CameraLocation();
                ON_3dVector camDir = capVp.CameraDirection();
                if (!camDir.Unitize())
                    return nlohmann::json::object();

                const size_t pixelCount = static_cast<size_t>(w) * static_cast<size_t>(h);
                std::vector<float> metricDepth(pixelCount, std::numeric_limits<float>::quiet_NaN());
                std::vector<double> validDepths;
                validDepths.reserve(pixelCount / 4);

                for (int y = 0; y < h; ++y)
                {
                    for (int x = 0; x < w; ++x)
                    {
                        const float raw = zbuffer.ZValue(x, y);
                        if (!(raw > 0.0f && raw < 1.0f) || !std::isfinite(raw))
                            continue;

                        const ON_3dPoint world = s2w * ON_3dPoint(
                            static_cast<double>(x),
                            static_cast<double>(y),
                            static_cast<double>(raw));
                        if (!world.IsValid())
                            continue;

                        const ON_3dVector delta = world - camLoc;
                        const double metric = delta.x * camDir.x + delta.y * camDir.y + delta.z * camDir.z;
                        if (!std::isfinite(metric) || metric <= 0.0)
                            continue;

                        metricDepth[static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(x)] =
                            static_cast<float>(metric);
                        validDepths.push_back(metric);
                    }
                }

                if (validDepths.empty())
                    return nlohmann::json::object();

                std::sort(validDepths.begin(), validDepths.end());
                const double nearDepth = PercentileSortedDouble(validDepths, 0.01);
                double farDepth = PercentileSortedDouble(validDepths, 0.99);
                if (!(farDepth > nearDepth))
                    farDepth = nearDepth + 1.0e-6;
                const double range = (std::max)(1.0e-12, farDepth - nearDepth);

                std::vector<uint8_t> gray(pixelCount, 0);
                for (size_t i = 0; i < pixelCount; ++i)
                {
                    const float m = metricDepth[i];
                    if (!std::isfinite(m))
                        continue;
                    double t = (static_cast<double>(m) - nearDepth) / range;
                    t = (std::max)(0.0, (std::min)(1.0, t));
                    // ControlNet depth convention (invert=true): near -> bright (255), far -> dark (20), sky/empty -> 0.
                    const double mapped = invert ? (255.0 - t * 235.0) : (20.0 + t * 235.0);
                    const long long rounded = std::llround(mapped);
                    gray[i] = static_cast<uint8_t>((std::max)(0LL, (std::min)(255LL, rounded)));
                }

                const ON_3dmUnitsAndTolerances& units = pDoc->Properties().ModelUnitsAndTolerances();
                nlohmann::json payload;
                payload["native_depth_gray8_base64"] = EncodeBase64(gray);
                payload["native_depth_width"] = w;
                payload["native_depth_height"] = h;
                payload["native_depth_near"] = nearDepth;
                payload["native_depth_far"] = farDepth;
                payload["native_depth_valid_pixels"] = static_cast<int>(validDepths.size());
                payload["native_depth_resolved_view"] = resolvedViewName;
                payload["native_depth_units"] = WideToUtf8(units.m_unit_system.ToString());
                payload["native_depth_invert"] = invert;
                return payload;
            }
            catch (...)
            {
                return nlohmann::json::object();
            }
        });

        const nlohmann::json payload = future.get();
        if (payload.is_object() && !payload.empty())
        {
            for (auto it = payload.begin(); it != payload.end(); ++it)
                body[it.key()] = it.value();
        }
    }
    catch (...)
    {
        // Graceful fallback to managed DepthMapGenerator if Z-buffer dispatch fails.
    }
}

} // namespace

void HandleVisionGenerate(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/generate", "generate");
}

void HandleVisionEnhancePrompt(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/enhance-prompt", "enhance_prompt");
}

void HandleVisionCaptureDepth(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (!ParseBodyAsObject(req, res, "capture_depth", body)) return;

    uint32_t docSn = 0;
    std::string docErr;
    if (!ValidateAndCanonicalizeDocumentSerial(body, docSn, docErr))
    {
        CRookServer::SendError(res, docErr);
        res.status = 400;
        res.set_header("X-Rook-Vision-Op", "capture_depth");
        return;
    }

    TryPopulateNativeZBufferDepth(body, docSn);
    const auto unavailableDiagnostic =
        Rook::Diagnostics::BuildVisionDispatchCallbackUnavailable("POST /vision/capture-depth", "capture_depth");
    ForwardVisionDispatch(res, "capture_depth", body, &unavailableDiagnostic);
}

void HandleVisionCaptureViewport(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/capture-viewport", "capture_viewport");
}

void HandleVisionListArtifacts(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionListWithQuery(req, res, "GET /vision/artifacts", "list_artifacts");
}

void HandleVisionGetArtifact(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "GET /vision/artifacts/{artifact_id}", "get_artifact", "artifact_id");
}

void HandleVisionApproveArtifact(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "POST /vision/artifacts/{artifact_id}/approve", "approve_artifact", "artifact_id");
}

void HandleVisionDeleteArtifact(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "DELETE /vision/artifacts/{artifact_id}", "delete_artifact", "artifact_id");
}

void HandleVisionConsumeApproved(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/artifacts/consume-approved", "consume_approved");
}

void HandleVisionImportImage(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/artifacts/import-image", "import_image");
}

void HandleVisionImportImageArtifact(
    const httplib::Request& /*req*/,
    httplib::Response& res,
    const httplib::ContentReader& content_reader)
{
    constexpr std::size_t kMaxImportBodyBytes = 15u * 1024u * 1024u;
    std::string rawBody;
    bool tooLarge = false;
    if (!content_reader([&](const char* data, size_t data_length) {
            if (rawBody.size() + data_length > kMaxImportBodyBytes)
            {
                tooLarge = true;
                return false;
            }
            rawBody.append(data, data_length);
            return true;
        }))
    {
        if (tooLarge)
        {
            CRookServer::SendError(res, "POST /vision/artifacts/import-image-bytes body exceeds 15 MiB limit.");
            res.status = 413;
            res.set_header("X-Rook-Vision-Op", "import_image_artifact");
            return;
        }
        CRookServer::SendError(res, "POST /vision/artifacts/import-image-bytes failed to read request body.");
        res.status = 400;
        res.set_header("X-Rook-Vision-Op", "import_image_artifact");
        return;
    }

    nlohmann::json body;
    if (!rawBody.empty())
    {
        try
        {
            body = nlohmann::json::parse(rawBody);
        }
        catch (const std::exception& ex)
        {
            CRookServer::SendError(
                res,
                std::string("Invalid JSON body for /vision/import_image_artifact: ") + ex.what());
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", "import_image_artifact");
            return;
        }
        if (!body.is_object())
        {
            CRookServer::SendError(res, "Vision request body must be a JSON object.");
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", "import_image_artifact");
            return;
        }
    }
    else
    {
        body = nlohmann::json::object();
    }

    ForwardVisionDispatchWithUnavailableDiagnostic(
        res,
        "POST /vision/artifacts/import-image-bytes",
        "import_image_artifact",
        body);
}

void HandleVisionDirectorPublishVideo(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/director/publish-video", "publish_director_video");
}

// ─── Video routes (V2 — long-form ops; C# accepts these names canonically) ──

void HandleVisionVideoSubmit(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/video/jobs", "submit_video_job");
}

void HandleVisionVideoStatus(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "GET /vision/video/jobs/{job_id}", "get_video_job", "job_id");
}

void HandleVisionVideoCancel(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "POST /vision/video/jobs/{job_id}/cancel", "cancel_video_job", "job_id");
}

void HandleVisionVideoResult(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "GET /vision/video/jobs/{job_id}/result", "get_video_job_result", "job_id");
}

void HandleVisionVideoEstimate(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/video/estimate", "estimate_video_job");
}

// ─── V4 video list routes ───────────────────────────────────────────

void HandleVisionVideoJobsList(const httplib::Request& req, httplib::Response& res)
{
    DispatchVideoJobsList(res, req, "GET /vision/video/jobs", "list_video_jobs");
}

void HandleVisionVideoModelsList(const httplib::Request& /*req*/, httplib::Response& res)
{
    // No params, no body — forward an empty JSON object. Managed
    // VideoOpHandler.ListModels reads no fields beyond `op`.
    nlohmann::json body = nlohmann::json::object();
    ForwardVisionDispatchWithUnavailableDiagnostic(
        res,
        "GET /vision/video/models",
        "list_video_models",
        body);
}

// Configured image operations share the existing callback and transport helpers.
void HandleVisionImageModelsList(const httplib::Request& /*req*/, httplib::Response& res)
{
    nlohmann::json body = nlohmann::json::object();
    ForwardVisionDispatchWithUnavailableDiagnostic(res, "GET /vision/image/models", "list_image_models", body);
}

void HandleVisionImageEstimate(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/image/estimate", "image_estimate");
}

void HandleVisionImageSubmit(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOp(req, res, "POST /vision/image/jobs", "image_generate_start");
}

void HandleVisionImageStatus(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "GET /vision/image/jobs/{job_id}", "image_job_status", "job_id");
}

void HandleVisionImageResult(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "GET /vision/image/jobs/{job_id}/result", "image_job_result", "job_id");
}

void HandleVisionImageCancel(const httplib::Request& req, httplib::Response& res)
{
    DispatchVisionOpWithPathId(req, res, "POST /vision/image/jobs/{job_id}/cancel", "image_job_cancel", "job_id");
}

void HandleVisionImageJobsList(const httplib::Request& req, httplib::Response& res)
{
    DispatchVideoJobsList(res, req, "GET /vision/image/jobs", "image_jobs");
}

// ─── Presentation diagnostics / repair (reconciler spec 2026-06-10) ─

void HandleVisionPresentation(const httplib::Request& req, httplib::Response& res)
{
    // STRICT contract: {"action":"dump"|"repair"}. This route is NOT a
    // pass-through — native parses the action, rejects anything else
    // with HTTP 400, and constructs the managed op body itself so no
    // user-controlled bytes reach vision_dispatch and the route cannot
    // invoke any other Vision op.
    nlohmann::json parsed;
    if (!ParseBodyAsObject(req, res, "presentation", parsed)) return;

    std::string action;
    if (parsed.contains("action") && parsed["action"].is_string())
    {
        action = parsed["action"].get<std::string>();
    }

    const char* op = nullptr;
    if (action == "dump")
    {
        op = "get_presentation_diagnostics";
    }
    else if (action == "repair")
    {
        op = "repair_presentation";
    }
    else
    {
        CRookServer::SendError(
            res,
            "POST /vision/presentation: 'action' must be 'dump' or 'repair'.");
        res.status = 400;
        res.set_header("X-Rook-Vision-Op", "presentation");
        return;
    }

    // Freshly-constructed body: ForwardVisionDispatch injects the op, so
    // the forwarded JSON is exactly {"op":"<op>"} — nothing else.
    nlohmann::json body = nlohmann::json::object();
    ForwardVisionDispatchWithUnavailableDiagnostic(
        res,
        "POST /vision/presentation",
        op,
        body);
}

} // namespace Handlers
} // namespace Rook
