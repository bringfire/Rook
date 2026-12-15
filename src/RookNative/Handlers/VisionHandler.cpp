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
#include "Handlers/CameraCanonicalFormat.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/RouteDiagnostics.h"
#include "Models/DocumentHelpers.h"
#include "RookServer.h"
#include "Threading/MainThreadDispatcher.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <memory>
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
        "native_depth_applied_camera_hash",
        "native_depth_clip_near",
        "native_depth_clip_far",
    };
    for (const char* k : kNativeKeys)
        body.erase(k);
}

std::string Sha256HexLower(const std::string& input)
{
    static constexpr uint32_t k[64] = {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
    };
    auto rotr = [](uint32_t x, uint32_t n) -> uint32_t { return (x >> n) | (x << (32u - n)); };

    uint32_t state[8] = {
        0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
        0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u
    };

    std::vector<uint8_t> msg(input.begin(), input.end());
    const uint64_t bitLen = static_cast<uint64_t>(msg.size()) * 8ull;
    msg.push_back(0x80u);
    while ((msg.size() % 64u) != 56u)
        msg.push_back(0x00u);
    for (int i = 7; i >= 0; --i)
        msg.push_back(static_cast<uint8_t>((bitLen >> (i * 8)) & 0xFFu));

    for (size_t offset = 0; offset < msg.size(); offset += 64u)
    {
        uint32_t w[64] = {};
        for (size_t i = 0; i < 16; ++i)
        {
            const size_t idx = offset + i * 4u;
            w[i] = (static_cast<uint32_t>(msg[idx]) << 24)
                 | (static_cast<uint32_t>(msg[idx + 1]) << 16)
                 | (static_cast<uint32_t>(msg[idx + 2]) << 8)
                 |  static_cast<uint32_t>(msg[idx + 3]);
        }
        for (size_t i = 16; i < 64; ++i)
        {
            const uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }

        uint32_t a = state[0], b = state[1], c = state[2], d = state[3];
        uint32_t e = state[4], f = state[5], g = state[6], h = state[7];
        for (size_t i = 0; i < 64; ++i)
        {
            const uint32_t S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            const uint32_t ch = (e & f) ^ ((~e) & g);
            const uint32_t temp1 = h + S1 + ch + k[i] + w[i];
            const uint32_t S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            const uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            const uint32_t temp2 = S0 + maj;

            h = g; g = f; f = e; e = d + temp1;
            d = c; c = b; b = a; a = temp1 + temp2;
        }
        state[0] += a; state[1] += b; state[2] += c; state[3] += d;
        state[4] += e; state[5] += f; state[6] += g; state[7] += h;
    }

    static constexpr char kHex[] = "0123456789abcdef";
    std::string hex;
    hex.reserve(64);
    for (uint32_t word : state)
    {
        for (int shift = 28; shift >= 0; shift -= 4)
            hex.push_back(kHex[(word >> shift) & 0xFu]);
    }
    return hex;
}

std::string ComputeAppliedCameraHash(const ON_Viewport& vp)
{
    std::string proj = "perspective";
    if (vp.IsTwoPointPerspectiveProjection())
        proj = "two_point";
    else if (vp.IsParallelProjection())
        proj = "parallel";

    const ON_3dPoint loc = vp.CameraLocation();
    ON_3dVector dir = vp.CameraDirection();
    ON_3dVector up = vp.CameraUp();
    if (!dir.Unitize() || !up.Unitize())
        return std::string();

    double L = 0.0, R = 0.0, B = 0.0, T = 0.0, N = 0.0, F = 0.0;
    if (!vp.GetFrustum(&L, &R, &B, &T, &N, &F))
        return std::string();

    double fl = 0.0, fr = 0.0, fb = 0.0, ft = 0.0;
    if (proj == "parallel")
    {
        fl = L;
        fr = R;
        fb = B;
        ft = T;
    }
    else
    {
        if (!std::isfinite(N) || !(N > 0.0))
            return std::string();
        fl = L / N;
        fr = R / N;
        fb = B / N;
        ft = T / N;
    }

    const std::string canonical = "cam_v2|" + proj + "|"
        + FormatCanonicalDouble(loc.x) + "," + FormatCanonicalDouble(loc.y) + "," + FormatCanonicalDouble(loc.z) + "|"
        + FormatCanonicalDouble(dir.x) + "," + FormatCanonicalDouble(dir.y) + "," + FormatCanonicalDouble(dir.z) + "|"
        + FormatCanonicalDouble(up.x) + "," + FormatCanonicalDouble(up.y) + "," + FormatCanonicalDouble(up.z) + "|"
        + FormatCanonicalDouble(fl) + "," + FormatCanonicalDouble(fr) + "," + FormatCanonicalDouble(fb) + ","
        + FormatCanonicalDouble(ft);
    return Sha256HexLower(canonical);
}

struct NativeCameraSpec
{
    std::string projection;
    std::array<double, 3> location{};
    std::array<double, 3> direction{};
    std::array<double, 3> up{};
    std::array<double, 6> frustum{};
    double axialTargetDistance = 1.0;
    double lensMm = 50.0;
};

template <size_t N>
bool TryReadFiniteDoubleArray(const nlohmann::json& obj, const char* key, std::array<double, N>& out, std::string& err)
{
    if (!obj.contains(key) || !obj[key].is_array() || obj[key].size() != N)
    {
        err = std::string("camera.") + key + " must be a numeric array of length " + std::to_string(N) + ".";
        return false;
    }
    for (size_t i = 0; i < N; ++i)
    {
        if (!obj[key][i].is_number())
        {
            err = std::string("camera.") + key + " entries must be numbers.";
            return false;
        }
        const double v = obj[key][i].get<double>();
        if (!std::isfinite(v))
        {
            err = std::string("camera.") + key + " entries must be finite.";
            return false;
        }
        out[i] = v;
    }
    return true;
}

bool TryParseCameraSpec(const nlohmann::json& body, bool& hasCamera, NativeCameraSpec& outSpec, std::string& outErr)
{
    hasCamera = false;
    if (!body.contains("camera"))
        return true;

    const auto& cam = body["camera"];
    if (!cam.is_object())
    {
        outErr = "camera must be a JSON object.";
        return false;
    }

    if (!cam.contains("projection") || !cam["projection"].is_string())
    {
        outErr = "camera.projection must be a string.";
        return false;
    }
    outSpec.projection = ToLowerAscii(cam["projection"].get<std::string>());
    if (outSpec.projection != "perspective" && outSpec.projection != "two_point" && outSpec.projection != "parallel")
    {
        outErr = "camera.projection must be 'perspective', 'two_point', or 'parallel'.";
        return false;
    }

    if (!TryReadFiniteDoubleArray(cam, "location", outSpec.location, outErr)
        || !TryReadFiniteDoubleArray(cam, "direction", outSpec.direction, outErr)
        || !TryReadFiniteDoubleArray(cam, "up", outSpec.up, outErr)
        || !TryReadFiniteDoubleArray(cam, "frustum", outSpec.frustum, outErr))
    {
        return false;
    }

    ON_3dVector dir(outSpec.direction[0], outSpec.direction[1], outSpec.direction[2]);
    ON_3dVector up(outSpec.up[0], outSpec.up[1], outSpec.up[2]);
    if (!dir.Unitize() || !up.Unitize() || ON_CrossProduct(dir, up).Length() <= 1e-6)
    {
        outErr = "camera direction and up vectors must be non-zero and non-collinear.";
        return false;
    }

    if (!(outSpec.frustum[0] < outSpec.frustum[1])
        || !(outSpec.frustum[2] < outSpec.frustum[3])
        || !(outSpec.frustum[4] > 0.0)
        || !(outSpec.frustum[4] < outSpec.frustum[5]))
    {
        outErr = "camera.frustum requires left < right, bottom < top, and 0 < near < far.";
        return false;
    }

    if (!cam.contains("axial_target_distance") || !cam["axial_target_distance"].is_number()
        || !std::isfinite(cam["axial_target_distance"].get<double>())
        || !(cam["axial_target_distance"].get<double>() > 0.0))
    {
        outErr = "camera.axial_target_distance must be a positive finite number.";
        return false;
    }
    outSpec.axialTargetDistance = cam["axial_target_distance"].get<double>();

    if (!cam.contains("lens_mm") || !cam["lens_mm"].is_number()
        || !std::isfinite(cam["lens_mm"].get<double>())
        || !(cam["lens_mm"].get<double>() > 0.0))
    {
        outErr = "camera.lens_mm must be a positive finite number.";
        return false;
    }
    outSpec.lensMm = cam["lens_mm"].get<double>();

    hasCamera = true;
    return true;
}

bool GetVisibleDocumentBoundingBox(CRhinoDoc* pDoc, ON_BoundingBox& outBox)
{
    if (!pDoc)
    {
        outBox = ON_BoundingBox();
        return false;
    }

    outBox = pDoc->BoundingBox(false, true, true);
    return outBox.IsValid() && !outBox.IsEmpty();
}

bool ApplyCameraSpecAndClipToViewport(
    CRhinoDoc* pDoc,
    ON_Viewport& vp,
    const NativeCameraSpec& spec,
    int width,
    int height,
    double& outClipNear,
    double& outClipFar,
    std::string& outErr)
{
    if (!pDoc || width <= 0 || height <= 0)
    {
        outErr = "Invalid document or capture dimensions.";
        return false;
    }

    const double aspect = static_cast<double>(width) / static_cast<double>(height);
    const double w0 = spec.frustum[1] - spec.frustum[0];
    const double h0 = spec.frustum[3] - spec.frustum[2];
    const double cx = 0.5 * (spec.frustum[0] + spec.frustum[1]);
    const double cy = 0.5 * (spec.frustum[2] + spec.frustum[3]);
    const double s = (std::min)(w0, h0);
    const double w = s * (std::max)(1.0, aspect);
    const double h = s * (std::max)(1.0, 1.0 / aspect);
    const double l = cx - 0.5 * w;
    const double r = cx + 0.5 * w;
    const double b = cy - 0.5 * h;
    const double t = cy + 0.5 * h;
    const double n0 = spec.frustum[4];
    const double f0 = spec.frustum[5];

    ON_3dVector dirVec(spec.direction[0], spec.direction[1], spec.direction[2]);
    ON_3dVector upVec(spec.up[0], spec.up[1], spec.up[2]);
    dirVec.Unitize();
    upVec.Unitize();

    auto setCameraBasis = [](ON_Viewport& targetVp, const ON_3dVector& d, const ON_3dVector& u) -> bool {
        ON_3dVector curDir = targetVp.CameraDirection();
        ON_3dVector curUp = targetVp.CameraUp();
        if (curDir.Unitize() && curUp.Unitize() && std::fabs(ON_DotProduct(d, curUp)) > 0.9)
        {
            ON_3dVector safeUp = ON_CrossProduct(curDir, d);
            if (!safeUp.Unitize())
            {
                safeUp = ON_CrossProduct(curDir, std::fabs(curDir.x) < 0.9 ? ON_3dVector::XAxis : ON_3dVector::YAxis);
                safeUp.Unitize();
            }
            if (!targetVp.SetCameraUp(safeUp))
                return false;
        }
        return targetVp.SetCameraDirection(d) && targetVp.SetCameraUp(u);
    };

    const ON_3dPoint camLoc(spec.location[0], spec.location[1], spec.location[2]);
    vp = ON_Viewport();
    vp.SetScreenPort(0, width, height, 0, 0, 1);

    if (!vp.SetCameraLocation(camLoc)
        || !setCameraBasis(vp, dirVec, upVec)
        || !vp.SetFrustum(l, r, b, t, n0, f0))
    {
        outErr = "Failed priming camera optics onto ON_Viewport.";
        return false;
    }

    bool projOk = false;
    if (spec.projection == "two_point")
        projOk = vp.ChangeToTwoPointPerspectiveProjection(spec.axialTargetDistance, upVec, spec.lensMm);
    else if (spec.projection == "parallel")
        projOk = vp.ChangeToParallelProjection(false);
    else
        projOk = vp.ChangeToPerspectiveProjection(spec.axialTargetDistance, false, spec.lensMm);

    if (!projOk
        || !vp.SetCameraLocation(camLoc)
        || !setCameraBasis(vp, dirVec, upVec)
        || !vp.SetFrustum(l, r, b, t, n0, f0))
    {
        outErr = "Failed applying camera optics onto ON_Viewport.";
        return false;
    }

    // Shared clipping bounds policy: visible document bounding box B_doc
    // (non-tight, include custom render meshes, include curves). Using one shared native helper
    // ensures page-space objects + custom render meshes match across depth, RGB, and GH masks.
    const double minNear = (std::max)(1e-3, 1e-4 * spec.axialTargetDistance);
    ON_BoundingBox bDoc;
    const bool hasBounds = GetVisibleDocumentBoundingBox(pDoc, bDoc);
    double bbNear = 0.0, bbFar = 0.0;
    double clipNear = minNear;
    double clipFar = (std::max)(minNear * 1000.0, spec.axialTargetDistance * 10.0);
    if (hasBounds && vp.GetBoundingBoxDepth(bDoc, &bbNear, &bbFar) && bbFar > 0.0)
    {
        clipNear = (bbNear > minNear) ? (std::max)(minNear, bbNear * 0.99) : minNear;
        clipFar = (std::max)(bbFar * 1.01, clipNear * 1.05);
        if (!(clipFar > clipNear))
            clipFar = clipNear * 1.05;
    }

    if (!vp.SetFrustumNearFar(clipNear, clipFar)
        || !vp.SetScreenPort(0, width, height, 0, 0, 1)
        || !vp.IsValidCamera()
        || !vp.IsValidFrustum())
    {
        outErr = "Failed fitting frustum clipping planes to document bounds.";
        return false;
    }

    double rl = 0.0, rr = 0.0, rb = 0.0, rt = 0.0, rn = 0.0, rf = 0.0;
    if (!vp.GetFrustum(&rl, &rr, &rb, &rt, &rn, &rf))
    {
        outErr = "Failed reading back clipped frustum.";
        return false;
    }
    outClipNear = rn;
    outClipFar = rf;
    return true;
}

CRhinoViewport* FindPreferredModelHostViewport(CRhinoDoc* pDoc, const CRhinoDetailViewObject* pFallbackDetail = nullptr)
{
    if (!pDoc)
        return nullptr;

    ON_SimpleArray<CRhinoView*> views;
    pDoc->GetViewList(views, CRhinoView::ViewTypeFilter::Model);
    for (int i = 0; i < views.Count(); ++i)
    {
        if (views[i] && views[i]->ActiveViewport().ParentView() != nullptr)
            return &views[i]->ActiveViewport();
    }

    if (pFallbackDetail && pFallbackDetail->ParentPageView())
        return &pFallbackDetail->ParentPageView()->MainViewport();

    CRhinoView* pActive = pDoc->ActiveView();
    return (pActive && pActive->ActiveViewport().ParentView() != nullptr)
        ? &pActive->ActiveViewport()
        : nullptr;
}

ON_UUID ResolveVisibilityViewportId(const CRhinoViewport* pSourceVp, const CRhinoViewport* pHostVp)
{
    if (pSourceVp && ON_UuidIsNotNil(pSourceVp->ViewportId()))
        return pSourceVp->ViewportId();
    if (pHostVp && ON_UuidIsNotNil(pHostVp->ViewportId()))
        return pHostVp->ViewportId();
    return ON_nil_uuid;
}

void PreserveSourceVisibilityContext(CRhinoViewport& captureViewport, ON_UUID sourceViewportId)
{
    if (ON_UuidIsNotNil(sourceViewportId))
        captureViewport.m_v.m_vp.ChangeViewportId(sourceViewportId);
}

struct ScopedDetachedViewportId
{
    CRhinoViewport& vp;
    ~ScopedDetachedViewportId()
    {
        vp.m_v.m_vp.ChangeViewportId(ON_nil_uuid);
    }
};

bool ResolveDetachedHostContext(
    CRhinoDoc* pDoc,
    const std::string& viewIdStr,
    CRhinoViewport*& outHostVpForCopy,
    const CRhinoViewport*& outSourceVp,
    std::string& outResolvedName,
    std::string& outErr)
{
    outHostVpForCopy = nullptr;
    outSourceVp = nullptr;
    outResolvedName.clear();
    outErr.clear();

    if (!pDoc)
    {
        outErr = "No active Rhino document.";
        return false;
    }

    if (viewIdStr.empty())
    {
        CRhinoView* pActive = pDoc->ActiveView();
        if (!pActive)
        {
            outErr = "Requested detached capture host viewport or detail is unavailable.";
            return false;
        }
        outSourceVp = &pActive->ActiveViewport();
        outResolvedName = WideToUtf8(outSourceVp->Name());
        if (pActive->IsPageView())
        {
            outHostVpForCopy = FindPreferredModelHostViewport(pDoc);
            if (!outHostVpForCopy)
                outHostVpForCopy = &pActive->ActiveViewport();
        }
        else
        {
            outHostVpForCopy = &pActive->ActiveViewport();
        }
        return outHostVpForCopy && outHostVpForCopy->ParentView() != nullptr;
    }

    bool allDigits = true;
    for (unsigned char ch : viewIdStr)
    {
        if (ch < '0' || ch > '9') { allDigits = false; break; }
    }
    if (allDigits)
    {
        try
        {
            const unsigned long sn = std::stoul(viewIdStr);
            if (sn > 0 && sn <= UINT_MAX)
            {
                CRhinoView* v = CRhinoView::FromRuntimeSerialNumber(static_cast<unsigned int>(sn));
                if (v && v->DocumentRuntimeSerialNumber() == pDoc->RuntimeSerialNumber())
                {
                    outSourceVp = &v->ActiveViewport();
                    outResolvedName = WideToUtf8(outSourceVp->Name());
                    outHostVpForCopy = v->IsPageView()
                        ? (FindPreferredModelHostViewport(pDoc) ? FindPreferredModelHostViewport(pDoc) : &v->ActiveViewport())
                        : &v->ActiveViewport();
                    return outHostVpForCopy && outHostVpForCopy->ParentView() != nullptr;
                }
            }
        }
        catch (...) {}
    }

    const ON_wString wId = Utf8ToWide(viewIdStr);
    const ON_UUID uuid = ON_UuidFromString(static_cast<const wchar_t*>(wId));
    if (ON_UuidIsNotNil(uuid))
    {
        if (CRhinoViewport* pVp = CRhinoViewport::FromViewportId(uuid);
            pVp && pVp->DocumentRuntimeSerialNumber() == pDoc->RuntimeSerialNumber())
        {
            outSourceVp = pVp;
            outResolvedName = WideToUtf8(pVp->Name());
            CRhinoView* pParent = pVp->ParentView();
            outHostVpForCopy = (pParent && !pParent->IsPageView())
                ? pVp
                : (FindPreferredModelHostViewport(pDoc) ? FindPreferredModelHostViewport(pDoc) : pVp);
            if (outHostVpForCopy && outHostVpForCopy->ParentView() != nullptr)
                return true;
        }

        if (const CRhinoDetailViewObject* pDetail = CRhinoDetailViewObject::Cast(pDoc->LookupObject(uuid)))
        {
            outSourceVp = &pDetail->Viewport();
            outResolvedName = WideToUtf8(pDetail->Viewport().Name());
            outHostVpForCopy = FindPreferredModelHostViewport(pDoc, pDetail);
            if (outHostVpForCopy && outHostVpForCopy->ParentView() != nullptr)
                return true;
            outErr = "Detached capture host layout detail has no available parent or model view.";
            return false;
        }
    }

    outErr = "Requested viewport or layout detail is unavailable.";
    return false;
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

bool TryPopulateNativeZBufferDepth(
    nlohmann::json& body,
    uint32_t docSn,
    bool hasCamera,
    const NativeCameraSpec& cameraSpec,
    std::string& outFailureDetail)
{
    EraseUntrustedNativeDepthFields(body);

    std::string viewName;
    if (body.contains("view") && body["view"].is_string())
        viewName = body["view"].get<std::string>();
    else if (body.contains("view_name") && body["view_name"].is_string())
        viewName = body["view_name"].get<std::string>();

    std::string viewId;
    if (body.contains("view_id") && body["view_id"].is_string())
        viewId = body["view_id"].get<std::string>();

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
            [docSn, viewName, viewId, targetW, targetH, invert, hasCamera, cameraSpec]() -> nlohmann::json
        {
            CRhinoDoc* pDoc = (docSn > 0)
                ? CRhinoDoc::FromRuntimeSerialNumber(docSn)
                : RhinoApp().ActiveDoc();
            if (!pDoc)
                return nlohmann::json{ { "__error", "No active Rhino document." } };

            CRhinoViewport* pHostVp = nullptr;
            const CRhinoViewport* pSourceVp = nullptr;
            std::string initialResolvedName;
            std::string resolveErr;
            if (!ResolveDetachedHostContext(pDoc, viewId, pHostVp, pSourceVp, initialResolvedName, resolveErr) || !pHostVp)
                return nlohmann::json{ { "__error", resolveErr.empty() ? "Requested depth host viewport or detail is unavailable." : resolveErr } };

            CRhinoViewport captureViewport;
            captureViewport.CopyFrom(*pHostVp, false, true);
            if (!captureViewport.ParentView())
                return nlohmann::json{ { "__error", "Depth host viewport has no attached Rhino parent view." } };

            const ON_UUID visibilityViewportId = ResolveVisibilityViewportId(pSourceVp, pHostVp);
            PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
            // Armed before pipeline allocation so any early return clears the borrowed viewport UUID before ~CRhinoViewport.
            ScopedDetachedViewportId visibilityIdGuard{ captureViewport };

            captureViewport.m_v.m_bLockedProjection = false;
            captureViewport.m_v.m_vp.UnlockCamera();
            captureViewport.m_v.m_vp.UnlockFrustumSymmetry();

            struct ScopedDetachedPipeline
            {
                CRhinoViewport& vp;
                std::unique_ptr<CRhinoDisplayPipeline> dp;
                ~ScopedDetachedPipeline()
                {
                    vp.AttachPipeline(nullptr);
                }
            };

            std::unique_ptr<CRhinoDisplayPipeline> detachedPipeline(CRhinoDisplayPipeline::CreateDefaultPipeline());
            if (!detachedPipeline || !CRhinoDisplayPipeline::IsValidPipelinePointer(detachedPipeline.get()))
                return nlohmann::json{ { "__error", "Failed initializing detached display pipeline for Z-buffer capture." } };

            captureViewport.AttachPipeline(detachedPipeline.get());
            ScopedDetachedPipeline pipelineGuard{ captureViewport, std::move(detachedPipeline) };

            try
            {
                std::string resolvedViewName = initialResolvedName.empty() ? WideToUtf8(captureViewport.Name()) : initialResolvedName;
                double clipNear = 0.0;
                double clipFar = 0.0;
                std::string expectedCamHash;

                if (hasCamera)
                {
                    if (targetW < 100 || targetW > 4000 || targetH < 100 || targetH > 4000)
                        return nlohmann::json{ { "__error", "Aligned camera depth capture requires explicit width and height in [100, 4000]." } };

                    ON_Viewport camVp;
                    std::string camErr;
                    if (!ApplyCameraSpecAndClipToViewport(pDoc, camVp, cameraSpec, targetW, targetH, clipNear, clipFar, camErr))
                        return nlohmann::json{ { "__error", camErr } };

                    if (ON_UuidIsNotNil(visibilityViewportId))
                        camVp.ChangeViewportId(visibilityViewportId);

                    expectedCamHash = ComputeAppliedCameraHash(camVp);
                    captureViewport.SetScreenSize(targetW, targetH, false);
                    if (!captureViewport.SetVP(camVp, FALSE, FALSE))
                        return nlohmann::json{ { "__error", "Failed applying detached camera viewport." } };
                    PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
                    resolvedViewName = "camera_override";
                }
                else
                {
                    if (pSourceVp && pSourceVp != pHostVp)
                    {
                        ON_Viewport srcVpCopy = pSourceVp->VP();
                        if (ON_UuidIsNotNil(visibilityViewportId))
                            srcVpCopy.ChangeViewportId(visibilityViewportId);
                        captureViewport.SetVP(srcVpCopy, FALSE, FALSE);
                        PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
                        if (!WideToUtf8(pSourceVp->Name()).empty())
                            resolvedViewName = WideToUtf8(pSourceVp->Name());
                    }

                    if (!viewName.empty())
                    {
                        CRhinoViewport scratchVp;
                        scratchVp.CopyFrom(pSourceVp ? *pSourceVp : *pHostVp, false, false);
                        std::string candidateName;
                        if (TryApplyViewForDepth(pDoc, scratchVp, viewName, candidateName)
                            && captureViewport.SetVP(scratchVp.VP(), true, false))
                        {
                            PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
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
                    PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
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

                struct ScopedZBufferVisibilityId
                {
                    CRhinoViewport* vp = nullptr;
                    ON_UUID originalId = ON_nil_uuid;
                    bool modified = false;
                    ~ScopedZBufferVisibilityId()
                    {
                        if (modified && vp)
                            vp->m_v.m_vp.ChangeViewportId(originalId);
                    }
                };
                CRhinoViewport* pZVp = const_cast<CRhinoViewport*>(zbuffer.RhinoVP());
                ScopedZBufferVisibilityId zbufVisGuard{};
                if (pZVp && pZVp != &captureViewport && ON_UuidIsNotNil(visibilityViewportId))
                {
                    const ON_UUID currentId = pZVp->ViewportId();
                    if (currentId != visibilityViewportId)
                    {
                        zbufVisGuard.vp = pZVp;
                        zbufVisGuard.originalId = currentId;
                        zbufVisGuard.modified = true;
                        pZVp->m_v.m_vp.ChangeViewportId(visibilityViewportId);
                    }
                }

                if (!zbuffer.Capture())
                    return nlohmann::json{ { "__error", "CRhinoZBuffer::Capture() returned false." } };

                const int w = zbuffer.Width();
                const int h = zbuffer.Height();
                constexpr size_t kMaxPixels = 16ull * 1024ull * 1024ull;
                if (w <= 0 || h <= 0 || static_cast<size_t>(w) * static_cast<size_t>(h) > kMaxPixels)
                    return nlohmann::json{ { "__error", "Invalid Z-buffer dimensions." } };

                const ON_4iRect& capRect = zbuffer.CaptureRect();
                const bool expectExactTarget = hasCamera || (targetW >= 100 && targetH >= 100);
                if (expectExactTarget
                    && (w != targetW || h != targetH
                        || capRect.left != 0 || capRect.top != 0 || capRect.right != targetW || capRect.bottom != targetH))
                {
                    return nlohmann::json{ { "__error", "Z-buffer dimensions or capture rect did not match requested full target size." } };
                }

                // Always read the actual rendered viewport back from zbuffer.VP() for both
                // direct world unprojection and applied_camera_hash fingerprinting.
                const ON_Viewport& capVp = zbuffer.VP();
                if (!capVp.IsValidCamera() || !capVp.IsValidFrustum())
                    return nlohmann::json{ { "__error", "Captured Z-buffer viewport metadata is invalid." } };

                int pl = 0, pr = 0, pb = 0, pt = 0;
                if (!capVp.GetScreenPort(&pl, &pr, &pb, &pt, nullptr, nullptr)
                    || pl != 0 || pr != w || pb != h || pt != 0)
                {
                    return nlohmann::json{ { "__error", "Captured Z-buffer screen port did not match (0, W, H, 0)." } };
                }

                ON_Xform s2w;
                if (!capVp.GetXform(ON::screen_cs, ON::world_cs, s2w))
                    return nlohmann::json{ { "__error", "Failed retrieving screen-to-world transform from zbuffer.VP()." } };

                const ON_3dPoint camLoc = capVp.CameraLocation();
                ON_3dVector camDir = capVp.CameraDirection();
                if (!camDir.Unitize())
                    return nlohmann::json{ { "__error", "Invalid camera direction in zbuffer.VP()." } };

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
                            static_cast<double>(x) + 0.5,
                            static_cast<double>(y) + 0.5,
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
                    return nlohmann::json{ { "__error", "Native Z-buffer contained zero valid geometry pixels." } };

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

                double fn = 0.0, ff = 0.0;
                capVp.GetFrustum(nullptr, nullptr, nullptr, nullptr, &fn, &ff);

                const std::string actualCamHash = ComputeAppliedCameraHash(capVp);
                if (actualCamHash.empty())
                    return nlohmann::json{ { "__error", "Failed computing applied camera hash for captured Z-buffer." } };
                if (hasCamera && actualCamHash != expectedCamHash)
                    return nlohmann::json{ { "__error", "Captured Z-buffer optical camera projection drifted from requested CameraSpec." } };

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
                payload["native_depth_applied_camera_hash"] = actualCamHash;
                payload["native_depth_clip_near"] = fn;
                payload["native_depth_clip_far"] = ff;
                return payload;
            }
            catch (...)
            {
                return nlohmann::json{ { "__error", "Unexpected exception during native Z-buffer capture." } };
            }
        });

        const nlohmann::json payload = future.get();
        if (payload.is_object() && payload.contains("__error"))
        {
            outFailureDetail = payload["__error"].get<std::string>();
            return false;
        }
        if (payload.is_object() && !payload.empty() && payload.contains("native_depth_gray8_base64"))
        {
            for (auto it = payload.begin(); it != payload.end(); ++it)
                body[it.key()] = it.value();
            return true;
        }
        outFailureDetail = "Native Z-buffer returned an empty payload.";
        return false;
    }
    catch (const std::exception& ex)
    {
        outFailureDetail = ex.what();
        return false;
    }
    catch (...)
    {
        outFailureDetail = "Native Z-buffer dispatch failed.";
        return false;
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

    bool hasCamera = false;
    NativeCameraSpec cameraSpec;
    std::string camErr;
    if (!TryParseCameraSpec(body, hasCamera, cameraSpec, camErr))
    {
        CRookServer::SendError(res, camErr);
        res.status = 400;
        res.set_header("X-Rook-Vision-Op", "capture_depth");
        return;
    }

    bool requireZBuffer = hasCamera;
    if (body.contains("require_zbuffer"))
    {
        if (!body["require_zbuffer"].is_boolean())
        {
            CRookServer::SendError(res, "require_zbuffer must be a boolean.");
            res.status = 400;
            res.set_header("X-Rook-Vision-Op", "capture_depth");
            return;
        }
        requireZBuffer = hasCamera || body["require_zbuffer"].get<bool>();
    }

    std::string zbufErr;
    const bool zbufOk = TryPopulateNativeZBufferDepth(body, docSn, hasCamera, cameraSpec, zbufErr);
    if (requireZBuffer && !zbufOk)
    {
        nlohmann::json errBody = {
            { "success", false },
            { "code", "depth_zbuffer_unavailable" },
            { "error", zbufErr.empty() ? "Native Z-buffer depth capture failed." : zbufErr }
        };
        res.status = 422;
        res.set_header("X-Rook-Vision-Op", "capture_depth");
        res.set_content(errBody.dump(), "application/json");
        return;
    }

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

bool ResolveDetachedDisplayModeAndAttrs(
    const char* displayModeIdUtf8,
    const CRhinoViewport* pSourceVp,
    const CRhinoViewport* pHostVp,
    ON_UUID& outModeUuid,
    const CDisplayPipelineAttributes*& outAttrs)
{
    outModeUuid = ON_nil_uuid;
    outAttrs = nullptr;

    const bool hasExplicitMode = displayModeIdUtf8 && *displayModeIdUtf8;
    if (hasExplicitMode)
    {
        outModeUuid = ON_UuidFromString(displayModeIdUtf8);
        if (ON_UuidIsNil(outModeUuid))
            return false;

        outAttrs = CRhinoDisplayAttrsMgr::FindDisplayAttrs(outModeUuid);
        return outAttrs != nullptr;
    }

    const CRhinoViewport* pEffectiveSource = pSourceVp ? pSourceVp : pHostVp;
    outModeUuid = pEffectiveSource ? pEffectiveSource->m_v.m_display_mode_id : ON_nil_uuid;
    if (ON_UuidIsNil(outModeUuid))
        outModeUuid = CRhinoDisplayAttrsMgr::ShadedModeId();

    outAttrs = CRhinoDisplayAttrsMgr::FindDisplayAttrs(outModeUuid);
    if (!outAttrs)
    {
        outModeUuid = CRhinoDisplayAttrsMgr::ShadedModeId();
        outAttrs = CRhinoDisplayAttrsMgr::FindDisplayAttrs(outModeUuid);
    }
    return outAttrs != nullptr;
}

std::unique_ptr<CRhinoDisplayPipeline> CreatePipelineForAttrs(const CDisplayPipelineAttributes* pAttrs)
{
    if (!pAttrs)
        return nullptr;

    CRhinoDisplayPipeline* raw = pAttrs->NewDisplayPipeline();
    if (raw)
        return std::unique_ptr<CRhinoDisplayPipeline>(raw);

    if (const ON_ClassId* pClass = pAttrs->Pipeline())
    {
        raw = CreateDisplayPipeline(pClass);
        return std::unique_ptr<CRhinoDisplayPipeline>(raw);
    }

    raw = CRhinoDisplayPipeline::CreateDefaultPipeline();
    return std::unique_ptr<CRhinoDisplayPipeline>(raw);
}

bool ExpandFrustumToAspect(ON_Viewport& vp, double targetAspect)
{
    if (!std::isfinite(targetAspect) || !(targetAspect > 0.0))
        return false;

    double left = 0.0, right = 0.0, bottom = 0.0, top = 0.0, znear = 0.0, zfar = 0.0;
    if (!vp.GetFrustum(&left, &right, &bottom, &top, &znear, &zfar))
        return false;

    const double width = right - left;
    const double height = top - bottom;
    if (!(width > 0.0) || !(height > 0.0))
        return false;

    const double currentAspect = width / height;
    if (targetAspect > currentAspect)
    {
        const double centerX = 0.5 * (left + right);
        const double halfNewW = 0.5 * height * targetAspect;
        left = centerX - halfNewW;
        right = centerX + halfNewW;
    }
    else if (targetAspect < currentAspect)
    {
        const double centerY = 0.5 * (bottom + top);
        const double halfNewH = 0.5 * width / targetAspect;
        bottom = centerY - halfNewH;
        top = centerY + halfNewH;
    }

    return vp.SetFrustum(left, right, bottom, top, znear, zfar);
}

struct ScopedDetachedRgbPipeline
{
    CRhinoViewport& vp;
    std::unique_ptr<CRhinoDisplayPipeline> dp;
    ~ScopedDetachedRgbPipeline()
    {
        vp.AttachPipeline(nullptr);
    }
};

} // namespace Handlers
} // namespace Rook

extern "C" __declspec(dllexport) int RookNative_GetVisibleDocumentBoundingBox(
    unsigned int docSerial,
    double minOut[3],
    double maxOut[3])
{
    if (!RhinoIsMainThread() || !minOut || !maxOut)
        return 0;

    CRhinoDoc* pDoc = (docSerial > 0)
        ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
        : RhinoApp().ActiveDoc();
    if (!pDoc)
        return 0;

    ON_BoundingBox bDoc;
    if (!Rook::Handlers::GetVisibleDocumentBoundingBox(pDoc, bDoc))
        return -1;

    minOut[0] = bDoc.m_min.x;
    minOut[1] = bDoc.m_min.y;
    minOut[2] = bDoc.m_min.z;
    maxOut[0] = bDoc.m_max.x;
    maxOut[1] = bDoc.m_max.y;
    maxOut[2] = bDoc.m_max.z;
    return 1;
}

extern "C" __declspec(dllexport) int RookNative_CaptureDetachedRgb(
    unsigned int docSerial,
    const char* hostViewportIdUtf8,
    const char* displayModeIdUtf8,
    int width,
    int height,
    int projectionKind,
    const double location[3],
    const double direction[3],
    const double up[3],
    const double frustum[6],
    double axialTargetDistance,
    double lensMm,
    const wchar_t* outPngPath,
    double* outClipNear,
    double* outClipFar,
    char* outHashBuf,
    int outHashBufLen)
{
    if (!RhinoIsMainThread() || !location || !direction || !up || !frustum
        || !outPngPath || !*outPngPath || !outClipNear || !outClipFar
        || !outHashBuf || outHashBufLen < 65)
    {
        return 0;
    }
    if (width < 100 || width > 4000 || height < 100 || height > 4000)
        return 0;

    for (int i = 0; i < 3; ++i)
    {
        if (!std::isfinite(location[i]) || !std::isfinite(direction[i]) || !std::isfinite(up[i]))
            return 0;
    }
    for (int i = 0; i < 6; ++i)
    {
        if (!std::isfinite(frustum[i]))
            return 0;
    }
    if (!std::isfinite(axialTargetDistance) || !(axialTargetDistance > 0.0)
        || !std::isfinite(lensMm) || !(lensMm > 0.0)
        || !(frustum[0] < frustum[1]) || !(frustum[2] < frustum[3])
        || !(frustum[4] > 0.0) || !(frustum[4] < frustum[5]))
    {
        return 0;
    }

    try
    {
        CRhinoDoc* pDoc = (docSerial > 0)
            ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
            : RhinoApp().ActiveDoc();
        if (!pDoc)
            return -1;

        CRhinoViewport* pHostVp = nullptr;
        const CRhinoViewport* pSourceVp = nullptr;
        std::string resolvedName;
        std::string resolveErr;
        const std::string hostId = hostViewportIdUtf8 ? hostViewportIdUtf8 : "";
        if (!Rook::Handlers::ResolveDetachedHostContext(pDoc, hostId, pHostVp, pSourceVp, resolvedName, resolveErr) || !pHostVp)
            return -1;

        Rook::Handlers::NativeCameraSpec spec;
        spec.projection = (projectionKind == 1) ? "two_point" : ((projectionKind == 2) ? "parallel" : "perspective");
        for (int i = 0; i < 3; ++i)
        {
            spec.location[i] = location[i];
            spec.direction[i] = direction[i];
            spec.up[i] = up[i];
        }
        for (int i = 0; i < 6; ++i)
            spec.frustum[i] = frustum[i];
        spec.axialTargetDistance = axialTargetDistance;
        spec.lensMm = lensMm;

        ON_Viewport camVp;
        double clipNear = 0.0;
        double clipFar = 0.0;
        std::string camErr;
        if (!Rook::Handlers::ApplyCameraSpecAndClipToViewport(pDoc, camVp, spec, width, height, clipNear, clipFar, camErr))
            return 0;

        const ON_UUID visibilityViewportId = Rook::Handlers::ResolveVisibilityViewportId(pSourceVp, pHostVp);
        if (ON_UuidIsNotNil(visibilityViewportId))
            camVp.ChangeViewportId(visibilityViewportId);

        const std::string expectedHash = Rook::Handlers::ComputeAppliedCameraHash(camVp);
        if (expectedHash.empty())
            return 0;

        CRhinoViewport captureViewport;
        captureViewport.CopyFrom(*pHostVp, false, true);
        if (!captureViewport.ParentView())
            return -1;
        Rook::Handlers::PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
        // Armed before display-attribute lookup and pipeline allocation so any early return clears the borrowed UUID.
        Rook::Handlers::ScopedDetachedViewportId visibilityIdGuard{ captureViewport };

        captureViewport.m_v.m_bLockedProjection = false;
        captureViewport.m_v.m_vp.UnlockCamera();
        captureViewport.m_v.m_vp.UnlockFrustumSymmetry();

        ON_UUID modeUuid = ON_nil_uuid;
        const CDisplayPipelineAttributes* pAttrs = nullptr;
        if (!Rook::Handlers::ResolveDetachedDisplayModeAndAttrs(displayModeIdUtf8, pSourceVp, pHostVp, modeUuid, pAttrs))
            return 0;

        if (!captureViewport.SetDisplayMode(modeUuid))
            return 0;

        std::unique_ptr<CRhinoDisplayPipeline> detachedPipeline = Rook::Handlers::CreatePipelineForAttrs(pAttrs);
        if (!detachedPipeline || !CRhinoDisplayPipeline::IsValidPipelinePointer(detachedPipeline.get()))
            return 0;

        captureViewport.AttachPipeline(detachedPipeline.get());
        Rook::Handlers::ScopedDetachedRgbPipeline pipelineGuard{ captureViewport, std::move(detachedPipeline) };

        captureViewport.SetScreenSize(width, height, false);
        if (!captureViewport.SetVP(camVp, FALSE, FALSE))
            return 0;
        Rook::Handlers::PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);

        CRhinoDib dib;
        if (!dib.CreateDib(width, height, 24, true))
            return 0;

        if (!pipelineGuard.dp || !pipelineGuard.dp->DrawToDib(dib, width, height, *pAttrs))
            return 0;

        if (dib.Width() != width || dib.Height() != height)
            return 0;

        double actualNear = clipNear;
        double actualFar = clipFar;
        captureViewport.VP().GetFrustum(nullptr, nullptr, nullptr, nullptr, &actualNear, &actualFar);
        const std::string actualHash = Rook::Handlers::ComputeAppliedCameraHash(captureViewport.VP());
        if (actualHash.empty() || actualHash != expectedHash)
            return 0;
        if (actualHash.size() + 1 > static_cast<size_t>(outHashBufLen))
            return 0;

        if (!dib.WriteToFile(outPngPath))
            return 0;

        *outClipNear = actualNear;
        *outClipFar = actualFar;
        std::memcpy(outHashBuf, actualHash.c_str(), actualHash.size() + 1);
        return 1;
    }
    catch (...)
    {
        return 0;
    }
}

extern "C" __declspec(dllexport) int RookNative_CaptureViewportWithDisplayMode(
    unsigned int docSerial,
    const char* hostViewportIdUtf8,
    const char* displayModeIdUtf8,
    int width,
    int height,
    int expandFrustumToAspect,
    const wchar_t* outPngPath)
{
    if (!RhinoIsMainThread() || !outPngPath || !*outPngPath)
        return 0;
    if (width < 100 || width > 4000 || height < 100 || height > 4000)
        return 0;

    try
    {
        CRhinoDoc* pDoc = (docSerial > 0)
            ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
            : RhinoApp().ActiveDoc();
        if (!pDoc)
            return -1;

        CRhinoViewport* pHostVp = nullptr;
        const CRhinoViewport* pSourceVp = nullptr;
        std::string resolvedName;
        std::string resolveErr;
        const std::string hostId = hostViewportIdUtf8 ? hostViewportIdUtf8 : "";
        if (!Rook::Handlers::ResolveDetachedHostContext(pDoc, hostId, pHostVp, pSourceVp, resolvedName, resolveErr) || !pHostVp)
            return -1;

        const CRhinoViewport* pEffectiveSource = pSourceVp ? pSourceVp : pHostVp;
        const ON_UUID visibilityViewportId = Rook::Handlers::ResolveVisibilityViewportId(pSourceVp, pHostVp);

        CRhinoViewport captureViewport;
        captureViewport.CopyFrom(*pHostVp, false, true);
        if (!captureViewport.ParentView())
            return -1;
        Rook::Handlers::PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);
        // Armed before display-attribute lookup and pipeline allocation so any early return clears the borrowed UUID.
        Rook::Handlers::ScopedDetachedViewportId visibilityIdGuard{ captureViewport };

        captureViewport.m_v.m_bLockedProjection = false;
        captureViewport.m_v.m_vp.UnlockCamera();
        captureViewport.m_v.m_vp.UnlockFrustumSymmetry();

        ON_UUID modeUuid = ON_nil_uuid;
        const CDisplayPipelineAttributes* pAttrs = nullptr;
        if (!Rook::Handlers::ResolveDetachedDisplayModeAndAttrs(displayModeIdUtf8, pSourceVp, pHostVp, modeUuid, pAttrs))
            return 0;

        if (!captureViewport.SetDisplayMode(modeUuid))
            return 0;

        std::unique_ptr<CRhinoDisplayPipeline> detachedPipeline = Rook::Handlers::CreatePipelineForAttrs(pAttrs);
        if (!detachedPipeline || !CRhinoDisplayPipeline::IsValidPipelinePointer(detachedPipeline.get()))
            return 0;

        captureViewport.AttachPipeline(detachedPipeline.get());
        Rook::Handlers::ScopedDetachedRgbPipeline pipelineGuard{ captureViewport, std::move(detachedPipeline) };

        ON_Viewport vp = pEffectiveSource->VP();
        if (ON_UuidIsNotNil(visibilityViewportId))
            vp.ChangeViewportId(visibilityViewportId);

        captureViewport.SetScreenSize(width, height, false);
        if (!vp.SetScreenPort(0, width, height, 0, 0, 1))
            return 0;

        const double targetAspect = static_cast<double>(width) / static_cast<double>(height);
        if (expandFrustumToAspect != 0)
        {
            if (!Rook::Handlers::ExpandFrustumToAspect(vp, targetAspect))
                return 0;
        }
        else
        {
            if (!vp.SetFrustumAspect(targetAspect))
                return 0;
        }

        if (!captureViewport.SetVP(vp, FALSE, FALSE))
            return 0;
        Rook::Handlers::PreserveSourceVisibilityContext(captureViewport, visibilityViewportId);

        CRhinoDib dib;
        if (!dib.CreateDib(width, height, 24, true))
            return 0;

        if (!pipelineGuard.dp || !pipelineGuard.dp->DrawToDib(dib, width, height, *pAttrs))
            return 0;

        if (dib.Width() != width || dib.Height() != height)
            return 0;

        if (!dib.WriteToFile(outPngPath))
            return 0;

        return 1;
    }
    catch (...)
    {
        return 0;
    }
}
