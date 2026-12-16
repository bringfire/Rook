// GrasshopperProxyHandler.cpp
//
// Grasshopper routes are executed through a managed callback bridge that is
// registered from Rhino's real managed runtime. The legacy managed HTTP proxy
// remains only for non-GH compatibility paths still being retired.

#include "stdafx.h"
#include "Handlers/GrasshopperBridgeAbiValidation.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/RouteDiagnostics.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/WriteResult.h"
#include "Models/DocumentHelpers.h"
#include "RookServer.h"
#include "Threading/MainThreadDispatcher.h"

#include <cctype>
#include <cerrno>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <limits>
#include <sstream>
#include <winhttp.h>

#pragma comment(lib, "winhttp.lib")

namespace fs = std::filesystem;

namespace Rook {
namespace Handlers {

namespace {

ON_3dVector GetMake2dViewDirection(const std::string& viewName)
{
    if (IEquals(viewName, "top")) return -ON_3dVector::ZAxis;
    if (IEquals(viewName, "bottom")) return ON_3dVector::ZAxis;
    if (IEquals(viewName, "front")) return -ON_3dVector::YAxis;
    if (IEquals(viewName, "back")) return ON_3dVector::YAxis;
    if (IEquals(viewName, "left")) return ON_3dVector::XAxis;
    if (IEquals(viewName, "right")) return -ON_3dVector::XAxis;
    if (IEquals(viewName, "perspective")) return ON_3dVector(-1.0, -1.0, -1.0);
    return -ON_3dVector::YAxis;
}

ON_3dVector GetMake2dUpDirection(const std::string& viewName)
{
    if (IEquals(viewName, "top")) return ON_3dVector::YAxis;
    if (IEquals(viewName, "bottom")) return -ON_3dVector::YAxis;
    return ON_3dVector::ZAxis;
}

int EnsureMake2dLayer(CRhinoDoc* pDoc, const std::string& layerName)
{
    int layerIdx = FindLayerIndex(pDoc, layerName);
    if (layerIdx >= 0)
        return layerIdx;

    ON_Layer layer;
    layer.SetName(Utf8ToWide(layerName));
    return pDoc->m_layer_table.AddLayer(layer);
}

int EnsureMake2dHiddenLayer(CRhinoDoc* pDoc, int parentLayerIdx)
{
    if (parentLayerIdx < 0)
        return -1;

    std::string parentName = WideToUtf8(pDoc->m_layer_table[parentLayerIdx].Name());
    const std::string hiddenLayerPath = parentName + "::Hidden";
    int layerIdx = FindLayerIndex(pDoc, hiddenLayerPath);
    if (layerIdx >= 0)
        return layerIdx;

    ON_Layer hiddenLayer;
    hiddenLayer.SetName(L"Hidden");
    hiddenLayer.SetParentLayerId(pDoc->m_layer_table[parentLayerIdx].Id());
    hiddenLayer.SetColor(ON_Color(128, 128, 128));
    return pDoc->m_layer_table.AddLayer(hiddenLayer);
}

constexpr auto kDiscoveryFolderName = "rook";
constexpr uint32_t kGhBridgeAbiVersion = 19;

using GhBridgeCallbackFn = int(__stdcall*)(
    const char* request_json_utf8,
    int32_t request_json_length,
    char* response_json_utf8,
    int32_t response_json_capacity,
    int32_t* response_json_length,
    int32_t* http_status_code);

struct GhBridgeRegistration
{
    uint32_t struct_size = sizeof(GhBridgeRegistration);
    uint32_t version = kGhBridgeAbiVersion;
    GhBridgeCallbackFn gh_status = nullptr;
    GhBridgeCallbackFn gh_document = nullptr;
    GhBridgeCallbackFn gh_query = nullptr;
    GhBridgeCallbackFn gh_selection = nullptr;
    GhBridgeCallbackFn gh_categories = nullptr;
    GhBridgeCallbackFn gh_library = nullptr;
    GhBridgeCallbackFn gh_get_value = nullptr;
    GhBridgeCallbackFn gh_connections = nullptr;
    GhBridgeCallbackFn gh_groups = nullptr;
    GhBridgeCallbackFn gh_component = nullptr;
    GhBridgeCallbackFn gh_inspect_output = nullptr;
    GhBridgeCallbackFn gh_errors = nullptr;
    GhBridgeCallbackFn gh_get_reference = nullptr;
    GhBridgeCallbackFn gh_set_script = nullptr;
    GhBridgeCallbackFn gh_preview = nullptr;
    GhBridgeCallbackFn gh_clear = nullptr;
    GhBridgeCallbackFn gh_open_document = nullptr;
    GhBridgeCallbackFn gh_new_document = nullptr;
    GhBridgeCallbackFn gh_set_reference = nullptr;
    GhBridgeCallbackFn gh_clear_reference = nullptr;
    GhBridgeCallbackFn gh_move = nullptr;
    GhBridgeCallbackFn gh_group = nullptr;
    GhBridgeCallbackFn gh_group_resize = nullptr;
    GhBridgeCallbackFn gh_cluster = nullptr;
    GhBridgeCallbackFn gh_explore_selection = nullptr;
    GhBridgeCallbackFn gh_explore_cluster = nullptr;
    GhBridgeCallbackFn gh_batch_component_info = nullptr;
    GhBridgeCallbackFn gh_create_component = nullptr;
    GhBridgeCallbackFn gh_create_slider = nullptr;
    GhBridgeCallbackFn gh_create_panel = nullptr;
    GhBridgeCallbackFn gh_connect = nullptr;
    GhBridgeCallbackFn gh_disconnect = nullptr;
    GhBridgeCallbackFn gh_set_value = nullptr;
    GhBridgeCallbackFn gh_delete = nullptr;
    GhBridgeCallbackFn gh_solve = nullptr;
    // Canvas Graph Protocol
    GhBridgeCallbackFn gh_snapshot = nullptr;
    GhBridgeCallbackFn gh_edit = nullptr;
    GhBridgeCallbackFn gh_undo = nullptr;
    GhBridgeCallbackFn gh_canvas_focus = nullptr;
    GhBridgeCallbackFn gh_canvas_zoom = nullptr;
    GhBridgeCallbackFn gh_canvas_image = nullptr;
    GhBridgeCallbackFn gh_make2d = nullptr;
    GhBridgeCallbackFn gumball_extrude = nullptr;
    GhBridgeCallbackFn gumball_cut = nullptr;
    GhBridgeCallbackFn gumball_settings = nullptr;
    GhBridgeCallbackFn block_set_layers = nullptr;
    GhBridgeCallbackFn block_set_materials = nullptr;
    GhBridgeCallbackFn block_set_instance_properties = nullptr;
    GhBridgeCallbackFn block_set_instance_visibility = nullptr;
    GhBridgeCallbackFn block_transform_instance = nullptr;
    GhBridgeCallbackFn block_array_instances = nullptr;
    GhBridgeCallbackFn block_set_object_colors = nullptr;
    GhBridgeCallbackFn block_set_object_names = nullptr;
    GhBridgeCallbackFn block_set_object_user_strings = nullptr;
    GhBridgeCallbackFn block_find_instances = nullptr;
    GhBridgeCallbackFn block_user_strings = nullptr;
    GhBridgeCallbackFn block_objects_detailed = nullptr;
    GhBridgeCallbackFn block_replace_object_geometry = nullptr;
    GhBridgeCallbackFn block_transform_object = nullptr;
    GhBridgeCallbackFn create_geometry = nullptr;
    GhBridgeCallbackFn uv_planar = nullptr;
    GhBridgeCallbackFn game_export_prepare = nullptr;
    GhBridgeCallbackFn gh_script_params = nullptr;
    GhBridgeCallbackFn gh_bake_output = nullptr;
    // ABI v8: batch block operations
    GhBridgeCallbackFn block_set_layers_batch = nullptr;
    // ABI v9: more batch block operations
    GhBridgeCallbackFn block_set_materials_batch = nullptr;
    GhBridgeCallbackFn block_set_object_colors_batch = nullptr;
    GhBridgeCallbackFn block_set_object_user_strings_batch = nullptr;
    GhBridgeCallbackFn block_set_object_names_batch = nullptr;
    // ABI v10: batch block-instance transform
    GhBridgeCallbackFn block_transform_instance_batch = nullptr;
    // ABI v11: batch replace-object-geometry
    GhBridgeCallbackFn block_replace_object_geometry_batch = nullptr;
    // ABI v12: batch transform-object
    GhBridgeCallbackFn block_transform_object_batch = nullptr;
    // ABI v13: Tier 3 viewport capture (SDK-backed, managed-side)
    GhBridgeCallbackFn viewport_capture_tier3 = nullptr;
    // ABI v14: Vision domain (single generic dispatch; op carried in
    // request JSON). Keeps VisionHandler.cs as the single validation
    // boundary and avoids one callback slot per route for future PRs.
    GhBridgeCallbackFn vision_dispatch = nullptr;
    // ABI v17: CanvasDirector domain (single generic dispatch; op carried in
    // request JSON). Native /director/canvas/* remains the public surface.
    GhBridgeCallbackFn canvas_director_dispatch = nullptr;
    // ABI v15: BIM domain (single generic dispatch; op carried in
    // request JSON). Native /bim/* remains the only public HTTP surface.
    GhBridgeCallbackFn bim_dispatch = nullptr;
    // ABI v16: Reconstruction domain (single generic dispatch; op carried
    // in request JSON). Native /reconstruction/* remains public surface.
    GhBridgeCallbackFn reconstruction_dispatch = nullptr;
    // ABI v18: solve-readiness status and bounded off-UI wait.
    GhBridgeCallbackFn gh_solve_readiness = nullptr;
    GhBridgeCallbackFn gh_wait_for_solve_readiness = nullptr;
    // ABI v19: CAD domain (single generic dispatch; op carried in
    // request JSON). Native /cad/* remains the only public HTTP surface.
    GhBridgeCallbackFn cad_dispatch = nullptr;
};

#ifdef _WIN64
static_assert(sizeof(GhBridgeRegistration) == 648, "Expected ABI v19 x64 GhBridgeRegistration layout");
#endif

enum class BridgeInvokeResult
{
    Completed,
    Unavailable,
    Failed,
};

struct ProxyDiagnosticContext
{
    std::string route;
    std::string operation;
};

std::mutex g_ghBridgeMutex;
GhBridgeRegistration g_ghBridgeRegistration;

constexpr uint32_t kGh2BridgeAbiVersion = 1;
constexpr size_t kGh2MaxRequestBytes = 2u * 1024u * 1024u;

// Exact x64 ABI layout: offset 0 = struct_size (4B), offset 4 = version (4B),
// offset 8 = gh2_dispatch (8B), total = 16B.
struct Gh2BridgeRegistration
{
    uint32_t struct_size = sizeof(Gh2BridgeRegistration);
    uint32_t version = kGh2BridgeAbiVersion;
    GhBridgeCallbackFn gh2_dispatch = nullptr;
};
static_assert(sizeof(Gh2BridgeRegistration) == 16, "x64 Gh2BridgeRegistration size mismatch");

std::mutex g_gh2BridgeMutex;
std::condition_variable g_gh2BridgeDrainCv;
Gh2BridgeRegistration g_gh2BridgeRegistration;
int g_gh2InFlight = 0;
bool g_gh2BridgeRetiring = false;

class Gh2InFlightScope
{
public:
    Gh2InFlightScope()
    {
        std::lock_guard<std::mutex> lock(g_gh2BridgeMutex);
        if (!g_gh2BridgeRetiring
            && g_gh2BridgeRegistration.version == kGh2BridgeAbiVersion
            && g_gh2BridgeRegistration.gh2_dispatch != nullptr)
        {
            m_callback = g_gh2BridgeRegistration.gh2_dispatch;
            ++g_gh2InFlight;
        }
    }

    ~Gh2InFlightScope()
    {
        if (m_callback != nullptr)
        {
            std::lock_guard<std::mutex> lock(g_gh2BridgeMutex);
            --g_gh2InFlight;
            if (g_gh2InFlight <= 0)
            {
                g_gh2InFlight = 0;
                g_gh2BridgeRetiring = false;
                g_gh2BridgeDrainCv.notify_all();
            }
        }
    }

    Gh2InFlightScope(const Gh2InFlightScope&) = delete;
    Gh2InFlightScope& operator=(const Gh2InFlightScope&) = delete;

    GhBridgeCallbackFn Callback() const noexcept { return m_callback; }

private:
    GhBridgeCallbackFn m_callback = nullptr;
};

void ProxyManagedRequest(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    bool isPost,
    const ProxyDiagnosticContext* diagnosticContext = nullptr);

void SendProxyFailure(
    httplib::Response& res,
    int status,
    const std::string& message,
    const nlohmann::json* diagnostic = nullptr);

GhBridgeRegistration GetGhBridgeRegistrationSnapshot()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration;
}

std::string BuildRequestJson(const httplib::Request& req)
{
    if (!req.body.empty())
    {
        return req.body;
    }

    nlohmann::json body = nlohmann::json::object();
    for (const auto& param : req.params)
    {
        if (param.first == "documentSerialNumber" && !param.second.empty())
        {
            bool allDigits = true;
            for (unsigned char ch : param.second)
            {
                if (!std::isdigit(ch))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
            {
                errno = 0;
                char* endPtr = nullptr;
                unsigned long long val = std::strtoull(param.second.c_str(), &endPtr, 10);
                if (errno == 0 && endPtr == param.second.c_str() + param.second.size() &&
                    val > 0 && val <= (std::numeric_limits<unsigned int>::max)())
                {
                    body[param.first] = static_cast<unsigned int>(val);
                    continue;
                }
            }
        }
        body[param.first] = param.second;
    }

    return body.dump();
}

bool HasGrasshopperCoreRegistrationLocked(const GhBridgeRegistration& registration)
{
    return registration.version == kGhBridgeAbiVersion
        && registration.gh_status != nullptr
        && registration.gh_document != nullptr
        && registration.gh_query != nullptr
        && registration.gh_selection != nullptr
        && registration.gh_categories != nullptr
        && registration.gh_library != nullptr
        && registration.gh_get_value != nullptr
        && registration.gh_connections != nullptr
        && registration.gh_groups != nullptr
        && registration.gh_component != nullptr
        && registration.gh_inspect_output != nullptr
        && registration.gh_errors != nullptr
        && registration.gh_get_reference != nullptr
        && registration.gh_set_script != nullptr
        && registration.gh_preview != nullptr
        && registration.gh_clear != nullptr
        && registration.gh_open_document != nullptr
        && registration.gh_new_document != nullptr
        && registration.gh_set_reference != nullptr
        && registration.gh_clear_reference != nullptr
        && registration.gh_move != nullptr
        && registration.gh_group != nullptr
        && registration.gh_group_resize != nullptr
        && registration.gh_cluster != nullptr
        && registration.gh_explore_selection != nullptr
        && registration.gh_explore_cluster != nullptr
        && registration.gh_batch_component_info != nullptr
        && registration.gh_create_component != nullptr
        && registration.gh_create_slider != nullptr
        && registration.gh_create_panel != nullptr
        && registration.gh_connect != nullptr
        && registration.gh_disconnect != nullptr
        && registration.gh_set_value != nullptr
        && registration.gh_delete != nullptr
        && registration.gh_solve != nullptr
        && registration.gh_bake_output != nullptr
        && registration.gh_solve_readiness != nullptr
        && registration.gh_wait_for_solve_readiness != nullptr;
}

bool HasBlockDefinitionMutationRegistrationLocked(const GhBridgeRegistration& registration)
{
    return registration.version == kGhBridgeAbiVersion
        && registration.block_set_layers != nullptr
        && registration.block_set_materials != nullptr
        && registration.block_set_object_colors != nullptr
        && registration.block_set_object_names != nullptr
        && registration.block_set_object_user_strings != nullptr
        && registration.block_replace_object_geometry != nullptr
        && registration.block_transform_object != nullptr;
}

bool HasGhBridgeRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    const auto& registration = g_ghBridgeRegistration;
    return HasGrasshopperCoreRegistrationLocked(registration)
        && registration.vision_dispatch != nullptr
        && registration.bim_dispatch != nullptr;
}

std::string GetManagedDiscoveryPath()
{
    const DWORD pid = ::GetCurrentProcessId();
    const fs::path discoveryFolder = fs::temp_directory_path() / kDiscoveryFolderName;
    const fs::path companionPath = discoveryFolder / ("companion-" + std::to_string(pid) + ".json");
    if (fs::exists(companionPath))
    {
        return companionPath.string();
    }

    return (discoveryFolder / ("instance-" + std::to_string(pid) + ".json")).string();
}

bool TryGetManagedPort(int& port, std::string& host, std::string& error)
{
    try
    {
        const std::string discoveryPath = GetManagedDiscoveryPath();
        if (!fs::exists(discoveryPath))
        {
            error = "Managed Grasshopper bridge is unavailable for this Rhino process. "
                "Expected discovery file at " + discoveryPath + ".";
            return false;
        }

        std::ifstream file(discoveryPath);
        if (!file.is_open())
        {
            error = "Failed to open managed Grasshopper discovery file: " + discoveryPath;
            return false;
        }

        nlohmann::json info;
        file >> info;

        if (!info.contains("port") || !info["port"].is_number_integer())
        {
            error = "Managed Grasshopper discovery file does not contain a valid port.";
            return false;
        }

        port = info["port"].get<int>();
        host = info.value("host", "127.0.0.1");
        return true;
    }
    catch (const std::exception& ex)
    {
        error = ex.what();
        return false;
    }
}

BridgeInvokeResult TryInvokeRegisteredCallback(
    GhBridgeCallbackFn callback,
    const httplib::Request& req,
    httplib::Response& res,
    std::string& error)
{
    if (!callback)
    {
        return BridgeInvokeResult::Unavailable;
    }

    const std::string requestJson = BuildRequestJson(req);
    std::vector<char> responseBuffer(1024 * 1024, '\0');
    int32_t responseLength = 0;
    int32_t statusCode = 0;

    const int rc = callback(
        requestJson.c_str(),
        static_cast<int32_t>(requestJson.size()),
        responseBuffer.data(),
        static_cast<int32_t>(responseBuffer.size()),
        &responseLength,
        &statusCode);

    if (rc != 0)
    {
        std::ostringstream message;
        message << "Managed GH callback invocation failed (" << rc << ").";
        error = message.str();
        return BridgeInvokeResult::Failed;
    }

    if (responseLength < 0 || responseLength > static_cast<int32_t>(responseBuffer.size()))
    {
        error = "Managed GH callback returned an invalid response length.";
        return BridgeInvokeResult::Failed;
    }

    res.status = statusCode == 0 ? 200 : statusCode;
    res.set_content(
        std::string(responseBuffer.data(), responseBuffer.data() + responseLength),
        "application/json");
    return BridgeInvokeResult::Completed;
}

BridgeInvokeResult TryInvokeRegisteredCallbackWithBody(
    GhBridgeCallbackFn callback,
    const std::string& requestJson,
    std::string& responseJson,
    int& outStatusCode,
    std::string& error)
{
    if (!callback)
    {
        return BridgeInvokeResult::Unavailable;
    }

    std::vector<char> responseBuffer(1024 * 1024, '\0');
    int32_t responseLength = 0;
    int32_t statusCode = 0;

    const int rc = callback(
        requestJson.c_str(),
        static_cast<int32_t>(requestJson.size()),
        responseBuffer.data(),
        static_cast<int32_t>(responseBuffer.size()),
        &responseLength,
        &statusCode);

    if (rc != 0)
    {
        std::ostringstream message;
        message << "Managed GH callback invocation failed (" << rc << ").";
        error = message.str();
        return BridgeInvokeResult::Failed;
    }

    if (responseLength < 0 || responseLength > static_cast<int32_t>(responseBuffer.size()))
    {
        error = "Managed GH callback returned an invalid response length.";
        return BridgeInvokeResult::Failed;
    }

    responseJson.assign(responseBuffer.data(), responseBuffer.data() + responseLength);
    outStatusCode = statusCode == 0 ? 200 : statusCode;
    return BridgeInvokeResult::Completed;
}

void DispatchGrasshopperRoute(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    GhBridgeCallbackFn callback)
{
    std::string error;
    const auto result = TryInvokeRegisteredCallback(callback, req, res, error);
    if (result == BridgeInvokeResult::Completed)
    {
        res.set_header("X-Rook-Gh-Bridge", "callback");
        return;
    }

    if (result == BridgeInvokeResult::Failed)
    {
        RhinoApp().Print(L"RookNative: GH callback bridge failed for %hs. %hs\n",
            path.c_str(),
            error.c_str());
        SendProxyFailure(res, 500, error);
        res.set_header("X-Rook-Gh-Bridge", "callback");
        return;
    }

    SendProxyFailure(
        res,
        503,
        "Native Grasshopper callback bridge is not registered for this Rhino process.");
    res.set_header("X-Rook-Gh-Bridge", "unavailable");
}

void SendProxyFailure(
    httplib::Response& res,
    int status,
    const std::string& message,
    const nlohmann::json* diagnostic)
{
    if (diagnostic != nullptr)
    {
        CRookServer::SendErrorWithDiagnostic(res, message, *diagnostic);
        res.status = status;
        return;
    }

    nlohmann::json envelope;
    envelope["success"] = false;
    envelope["data"] = message;

    res.status = status;
    res.set_content(envelope.dump(), "application/json");
}

void CopyManagedResponse(const httplib::Result& result, httplib::Response& res)
{
    if (!result)
    {
        SendProxyFailure(res, 502, "Managed Grasshopper bridge request failed before a response was received.");
        return;
    }

    const auto contentType = result->get_header_value("Content-Type");
    res.set_content(
        result->body,
        contentType.empty() ? "application/json" : contentType.c_str());
    res.status = result->status;
}

std::wstring Utf8ToWide(const std::string& input)
{
    if (input.empty())
    {
        return std::wstring();
    }

    const int size = ::MultiByteToWideChar(CP_UTF8, 0, input.c_str(), -1, nullptr, 0);
    if (size <= 0)
    {
        return std::wstring();
    }

    std::wstring result(size - 1, L'\0');
    ::MultiByteToWideChar(CP_UTF8, 0, input.c_str(), -1, result.data(), size);
    return result;
}

std::string WideToUtf8(const std::wstring& input)
{
    if (input.empty())
    {
        return std::string();
    }

    const int size = ::WideCharToMultiByte(CP_UTF8, 0, input.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (size <= 0)
    {
        return std::string();
    }

    std::string result(size - 1, '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, input.c_str(), -1, result.data(), size, nullptr, nullptr);
    return result;
}

std::string UrlEncode(const std::string& input)
{
    std::ostringstream encoded;
    encoded.fill('0');
    encoded << std::hex << std::uppercase;

    for (unsigned char ch : input)
    {
        if ((ch >= 'A' && ch <= 'Z') ||
            (ch >= 'a' && ch <= 'z') ||
            (ch >= '0' && ch <= '9') ||
            ch == '-' || ch == '_' || ch == '.' || ch == '~')
        {
            encoded << ch;
        }
        else
        {
            encoded << '%' << std::setw(2) << static_cast<int>(ch);
        }
    }

    return encoded.str();
}

std::string BuildTarget(const std::string& path, const httplib::Request& req, bool isPost)
{
    if (isPost || req.params.empty())
    {
        return path;
    }

    std::ostringstream target;
    target << path << '?';

    bool first = true;
    for (const auto& param : req.params)
    {
        if (!first)
        {
            target << '&';
        }

        first = false;
        target << UrlEncode(param.first) << '=' << UrlEncode(param.second);
    }

    return target.str();
}

std::string FormatWinHttpError(const char* step, DWORD errorCode)
{
    std::ostringstream message;
    message << step << " failed (WinHTTP " << errorCode << ")";

    LPWSTR buffer = nullptr;
    const DWORD flags = FORMAT_MESSAGE_ALLOCATE_BUFFER |
        FORMAT_MESSAGE_FROM_SYSTEM |
        FORMAT_MESSAGE_IGNORE_INSERTS;
    const DWORD size = ::FormatMessageW(
        flags,
        nullptr,
        errorCode,
        0,
        reinterpret_cast<LPWSTR>(&buffer),
        0,
        nullptr);

    if (size != 0 && buffer != nullptr)
    {
        std::wstring text(buffer, size);
        ::LocalFree(buffer);

        while (!text.empty() && (text.back() == L'\r' || text.back() == L'\n'))
        {
            text.pop_back();
        }

        const auto utf8 = WideToUtf8(text);
        if (!utf8.empty())
        {
            message << ": " << utf8;
        }
    }

    return message.str();
}

bool QueryResponseHeaderString(HINTERNET request, DWORD infoLevel, std::string& value)
{
    DWORD size = 0;
    if (::WinHttpQueryHeaders(request, infoLevel, WINHTTP_HEADER_NAME_BY_INDEX, nullptr, &size, WINHTTP_NO_HEADER_INDEX))
    {
        return false;
    }

    const DWORD error = ::GetLastError();
    if (error != ERROR_INSUFFICIENT_BUFFER || size == 0)
    {
        return false;
    }

    std::wstring buffer(size / sizeof(wchar_t), L'\0');
    if (!::WinHttpQueryHeaders(
        request,
        infoLevel,
        WINHTTP_HEADER_NAME_BY_INDEX,
        buffer.data(),
        &size,
        WINHTTP_NO_HEADER_INDEX))
    {
        return false;
    }

    if (!buffer.empty() && buffer.back() == L'\0')
    {
        buffer.pop_back();
    }

    value = WideToUtf8(buffer);
    return true;
}

bool QueryResponseStatusCode(HINTERNET request, int& statusCode)
{
    DWORD size = sizeof(DWORD);
    DWORD status = 0;
    if (!::WinHttpQueryHeaders(
        request,
        WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
        WINHTTP_HEADER_NAME_BY_INDEX,
        &status,
        &size,
        WINHTTP_NO_HEADER_INDEX))
    {
        return false;
    }

    statusCode = static_cast<int>(status);
    return true;
}

bool TryForwardGrasshopperRequest(
    int managedPort,
    const std::string& managedHost,
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    bool isPost,
    std::string& error)
{
    const std::wstring target = Utf8ToWide(BuildTarget(path, req, isPost));
    if (target.empty())
    {
        error = "Failed to build proxied Grasshopper target URL.";
        return false;
    }

    HINTERNET session = ::WinHttpOpen(
        L"RookNative/1.0",
        WINHTTP_ACCESS_TYPE_NO_PROXY,
        WINHTTP_NO_PROXY_NAME,
        WINHTTP_NO_PROXY_BYPASS,
        0);
    if (!session)
    {
        error = FormatWinHttpError("WinHttpOpen", ::GetLastError());
        return false;
    }

    HINTERNET connection = nullptr;
    HINTERNET request = nullptr;

    auto closeHandles = [&]() {
        if (request) ::WinHttpCloseHandle(request);
        if (connection) ::WinHttpCloseHandle(connection);
        if (session) ::WinHttpCloseHandle(session);
    };

    const std::wstring wideHost = Utf8ToWide(managedHost);
    if (wideHost.empty())
    {
        error = "Failed to convert managed plugin host to wide string.";
        closeHandles();
        return false;
    }
    connection = ::WinHttpConnect(session, wideHost.c_str(), static_cast<INTERNET_PORT>(managedPort), 0);
    if (!connection)
    {
        error = FormatWinHttpError("WinHttpConnect", ::GetLastError());
        closeHandles();
        return false;
    }

    request = ::WinHttpOpenRequest(
        connection,
        isPost ? L"POST" : L"GET",
        target.c_str(),
        nullptr,
        WINHTTP_NO_REFERER,
        WINHTTP_DEFAULT_ACCEPT_TYPES,
        0);
    if (!request)
    {
        error = FormatWinHttpError("WinHttpOpenRequest", ::GetLastError());
        closeHandles();
        return false;
    }

    ::WinHttpSetTimeouts(request, 2000, 2000, 30000, 120000);

    std::wstring headerBlock = L"Accept: application/json\r\n";
    if (isPost)
    {
        const auto contentType = req.get_header_value("Content-Type");
        headerBlock += L"Content-Type: ";
        headerBlock += Utf8ToWide(contentType.empty() ? "application/json" : contentType);
        headerBlock += L"\r\n";
    }

    LPVOID optionalBody = WINHTTP_NO_REQUEST_DATA;
    DWORD optionalBodyLength = 0;
    if (isPost && !req.body.empty())
    {
        optionalBody = const_cast<char*>(req.body.data());
        optionalBodyLength = static_cast<DWORD>(req.body.size());
    }

    if (!::WinHttpSendRequest(
        request,
        headerBlock.c_str(),
        static_cast<DWORD>(headerBlock.length()),
        optionalBody,
        optionalBodyLength,
        optionalBodyLength,
        0))
    {
        error = FormatWinHttpError("WinHttpSendRequest", ::GetLastError());
        closeHandles();
        return false;
    }

    if (!::WinHttpReceiveResponse(request, nullptr))
    {
        error = FormatWinHttpError("WinHttpReceiveResponse", ::GetLastError());
        closeHandles();
        return false;
    }

    int statusCode = 0;
    if (!QueryResponseStatusCode(request, statusCode))
    {
        error = FormatWinHttpError("WinHttpQueryHeaders(status)", ::GetLastError());
        closeHandles();
        return false;
    }

    std::string contentType;
    QueryResponseHeaderString(request, WINHTTP_QUERY_CONTENT_TYPE, contentType);

    std::string responseBody;
    for (;;)
    {
        DWORD available = 0;
        if (!::WinHttpQueryDataAvailable(request, &available))
        {
            error = FormatWinHttpError("WinHttpQueryDataAvailable", ::GetLastError());
            closeHandles();
            return false;
        }

        if (available == 0)
        {
            break;
        }

        std::string chunk(available, '\0');
        DWORD downloaded = 0;
        if (!::WinHttpReadData(request, chunk.data(), available, &downloaded))
        {
            error = FormatWinHttpError("WinHttpReadData", ::GetLastError());
            closeHandles();
            return false;
        }

        chunk.resize(downloaded);
        responseBody += chunk;
    }

    res.status = statusCode;
    res.set_content(responseBody, contentType.empty() ? "application/json" : contentType.c_str());
    closeHandles();
    return true;
}

nlohmann::json BuildProxyUnavailableDiagnostic(const ProxyDiagnosticContext& context)
{
    return Rook::Diagnostics::BuildBlockMutationManagedProxyUnavailable(
        context.route,
        context.operation);
}

nlohmann::json BuildProxyForwardFailedDiagnostic(const ProxyDiagnosticContext& context)
{
    return Rook::Diagnostics::BuildBlockMutationManagedProxyForwardFailed(
        context.route,
        context.operation);
}

void ProxyManagedRequest(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    bool isPost,
    const ProxyDiagnosticContext* diagnosticContext)
{
    int managedPort = 0;
    std::string managedHost = "127.0.0.1";
    std::string error;
    if (!TryGetManagedPort(managedPort, managedHost, error))
    {
        if (diagnosticContext != nullptr)
        {
            const auto diagnostic = BuildProxyUnavailableDiagnostic(*diagnosticContext);
            SendProxyFailure(res, 503, error, &diagnostic);
            return;
        }

        SendProxyFailure(res, 503, error);
        return;
    }

    if (!TryForwardGrasshopperRequest(managedPort, managedHost, req, res, path, isPost, error))
    {
        if (diagnosticContext != nullptr)
        {
            const auto diagnostic = BuildProxyForwardFailedDiagnostic(*diagnosticContext);
            SendProxyFailure(res, 502, error, &diagnostic);
            return;
        }

        SendProxyFailure(res, 502, error);
    }
}

} // namespace

extern "C" __declspec(dllexport) int __stdcall RookRegisterGhBridge(const GhBridgeRegistration* registration)
{
    const bool registrationIsNull = registration == nullptr;
    const int validation = Rook::Handlers::Detail::ValidateGhBridgeRegistration(
        registrationIsNull,
        registrationIsNull ? 0 : registration->version,
        registrationIsNull ? 0 : registration->struct_size,
        kGhBridgeAbiVersion,
        static_cast<uint32_t>(sizeof(GhBridgeRegistration)));
    if (validation != 0)
        return validation;

    {
        std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
        g_ghBridgeRegistration = *registration;
    }
    CRookServer::Instance().RefreshDiscoveryFile();
    return 0;
}

extern "C" __declspec(dllexport) void __stdcall RookClearGhBridge()
{
    {
        std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
        g_ghBridgeRegistration = GhBridgeRegistration{};
    }
    CRookServer::Instance().RefreshDiscoveryFile();
}

extern "C" __declspec(dllexport) int __stdcall RookRegisterGh2Bridge(const Gh2BridgeRegistration* registration)
{
    const bool registrationIsNull = registration == nullptr;
    const int validation = Rook::Handlers::Detail::ValidateGhBridgeRegistration(
        registrationIsNull,
        registrationIsNull ? 0 : registration->version,
        registrationIsNull ? 0 : registration->struct_size,
        kGh2BridgeAbiVersion,
        static_cast<uint32_t>(sizeof(Gh2BridgeRegistration)));
    if (validation != 0)
        return validation;

    if (registration->gh2_dispatch == nullptr)
        return 4;

    {
        std::lock_guard<std::mutex> lock(g_gh2BridgeMutex);
        if (g_gh2BridgeRetiring || g_gh2InFlight > 0)
            return 5;
        g_gh2BridgeRegistration = *registration;
    }
    CRookServer::Instance().RefreshDiscoveryFile();
    return 0;
}

extern "C" __declspec(dllexport) void __stdcall RookClearGh2Bridge()
{
    {
        std::unique_lock<std::mutex> lock(g_gh2BridgeMutex);
        g_gh2BridgeRetiring = true;
        g_gh2BridgeRegistration = Gh2BridgeRegistration{};
        g_gh2BridgeDrainCv.wait_for(
            lock,
            std::chrono::seconds(15),
            []() { return g_gh2InFlight == 0; });
        if (g_gh2InFlight == 0)
            g_gh2BridgeRetiring = false;
    }
    CRookServer::Instance().RefreshDiscoveryFile();
}

void ClearGh2BridgeRegistration()
{
    RookClearGh2Bridge();
}

bool IsGh2BridgeRegistered()
{
    std::lock_guard<std::mutex> lock(g_gh2BridgeMutex);
    return g_gh2BridgeRegistration.version == kGh2BridgeAbiVersion
        && g_gh2BridgeRegistration.gh2_dispatch != nullptr;
}

static_assert(kGhBridgeAbiVersion == 19, "Keep kRookGhBridgeAbiMarker synchronized with kGhBridgeAbiVersion");
extern "C" __declspec(dllexport) const char kRookGhBridgeAbiMarker[] = "ROOK_GH_BRIDGE_ABI=19;";
static_assert(kGh2BridgeAbiVersion == 1, "Keep kRookGh2BridgeAbiMarker synchronized with kGh2BridgeAbiVersion");
extern "C" __declspec(dllexport) const char kRookGh2BridgeAbiMarker[] = "ROOK_GH2_BRIDGE_ABI=1;";

void ClearGrasshopperBridgeRegistration()
{
    RookClearGhBridge();
    RookClearGh2Bridge();
}

bool HasGrasshopperBridgeRegistration()
{
    return HasGhBridgeRegistration();
}

bool HasGrasshopperCoreRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return HasGrasshopperCoreRegistrationLocked(g_ghBridgeRegistration);
}

bool HasVisionDispatchRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.vision_dispatch != nullptr;
}

bool HasCanvasDirectorDispatchRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.canvas_director_dispatch != nullptr;
}

bool HasBimDispatchRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.bim_dispatch != nullptr;
}

bool HasCadDispatchRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.cad_dispatch != nullptr;
}

bool HasReconstructionDispatchRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.reconstruction_dispatch != nullptr;
}

bool HasViewportCaptureTier3Registration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.version == kGhBridgeAbiVersion
        && g_ghBridgeRegistration.viewport_capture_tier3 != nullptr;
}

bool HasBlockDefinitionMutationRegistration()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return HasBlockDefinitionMutationRegistrationLocked(g_ghBridgeRegistration);
}

bool HasCanvasGraphProtocol()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.gh_snapshot != nullptr
        && g_ghBridgeRegistration.gh_edit != nullptr
        && g_ghBridgeRegistration.gh_undo != nullptr;
}

bool HasCanvasGraphNavigation()
{
    std::lock_guard<std::mutex> lock(g_ghBridgeMutex);
    return g_ghBridgeRegistration.gh_canvas_focus != nullptr
        && g_ghBridgeRegistration.gh_canvas_zoom != nullptr
        && g_ghBridgeRegistration.gh_canvas_image != nullptr;
}

ProxyDiagnosticContext BuildBlockMutationProxyDiagnosticContext(
    const std::string& route,
    const std::string& operation)
{
    ProxyDiagnosticContext context;
    context.route = route;
    context.operation = operation;
    return context;
}

void DispatchManagedCompanionRouteOrProxy(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    GhBridgeCallbackFn callback,
    bool isPost,
    const ProxyDiagnosticContext* diagnosticContext = nullptr)
{
    if (callback != nullptr)
    {
        DispatchGrasshopperRoute(req, res, path, callback);
        return;
    }

    ProxyManagedRequest(req, res, path, isPost, diagnosticContext);
}

void ProxyManagedCompanionRequest(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& path,
    bool isPost)
{
    ProxyManagedRequest(req, res, path, isPost);
}

bool TryHandleManagedCreate(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.create_geometry != nullptr)
    {
        DispatchGrasshopperRoute(req, res, "/create", registration.create_geometry);
        return true;
    }

    return false;
}

ManagedCreateInvokeResult InvokeManagedCreateWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.create_geometry == nullptr)
    {
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.create_geometry,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeViewportCaptureTier3WithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.viewport_capture_tier3 == nullptr)
    {
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.viewport_capture_tier3,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeVisionDispatchWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.vision_dispatch == nullptr)
    {
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.vision_dispatch,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeCanvasDirectorDispatchWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.canvas_director_dispatch == nullptr)
    {
        error = "CanvasDirector dispatch callback is not registered.";
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.canvas_director_dispatch,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeBimDispatchWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.bim_dispatch == nullptr)
    {
        error = "BIM dispatch callback is not registered.";
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.bim_dispatch,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeCadDispatchWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.cad_dispatch == nullptr)
    {
        error = "CAD dispatch callback is not registered.";
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.cad_dispatch,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

ManagedCreateInvokeResult InvokeReconstructionDispatchWithBody(
    const std::string& requestJson,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    if (registration.reconstruction_dispatch == nullptr)
    {
        error = "Reconstruction dispatch callback is not registered.";
        return ManagedCreateInvokeResult::Unavailable;
    }

    const auto result = TryInvokeRegisteredCallbackWithBody(
        registration.reconstruction_dispatch,
        requestJson,
        responseJson,
        statusCode,
        error);

    switch (result)
    {
    case BridgeInvokeResult::Completed:
        return ManagedCreateInvokeResult::Ok;
    case BridgeInvokeResult::Unavailable:
        return ManagedCreateInvokeResult::Unavailable;
    case BridgeInvokeResult::Failed:
    default:
        return ManagedCreateInvokeResult::Failed;
    }
}

void SendReconstructionDispatchError(
    httplib::Response& res,
    const char* op,
    int status,
    const std::string& code,
    const std::string& message,
    bool retryable,
    const char* field = nullptr)
{
    nlohmann::json envelope;
    nlohmann::json data;
    data["code"] = code;
    data["message"] = message;
    data["retryable"] = retryable;
    data["field"] = field == nullptr ? nlohmann::json(nullptr) : nlohmann::json(field);
    data["details"] = nlohmann::json::object();
    envelope["success"] = false;
    envelope["data"] = data;

    res.status = status;
    res.set_content(envelope.dump(), "application/json");
    res.set_header("X-Rook-Reconstruction-Op", op);
}

bool ParseReconstructionBodyAsObject(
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
            SendReconstructionDispatchError(
                res,
                op,
                400,
                "invalid_json",
                std::string("Invalid JSON body for /reconstruction/") + op + ": " + ex.what(),
                false,
                "body");
            return false;
        }

        if (!out.is_object())
        {
            SendReconstructionDispatchError(
                res,
                op,
                400,
                "invalid_request",
                std::string("Reconstruction request body must be a JSON object (got ") +
                    out.type_name() + ").",
                false,
                "body");
            return false;
        }
    }
    else
    {
        out = nlohmann::json::object();
    }

    return true;
}

void ForwardReconstructionDispatch(
    httplib::Response& res,
    const char* op,
    nlohmann::json& body)
{
    body["op"] = op;

    std::string responseJson;
    int statusCode = 0;
    std::string invokeError;
    const auto result = InvokeReconstructionDispatchWithBody(
        body.dump(),
        responseJson,
        statusCode,
        invokeError);

    switch (result)
    {
    case ManagedCreateInvokeResult::Ok:
        res.status = statusCode == 0 ? 200 : statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Reconstruction-Op", op);
        return;
    case ManagedCreateInvokeResult::Unavailable:
        SendReconstructionDispatchError(
            res,
            op,
            503,
            "reconstruction_unavailable",
            "Reconstruction routes require the Rook companion plugin. "
            "Ensure Rook.rhp is loaded in Rhino, then retry.",
            true);
        return;
    case ManagedCreateInvokeResult::Failed:
    default:
        SendReconstructionDispatchError(
            res,
            op,
            500,
            "reconstruction_dispatch_failed",
            std::string("Reconstruction dispatch failed for op '") + op + "': " + invokeError,
            true);
        return;
    }
}

void DispatchReconstructionOp(
    const httplib::Request& req,
    httplib::Response& res,
    const char* op)
{
    nlohmann::json body;
    if (!ParseReconstructionBodyAsObject(req, res, op, body)) return;
    ForwardReconstructionDispatch(res, op, body);
}

void DispatchReconstructionOpWithJobId(
    const httplib::Request& req,
    httplib::Response& res,
    const char* op)
{
    nlohmann::json body;
    if (!ParseReconstructionBodyAsObject(req, res, op, body)) return;
    body["job_id"] = req.matches[1].str();
    ForwardReconstructionDispatch(res, op, body);
}

bool IsCanonicalIntegerStringForReconstruction(const std::string& s)
{
    if (s.empty()) return false;
    size_t i = 0;
    if (s[0] == '-')
    {
        if (s.size() == 1) return false;
        i = 1;
    }
    for (; i < s.size(); ++i)
    {
        if (s[i] < '0' || s[i] > '9') return false;
    }
    return true;
}

void HandleReconstructionModels(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body = nlohmann::json::object();
    if (req.has_param("include_experimental"))
    {
        const auto raw = req.get_param_value("include_experimental");
        body["include_experimental"] = raw == "true" || raw == "1";
    }
    if (req.has_param("include_hidden"))
    {
        const auto raw = req.get_param_value("include_hidden");
        body["include_hidden"] = raw == "true" || raw == "1";
    }
    ForwardReconstructionDispatch(res, "models", body);
}

void HandleReconstructionSubmit(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOp(req, res, "submit_job");
}

void HandleReconstructionRemoveBackground(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOp(req, res, "remove_background");
}

void HandleReconstructionPostprocess(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOp(req, res, "postprocess_job");
}

void HandleReconstructionBalance(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body = nlohmann::json::object();
    if (req.has_param("provider"))
        body["provider"] = req.get_param_value("provider");
    ForwardReconstructionDispatch(res, "provider_balance", body);
}

void HandleReconstructionAssembleViewSet(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOp(req, res, "assemble_view_set");
}

void HandleReconstructionJobsList(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body = nlohmann::json::object();
    if (req.has_param("limit"))
    {
        const auto raw = req.get_param_value("limit");
        if (IsCanonicalIntegerStringForReconstruction(raw))
        {
            try
            {
                body["limit"] = std::stoi(raw);
            }
            catch (const std::out_of_range&)
            {
                body["limit"] = raw;
            }
        }
        else
        {
            body["limit"] = raw;
        }
    }
    ForwardReconstructionDispatch(res, "list_jobs", body);
}

void HandleReconstructionStatus(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOpWithJobId(req, res, "job_status");
}

void HandleReconstructionCancel(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOpWithJobId(req, res, "cancel_job");
}

void HandleReconstructionResult(const httplib::Request& req, httplib::Response& res)
{
    DispatchReconstructionOpWithJobId(req, res, "job_result");
}

void SendBimDispatchError(
    httplib::Response& res,
    const std::string& op,
    int status,
    const std::string& errorCode,
    const std::string& message,
    const nlohmann::json* diagnostic = nullptr)
{
    nlohmann::json envelope;
    nlohmann::json data;
    data["errorCode"] = errorCode;
    data["message"] = message;
    envelope["success"] = false;
    envelope["data"] = data;
    if (diagnostic != nullptr)
        envelope["diagnostic"] = *diagnostic;

    res.status = status;
    res.set_content(envelope.dump(), "application/json");
    res.set_header("X-Rook-Bim-Op", op);
}

bool ParseBimPostBody(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& op,
    nlohmann::json& body,
    const char* malformedBodyCode = "invalid_scope")
{
    if (req.body.empty())
    {
        body = nlohmann::json::object();
        res.set_header("X-Rook-Bim-Op", op);
        return true;
    }

    try
    {
        body = nlohmann::json::parse(req.body);
    }
    catch (const std::exception& ex)
    {
        SendBimDispatchError(
            res,
            op,
            400,
            malformedBodyCode,
            std::string("Invalid JSON body for /bim/") + op + ": " + ex.what());
        return false;
    }

    if (!body.is_object())
    {
        SendBimDispatchError(
            res,
            op,
            400,
            malformedBodyCode,
            std::string("Invalid JSON body for /bim/") + op + ": expected an object.");
        return false;
    }

    res.set_header("X-Rook-Bim-Op", op);
    return true;
}

void ForwardBimDispatch(
    const httplib::Request& /*req*/,
    httplib::Response& res,
    const std::string& route,
    const std::string& op,
    nlohmann::json body)
{
    body["op"] = op;

    std::string responseJson;
    int statusCode = 0;
    std::string error;
    const auto result = InvokeBimDispatchWithBody(body.dump(), responseJson, statusCode, error);

    switch (result)
    {
    case ManagedCreateInvokeResult::Ok:
        res.status = statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Bim-Op", op);
        return;
    case ManagedCreateInvokeResult::Unavailable:
    {
        const auto diagnostic =
            Rook::Diagnostics::BuildBimDispatchCallbackUnavailable(route, op);
        SendBimDispatchError(
            res,
            op,
            503,
            "rookbim_unavailable",
            error.empty() ? "BIM dispatch callback is not registered." : error,
            &diagnostic);
        return;
    }
    case ManagedCreateInvokeResult::Failed:
    default:
        SendBimDispatchError(
            res,
            op,
            500,
            "internal_error",
            error.empty() ? "BIM dispatch failed." : error);
        return;
    }
}

void HandleBimStatus(const httplib::Request& req, httplib::Response& res)
{
    ForwardBimDispatch(req, res, "GET /bim/status", "status", nlohmann::json::object());
}

void HandleBimActiveDocument(const httplib::Request& req, httplib::Response& res)
{
    ForwardBimDispatch(req, res, "GET /bim/active-document", "active_document", nlohmann::json::object());
}

void HandleBimCategories(const httplib::Request& req, httplib::Response& res)
{
    ForwardBimDispatch(req, res, "GET /bim/categories", "list_categories", nlohmann::json::object());
}

void HandleBimQueryElements(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "query_elements", body))
        ForwardBimDispatch(req, res, "POST /bim/query-elements", "query_elements", body);
}

void HandleBimElementInfo(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "element_info", body))
        ForwardBimDispatch(req, res, "POST /bim/element-info", "element_info", body);
}

void HandleBimElementParameters(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "element_parameters", body))
        ForwardBimDispatch(req, res, "POST /bim/element-parameters", "element_parameters", body);
}

void HandleBimSelectElements(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "select_elements", body))
        ForwardBimDispatch(req, res, "POST /bim/select-elements", "select_elements", body);
}

void HandleBimClearSelection(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "clear_selection", body))
        ForwardBimDispatch(req, res, "POST /bim/clear-selection", "clear_selection", body);
}

void HandleBimExportElements(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "export_elements", body))
        ForwardBimDispatch(req, res, "POST /bim/export-elements", "export_elements", body);
}

void HandleBimExportPreset(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "export_preset", body))
        ForwardBimDispatch(req, res, "POST /bim/export-preset", "export_preset", body);
}

void HandleBimDocumentCatalog(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "document_catalog", body, "invalid_request"))
        ForwardBimDispatch(req, res, "POST /bim/document-catalog", "document_catalog", body);
}

// The one BIM route that writes the host document. Native stays an opaque
// forwarder: validation, the transaction and the rollback rules live in the
// managed RookBIM module.
void HandleBimRunTransaction(const httplib::Request& req, httplib::Response& res)
{
    // These routes have no scope argument: a malformed body is an invalid
    // request, the same code the managed handler uses for their fields.
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "run_transaction", body, "invalid_request"))
        ForwardBimDispatch(req, res, "POST /bim/run-transaction", "run_transaction", body);
}

// Reads how an earlier run-transaction call ended. Answered by the managed
// handler from memory, without entering Revit's API thread.
void HandleBimTransactionReceipt(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseBimPostBody(req, res, "transaction_receipt", body, "invalid_request"))
        ForwardBimDispatch(req, res, "POST /bim/transaction-receipt", "transaction_receipt", body);
}

void SendCadDispatchError(
    httplib::Response& res,
    const std::string& op,
    int status,
    const std::string& errorCode,
    const std::string& message,
    const nlohmann::json* diagnostic = nullptr)
{
    nlohmann::json envelope;
    nlohmann::json data;
    data["errorCode"] = errorCode;
    data["message"] = message;
    data["retryable"] = (errorCode == "rookcad_unavailable");
    data["outcome"] = (errorCode == "internal_error") ? "indeterminate" : "not_started";
    envelope["success"] = false;
    envelope["data"] = data;
    if (diagnostic != nullptr)
        envelope["diagnostic"] = *diagnostic;

    res.status = status;
    res.set_content(envelope.dump(), "application/json");
    res.set_header("X-Rook-Cad-Op", op);
}

nlohmann::json BuildDispatcherBusySnapshotJson()
{
    const auto s = CMainThreadDispatcher::Instance().GetBusySnapshot();
    nlohmann::json obj;
    obj["running"] = s.running;
    obj["commandActive"] = s.commandActive;
    obj["commandDepth"] = s.commandDepth;
    obj["saveDepth"] = s.saveDepth;
    obj["suspendDepth"] = s.suspendDepth;
    obj["subclassedHwndValid"] = s.subclassedHwndValid;
    obj["subclassInstalled"] = s.subclassInstalled;
    obj["rhinoInside"] = s.rhinoInside;
    obj["activeCommandNames"] = s.activeCommandNames;
    return obj;
}

void ForwardCadDispatch(
    const httplib::Request& /*req*/,
    httplib::Response& res,
    const std::string& route,
    const std::string& op,
    nlohmann::json body)
{
    body["op"] = op;

    std::string responseJson;
    int statusCode = 0;
    std::string error;
    const auto result = InvokeCadDispatchWithBody(body.dump(), responseJson, statusCode, error);

    switch (result)
    {
    case ManagedCreateInvokeResult::Ok:
        res.status = statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Cad-Op", op);
        return;
    case ManagedCreateInvokeResult::Unavailable:
    {
        auto diagnostic =
            Rook::Diagnostics::BuildCadDispatchCallbackUnavailable(route, op);
        diagnostic["dispatcherSnapshot"] = BuildDispatcherBusySnapshotJson();
        SendCadDispatchError(
            res,
            op,
            503,
            "rookcad_unavailable",
            error.empty() ? "CAD dispatch callback is not registered." : error,
            &diagnostic);
        return;
    }
    case ManagedCreateInvokeResult::Failed:
    default:
        SendCadDispatchError(
            res,
            op,
            500,
            "internal_error",
            error.empty() ? "CAD dispatch failed." : error);
        return;
    }
}

bool ParseCadPostBody(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& op,
    nlohmann::json& body)
{
    if (req.body.empty())
    {
        body = nlohmann::json::object();
        res.set_header("X-Rook-Cad-Op", op);
        return true;
    }

    try
    {
        body = nlohmann::json::parse(req.body);
    }
    catch (const nlohmann::json::parse_error& ex)
    {
        SendCadDispatchError(
            res,
            op,
            400,
            "invalid_request",
            std::string("Invalid JSON body for /cad/") + op + ": malformed JSON at byte " + std::to_string(ex.byte) + ".");
        return false;
    }
    catch (const std::exception& ex)
    {
        std::string detail(ex.what());
        constexpr size_t kMaxDetailBytes = 256;
        if (detail.size() > kMaxDetailBytes)
        {
            detail.resize(kMaxDetailBytes);
            detail += "...";
        }
        SendCadDispatchError(
            res,
            op,
            400,
            "invalid_request",
            std::string("Invalid JSON body for /cad/") + op + ": " + detail);
        return false;
    }

    if (!body.is_object())
    {
        SendCadDispatchError(
            res,
            op,
            400,
            "invalid_request",
            std::string("Invalid JSON body for /cad/") + op + ": expected an object.");
        return false;
    }

    res.set_header("X-Rook-Cad-Op", op);
    return true;
}

void HandleCadStatus(const httplib::Request& req, httplib::Response& res)
{
    ForwardCadDispatch(req, res, "GET /cad/status", "status", nlohmann::json::object());
}

void HandleCadActiveDocument(const httplib::Request& req, httplib::Response& res)
{
    ForwardCadDispatch(req, res, "GET /cad/active-document", "active_document", nlohmann::json::object());
}

void HandleCadXrefs(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "xrefs", body))
        ForwardCadDispatch(req, res, "POST /cad/xrefs", "xrefs", body);
}

void HandleCadQueryEntities(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "query_entities", body))
        ForwardCadDispatch(req, res, "POST /cad/query-entities", "query_entities", body);
}

void HandleCadEntityInfo(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "entity_info", body))
        ForwardCadDispatch(req, res, "POST /cad/entity-info", "entity_info", body);
}

void HandleCadCapture(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "capture", body))
        ForwardCadDispatch(req, res, "POST /cad/capture", "capture", body);
}

void HandleCadSelectEntities(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "select_entities", body))
        ForwardCadDispatch(req, res, "POST /cad/select-entities", "select_entities", body);
}

void HandleCadClearSelection(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "clear_selection", body))
        ForwardCadDispatch(req, res, "POST /cad/clear-selection", "clear_selection", body);
}

void HandleCadZoom(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "zoom", body))
        ForwardCadDispatch(req, res, "POST /cad/zoom", "zoom", body);
}

void HandleCadDwgHealth(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "dwg_health", body))
        ForwardCadDispatch(req, res, "POST /cad/dwg-health", "dwg_health", body);
}

void HandleCadOperationReceipt(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "operation_receipt", body))
        ForwardCadDispatch(req, res, "POST /cad/operation-receipt", "operation_receipt", body);
}

void HandleCadRecoverDwg(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "recover_dwg", body))
        ForwardCadDispatch(req, res, "POST /cad/recover-dwg", "recover_dwg", body);
}

void HandleCadManageXref(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "manage_xref", body))
        ForwardCadDispatch(req, res, "POST /cad/manage-xref", "manage_xref", body);
}

void HandleCadWriteDwg(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "write_dwg", body))
        ForwardCadDispatch(req, res, "POST /cad/write-dwg", "write_dwg", body);
}

void HandleCadEditDwg(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "edit_dwg", body))
        ForwardCadDispatch(req, res, "POST /cad/edit-dwg", "edit_dwg", body);
}

void HandleCadImportToRhino(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "import_to_rhino", body))
        ForwardCadDispatch(req, res, "POST /cad/import-to-rhino", "import_to_rhino", body);
}

void HandleCadDiff(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseCadPostBody(req, res, "diff", body))
        ForwardCadDispatch(req, res, "POST /cad/diff", "diff", body);
}

void HandleManagedUvPlanar(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchManagedCompanionRouteOrProxy(req, res, "/material/uv-planar", registration.uv_planar, true);
}

void HandleManagedGameExportPrepare(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchManagedCompanionRouteOrProxy(req, res, "/game-export/prepare", registration.game_export_prepare, true);
}

void HandleMake2d(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string viewName = body.value("view", std::string("Front"));
    bool showHiddenLines = body.value("showHiddenLines", false);
    std::string targetLayer = body.value("targetLayer", std::string("Make2D"));

    std::vector<ON_UUID> ids;
    if (body.contains("ids"))
    {
        try { ids = ParseUuids(body, "ids"); }
        catch (const std::invalid_argument& ex)
        {
            CRookServer::SendError(res, ex.what());
            return;
        }
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, viewName, showHiddenLines, targetLayer, ids]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        if (nullptr == pDoc)
            throw std::runtime_error("No active document");

        std::vector<const CRhinoObject*> sourceObjects;
        if (!ids.empty())
        {
            for (const auto& id : ids)
            {
                const CRhinoObject* obj = pDoc->LookupObject(id);
                if (obj && !obj->Attributes().IsInstanceDefinitionObject())
                    sourceObjects.push_back(obj);
            }
        }
        else
        {
            CRhinoObjectIterator it(*pDoc,
                CRhinoObjectIterator::normal_objects,
                CRhinoObjectIterator::active_objects);
            for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
            {
                if (!obj->Attributes().IsInstanceDefinitionObject())
                    sourceObjects.push_back(obj);
            }
        }

        if (sourceObjects.empty())
            throw std::invalid_argument("No objects to process");

        const int layerIdx = EnsureMake2dLayer(pDoc, targetLayer);
        if (layerIdx < 0)
            throw std::runtime_error("Failed to create target layer");

        int hiddenLayerIdx = -1;
        if (showHiddenLines)
            hiddenLayerIdx = EnsureMake2dHiddenLayer(pDoc, layerIdx);

        const ON_3dVector viewDirection = GetMake2dViewDirection(viewName);
        ON_Plane projectionPlane(ON_3dPoint::Origin, viewDirection);
        ON_Xform toWorldXY;
        if (!toWorldXY.ChangeBasis(projectionPlane, ON_Plane::World_xy))
            throw std::runtime_error("Failed to create Make2D projection transform");

        ON_SilhouetteParameters silhouetteParams;
        if (!silhouetteParams.SetParallel(viewDirection, pDoc->AbsoluteTolerance(), pDoc->AngleToleranceRadians()))
            throw std::runtime_error("Failed to initialize Make2D silhouette parameters");
        silhouetteParams.SetTypeMask(ON_SIL_EVENT::TYPE::kSilBoundary | ON_SIL_EVENT::TYPE::kNonSilCrease);

        UndoScope undo(pDoc, L"Make2D");
        std::vector<std::string> createdIds;
        int visibleCurves = 0;
        int hiddenCurves = 0;

        ON_3dmObjectAttributes visibleAttrs;
        visibleAttrs.m_layer_index = layerIdx;
        ON_3dmObjectAttributes hiddenAttrs;
        hiddenAttrs.m_layer_index = hiddenLayerIdx >= 0 ? hiddenLayerIdx : layerIdx;

        auto addProjectedCurve = [&](const ON_Curve& sourceCurve, bool isHidden) -> void
        {
            std::unique_ptr<ON_Curve> projected(RhinoProjectToPlane(sourceCurve, projectionPlane, pDoc->AbsoluteTolerance()));
            if (!projected)
                return;

            if (!projected->Transform(toWorldXY))
                return;

            const ON_3dmObjectAttributes& attrs = isHidden ? hiddenAttrs : visibleAttrs;
            CRhinoCurveObject* newObj = pDoc->AddCurveObject(*projected, &attrs);
            if (nullptr == newObj)
                return;

            createdIds.push_back(UuidToString(newObj->Id()));
            if (isHidden)
                hiddenCurves++;
            else
                visibleCurves++;
        };

        int supportedCount = 0;
        for (const auto* obj : sourceObjects)
        {
            const ON_Geometry* geometry = obj->Geometry();
            if (nullptr == geometry)
                continue;

            if (const ON_Brep* brep = ON_Brep::Cast(geometry))
            {
                ON_ClassArray<ON_SIL_EVENT> silhouettes;
                if (brep->GetSilhouette(silhouetteParams, nullptr, 0, silhouettes, nullptr, nullptr))
                {
                    for (int i = 0; i < silhouettes.Count(); ++i)
                    {
                        const ON_SIL_EVENT& sil = silhouettes[i];
                        if (sil.m_curve3d != nullptr)
                            addProjectedCurve(*sil.m_curve3d, false);
                    }
                }

                for (int ei = 0; ei < brep->m_E.Count(); ++ei)
                {
                    const ON_BrepEdge& edge = brep->m_E[ei];
                    std::unique_ptr<ON_Curve> edgeCurve(edge.DuplicateCurve());
                    if (edgeCurve)
                        addProjectedCurve(*edgeCurve, false);
                }

                supportedCount++;
                continue;
            }

            if (const ON_Extrusion* extrusion = ON_Extrusion::Cast(geometry))
            {
                std::unique_ptr<ON_Brep> brep(extrusion->BrepForm());
                if (!brep)
                    continue;

                ON_ClassArray<ON_SIL_EVENT> silhouettes;
                if (brep->GetSilhouette(silhouetteParams, nullptr, 0, silhouettes, nullptr, nullptr))
                {
                    for (int i = 0; i < silhouettes.Count(); ++i)
                    {
                        const ON_SIL_EVENT& sil = silhouettes[i];
                        if (sil.m_curve3d != nullptr)
                            addProjectedCurve(*sil.m_curve3d, false);
                    }
                }

                for (int ei = 0; ei < brep->m_E.Count(); ++ei)
                {
                    const ON_BrepEdge& edge = brep->m_E[ei];
                    std::unique_ptr<ON_Curve> edgeCurve(edge.DuplicateCurve());
                    if (edgeCurve)
                        addProjectedCurve(*edgeCurve, false);
                }

                supportedCount++;
                continue;
            }

            if (const ON_Mesh* mesh = ON_Mesh::Cast(geometry))
            {
                ON_ClassArray<ON_SIL_EVENT> silhouettes;
                if (mesh->GetSilhouette(silhouetteParams, nullptr, 0, silhouettes, nullptr, nullptr))
                {
                    for (int i = 0; i < silhouettes.Count(); ++i)
                    {
                        const ON_SIL_EVENT& sil = silhouettes[i];
                        if (sil.m_curve3d != nullptr)
                            addProjectedCurve(*sil.m_curve3d, false);
                    }
                }

                supportedCount++;
                continue;
            }

            if (const ON_Curve* curve = ON_Curve::Cast(geometry))
            {
                addProjectedCurve(*curve, false);
                supportedCount++;
                continue;
            }
        }

        if (supportedCount == 0)
            throw std::invalid_argument("No supported objects to process");

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["view"] = viewName;
        wr.data["visibleCurves"] = visibleCurves;
        wr.data["hiddenCurves"] = hiddenCurves;
        wr.data["createdIds"] = createdIds;
        wr.data["targetLayer"] = targetLayer;
        return wr;
    });

    try
    {
        auto result = future.get();
        CRookServer::SendSuccess(res, result.data);
        res.set_header("X-Rook-Make2d-Bridge", "native");
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
        res.set_header("X-Rook-Make2d-Bridge", "native");
    }
}

void HandleGrasshopperStatus(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/status", registration.gh_status);
}

void HandleGrasshopperDocument(const httplib::Request& req, httplib::Response& res)
{
    const StrictDocRequest strictReq = ParseStrictDocRequest(req);
    if (strictReq.strictDocumentSerial || !strictReq.expectedHostGenerationId.empty() || !strictReq.parseErrorCode.empty())
    {
        const std::string liveGenId = CRookServer::Instance().HostGenerationId();
        auto future = CMainThreadDispatcher::Instance().Dispatch([strictReq, liveGenId]() -> bool
        {
            (void)ResolveDocStrict(strictReq, liveGenId);
            return true;
        });
        try
        {
            (void)future.get();
        }
        catch (const StrictDocError& ex)
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", ex.code},
                {"error", ex.what()},
            });
            return;
        }
        catch (const std::exception& ex)
        {
            CRookServer::SendError(res, ex.what());
            return;
        }
    }

    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/document", registration.gh_document);
}

void HandleGrasshopperQuery(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/query", registration.gh_query);
}

void HandleGrasshopperSelection(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/selection", registration.gh_selection);
}

void HandleGrasshopperCategories(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/categories", registration.gh_categories);
}

void HandleGrasshopperLibrary(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/library", registration.gh_library);
}

void HandleGrasshopperGetValue(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/value", registration.gh_get_value);
}

void HandleGrasshopperSetValue(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/value", registration.gh_set_value);
}

void HandleGrasshopperSetScript(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/script", registration.gh_set_script);
}

void HandleGrasshopperScriptParams(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/script-params", registration.gh_script_params);
}

void HandleGrasshopperConnections(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/connections", registration.gh_connections);
}

void HandleGrasshopperDelete(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/delete", registration.gh_delete);
}

void HandleGrasshopperPreview(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/preview", registration.gh_preview);
}

void HandleGrasshopperClear(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/clear", registration.gh_clear);
}

void HandleGrasshopperOpenDocument(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/document/open", registration.gh_open_document);
}

void HandleGrasshopperNewDocument(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/document/new", registration.gh_new_document);
}

void HandleGrasshopperMove(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/move", registration.gh_move);
}

void HandleGrasshopperGroup(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/group", registration.gh_group);
}

void HandleGrasshopperGroups(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/groups", registration.gh_groups);
}

void HandleGrasshopperGroupResize(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/group-resize", registration.gh_group_resize);
}

void HandleGrasshopperCluster(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/cluster", registration.gh_cluster);
}

void HandleGrasshopperExploreSelection(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/explore-selection", registration.gh_explore_selection);
}

void HandleGrasshopperExploreCluster(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/explore-cluster", registration.gh_explore_cluster);
}

void HandleGrasshopperBatchComponentInfo(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/batch-component-info", registration.gh_batch_component_info);
}

void HandleGrasshopperCreateComponent(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/create-component", registration.gh_create_component);
}

void HandleGrasshopperCreateSlider(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/create-slider", registration.gh_create_slider);
}

void HandleGrasshopperCreatePanel(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/create-panel", registration.gh_create_panel);
}

void HandleGrasshopperComponent(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/component", registration.gh_component);
}

void HandleGrasshopperInspectOutput(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/inspect-output", registration.gh_inspect_output);
}

void HandleGrasshopperErrors(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/errors", registration.gh_errors);
}

void HandleGrasshopperConnect(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/connect", registration.gh_connect);
}

void HandleGrasshopperDisconnect(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/disconnect", registration.gh_disconnect);
}

void HandleGrasshopperSetReference(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/set-reference", registration.gh_set_reference);
}

void HandleGrasshopperGetReference(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/get-reference", registration.gh_get_reference);
}

void HandleGrasshopperClearReference(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/clear-reference", registration.gh_clear_reference);
}

void HandleGrasshopperSolve(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/solve", registration.gh_solve);
}

void HandleGrasshopperSolveReadiness(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/solve-readiness", registration.gh_solve_readiness);
}

void HandleGrasshopperWaitForSolveReadiness(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(
        req,
        res,
        "/gh/wait-for-solve-readiness",
        registration.gh_wait_for_solve_readiness);
}

void HandleGrasshopperSnapshot(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/snapshot", registration.gh_snapshot);
}

void HandleGrasshopperEdit(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/edit", registration.gh_edit);
}

void HandleGrasshopperUndo(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/undo", registration.gh_undo);
}

void HandleGrasshopperCanvasFocus(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/canvas/focus", registration.gh_canvas_focus);
}

void HandleGrasshopperCanvasZoom(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/canvas/zoom", registration.gh_canvas_zoom);
}

void HandleGrasshopperCanvasImage(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/canvas/image", registration.gh_canvas_image);
}

void HandleGrasshopperBakeOutput(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchGrasshopperRoute(req, res, "/gh/bake", registration.gh_bake_output);
}

void HandleManagedBlockSetLayers(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-layers", "set_layers");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-layers",
        registration.block_set_layers,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetLayersBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-layers-batch", "set_layers");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-layers-batch",
        registration.block_set_layers_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetMaterials(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-materials", "set_materials");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-materials",
        registration.block_set_materials,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetMaterialsBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-materials-batch", "set_materials");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-materials-batch",
        registration.block_set_materials_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetObjectColors(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-colors", "set_object_colors");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-colors",
        registration.block_set_object_colors,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetObjectColorsBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-colors-batch", "set_object_colors");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-colors-batch",
        registration.block_set_object_colors_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetObjectNames(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-names", "set_object_names");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-names",
        registration.block_set_object_names,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetObjectNamesBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-names-batch", "set_object_names");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-names-batch",
        registration.block_set_object_names_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockSetObjectUserStringsBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-user-strings-batch", "set_object_user_strings");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-user-strings-batch",
        registration.block_set_object_user_strings_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockTransformInstanceBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/transform-instance-batch",
        registration.block_transform_instance_batch,
        true);
}

void HandleManagedBlockSetObjectUserStrings(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/set-object-user-strings", "set_object_user_strings");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/set-object-user-strings",
        registration.block_set_object_user_strings,
        true,
        &diagnosticContext);
}

void HandleManagedBlockReplaceObjectGeometry(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/replace-object-geometry", "replace_object_geometry");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/replace-object-geometry",
        registration.block_replace_object_geometry,
        true,
        &diagnosticContext);
}

void HandleManagedBlockReplaceObjectGeometryBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/replace-object-geometry-batch", "replace_object_geometry");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/replace-object-geometry-batch",
        registration.block_replace_object_geometry_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockTransformObjectBatch(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/transform-object-batch", "transform_object");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/transform-object-batch",
        registration.block_transform_object_batch,
        true,
        &diagnosticContext);
}

void HandleManagedBlockTransformObject(const httplib::Request& req, httplib::Response& res)
{
    const auto registration = GetGhBridgeRegistrationSnapshot();
    const auto diagnosticContext =
        BuildBlockMutationProxyDiagnosticContext("POST /block/transform-object", "transform_object");
    DispatchManagedCompanionRouteOrProxy(req, res,
        "/block/transform-object",
        registration.block_transform_object,
        true,
        &diagnosticContext);
}

namespace {

void SendGh2DispatchError(
    httplib::Response& res,
    const std::string& op,
    int status,
    const std::string& errorCode,
    const std::string& message,
    const std::string& nextAction)
{
    nlohmann::json data;
    data["error"] = errorCode;
    data["message"] = message;
    data["changed"] = false;
    data["nextAction"] = nextAction;

    nlohmann::json envelope;
    envelope["success"] = false;
    envelope["data"] = data;

    res.status = status;
    res.set_content(envelope.dump(), "application/json");
    res.set_header("X-Rook-Gh2-Op", op);
}

bool ParseGh2PostBody(
    const httplib::Request& req,
    httplib::Response& res,
    const std::string& op,
    nlohmann::json& body)
{
    if (req.body.size() > kGh2MaxRequestBytes)
    {
        SendGh2DispatchError(
            res,
            op,
            413,
            "request_body_too_large",
            "GH2 request body exceeds 2 MiB limit.",
            "Reduce request payload or split batch operations.");
        return false;
    }

    if (req.body.empty())
    {
        body = nlohmann::json::object();
        res.set_header("X-Rook-Gh2-Op", op);
        return true;
    }

    try
    {
        body = nlohmann::json::parse(req.body);
    }
    catch (const std::exception& ex)
    {
        SendGh2DispatchError(
            res,
            op,
            400,
            "invalid_request_json",
            std::string("Invalid JSON body for /gh2/") + op + ": " + ex.what(),
            "Send a valid JSON object matching the route schema.");
        return false;
    }

    if (!body.is_object())
    {
        SendGh2DispatchError(
            res,
            op,
            400,
            "invalid_request_json",
            std::string("Invalid JSON body for /gh2/") + op + ": expected a JSON object.",
            "Wrap request arguments in a JSON object.");
        return false;
    }

    constexpr int kGh2MaxJsonDepth = 32;
    bool depthExceeded = false;
    std::vector<std::pair<const nlohmann::json*, int>> stack;
    stack.emplace_back(&body, 1);
    while (!stack.empty())
    {
        const auto [node, depth] = stack.back();
        stack.pop_back();
        if (depth > kGh2MaxJsonDepth)
        {
            depthExceeded = true;
            break;
        }
        if (node->is_object())
        {
            for (auto it = node->begin(); it != node->end(); ++it)
            {
                if (it->is_structured())
                    stack.emplace_back(&(*it), depth + 1);
            }
        }
        else if (node->is_array())
        {
            for (const auto& elem : *node)
            {
                if (elem.is_structured())
                    stack.emplace_back(&elem, depth + 1);
            }
        }
    }

    if (depthExceeded)
    {
        SendGh2DispatchError(
            res,
            op,
            400,
            "json_depth_exceeded",
            "GH2 request JSON exceeds maximum nesting depth of 32.",
            "Flatten nested request structures and retry.");
        return false;
    }

    res.set_header("X-Rook-Gh2-Op", op);
    return true;
}

void ForwardGh2Dispatch(
    httplib::Response& res,
    const std::string& op,
    nlohmann::json body)
{
    const int rhinoMajor = RhinoApp().ExeVersion();
    if (rhinoMajor > 0 && rhinoMajor < 9)
    {
        SendGh2DispatchError(
            res,
            op,
            400,
            "requires_rhino_9",
            "Grasshopper 2 routes require Rhino 9 or newer.",
            "Call rhino_sessions to select a Rhino 9 session.");
        return;
    }

    body["op"] = op;
    body["_native_host_generation_id"] = CRookServer::Instance().HostGenerationId();
    const std::string requestPayload = body.dump();
    if (requestPayload.size() > kGh2MaxRequestBytes)
    {
        SendGh2DispatchError(
            res,
            op,
            413,
            "request_body_too_large",
            "GH2 serialized request payload exceeds 2 MiB limit.",
            "Reduce request payload or split batch operations.");
        return;
    }

    Gh2InFlightScope scope;
    if (scope.Callback() == nullptr)
    {
        SendGh2DispatchError(
            res,
            op,
            503,
            "gh2_bridge_not_registered",
            "GH2 managed bridge callback is not registered.",
            "Call GET /capabilities or check that Rook.Gh2.dll loaded on Rhino 9 net8.0.");
        return;
    }

    std::string responseJson;
    int statusCode = 0;
    std::string error;
    const auto invokeResult = TryInvokeRegisteredCallbackWithBody(
        scope.Callback(),
        requestPayload,
        responseJson,
        statusCode,
        error);

    if (invokeResult == BridgeInvokeResult::Completed)
    {
        res.status = statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Gh2-Op", op);
        return;
    }

    SendGh2DispatchError(
        res,
        op,
        500,
        "internal_error",
        error.empty() ? "GH2 bridge callback failed." : error,
        "Call gh2_status to inspect bridge and runtime state.");
}

} // namespace

void HandleGh2Status(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body = nlohmann::json::object();
    if (req.method == "POST")
    {
        if (!ParseGh2PostBody(req, res, "status", body))
            return;
    }
    else
    {
        if (req.has_param("operation_id"))
            body["operation_id"] = req.get_param_value("operation_id");
        if (req.has_param("doc_identity"))
            body["doc_identity"] = req.get_param_value("doc_identity");
    }
    ForwardGh2Dispatch(res, "status", body);
}

void HandleGh2Document(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "document", body))
        ForwardGh2Dispatch(res, "document", body);
}

void HandleGh2Library(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "library", body))
        ForwardGh2Dispatch(res, "library", body);
}

void HandleGh2Snapshot(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "snapshot", body))
        ForwardGh2Dispatch(res, "snapshot", body);
}

void HandleGh2InspectOutput(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "inspect_output", body))
        ForwardGh2Dispatch(res, "inspect_output", body);
}

void HandleGh2Errors(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "errors", body))
        ForwardGh2Dispatch(res, "errors", body);
}

void HandleGh2Edit(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "edit", body))
        ForwardGh2Dispatch(res, "edit", body);
}

void HandleGh2Undo(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "undo", body))
        ForwardGh2Dispatch(res, "undo", body);
}

void HandleGh2CreateScript(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "create_script", body))
        ForwardGh2Dispatch(res, "create_script", body);
}

void HandleGh2UpdateScript(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "update_script", body))
        ForwardGh2Dispatch(res, "update_script", body);
}

void HandleGh2Bake(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "bake", body))
        ForwardGh2Dispatch(res, "bake", body);
}

void HandleGh2Reference(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "reference", body))
        ForwardGh2Dispatch(res, "reference", body);
}

void HandleGh2Cluster(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "cluster", body))
        ForwardGh2Dispatch(res, "cluster", body);
}

void HandleGh2GraphRootsSnapshot(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "graphroots_snapshot", body))
        ForwardGh2Dispatch(res, "graphroots_snapshot", body);
}

void HandleGh2ProvenanceCheck(const httplib::Request& req, httplib::Response& res)
{
    nlohmann::json body;
    if (ParseGh2PostBody(req, res, "provenance_check", body))
        ForwardGh2Dispatch(res, "provenance_check", body);
}

} // namespace Handlers
} // namespace Rook
