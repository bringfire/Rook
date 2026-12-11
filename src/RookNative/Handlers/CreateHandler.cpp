// CreateHandler.cpp
//
// POST /create — Creates geometry objects by type.
// Supports: POINT, LINE, POLYLINE, CIRCLE, ARC, RECTANGLE,
//           BOX, SPHERE, CYLINDER, CONE, EXTRUDE,
//           INTERPOLATED_CURVE, CONTROL_POINT_CURVE

#include "stdafx.h"
#include "Handlers/CreateHandler.h"
#include "Infrastructure/LayerHelpers.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/ObjectDiffTracker.h"
#include "Infrastructure/WriteResult.h"
#include "Models/Snapshots.h"
#include "Models/DocumentHelpers.h"
#include "Serialization/RhinoSerializer.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <stdexcept>
#include <unordered_set>
#include <utility>
#include <vector>

namespace Rook {
namespace Handlers {

// ─── Structured Error & Helpers ─────────────────────────────────────

struct CreateHandlerError : public std::runtime_error
{
    int httpStatus = 400;
    std::string errorCode;
    nlohmann::json extra = nlohmann::json::object();

    CreateHandlerError(
        int status,
        std::string code,
        const std::string& message,
        nlohmann::json extraFields = nlohmann::json::object())
        : std::runtime_error(message)
        , httpStatus(status)
        , errorCode(std::move(code))
        , extra(std::move(extraFields))
    {}
};

static void SendCreateHandlerError(httplib::Response& res, const CreateHandlerError& ex)
{
    nlohmann::json payload = ex.extra.is_object() ? ex.extra : nlohmann::json::object();
    payload["errorCode"] = ex.errorCode;
    payload["error"] = ex.what();
    CRookServer::SendErrorData(res, payload);
    // SendErrorData sets res.status = 400; assign the handler status after it.
    res.status = ex.httpStatus;
}

static std::string AsciiLower(std::string s)
{
    for (char& ch : s)
    {
        if (ch >= 'A' && ch <= 'Z')
            ch = static_cast<char>(ch - 'A' + 'a');
    }
    return s;
}

static std::string TrimAscii(const std::string& s)
{
    size_t start = 0;
    while (start < s.size() && std::isspace(static_cast<unsigned char>(s[start])))
        ++start;
    size_t end = s.size();
    while (end > start && std::isspace(static_cast<unsigned char>(s[end - 1])))
        --end;
    return s.substr(start, end - start);
}

static ON::LengthUnitSystem ParseCreateUnitSystem(const std::string& raw, bool& isCustomOut)
{
    isCustomOut = false;
    const std::string trimmed = TrimAscii(raw);
    if (trimmed.empty())
        return ON::LengthUnitSystem::None;
    if (IEquals(trimmed, "custom") || IEquals(trimmed, "customunits") || IEquals(trimmed, "custom_units"))
    {
        isCustomOut = true;
        return ON::LengthUnitSystem::CustomUnits;
    }
    if (IEquals(trimmed, "millimeters") || IEquals(trimmed, "millimeter") ||
        IEquals(trimmed, "millimetres") || IEquals(trimmed, "millimetre") || IEquals(trimmed, "mm"))
        return ON::LengthUnitSystem::Millimeters;
    if (IEquals(trimmed, "centimeters") || IEquals(trimmed, "centimeter") ||
        IEquals(trimmed, "centimetres") || IEquals(trimmed, "centimetre") || IEquals(trimmed, "cm"))
        return ON::LengthUnitSystem::Centimeters;
    if (IEquals(trimmed, "meters") || IEquals(trimmed, "meter") ||
        IEquals(trimmed, "metres") || IEquals(trimmed, "metre") || IEquals(trimmed, "m"))
        return ON::LengthUnitSystem::Meters;
    if (IEquals(trimmed, "kilometers") || IEquals(trimmed, "kilometer") ||
        IEquals(trimmed, "kilometres") || IEquals(trimmed, "kilometre") || IEquals(trimmed, "km"))
        return ON::LengthUnitSystem::Kilometers;
    if (IEquals(trimmed, "inches") || IEquals(trimmed, "inch") || IEquals(trimmed, "in"))
        return ON::LengthUnitSystem::Inches;
    if (IEquals(trimmed, "feet") || IEquals(trimmed, "foot") || IEquals(trimmed, "ft"))
        return ON::LengthUnitSystem::Feet;
    if (IEquals(trimmed, "yards") || IEquals(trimmed, "yard") || IEquals(trimmed, "yd"))
        return ON::LengthUnitSystem::Yards;
    if (IEquals(trimmed, "miles") || IEquals(trimmed, "mile") || IEquals(trimmed, "mi"))
        return ON::LengthUnitSystem::Miles;
    if (IEquals(trimmed, "microinches"))
        return ON::LengthUnitSystem::Microinches;
    if (IEquals(trimmed, "mils"))
        return ON::LengthUnitSystem::Mils;
    if (IEquals(trimmed, "microns") || IEquals(trimmed, "micron") ||
        IEquals(trimmed, "micrometers") || IEquals(trimmed, "micrometer") ||
        IEquals(trimmed, "micrometres") || IEquals(trimmed, "micrometre") || IEquals(trimmed, "um"))
        return ON::LengthUnitSystem::Microns;
    if (IEquals(trimmed, "nanometers") || IEquals(trimmed, "nanometer") ||
        IEquals(trimmed, "nanometres") || IEquals(trimmed, "nanometre") || IEquals(trimmed, "nm"))
        return ON::LengthUnitSystem::Nanometers;
    if (IEquals(trimmed, "angstroms") || IEquals(trimmed, "angstrom"))
        return ON::LengthUnitSystem::Angstroms;
    if (IEquals(trimmed, "decimeters") || IEquals(trimmed, "decimeter") ||
        IEquals(trimmed, "decimetres") || IEquals(trimmed, "decimetre") || IEquals(trimmed, "dm"))
        return ON::LengthUnitSystem::Decimeters;
    return ON::LengthUnitSystem::None;
}

static bool IsConcreteLengthUnit(ON::LengthUnitSystem unit)
{
    return unit != ON::LengthUnitSystem::None &&
           unit != ON::LengthUnitSystem::Unset &&
           unit != ON::LengthUnitSystem::CustomUnits;
}

ON::LengthUnitSystem ParseLengthUnitSystemName(const std::string& raw, bool& isCustomOut)
{
    return ParseCreateUnitSystem(raw, isCustomOut);
}

bool IsConcreteLengthUnitSystem(ON::LengthUnitSystem unit)
{
    return IsConcreteLengthUnit(unit);
}

static ON::LengthUnitSystem ResolveRequiredUnitString(
    const std::string& raw,
    const char* fieldName)
{
    bool isCustom = false;
    const ON::LengthUnitSystem unit = ParseCreateUnitSystem(raw, isCustom);
    if (isCustom || !IsConcreteLengthUnit(unit))
    {
        throw CreateHandlerError(
            400,
            "unsupported_units",
            std::string("Unsupported unit value in '") + fieldName + "': '" + raw + "'");
    }
    return unit;
}

static void AssertJsonNumber(const nlohmann::json& j, const char* context)
{
    if (!j.is_number() || j.is_boolean())
        throw CreateHandlerError(400, "invalid_input", std::string(context) + " must contain numeric values");
    const double val = j.get<double>();
    if (!std::isfinite(val))
        throw CreateHandlerError(400, "invalid_input", std::string(context) + " contains non-finite number");
}

static std::vector<unsigned char> DecodeStrictBase643dm(const std::string& b64)
{
    constexpr size_t kMaxBase64Len = 24u * 1024u * 1024u;
    constexpr size_t kMax3dmBytes = 16u * 1024u * 1024u;
    if (b64.empty())
        throw CreateHandlerError(400, "invalid_3dm_blob", "'dataBase64' must be non-empty");
    if (b64.size() > kMaxBase64Len)
    {
        throw CreateHandlerError(
            413,
            "payload_limit_exceeded",
            "Encoded dataBase64 payload exceeds 24 MiB limit");
    }
    if ((b64.size() % 4) != 0)
        throw CreateHandlerError(400, "invalid_3dm_blob", "'dataBase64' length must be a multiple of 4");

    auto decodeChar = [](unsigned char c) -> int {
        if (c >= 'A' && c <= 'Z') return c - 'A';
        if (c >= 'a' && c <= 'z') return 26 + (c - 'a');
        if (c >= '0' && c <= '9') return 52 + (c - '0');
        if (c == '+') return 62;
        if (c == '/') return 63;
        return -1;
    };

    const size_t n = b64.size();
    size_t pad = 0;
    if (n >= 1 && b64[n - 1] == '=') ++pad;
    if (n >= 2 && b64[n - 2] == '=') ++pad;
    if (pad == 1 && b64[n - 2] == '=')
        throw CreateHandlerError(400, "invalid_3dm_blob", "Malformed base64 padding");

    const size_t maxDecoded = (n / 4) * 3 - pad;
    if (maxDecoded > kMax3dmBytes)
    {
        throw CreateHandlerError(
            413,
            "payload_limit_exceeded",
            "Decoded .3dm payload exceeds 16 MiB limit");
    }

    std::vector<unsigned char> out;
    out.reserve(maxDecoded);

    for (size_t i = 0; i < n; i += 4)
    {
        const unsigned char c0 = static_cast<unsigned char>(b64[i]);
        const unsigned char c1 = static_cast<unsigned char>(b64[i + 1]);
        const unsigned char c2 = static_cast<unsigned char>(b64[i + 2]);
        const unsigned char c3 = static_cast<unsigned char>(b64[i + 3]);

        const int v0 = decodeChar(c0);
        const int v1 = decodeChar(c1);
        if (v0 < 0 || v1 < 0)
            throw CreateHandlerError(400, "invalid_3dm_blob", "Invalid character in base64 payload");

        const bool isLast = (i + 4 == n);
        if (c2 == '=')
        {
            if (!isLast || c3 != '=')
                throw CreateHandlerError(400, "invalid_3dm_blob", "Unexpected '=' in base64 payload");
            if ((v1 & 0x0F) != 0)
                throw CreateHandlerError(400, "invalid_3dm_blob", "Non-zero trailing padding bits in base64");
            out.push_back(static_cast<unsigned char>((v0 << 2) | (v1 >> 4)));
            break;
        }
        const int v2 = decodeChar(c2);
        if (v2 < 0)
            throw CreateHandlerError(400, "invalid_3dm_blob", "Invalid character in base64 payload");

        if (c3 == '=')
        {
            if (!isLast)
                throw CreateHandlerError(400, "invalid_3dm_blob", "Unexpected '=' in base64 payload");
            if ((v2 & 0x03) != 0)
                throw CreateHandlerError(400, "invalid_3dm_blob", "Non-zero trailing padding bits in base64");
            out.push_back(static_cast<unsigned char>((v0 << 2) | (v1 >> 4)));
            out.push_back(static_cast<unsigned char>(((v1 & 0x0F) << 4) | (v2 >> 2)));
            break;
        }
        const int v3 = decodeChar(c3);
        if (v3 < 0)
            throw CreateHandlerError(400, "invalid_3dm_blob", "Invalid character in base64 payload");

        out.push_back(static_cast<unsigned char>((v0 << 2) | (v1 >> 4)));
        out.push_back(static_cast<unsigned char>(((v1 & 0x0F) << 4) | (v2 >> 2)));
        out.push_back(static_cast<unsigned char>(((v2 & 0x03) << 6) | v3));
    }

    if (out.size() > kMax3dmBytes)
    {
        throw CreateHandlerError(
            413,
            "payload_limit_exceeded",
            "Decoded .3dm payload exceeds 16 MiB limit");
    }
    if (out.size() < 32 || std::memcmp(out.data(), "3D Geometry File Format", 23) != 0)
        throw CreateHandlerError(400, "invalid_3dm_blob", "Decoded payload is not a valid OpenNURBS .3dm header");

    ON_Buffer probeBuf;
    if (probeBuf.Write(out.size(), out.data()) != out.size() || !probeBuf.SeekFromStart(0))
        throw CreateHandlerError(400, "invalid_3dm_blob", "Failed to buffer decoded .3dm bytes");
    ON_BinaryArchiveBuffer probeArchive(ON::archive_mode::read3dm, &probeBuf);
    int version = 0;
    ON_String startComment;
    if (!probeArchive.Read3dmStartSection(&version, startComment) || version <= 0)
        throw CreateHandlerError(400, "invalid_3dm_blob", "OpenNURBS .3dm archive has missing or zero version");

    return out;
}

static void SanitizeOnObject(ON_Object& obj)
{
    obj.PurgeUserData();
    ON_ClassArray<ON_UserString> userStrings;
    obj.GetUserStrings(userStrings);
    for (int i = 0; i < userStrings.Count(); ++i)
    {
        const wchar_t* key = static_cast<const wchar_t*>(userStrings[i].m_key);
        if (key && *key)
            obj.SetUserString(key, nullptr);
    }
    if (obj.UserStringCount() != 0)
    {
        throw CreateHandlerError(
            400,
            "invalid_3dm_blob",
            "Failed to strip embedded user strings from .3dm geometry");
    }
}

static void SanitizeGeometryRecursive(ON_Geometry& geom)
{
    SanitizeOnObject(geom);

    if (ON_PolyCurve* pc = ON_PolyCurve::Cast(&geom))
    {
        const int segCount = pc->Count();
        for (int i = 0; i < segCount; ++i)
        {
            if (ON_Curve* seg = pc->SegmentCurve(i))
                SanitizeGeometryRecursive(*seg);
        }
        return;
    }

    if (ON_Extrusion* ext = ON_Extrusion::Cast(&geom))
    {
        ext->DestroyMesh(ON::any_mesh);
        ext->DestroyRuntimeCache(true);
        if (ext->m_profile)
            SanitizeGeometryRecursive(*ext->m_profile);
        return;
    }

    if (ON_RevSurface* rev = ON_RevSurface::Cast(&geom))
    {
        rev->DestroyRuntimeCache(true);
        if (rev->m_curve)
            SanitizeGeometryRecursive(*rev->m_curve);
        return;
    }

    if (ON_SumSurface* sum = ON_SumSurface::Cast(&geom))
    {
        sum->DestroyRuntimeCache(true);
        for (int i = 0; i < 2; ++i)
        {
            if (sum->m_curve[i])
                SanitizeGeometryRecursive(*sum->m_curve[i]);
        }
        return;
    }

    if (ON_Brep* brep = ON_Brep::Cast(&geom))
    {
        brep->DestroyMesh(ON::any_mesh);
        brep->DestroyRuntimeCache(true);
        for (int i = 0; i < brep->m_F.Count(); ++i)
            brep->m_F[i].DestroyMesh(ON::any_mesh);
        for (int i = 0; i < brep->m_V.Count(); ++i)
            SanitizeOnObject(brep->m_V[i]);
        for (int i = 0; i < brep->m_T.Count(); ++i)
            SanitizeOnObject(brep->m_T[i]);
        for (int i = 0; i < brep->m_L.Count(); ++i)
            SanitizeOnObject(brep->m_L[i]);
        for (int i = 0; i < brep->m_F.Count(); ++i)
            SanitizeOnObject(brep->m_F[i]);
        for (int i = 0; i < brep->m_E.Count(); ++i)
            SanitizeOnObject(brep->m_E[i]);
        for (int i = 0; i < brep->m_C2.Count(); ++i)
        {
            if (brep->m_C2[i])
                SanitizeGeometryRecursive(*brep->m_C2[i]);
        }
        for (int i = 0; i < brep->m_C3.Count(); ++i)
        {
            if (brep->m_C3[i])
                SanitizeGeometryRecursive(*brep->m_C3[i]);
        }
        for (int i = 0; i < brep->m_S.Count(); ++i)
        {
            if (brep->m_S[i])
                SanitizeGeometryRecursive(*brep->m_S[i]);
        }
    }
}

static CRhinoDoc* ResolveCreateDocOrThrow(
    const StrictDocRequest& strictReq,
    const std::string& liveHostGenerationId,
    const std::string& typeStr)
{
    (void)typeStr;
    return ResolveDocStrict(strictReq, liveHostGenerationId, true);
}

// Snapshot a newly created CRhinoObject into an ObjectSnapshot.
// Must be called on the main thread.
static ObjectSnapshot CaptureCreatedObject(const CRhinoObject* obj, CRhinoDoc* pDoc)
{
    ObjectSnapshot snap;
    snap.id = UuidToString(obj->Attributes().m_uuid);
    snap.type = ObjectTypeToString(obj->ObjectType());

    int layerIdx = obj->Attributes().m_layer_index;
    if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount())
    {
        ON_wString layerPath;
        pDoc->m_layer_table.GetLayerPathName(layerIdx, layerPath);
        snap.layer = WideToUtf8(layerPath);
    }
    else
    {
        snap.layer = "Default";
    }

    snap.name = WideToUtf8(obj->Attributes().m_name);
    snap.visible = obj->IsVisible();
    CaptureObjectState(obj, pDoc, snap);

    ON_BoundingBox bbox = obj->BoundingBox();
    if (bbox.IsValid())
    {
        snap.bbox.min = { RoundTo(bbox.m_min.x, 4), RoundTo(bbox.m_min.y, 4), RoundTo(bbox.m_min.z, 4) };
        snap.bbox.max = { RoundTo(bbox.m_max.x, 4), RoundTo(bbox.m_max.y, 4), RoundTo(bbox.m_max.z, 4) };
    }

    if (obj->Attributes().ColorSource() == ON::color_from_object)
    {
        ON_Color c = obj->Attributes().m_color;
        snap.color = ColorSnapshot{
            static_cast<int>(c.Red()),
            static_cast<int>(c.Green()),
            static_cast<int>(c.Blue())
        };
    }

    return snap;
}

static bool ValidateCreateUserStrings(const nlohmann::json& body)
{
    if (!body.contains("userStrings"))
        return false;
    if (!body["userStrings"].is_object())
        throw CreateHandlerError(400, "invalid_input", "'userStrings' must be a JSON object of non-empty strings");
    size_t totalBytes = 0;
    constexpr size_t kMaxCreateUserStringsBytes = 65536;
    std::unordered_set<std::string> lowerKeys;
    bool hasSpeckleProvenance = false;

    for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
    {
        if (it.key().empty() || it.key().find('\0') != std::string::npos)
            throw CreateHandlerError(400, "invalid_input", "userStrings keys must be non-empty strings without NUL bytes");
        const std::string lowerKey = AsciiLower(it.key());
        if (!lowerKeys.insert(lowerKey).second)
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "Duplicate userStrings key differing only by case: '" + it.key() + "'");
        }
        if (lowerKey.rfind("rook.speckle.", 0) == 0)
            hasSpeckleProvenance = true;

        if (!it.value().is_string())
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "userStrings['" + it.key() + "'] must be a non-empty string");
        }
        const std::string val = it.value().get<std::string>();
        if (val.empty() || val.find('\0') != std::string::npos)
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "userStrings['" + it.key() + "'] must be a non-empty string without NUL bytes");
        }
        totalBytes += it.key().size() + val.size();
        if (totalBytes > kMaxCreateUserStringsBytes)
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "userStrings exceed maximum 64 KiB budget");
        }
    }
    return hasSpeckleProvenance;
}

// Apply common attributes (name, layer/layerId, color, atomic userStrings) to object attributes.
static void ApplyCommonAttributes(ON_3dmObjectAttributes& attrs,
                                   const nlohmann::json& body,
                                   CRhinoDoc* pDoc)
{
    if (body.contains("name") && body["name"].is_string())
    {
        attrs.m_name = Utf8ToWide(body["name"].get<std::string>());
    }

    if (body.contains("layerId") && body["layerId"].is_string() &&
        !body["layerId"].get<std::string>().empty())
    {
        const std::string lid = body["layerId"].get<std::string>();
        const int idx = FindLayerIndexByUuid(pDoc, lid);
        if (idx < 0)
            throw std::invalid_argument("Layer ID not found: " + lid);
        attrs.m_layer_index = idx;
    }
    else if (body.contains("layer") && body["layer"].is_string())
    {
        std::string layerName = body["layer"].get<std::string>();
        auto ref = Rook::Infrastructure::ResolveLayerRef(pDoc, layerName, "layer");
        attrs.m_layer_index = ref.index;
    }

    if (body.contains("color"))
    {
        try
        {
            ON_Color c = ParseColor(body, "color");
            attrs.m_color = c;
            attrs.SetColorSource(ON::color_from_object);
        }
        catch (...) {}  // silently ignore bad color
    }

    if (body.contains("userStrings") && body["userStrings"].is_object())
    {
        for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
        {
            if (!attrs.SetUserString(
                    Utf8ToWide(it.key()),
                    Utf8ToWide(it.value().get<std::string>())))
            {
                throw std::runtime_error("Failed to attach userString '" + it.key() + "'");
            }
        }
    }
}

// Resolve a plane from the "plane" string field (XY, XZ, YZ).
static ON_Plane ResolvePlane(const nlohmann::json& body, const ON_3dPoint& center)
{
    std::string planeStr = body.value("plane", "XY");
    if (IEquals(planeStr, "XZ"))
        return ON_Plane(center, ON_3dVector::XAxis, ON_3dVector::ZAxis);
    if (IEquals(planeStr, "YZ"))
        return ON_Plane(center, ON_3dVector::YAxis, ON_3dVector::ZAxis);
    return ON_Plane(center, ON_3dVector::XAxis, ON_3dVector::YAxis);  // XY default
}

static bool TryParsePoint3dField(
    const nlohmann::json& body,
    const char* key,
    ON_3dPoint& pointOut)
{
    if (!body.contains(key) || !body[key].is_array() || body[key].size() < 3)
        return false;

    pointOut = ParsePoint3dOrDefault(body, key, ON_3dPoint::Origin);
    return true;
}

// ─── Type dispatch ──────────────────────────────────────────────────

struct ParsedMeshFace
{
    int count = 3;
    int idx[4] = {0, 0, 0, 0};
};

struct ParsedMeshPayload
{
    std::vector<ON_3dPoint> vertices;
    std::vector<ParsedMeshFace> faces;
    bool hasNormals = false;
    std::vector<ON_3dVector> normals;
    bool hasUvs = false;
    std::vector<ON_2fPoint> uvs;
    bool hasColors = false;
    std::vector<ON_Color> colors;
    bool hasExpectedDocUnits = false;
    ON::LengthUnitSystem expectedDocUnits = ON::LengthUnitSystem::None;
};

struct Parsed3dmPayload
{
    std::vector<unsigned char> bytes;
    bool hasTransform = false;
    ON_Xform rowXform = ON_Xform::IdentityTransformation;
    bool hasTransformUnits = false;
    ON::LengthUnitSystem transformUnits = ON::LengthUnitSystem::None;
    bool hasSourceUnits = false;
    ON::LengthUnitSystem sourceUnits = ON::LengthUnitSystem::None;
    bool hasFallbackSourceUnits = false;
    ON::LengthUnitSystem fallbackSourceUnits = ON::LengthUnitSystem::None;
    bool hasExpectedDocUnits = false;
    ON::LengthUnitSystem expectedDocUnits = ON::LengthUnitSystem::None;
};

static std::unique_ptr<ParsedMeshPayload> ParseMeshPayload(
    const nlohmann::json& body,
    bool hasSpeckleProvenance)
{
    constexpr size_t kMinVertices = 3;
    constexpr size_t kMaxVertices = 500000;
    constexpr size_t kMaxFaces = 1000000;

    auto out = std::make_unique<ParsedMeshPayload>();

    if (body.contains("expectedDocUnits") && !body["expectedDocUnits"].is_null())
    {
        if (!body["expectedDocUnits"].is_string())
            throw CreateHandlerError(400, "invalid_input", "'expectedDocUnits' must be a string");
        out->hasExpectedDocUnits = true;
        out->expectedDocUnits = ResolveRequiredUnitString(
            body["expectedDocUnits"].get<std::string>(), "expectedDocUnits");
    }
    else if (hasSpeckleProvenance)
    {
        throw CreateHandlerError(
            400,
            "custody_required",
            "Speckle MESH create requires 'expectedDocUnits'");
    }

    if (!body.contains("vertices") || !body["vertices"].is_array() || body["vertices"].empty())
        throw CreateHandlerError(400, "invalid_input", "MESH requires non-empty 'vertices' array");
    const auto& vertsJson = body["vertices"];
    if (vertsJson[0].is_array())
    {
        const size_t vCount = vertsJson.size();
        if (vCount < kMinVertices || vCount > kMaxVertices)
            throw CreateHandlerError(400, "invalid_input", "MESH vertexCount must be in [3, 500000]");
        out->vertices.reserve(vCount);
        for (const auto& item : vertsJson)
        {
            if (!item.is_array() || item.size() != 3)
                throw CreateHandlerError(400, "invalid_input", "Each MESH vertex must be a 3-number [x, y, z] triplet");
            AssertJsonNumber(item[0], "vertices");
            AssertJsonNumber(item[1], "vertices");
            AssertJsonNumber(item[2], "vertices");
            out->vertices.emplace_back(item[0].get<double>(), item[1].get<double>(), item[2].get<double>());
        }
    }
    else
    {
        if ((vertsJson.size() % 3) != 0)
            throw CreateHandlerError(400, "invalid_input", "Flat MESH 'vertices' length must be a multiple of 3");
        const size_t vCount = vertsJson.size() / 3;
        if (vCount < kMinVertices || vCount > kMaxVertices)
            throw CreateHandlerError(400, "invalid_input", "MESH vertexCount must be in [3, 500000]");
        out->vertices.reserve(vCount);
        for (size_t i = 0; i < vertsJson.size(); i += 3)
        {
            AssertJsonNumber(vertsJson[i], "vertices");
            AssertJsonNumber(vertsJson[i + 1], "vertices");
            AssertJsonNumber(vertsJson[i + 2], "vertices");
            out->vertices.emplace_back(
                vertsJson[i].get<double>(),
                vertsJson[i + 1].get<double>(),
                vertsJson[i + 2].get<double>());
        }
    }

    const int vCountInt = static_cast<int>(out->vertices.size());

    if (!body.contains("faces") || !body["faces"].is_array() || body["faces"].empty())
        throw CreateHandlerError(400, "invalid_input", "MESH requires non-empty 'faces' array");
    const auto& facesJson = body["faces"];
    if (facesJson.size() > kMaxFaces)
        throw CreateHandlerError(400, "invalid_input", "MESH faceCount exceeds 1,000,000 limit");
    out->faces.reserve(facesJson.size());

    auto parseIdx = [&](const nlohmann::json& e) -> int {
        if (e.is_boolean() || (!e.is_number_integer() && !e.is_number_unsigned()))
            throw CreateHandlerError(400, "invalid_input", "MESH face indices must be integers");
        const long long v = e.get<long long>();
        if (v < 0 || v >= vCountInt)
            throw CreateHandlerError(400, "invalid_input", "MESH face vertex index out of range");
        return static_cast<int>(v);
    };

    for (const auto& f : facesJson)
    {
        if (!f.is_array() || (f.size() != 3 && f.size() != 4))
            throw CreateHandlerError(400, "invalid_input", "Each MESH face must be a 3-int tri or 4-int quad tuple");
        ParsedMeshFace pf;
        pf.count = static_cast<int>(f.size());
        pf.idx[0] = parseIdx(f[0]);
        pf.idx[1] = parseIdx(f[1]);
        pf.idx[2] = parseIdx(f[2]);
        if (pf.count == 3)
        {
            if (pf.idx[0] == pf.idx[1] || pf.idx[1] == pf.idx[2] || pf.idx[0] == pf.idx[2])
                throw CreateHandlerError(400, "invalid_input", "MESH triangle must have 3 distinct vertex indices");
        }
        else
        {
            pf.idx[3] = parseIdx(f[3]);
            if (pf.idx[0] == pf.idx[1] || pf.idx[0] == pf.idx[2] || pf.idx[0] == pf.idx[3] ||
                pf.idx[1] == pf.idx[2] || pf.idx[1] == pf.idx[3] || pf.idx[2] == pf.idx[3])
            {
                throw CreateHandlerError(400, "invalid_input", "MESH quad must have 4 distinct vertex indices");
            }
        }
        out->faces.push_back(pf);
    }

    if (body.contains("normals") && !body["normals"].is_null())
    {
        const auto& nJson = body["normals"];
        if (!nJson.is_array() || nJson.size() != out->vertices.size())
            throw CreateHandlerError(400, "invalid_input", "MESH 'normals' count must match vertexCount");
        out->hasNormals = true;
        out->normals.reserve(nJson.size());
        for (const auto& item : nJson)
        {
            if (!item.is_array() || item.size() != 3)
                throw CreateHandlerError(400, "invalid_input", "Each MESH normal must be a 3-number vector");
            AssertJsonNumber(item[0], "normals");
            AssertJsonNumber(item[1], "normals");
            AssertJsonNumber(item[2], "normals");
            const double nx = item[0].get<double>();
            const double ny = item[1].get<double>();
            const double nz = item[2].get<double>();
            const double lenSq = nx * nx + ny * ny + nz * nz;
            if (!std::isfinite(lenSq) || lenSq <= 1e-24)
                throw CreateHandlerError(400, "invalid_input", "MESH normal vector cannot be zero or non-finite");
            const double invLen = 1.0 / std::sqrt(lenSq);
            out->normals.emplace_back(nx * invLen, ny * invLen, nz * invLen);
        }
    }

    if (body.contains("uvs") && !body["uvs"].is_null())
    {
        const auto& uvJson = body["uvs"];
        if (!uvJson.is_array() || uvJson.size() != out->vertices.size())
            throw CreateHandlerError(400, "invalid_input", "MESH 'uvs' count must match vertexCount");
        out->hasUvs = true;
        out->uvs.reserve(uvJson.size());
        for (const auto& item : uvJson)
        {
            if (!item.is_array() || item.size() != 2)
                throw CreateHandlerError(400, "invalid_input", "Each MESH UV entry must be a 2-number [u, v] pair");
            AssertJsonNumber(item[0], "uvs");
            AssertJsonNumber(item[1], "uvs");
            const float uf = static_cast<float>(item[0].get<double>());
            const float vf = static_cast<float>(item[1].get<double>());
            if (!std::isfinite(uf) || !std::isfinite(vf))
                throw CreateHandlerError(400, "invalid_input", "MESH UV overflows float32 finiteness");
            out->uvs.emplace_back(uf, vf);
        }
    }

    if (body.contains("colors") && !body["colors"].is_null())
    {
        const auto& cJson = body["colors"];
        if (!cJson.is_array() || cJson.size() != out->vertices.size())
            throw CreateHandlerError(400, "invalid_input", "MESH 'colors' count must match vertexCount");
        out->hasColors = true;
        out->colors.reserve(cJson.size());
        for (const auto& item : cJson)
        {
            if (item.is_boolean() || (!item.is_number_integer() && !item.is_number_unsigned()))
                throw CreateHandlerError(400, "invalid_input", "MESH 'colors' entries must be 32-bit integers");
            uint32_t argb = 0;
            if (item.is_number_unsigned())
            {
                const unsigned long long uval = item.get<unsigned long long>();
                if (uval > (std::numeric_limits<uint32_t>::max)())
                    throw CreateHandlerError(400, "invalid_input", "MESH color integer out of 32-bit range");
                argb = static_cast<uint32_t>(uval);
            }
            else
            {
                const long long sval = item.get<long long>();
                if (sval < (std::numeric_limits<int32_t>::min)() ||
                    sval > static_cast<long long>((std::numeric_limits<uint32_t>::max)()))
                {
                    throw CreateHandlerError(400, "invalid_input", "MESH color integer out of 32-bit range");
                }
                argb = static_cast<uint32_t>(static_cast<int32_t>(sval));
            }
            const int a = static_cast<int>((argb >> 24) & 0xFFu);
            const int r = static_cast<int>((argb >> 16) & 0xFFu);
            const int g = static_cast<int>((argb >> 8) & 0xFFu);
            const int b = static_cast<int>(argb & 0xFFu);
            out->colors.emplace_back(r, g, b, 255 - a);
        }
    }

    return out;
}

static std::unique_ptr<Parsed3dmPayload> Parse3dmPayload(
    const nlohmann::json& body,
    bool hasSpeckleProvenance)
{
    auto out = std::make_unique<Parsed3dmPayload>();

    if (body.contains("expectedDocUnits") && !body["expectedDocUnits"].is_null())
    {
        if (!body["expectedDocUnits"].is_string())
            throw CreateHandlerError(400, "invalid_input", "'expectedDocUnits' must be a string");
        out->hasExpectedDocUnits = true;
        out->expectedDocUnits = ResolveRequiredUnitString(
            body["expectedDocUnits"].get<std::string>(), "expectedDocUnits");
    }
    else if (hasSpeckleProvenance)
    {
        throw CreateHandlerError(
            400,
            "custody_required",
            "Speckle OPENNURBS_3DM create requires 'expectedDocUnits'");
    }

    if (body.contains("sourceUnits") && !body["sourceUnits"].is_null())
    {
        if (!body["sourceUnits"].is_string())
            throw CreateHandlerError(400, "invalid_input", "'sourceUnits' must be a string");
        out->hasSourceUnits = true;
        out->sourceUnits = ResolveRequiredUnitString(
            body["sourceUnits"].get<std::string>(), "sourceUnits");
    }

    if (body.contains("fallbackSourceUnits") && !body["fallbackSourceUnits"].is_null())
    {
        if (!body["fallbackSourceUnits"].is_string())
            throw CreateHandlerError(400, "invalid_input", "'fallbackSourceUnits' must be a string");
        out->hasFallbackSourceUnits = true;
        out->fallbackSourceUnits = ResolveRequiredUnitString(
            body["fallbackSourceUnits"].get<std::string>(), "fallbackSourceUnits");
    }

    if (body.contains("transformUnits") && !body["transformUnits"].is_null())
    {
        if (!body["transformUnits"].is_string())
            throw CreateHandlerError(400, "invalid_input", "'transformUnits' must be a string");
        out->hasTransformUnits = true;
        out->transformUnits = ResolveRequiredUnitString(
            body["transformUnits"].get<std::string>(), "transformUnits");
    }

    if (!body.contains("dataBase64") || !body["dataBase64"].is_string())
        throw CreateHandlerError(400, "invalid_3dm_blob", "OPENNURBS_3DM requires string 'dataBase64'");
    out->bytes = DecodeStrictBase643dm(body["dataBase64"].get<std::string>());

    if (body.contains("transform") && !body["transform"].is_null())
    {
        const auto& tf = body["transform"];
        if (!tf.is_array() || tf.size() != 16)
            throw CreateHandlerError(400, "invalid_input", "OPENNURBS_3DM 'transform' must be a 16-element array");
        double m[16] = {};
        for (size_t i = 0; i < 16; ++i)
        {
            AssertJsonNumber(tf[i], "transform");
            m[i] = tf[i].get<double>();
        }
        if (std::abs(m[12]) > 1e-12 || std::abs(m[13]) > 1e-12 ||
            std::abs(m[14]) > 1e-12 || std::abs(m[15] - 1.0) > 1e-9)
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "OPENNURBS_3DM 'transform' must be an affine matrix with [0,0,0,1] bottom row");
        }
        const double row0 = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
        const double row1 = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
        const double row2 = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
        const double maxRowNorm = (std::max)({row0, row1, row2});
        if (!std::isfinite(maxRowNorm) || !(maxRowNorm > 1e-12))
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "OPENNURBS_3DM 'transform' 3x3 linear block is degenerate or singular");
        }
        const double invS = 1.0 / maxRowNorm;
        const double a00 = m[0] * invS, a01 = m[1] * invS, a02 = m[2] * invS;
        const double a10 = m[4] * invS, a11 = m[5] * invS, a12 = m[6] * invS;
        const double a20 = m[8] * invS, a21 = m[9] * invS, a22 = m[10] * invS;
        const double normDet3x3 =
            a00 * (a11 * a22 - a12 * a21) -
            a01 * (a10 * a22 - a12 * a20) +
            a02 * (a10 * a21 - a11 * a20);
        if (!std::isfinite(normDet3x3) || !(std::abs(normDet3x3) > 1e-12))
        {
            throw CreateHandlerError(
                400,
                "invalid_input",
                "OPENNURBS_3DM 'transform' 3x3 linear block is degenerate or singular");
        }
        out->hasTransform = true;
        out->rowXform = ON_Xform::IdentityTransformation;
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 4; ++c)
                out->rowXform[r][c] = m[r * 4 + c];
        }
        out->rowXform[3][0] = 0.0;
        out->rowXform[3][1] = 0.0;
        out->rowXform[3][2] = 0.0;
        out->rowXform[3][3] = 1.0;
    }

    return out;
}

static void VerifyDocUnitsMatchOrThrow(
    const ON_UnitSystem& docUs,
    bool hasExpectedDocUnits,
    ON::LengthUnitSystem expectedDocUnits)
{
    if (docUs.UnitSystem() == ON::LengthUnitSystem::CustomUnits)
    {
        throw CreateHandlerError(
            400,
            "unsupported_units",
            "Active Rhino document uses CustomUnits which is unsupported by Speckle Phase 2B-1");
    }
    if (hasExpectedDocUnits && docUs.UnitSystem() != expectedDocUnits)
    {
        throw CreateHandlerError(
            400,
            "doc_units_mismatch",
            "Active Rhino document units changed relative to requested 'expectedDocUnits'");
    }
}

struct CreateResult {
    ON_UUID createdId = ON_nil_uuid;
    ObjectSnapshot snapshot;
};

static CreateResult FinalizeCreatedObject(
    const CRhinoObject* obj,
    CRhinoDoc* pDoc,
    ON_UUID& outCreatedId)
{
    if (!obj)
        throw std::runtime_error("Created object pointer is null");
    outCreatedId = obj->Attributes().m_uuid;
    CreateResult cr;
    cr.createdId = outCreatedId;
    cr.snapshot = CaptureCreatedObject(obj, pDoc);
    return cr;
}

static CreateResult CreatePoint(const nlohmann::json& body, CRhinoDoc* pDoc,
                                 ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint pt;
    if (body.contains("point"))
        pt = ParsePoint3d(body, "point");
    else if (body.contains("location"))
        pt = ParsePoint3d(body, "location");
    else
        throw std::invalid_argument("POINT requires 'point' or 'location'");

    auto* obj = pDoc->AddPointObject(pt, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create point object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateLine(const nlohmann::json& body, CRhinoDoc* pDoc,
                                ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint start = ParsePoint3d(body, "start");
    ON_3dPoint end = ParsePoint3d(body, "end");

    ON_LineCurve line(start, end);
    auto* obj = pDoc->AddCurveObject(line, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create line object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreatePolyline(const nlohmann::json& body, CRhinoDoc* pDoc,
                                    ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    auto points = ParsePointArray(body, "points");
    if (points.size() < 2)
        throw std::invalid_argument("POLYLINE requires at least 2 points");

    ON_Polyline polyline;
    for (const auto& pt : points)
        polyline.Append(pt);

    auto* obj = pDoc->AddCurveObject(polyline, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create polyline object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateCircle(const nlohmann::json& body, CRhinoDoc* pDoc,
                                  ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint center = ParsePoint3dOrDefault(body, "center", ON_3dPoint::Origin);
    double radius = body.value("radius", 0.0);
    if (radius <= 0)
        throw std::invalid_argument("CIRCLE requires a positive radius");

    ON_Plane plane = ResolvePlane(body, center);
    ON_Circle circle(plane, radius);

    auto* obj = pDoc->AddCurveObject(circle, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create circle object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateArc(const nlohmann::json& body, CRhinoDoc* pDoc,
                               ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint center = ParsePoint3dOrDefault(body, "center", ON_3dPoint::Origin);
    double radius = body.value("radius", 0.0);
    if (radius <= 0)
        throw std::invalid_argument("ARC requires a positive radius");

    double startAngleDeg = body.value("startAngle", 0.0);
    double endAngleDeg = body.value("endAngle", 360.0);
    double startRad = startAngleDeg * (ON_PI / 180.0);
    double endRad = endAngleDeg * (ON_PI / 180.0);

    ON_Plane plane = ResolvePlane(body, center);
    ON_Circle circle(plane, radius);
    ON_Arc arc(circle, ON_Interval(startRad, endRad));

    auto* obj = pDoc->AddCurveObject(arc, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create arc object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateRectangle(const nlohmann::json& body, CRhinoDoc* pDoc,
                                     ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    double width = body.value("width", 0.0);
    double height = body.value("height", 0.0);
    if (width <= 0 || height <= 0)
        throw std::invalid_argument("RECTANGLE requires positive width and height");

    ON_3dPoint origin = ParsePoint3dOrDefault(body, "origin",
        ParsePoint3dOrDefault(body, "corner", ON_3dPoint::Origin));

    // Build a closed polyline rectangle
    ON_Polyline rect;
    rect.Append(origin);
    rect.Append(origin + ON_3dVector(width, 0, 0));
    rect.Append(origin + ON_3dVector(width, height, 0));
    rect.Append(origin + ON_3dVector(0, height, 0));
    rect.Append(origin);  // close

    auto* obj = pDoc->AddCurveObject(rect, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create rectangle object");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateBox(const nlohmann::json& body, CRhinoDoc* pDoc,
                               ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint corner1;
    ON_3dPoint corner2;
    const bool hasCornerPair =
        TryParsePoint3dField(body, "corner1", corner1) &&
        TryParsePoint3dField(body, "corner2", corner2);

    // Accept width/depth/height or x/y/z
    double w = body.contains("width") ? body.value("width", 0.0) : body.value("x", 0.0);
    double d = body.contains("depth") ? body.value("depth", 0.0) : body.value("y", 0.0);
    double h = body.contains("height") ? body.value("height", 0.0) : body.value("z", 0.0);

    ON_3dPoint origin = ParsePoint3dOrDefault(body, "origin",
        ParsePoint3dOrDefault(body, "corner", ON_3dPoint::Origin));
    if (hasCornerPair)
    {
        origin = ON_3dPoint(
            (std::min)(corner1.x, corner2.x),
            (std::min)(corner1.y, corner2.y),
            (std::min)(corner1.z, corner2.z));
        w = std::abs(corner2.x - corner1.x);
        d = std::abs(corner2.y - corner1.y);
        h = std::abs(corner2.z - corner1.z);
    }
    if (w <= 0 || d <= 0 || h <= 0)
    {
        throw std::invalid_argument(
            "BOX requires either {origin|corner, width, depth, height} "
            "(or x/y/z aliases) or {corner1, corner2} with different coordinates");
    }

    // ON_BrepBox requires 8 corners in specific order
    ON_3dPoint corners[8];
    corners[0] = origin;
    corners[1] = origin + ON_3dVector(w, 0, 0);
    corners[2] = origin + ON_3dVector(w, d, 0);
    corners[3] = origin + ON_3dVector(0, d, 0);
    corners[4] = origin + ON_3dVector(0, 0, h);
    corners[5] = origin + ON_3dVector(w, 0, h);
    corners[6] = origin + ON_3dVector(w, d, h);
    corners[7] = origin + ON_3dVector(0, d, h);

    ON_Brep* pBrep = ON_BrepBox(corners);
    if (!pBrep)
        throw std::runtime_error("Failed to create box brep");

    auto* obj = pDoc->AddBrepObject(*pBrep, &attrs);
    delete pBrep;
    if (!obj)
        throw std::runtime_error("Failed to add box object to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateSphere(const nlohmann::json& body, CRhinoDoc* pDoc,
                                  ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint center = ParsePoint3dOrDefault(body, "center", ON_3dPoint::Origin);
    double radius = body.value("radius", 0.0);
    if (radius <= 0)
        throw std::invalid_argument("SPHERE requires a positive radius");

    ON_Sphere sphere(center, radius);
    ON_Brep* pBrep = ON_BrepSphere(sphere);
    if (!pBrep)
        throw std::runtime_error("Failed to create sphere brep");

    auto* obj = pDoc->AddBrepObject(*pBrep, &attrs);
    delete pBrep;
    if (!obj)
        throw std::runtime_error("Failed to add sphere object to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateCylinder(const nlohmann::json& body, CRhinoDoc* pDoc,
                                    ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    double radius = body.value("radius", 0.0);
    double height = body.value("height", 0.0);
    if (radius <= 0 || height == 0)
        throw std::invalid_argument("CYLINDER requires positive radius and non-zero height");

    ON_3dPoint center = ParsePoint3dOrDefault(body, "center",
        ParsePoint3dOrDefault(body, "base", ON_3dPoint::Origin));

    ON_Plane plane(center, ON_3dVector::ZAxis);
    ON_Circle circle(plane, radius);
    ON_Cylinder cylinder(circle, height);

    ON_Brep* pBrep = ON_BrepCylinder(cylinder, true, true);
    if (!pBrep)
        throw std::runtime_error("Failed to create cylinder brep");

    auto* obj = pDoc->AddBrepObject(*pBrep, &attrs);
    delete pBrep;
    if (!obj)
        throw std::runtime_error("Failed to add cylinder object to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateCone(const nlohmann::json& body, CRhinoDoc* pDoc,
                                ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    double radius = body.value("radius", 0.0);
    double height = body.value("height", 0.0);
    if (radius <= 0 || height == 0)
        throw std::invalid_argument("CONE requires positive radius and non-zero height");

    ON_3dPoint center = ParsePoint3dOrDefault(body, "center",
        ParsePoint3dOrDefault(body, "base", ON_3dPoint::Origin));

    // ON_Cone: plane at the base, height to the apex, radius at the base
    ON_Plane plane(center, ON_3dVector::ZAxis);
    ON_Cone cone(plane, height, radius);

    ON_Brep* pBrep = ON_BrepCone(cone, true);
    if (!pBrep)
        throw std::runtime_error("Failed to create cone brep");

    auto* obj = pDoc->AddBrepObject(*pBrep, &attrs);
    delete pBrep;
    if (!obj)
        throw std::runtime_error("Failed to add cone object to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateExtrude(const nlohmann::json& body, CRhinoDoc* pDoc,
                                   ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_UUID curveId = ParseUuid(body, "curveId");
    const CRhinoObject* curveObj = pDoc->LookupObject(curveId);
    if (!curveObj)
        throw std::invalid_argument("Curve not found: " + UuidToString(curveId));

    const ON_Curve* pCurve = ON_Curve::Cast(curveObj->Geometry());
    if (!pCurve)
        throw std::invalid_argument("Object is not a curve");

    // Direction: explicit direction vector, or height along Z
    ON_3dVector direction(0, 0, 0);
    if (body.contains("direction"))
    {
        direction = ParseVector3d(body, "direction");
    }
    else
    {
        double height = body.value("height", 0.0);
        if (height == 0)
            throw std::invalid_argument("EXTRUDE requires 'direction' or non-zero 'height'");
        direction = ON_3dVector(0, 0, height);
    }

    bool cap = body.value("cap", true);

    // Use Rhino's _ExtrudeCrv command for reliable results.
    // Note: RunScript creates its own undo record, which nests inside the caller's
    // UndoScope("Create Object"). A single Undo will revert both the extrusion
    // and the selection, which is the desired behavior.
    // Select the curve by UUID, then run the command.
    unsigned int docRuntimeSn = pDoc->RuntimeSerialNumber();
    std::string curveIdStr = UuidToString(curveId);
    ON_wString wCurveId = Utf8ToWide(curveIdStr);

    // Track objects before command
    ObjectDiffTracker tracker(pDoc);

    // Build the command: select by ID, then extrude with direction
    std::wstring script = L"_-SelId " + std::wstring(static_cast<const wchar_t*>(wCurveId)) +
        L" _-ExtrudeCrv _Solid=" + std::wstring(cap ? L"_Yes" : L"_No") +
        L" " + std::to_wstring(direction.x) + L"," +
        std::to_wstring(direction.y) + L"," +
        std::to_wstring(direction.z) + L"\n";

    RhinoApp().RunScript(docRuntimeSn, script.c_str(), 0);

    auto newObjects = tracker.GetNewObjects();
    if (newObjects.empty())
        throw std::runtime_error("Extrusion command did not create an object");

    // Return the first newly created object
    const CRhinoObject* newObj = pDoc->LookupObject(newObjects[0]);
    if (!newObj)
        throw std::runtime_error("Could not find extruded object");
    outCreatedId = newObj->Attributes().m_uuid;

    const bool hasExplicitLayer =
        (body.contains("layerId") && body["layerId"].is_string() && !body["layerId"].get<std::string>().empty()) ||
        (body.contains("layer") && body["layer"].is_string() && !body["layer"].get<std::string>().empty());
    const bool hasExplicitName = body.contains("name") && body["name"].is_string();
    const bool hasExplicitColor = attrs.ColorSource() == ON::color_from_object;
    const bool hasUserStringsAttr = body.contains("userStrings") && body["userStrings"].is_object();

    if (hasUserStringsAttr || hasExplicitLayer || hasExplicitName || hasExplicitColor)
    {
        ON_3dmObjectAttributes updated = newObj->Attributes();
        if (hasExplicitLayer)
            updated.m_layer_index = attrs.m_layer_index;
        if (hasExplicitName)
            updated.m_name = attrs.m_name;
        if (hasExplicitColor)
        {
            updated.m_color = attrs.m_color;
            updated.SetColorSource(ON::color_from_object);
        }
        if (hasUserStringsAttr)
        {
            for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
            {
                if (!updated.SetUserString(
                        Utf8ToWide(it.key()),
                        Utf8ToWide(it.value().get<std::string>())))
                {
                    if (pDoc->DeleteObject(CRhinoObjRef(newObj), true, true))
                        outCreatedId = ON_nil_uuid;
                    throw std::runtime_error("Failed to apply userString '" + it.key() + "' on extrusion");
                }
            }
        }
        if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(newObj), updated, true))
        {
            if (pDoc->DeleteObject(CRhinoObjRef(newObj), true, true))
                outCreatedId = ON_nil_uuid;
            throw std::runtime_error("Failed to modify extruded object attributes");
        }
        newObj = pDoc->LookupObject(newObjects[0]);
        if (!newObj)
            throw std::runtime_error("Extruded object disappeared after attribute update");
    }

    return FinalizeCreatedObject(newObj, pDoc, outCreatedId);
}

static CreateResult CreateInterpolatedCurve(const nlohmann::json& body, CRhinoDoc* pDoc,
                                             ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    auto points = ParsePointArray(body, "points");
    if (points.size() < 2)
        throw std::invalid_argument("INTERPOLATED_CURVE requires at least 2 points");

    int degree = body.value("degree", 3);
    degree = (std::max)(1, (std::min)(degree, 11));

    // Use RhinoInterpCurve for interpolated curve through points
    ON_3dPointArray ptArray;
    for (const auto& pt : points)
        ptArray.Append(pt);

    // RhinoInterpCurve(degree, points, start_tan, end_tan, knot_style)
    // knot_style 0 = uniform, nullptr tangents = natural end conditions
    ON_NurbsCurve* pCurve = RhinoInterpCurve(degree, ptArray, nullptr, nullptr, 0);
    if (!pCurve)
        throw std::runtime_error("Failed to create interpolated curve");

    auto* obj = pDoc->AddCurveObject(*pCurve, &attrs);
    delete pCurve;
    if (!obj)
        throw std::runtime_error("Failed to add interpolated curve to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateControlPointCurve(const nlohmann::json& body, CRhinoDoc* pDoc,
                                             ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    auto points = ParsePointArray(body, "points");
    if (points.size() < 2)
        throw std::invalid_argument("CONTROL_POINT_CURVE requires at least 2 points");

    int degree = body.value("degree", 3);
    int ptCount = static_cast<int>(points.size());
    degree = (std::max)(1, (std::min)(degree, ptCount - 1));

    // Build a clamped uniform NURBS curve with given control points
    ON_NurbsCurve curve(3, false, degree + 1, ptCount);

    // Clamped uniform knot vector
    curve.MakeClampedUniformKnotVector();

    for (int i = 0; i < ptCount; ++i)
        curve.SetCV(i, points[i]);

    auto* obj = pDoc->AddCurveObject(curve, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to add control point curve to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateText(const nlohmann::json& body, CRhinoDoc* pDoc,
                                ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    std::string text = body.value("text", "");
    if (text.empty())
        throw std::invalid_argument("TEXT requires non-empty 'text'");

    ON_3dPoint point = ParsePoint3dOrDefault(body, "point", ON_3dPoint::Origin);
    double height = body.value("height", 1.0);
    if (!(height > 0.0))
        throw std::invalid_argument("TEXT requires positive 'height'");

    ON_Plane plane = ON_Plane::World_xy;
    plane.origin = point;

    const auto dimContext = pDoc->DimStyleContext();
    const ON_DimStyle parentDimStyle = dimContext.CurrentDimStyle();
    ON_DimStyle dimStyle = parentDimStyle;
    dimStyle.SetTextHeight(height);

    std::string fontName = body.value("font", std::string("Arial"));
    bool bold = body.value("bold", false);
    bool italic = body.value("italic", false);

    ON_Font font;
    if (!font.SetFontCharacteristics(
            Utf8ToWide(fontName),
            bold,
            italic,
            false,
            false))
    {
        font = RhinoApp().AppSettings().DefaultFont();
    }
    dimStyle.SetFont(font);

    ON_Text textObject;
    const ON_wString wideText = Utf8ToWide(text);
    if (!textObject.Create(wideText, &dimStyle, plane))
        throw std::runtime_error("Failed to build text annotation");

    // Persist annotation-level overrides explicitly. Passing an override
    // dimstyle into ON_Text::Create() is not enough by itself for the final
    // object to retain height/font styling.
    textObject.SetTextHeight(&parentDimStyle, height);
    textObject.SetAnnotationFont(&font, &parentDimStyle);
    textObject.SetAnnotationBold(bold, &parentDimStyle);
    textObject.SetAnnotationItalic(italic, &parentDimStyle);
    if (!fontName.empty())
        textObject.SetAnnotationFacename(true, Utf8ToWide(fontName), &parentDimStyle);

    auto* textRhinoObject = pDoc->CreateTextObject(textObject, &attrs);
    if (!textRhinoObject)
        throw std::runtime_error("Failed to create text object");

    if (!pDoc->AddObject(textRhinoObject))
    {
        delete textRhinoObject;
        throw std::runtime_error("Failed to add text object to document");
    }

    return FinalizeCreatedObject(textRhinoObject, pDoc, outCreatedId);
}

static CreateResult CreateLinearDimension(const nlohmann::json& body, CRhinoDoc* pDoc,
                                           ON_3dmObjectAttributes& attrs, ON_UUID& outCreatedId)
{
    ON_3dPoint start = ParsePoint3d(body, "start");
    ON_3dPoint end = ParsePoint3d(body, "end");
    double offset = body.value("offset", 1.0);

    ON_3dVector direction = end - start;
    if (!direction.Unitize())
        throw std::invalid_argument("DIMENSION_LINEAR requires distinct start and end points");

    ON_3dVector perpDir = ON_CrossProduct(direction, ON_3dVector::ZAxis);
    if (!perpDir.Unitize())
    {
        perpDir = ON_CrossProduct(direction, ON_3dVector::YAxis);
        if (!perpDir.Unitize())
            throw std::runtime_error("Failed to construct linear dimension plane");
    }

    const ON_3dPoint mid = start + 0.5 * (end - start);
    const ON_3dPoint offsetPoint = mid + offset * perpDir;
    ON_3dVector planeNormal = ON_CrossProduct(direction, perpDir);
    if (!planeNormal.Unitize())
        planeNormal = ON_3dVector::ZAxis;

    const auto dimContext = pDoc->DimStyleContext();
    auto* obj = pDoc->AddDimLinearObject(
        start,
        end,
        offsetPoint,
        planeNormal,
        &dimContext.CurrentDimStyle(),
        &attrs);
    if (!obj)
        throw std::runtime_error("Failed to create linear dimension");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateMesh(
    const ParsedMeshPayload& payload,
    CRhinoDoc* pDoc,
    ON_3dmObjectAttributes& attrs,
    ON_UUID& outCreatedId)
{
    const ON_UnitSystem& docUs = pDoc->Properties().ModelUnitsAndTolerances().m_unit_system;
    VerifyDocUnitsMatchOrThrow(docUs, payload.hasExpectedDocUnits, payload.expectedDocUnits);

    const int vertexCount = static_cast<int>(payload.vertices.size());
    const int faceCount = static_cast<int>(payload.faces.size());

    ON_Mesh mesh(faceCount, vertexCount, payload.hasNormals, payload.hasUvs);

    ON_3dPointArray& dv = mesh.DoublePrecisionVertices();
    dv.Reserve(vertexCount);
    for (const auto& pt : payload.vertices)
        dv.Append(pt);
    mesh.UpdateSinglePrecisionVertices();
    if (!mesh.HasSynchronizedDoubleAndSinglePrecisionVertices() ||
        mesh.VertexCount() != vertexCount)
    {
        throw CreateHandlerError(400, "invalid_input", "Failed to synchronize double/single precision mesh vertices");
    }

    for (int i = 0; i < faceCount; ++i)
    {
        const auto& f = payload.faces[static_cast<size_t>(i)];
        const bool ok = (f.count == 3)
            ? mesh.SetTriangle(i, f.idx[0], f.idx[1], f.idx[2])
            : mesh.SetQuad(i, f.idx[0], f.idx[1], f.idx[2], f.idx[3]);
        if (!ok)
            throw CreateHandlerError(400, "invalid_input", "Failed to assign mesh face at index " + std::to_string(i));
    }
    if (mesh.FaceCount() != faceCount)
        throw CreateHandlerError(400, "invalid_input", "Constructed mesh face count mismatch");

    if (payload.hasNormals)
    {
        mesh.m_N.Reserve(vertexCount);
        for (const auto& n : payload.normals)
            mesh.m_N.Append(ON_3fVector(static_cast<float>(n.x), static_cast<float>(n.y), static_cast<float>(n.z)));
    }
    else
    {
        if (!mesh.ComputeVertexNormals())
            throw CreateHandlerError(400, "invalid_input", "Failed to compute vertex normals on mesh");
    }

    if (payload.hasUvs)
    {
        mesh.m_T.Reserve(vertexCount);
        for (const auto& uv : payload.uvs)
            mesh.m_T.Append(uv);
    }

    if (payload.hasColors)
    {
        mesh.m_C.Reserve(vertexCount);
        for (const auto& c : payload.colors)
            mesh.m_C.Append(c);
    }

    mesh.Compact();
    if (!mesh.IsValid())
        throw CreateHandlerError(400, "invalid_input", "Constructed ON_Mesh failed OpenNURBS IsValid()");

    const CRhinoMeshObject* obj = pDoc->AddMeshObject(mesh, &attrs);
    if (!obj)
        throw std::runtime_error("Failed to add mesh object to document");

    return FinalizeCreatedObject(obj, pDoc, outCreatedId);
}

static CreateResult CreateOpenNurbs3dm(
    const Parsed3dmPayload& payload,
    CRhinoDoc* pDoc,
    ON_3dmObjectAttributes& attrs,
    ON_UUID& outCreatedId,
    unsigned int& outCreatedSn)
{
    ON_Buffer onBuf;
    if (onBuf.Write(payload.bytes.size(), payload.bytes.data()) != payload.bytes.size() ||
        !onBuf.SeekFromStart(0))
    {
        throw CreateHandlerError(400, "invalid_3dm_blob", "Failed to populate ON_Buffer from .3dm bytes");
    }

    ON_BinaryArchiveBuffer archive(ON::archive_mode::read3dm, &onBuf);
    if (!archive.SetShouldSerializeUserDataDefault(false))
        throw CreateHandlerError(400, "invalid_3dm_blob", "Failed to disable archive user-data serialization");

    ONX_Model model;
    if (!model.Read(archive))
        throw CreateHandlerError(400, "invalid_3dm_blob", "Failed to deserialize OpenNURBS .3dm archive");

    int geomCount = 0;
    const ON_ModelGeometryComponent* singleMgc = nullptr;
    {
        ONX_ModelComponentIterator it(model, ON_ModelComponent::Type::ModelGeometry);
        for (const ON_ModelComponent* c = it.FirstComponent(); c; c = it.NextComponent())
        {
            ++geomCount;
            if (!singleMgc)
                singleMgc = ON_ModelGeometryComponent::Cast(c);
        }
    }
    int lightCount = 0;
    {
        ONX_ModelComponentIterator it(model, ON_ModelComponent::Type::RenderLight);
        for (const ON_ModelComponent* c = it.FirstComponent(); c; c = it.NextComponent())
            ++lightCount;
    }

    if (geomCount + lightCount != 1)
    {
        throw CreateHandlerError(
            400,
            "invalid_3dm_blob",
            "OPENNURBS_3DM archive must contain exactly 1 geometry component (found " +
            std::to_string(geomCount) + " model geometries and " +
            std::to_string(lightCount) + " render lights)");
    }

    // Reconcile archive and document units BEFORE type rejection / Hatch fallback!
    const ON_UnitSystem& docUs = pDoc->Properties().ModelUnitsAndTolerances().m_unit_system;
    VerifyDocUnitsMatchOrThrow(docUs, payload.hasExpectedDocUnits, payload.expectedDocUnits);

    const ON_UnitSystem& archiveUs = model.m_settings.m_ModelUnitsAndTolerances.m_unit_system;
    if (archiveUs.UnitSystem() == ON::LengthUnitSystem::CustomUnits)
    {
        throw CreateHandlerError(
            400,
            "unsupported_units",
            "Embedded .3dm archive uses CustomUnits which is unsupported");
    }

    ON_UnitSystem resolvedSourceUs = archiveUs;
    const bool archiveHasConcrete = IsConcreteLengthUnit(archiveUs.UnitSystem());
    if (archiveHasConcrete)
    {
        if (payload.hasSourceUnits && archiveUs.UnitSystem() != payload.sourceUnits)
        {
            throw CreateHandlerError(
                400,
                "unit_mismatch",
                "Embedded .3dm archive units conflict with supplied 'sourceUnits'");
        }
    }
    else if (payload.hasSourceUnits)
    {
        resolvedSourceUs = ON_UnitSystem(payload.sourceUnits);
    }
    else if (payload.hasFallbackSourceUnits)
    {
        resolvedSourceUs = ON_UnitSystem(payload.fallbackSourceUnits);
    }
    else
    {
        throw CreateHandlerError(
            400,
            "missing_units",
            "Neither embedded .3dm archive nor request specifies concrete source length units");
    }

    const double unitScale = ON::UnitScale(resolvedSourceUs, docUs);
    if (!std::isfinite(unitScale) || unitScale <= 0.0)
        throw CreateHandlerError(400, "unsupported_units", "Invalid ON::UnitScale between source and doc units");

    if (lightCount == 1 && geomCount == 0)
    {
        throw CreateHandlerError(
            400,
            "unsupported_3dm_geometry_type",
            "RenderLight objects are not supported for Rhino reference materialization");
    }

    if (!singleMgc)
        throw CreateHandlerError(400, "invalid_3dm_blob", "Missing ModelGeometry component in .3dm archive");
    const ON_Geometry* geom = singleMgc->Geometry(nullptr);
    if (!geom)
        throw CreateHandlerError(400, "invalid_3dm_blob", "ModelGeometry component has null geometry");

    // Reject unsupported geometry subtypes BEFORE ON_Surface cast or doc mutation.
    if (ON_ClippingPlaneSurface::Cast(geom) ||
        ON_Hatch::Cast(geom) ||
        ON_Annotation::Cast(geom) ||
        ON_InstanceRef::Cast(geom) ||
        ON_Light::Cast(geom) ||
        ON_PointCloud::Cast(geom))
    {
        throw CreateHandlerError(
            400,
            "unsupported_3dm_geometry_type",
            "Unsupported OpenNURBS geometry subtype in .3dm payload");
    }

    std::unique_ptr<ON_Geometry> dupGeom(geom->Duplicate());
    if (!dupGeom)
        throw CreateHandlerError(400, "invalid_3dm_blob", "Failed to duplicate decoded .3dm geometry");

    SanitizeGeometryRecursive(*dupGeom);

    if (!dupGeom->IsValid())
    {
        throw CreateHandlerError(
            400,
            "invalid_3dm_geometry",
            "Decoded .3dm geometry failed OpenNURBS IsValid() prior to transform");
    }

    ON_Xform effectiveRowXform = payload.rowXform;
    if (payload.hasTransform && payload.hasTransformUnits &&
        payload.transformUnits != resolvedSourceUs.UnitSystem())
    {
        const double tfScale = ON::UnitScale(ON_UnitSystem(payload.transformUnits), resolvedSourceUs);
        if (!std::isfinite(tfScale) || tfScale <= 0.0)
            throw CreateHandlerError(400, "unsupported_units", "Invalid ON::UnitScale between transformUnits and source units");
        effectiveRowXform.m_xform[0][3] *= tfScale;
        effectiveRowXform.m_xform[1][3] *= tfScale;
        effectiveRowXform.m_xform[2][3] *= tfScale;
    }

    const ON_Xform combined = payload.hasTransform
        ? (ON_Xform::DiagonalTransformation(unitScale, unitScale, unitScale) * effectiveRowXform)
        : ON_Xform::DiagonalTransformation(unitScale, unitScale, unitScale);

    if (ON_Extrusion* ext = ON_Extrusion::Cast(dupGeom.get()))
    {
        if (!combined.IsIdentity() && combined.IsSimilarity() != 1)
        {
            ON_Brep* brepFromExt = ext->BrepForm();
            if (!brepFromExt)
                throw CreateHandlerError(400, "transform_failed", "Failed to convert reflected/sheared ON_Extrusion to BrepForm");
            dupGeom.reset(brepFromExt);
            SanitizeGeometryRecursive(*dupGeom);
        }
    }

    if (!combined.IsIdentity())
    {
        if (!dupGeom->Transform(combined) || !dupGeom->IsValid())
            throw CreateHandlerError(400, "transform_failed", "Failed to apply unit/affine transform cleanly to .3dm geometry");
    }

    if (ON_Brep* brep = ON_Brep::Cast(dupGeom.get()))
    {
        if (combined.Determinant() < 0.0 && brep->IsSolid() && brep->SolidOrientation() == -1)
        {
            brep->Flip();
            if (!brep->IsValid() || brep->SolidOrientation() != 1)
                throw CreateHandlerError(400, "transform_failed", "Reflected solid orientation repair failed");
        }
    }

    const CRhinoObject* addedObj = nullptr;
    if (const ON_Brep* brep = ON_Brep::Cast(dupGeom.get()))
    {
        addedObj = pDoc->AddBrepObject(*brep, &attrs);
    }
    else if (const ON_Extrusion* ext = ON_Extrusion::Cast(dupGeom.get()))
    {
        addedObj = pDoc->AddExtrusionObject(*ext, &attrs);
        if (!addedObj)
        {
            std::unique_ptr<ON_Brep> fallbackBrep(ext->BrepForm());
            if (!fallbackBrep)
                throw std::runtime_error("Failed to convert ON_Extrusion to BrepForm on add fallback");
            SanitizeGeometryRecursive(*fallbackBrep);
            addedObj = pDoc->AddBrepObject(*fallbackBrep, &attrs);
        }
    }
    else if (const ON_SubD* subd = ON_SubD::Cast(dupGeom.get()))
    {
        if (ON_UuidIsNil(attrs.m_uuid))
            attrs.m_uuid = ON_CreateId();
        ON_SubDRef subdRef = ON_SubDRef::CreateReferenceForExperts(*subd);
        const unsigned int sn = CRhinoSubDObject::AddToDocument(subdRef, attrs, pDoc->RuntimeSerialNumber());
        if (sn == 0)
            throw std::runtime_error("Failed to add ON_SubD object to document");
        outCreatedSn = sn;
        outCreatedId = attrs.m_uuid;
        addedObj = CRhinoObject::FromRuntimeSerialNumber(pDoc->RuntimeSerialNumber(), sn);
        if (!addedObj)
            throw std::runtime_error("Failed to resolve added CRhinoSubDObject by runtime serial");
    }
    else if (const ON_Mesh* mesh = ON_Mesh::Cast(dupGeom.get()))
    {
        addedObj = pDoc->AddMeshObject(*mesh, &attrs);
    }
    else if (const ON_Curve* curve = ON_Curve::Cast(dupGeom.get()))
    {
        addedObj = pDoc->AddCurveObject(*curve, &attrs);
    }
    else if (const ON_Surface* srf = ON_Surface::Cast(dupGeom.get()))
    {
        std::unique_ptr<ON_Brep> srfBrep(srf->BrepForm());
        if (!srfBrep)
            throw CreateHandlerError(400, "unsupported_3dm_geometry_type", "Surface could not convert to BrepForm");
        SanitizeGeometryRecursive(*srfBrep);
        addedObj = pDoc->AddBrepObject(*srfBrep, &attrs);
    }
    else if (const ON_Point* pt = ON_Point::Cast(dupGeom.get()))
    {
        addedObj = pDoc->AddPointObject(pt->point, &attrs);
    }
    else
    {
        throw CreateHandlerError(
            400,
            "unsupported_3dm_geometry_type",
            "Unsupported OpenNURBS geometry class in .3dm payload");
    }

    if (!addedObj)
        throw std::runtime_error("Failed to add decoded .3dm geometry to document");

    return FinalizeCreatedObject(addedObj, pDoc, outCreatedId);
}

// ─── POST /create ───────────────────────────────────────────────────

void HandleCreate(const httplib::Request& req, httplib::Response& res)
{
    HandleCreateWithBody(req, req.body, res);
}

void HandleCreateWithBody(const httplib::Request& req, const std::string& rawBody, httplib::Response& res)
{
    // Parse body on worker thread
    nlohmann::json body;

    if (!rawBody.empty())
    {
        body = nlohmann::json::parse(rawBody, nullptr, false);
        if (body.is_discarded() || !body.is_object())
        {
            CRookServer::SendError(res, "Invalid JSON body");
            return;
        }
    }
    else
    {
        CRookServer::SendError(res, "Request body is required");
        return;
    }

    if (!body.contains("type") || !body["type"].is_string())
    {
        CRookServer::SendError(res, "Missing required field: type");
        return;
    }

    bool hasSpeckleProvenance = false;
    try
    {
        hasSpeckleProvenance = ValidateCreateUserStrings(body);
    }
    catch (const CreateHandlerError& ex)
    {
        SendCreateHandlerError(res, ex);
        return;
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", "invalid_input"},
            {"error", ex.what()},
        });
        return;
    }

    const StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
    if (hasSpeckleProvenance)
    {
        if (!strictReq.parseErrorCode.empty())
        {
            SendCreateHandlerError(
                res,
                CreateHandlerError(400, strictReq.parseErrorCode, strictReq.parseErrorMessage));
            return;
        }
        if (!strictReq.strictDocumentSerial ||
            strictReq.expectedHostGenerationId.empty() ||
            strictReq.docSn == 0)
        {
            SendCreateHandlerError(
                res,
                CreateHandlerError(
                    400,
                    "custody_required",
                    "Speckle provenance /create requires strictDocumentSerial=true, "
                    "non-empty expectedHostGenerationId, and positive documentSerialNumber"));
            return;
        }
    }

    std::string typeStr = body["type"].get<std::string>();
    const bool hasUserStrings = body.contains("userStrings") && body["userStrings"].is_object();
    std::vector<std::pair<std::string, std::string>> expectedUserStrings;
    if (hasUserStrings)
    {
        expectedUserStrings.reserve(body["userStrings"].size());
        for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
            expectedUserStrings.emplace_back(it.key(), it.value().get<std::string>());
    }

    std::unique_ptr<ParsedMeshPayload> meshPayload;
    std::unique_ptr<Parsed3dmPayload> dmPayload;
    nlohmann::json dispatchBody;
    bool hasTopExpectedDocUnits = false;
    ON::LengthUnitSystem topExpectedDocUnits = ON::LengthUnitSystem::None;

    try
    {
        if (body.contains("expectedDocUnits") && !body["expectedDocUnits"].is_null())
        {
            if (!body["expectedDocUnits"].is_string())
                throw CreateHandlerError(400, "invalid_input", "'expectedDocUnits' must be a string");
            hasTopExpectedDocUnits = true;
            topExpectedDocUnits = ResolveRequiredUnitString(
                body["expectedDocUnits"].get<std::string>(), "expectedDocUnits");
        }

        if (IEquals(typeStr, "MESH"))
        {
            meshPayload = ParseMeshPayload(body, hasSpeckleProvenance);
        }
        else if (IEquals(typeStr, "OPENNURBS_3DM"))
        {
            dmPayload = Parse3dmPayload(body, hasSpeckleProvenance);
        }
        else
        {
            dispatchBody = std::move(body);
        }

        if (meshPayload || dmPayload)
        {
            dispatchBody = nlohmann::json::object();
            for (const char* k : {"name", "layerId", "layer", "color", "userStrings"})
            {
                if (body.contains(k))
                    dispatchBody[k] = body[k];
            }
        }
    }
    catch (const CreateHandlerError& ex)
    {
        SendCreateHandlerError(res, ex);
        return;
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", "invalid_input"},
            {"error", ex.what()},
        });
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [strictReq,
         typeStr = std::move(typeStr),
         body = std::move(dispatchBody),
         hasUserStrings,
         hasTopExpectedDocUnits,
         topExpectedDocUnits,
         expectedUserStrings = std::move(expectedUserStrings),
         meshPayload = std::move(meshPayload),
         dmPayload = std::move(dmPayload)]() mutable -> WriteResult
    {
        const std::string liveGenId = CRookServer::Instance().HostGenerationId();
        CRhinoDoc* pDoc = ResolveCreateDocOrThrow(strictReq, liveGenId, typeStr);
        if (hasTopExpectedDocUnits)
        {
            VerifyDocUnitsMatchOrThrow(
                pDoc->Properties().ModelUnitsAndTolerances().m_unit_system,
                hasTopExpectedDocUnits,
                topExpectedDocUnits);
        }
        UndoScope undo(pDoc, L"Create Object");

        ON_3dmObjectAttributes attrs;
        ApplyCommonAttributes(attrs, body, pDoc);

        ON_UUID createdId = ON_nil_uuid;
        unsigned int createdRuntimeSn = 0;
        CreateResult cr;

        try
        {
            if (IEquals(typeStr, "POINT"))
                cr = CreatePoint(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "TEXT"))
                cr = CreateText(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "DIMENSION_LINEAR") ||
                     IEquals(typeStr, "DIMENSIONLINEAR") ||
                     IEquals(typeStr, "LINEAR_DIMENSION"))
                cr = CreateLinearDimension(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "LINE"))
                cr = CreateLine(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "POLYLINE"))
                cr = CreatePolyline(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "CIRCLE"))
                cr = CreateCircle(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "ARC"))
                cr = CreateArc(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "RECTANGLE"))
                cr = CreateRectangle(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "BOX"))
                cr = CreateBox(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "SPHERE"))
                cr = CreateSphere(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "CYLINDER"))
                cr = CreateCylinder(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "CONE"))
                cr = CreateCone(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "EXTRUDE"))
                cr = CreateExtrude(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "INTERPOLATED_CURVE"))
                cr = CreateInterpolatedCurve(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "CONTROL_POINT_CURVE"))
                cr = CreateControlPointCurve(body, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "MESH"))
                cr = CreateMesh(*meshPayload, pDoc, attrs, createdId);
            else if (IEquals(typeStr, "OPENNURBS_3DM"))
                cr = CreateOpenNurbs3dm(*dmPayload, pDoc, attrs, createdId, createdRuntimeSn);
            else
                throw std::invalid_argument("Unknown or unsupported geometry type: " + typeStr);

            pDoc->Redraw();

            if (hasUserStrings)
            {
                const CRhinoObject* createdObj = pDoc->LookupObject(createdId);
                if (!createdObj)
                    throw std::runtime_error("Created object disappeared before userStrings readback verification");
                cr.snapshot.userStrings = CaptureObjectUserStrings(createdObj);
                for (const auto& kv : expectedUserStrings)
                {
                    auto found = cr.snapshot.userStrings->find(kv.first);
                    if (found == cr.snapshot.userStrings->end() || found->second != kv.second)
                    {
                        throw std::runtime_error(
                            "Atomic userStrings readback mismatch for key '" + kv.first + "'");
                    }
                }
            }

            WriteResult wr;
            wr.success = true;
            wr.data = Serializer::SerializeObject(cr.snapshot);
            return wr;
        }
        catch (...)
        {
            if (!ON_UuidIsNil(createdId) || createdRuntimeSn != 0)
            {
                const CRhinoObject* createdObj = !ON_UuidIsNil(createdId)
                    ? pDoc->LookupObject(createdId)
                    : nullptr;
                if (!createdObj && createdRuntimeSn != 0)
                    createdObj = CRhinoObject::FromRuntimeSerialNumber(pDoc->RuntimeSerialNumber(), createdRuntimeSn);
                const bool deleted = createdObj
                    ? pDoc->DeleteObject(CRhinoObjRef(createdObj), true, true)
                    : false;
                if (!deleted)
                {
                    const std::string orphanStr = !ON_UuidIsNil(createdId)
                        ? UuidToString(createdId)
                        : ("runtime_sn:" + std::to_string(createdRuntimeSn));
                    throw CreateHandlerError(
                        500,
                        "atomic_tag_rollback_failed",
                        "Failed to roll back created object after post-creation verification error",
                        {{"orphanedObjectId", orphanStr}});
                }
            }
            throw;
        }
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const CreateHandlerError& ex)
    {
        SendCreateHandlerError(res, ex);
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

} // namespace Handlers
} // namespace Rook
