// BlocksHandler.cpp
//
// Block definition and instance operations (20 unique handlers).
// Covers CRUD, geometry management, instance ops, linked blocks, utilities.

#include "stdafx.h"
#include "Handlers/BlocksHandler.h"
#include "Handlers/GeometryHandler.h"
#include "UserData/RookBlockBasePointUserData.h"
#include "Infrastructure/LayerHelpers.h"
#include "Serialization/RhinoSerializer.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Infrastructure/PathValidation.h"
#include "Infrastructure/ShapeMetrics.h"
#include "Models/DocumentHelpers.h"
#include "Models/CombinedBounds.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <set>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdlib>
#include <ctime>
#include <functional>
#include <initializer_list>
#include <memory>
#include <random>
#include <sstream>
#include <unordered_map>

namespace Rook {
namespace Handlers {

// ─── Helpers ────────────────────────────────────────────────────────

static int FindDefByName(CRhinoDoc* pDoc, const std::string& name)
{
    ON_wString wName = Utf8ToWide(name);
    return pDoc->m_instance_definition_table.FindInstanceDefinition(wName);
}

// True when no instance in the document shows the block, neither on its own nor
// inside another block. GetReferences() and InUse(0) only see the former.
static bool IsUnused(const CRhinoInstanceDefinition* def)
{
    return !def->InUse(1);
}

static int FindMaterialIndex(CRhinoDoc* pDoc, const std::string& name)
{
    ON_wString wName = Utf8ToWide(name);
    int count = pDoc->m_material_table.MaterialCount();
    for (int i = 0; i < count; ++i)
    {
        const CRhinoMaterial& mat = pDoc->m_material_table[i];
        if (mat.IsDeleted()) continue;
        if (mat.Name().CompareNoCase(wName) == 0)
            return i;
    }
    return -1;
}

static std::string GetLayerFullPath(CRhinoDoc* pDoc, int layerIdx)
{
    ON_wString fullPath;
    pDoc->m_layer_table.GetLayerPathName(layerIdx, fullPath);
    return WideToUtf8(fullPath);
}

// Decompose an instance xform into its translation and rotation
// components and return a new xform with scale reset to identity
// while translation + rotation are preserved. The public tool
// contract for /block/reset-scale{,-batch} is "reset scale to
// 1,1,1" — NOT "reset to identity orientation at the origin."
// An earlier version of both handlers extracted only translation,
// silently destroying rotation on every rotated block instance
// (flagged Codex 2026-04-20 review of PR #77).
//
// Column-length decomposition: the 3x3 linear part's columns
// encode per-axis rotation*scale. Dividing each column by its
// length produces an orthonormal rotation, which is recombined
// with the original translation.
//
// Reflection caveat: if oldXform includes reflection (e.g. mirror),
// column-length drops the sign — the result is pure rotation with
// determinant +1 rather than rotation*reflection (-1). That's
// consistent with the "reset scale" contract since reflection is
// a form of scaling; callers who want to preserve reflection can't
// use this route.
//
// Degenerate-scale guard: if any column has zero length (degenerate
// scale along that axis, shouldn't happen from Rhino's UI but
// possible via scripted insert), fall back to translation-only
// rather than producing NaN rows. This matches the legacy
// behavior on that edge case.
static ON_Xform BuildResetScaleXform(const ON_Xform& oldXform)
{
    const ON_3dVector translation(oldXform[0][3], oldXform[1][3], oldXform[2][3]);

    const double sx = ON_3dVector(oldXform[0][0], oldXform[1][0], oldXform[2][0]).Length();
    const double sy = ON_3dVector(oldXform[0][1], oldXform[1][1], oldXform[2][1]).Length();
    const double sz = ON_3dVector(oldXform[0][2], oldXform[1][2], oldXform[2][2]).Length();

    if (sx <= ON_EPSILON || sy <= ON_EPSILON || sz <= ON_EPSILON)
        return ON_Xform::TranslationTransformation(translation);

    ON_Xform result = ON_Xform::IdentityTransformation;
    result[0][0] = oldXform[0][0] / sx; result[1][0] = oldXform[1][0] / sx; result[2][0] = oldXform[2][0] / sx;
    result[0][1] = oldXform[0][1] / sy; result[1][1] = oldXform[1][1] / sy; result[2][1] = oldXform[2][1] / sy;
    result[0][2] = oldXform[0][2] / sz; result[1][2] = oldXform[1][2] / sz; result[2][2] = oldXform[2][2] / sz;
    result[0][3] = translation.x;
    result[1][3] = translation.y;
    result[2][3] = translation.z;
    return result;
}

static std::vector<ON_UUID> ParseInstanceIds(const nlohmann::json& body)
{
    std::vector<ON_UUID> ids;
    if (body.contains("ids") && body["ids"].is_array())
    {
        for (const auto& el : body["ids"])
        {
            if (!el.is_string()) continue;
            ON_UUID id = ON_UuidFromString(Utf8ToWide(el.get<std::string>()));
            if (!ON_UuidIsNil(id))
                ids.push_back(id);
        }
    }
    else if (body.contains("id") && body["id"].is_string())
    {
        ON_UUID id = ON_UuidFromString(Utf8ToWide(body["id"].get<std::string>()));
        if (!ON_UuidIsNil(id))
            ids.push_back(id);
    }
    return ids;
}

// Why an instance is still in the document, in the words of rhino_delete.
// Empty when it was deleted.
struct DeleteRefusal
{
    std::string reason;
    std::string message;
    explicit operator bool() const { return !reason.empty(); }
};

// Deletes an instance that is about to be made again in another form.
// Rhino keeps a locked, hidden or reference object and only says so in the
// return value; making the new instance anyway leaves two of them. A refused
// delete changes nothing, so the caller can stop there.
static DeleteRefusal DeleteInstance(CRhinoDoc* pDoc, const CRhinoObject* obj)
{
    if (pDoc->DeleteObject(CRhinoObjRef(obj), /*bQuiet*/ true)) return {};

    const std::string id = UuidToString(obj->Attributes().m_uuid);
    const int layerIdx = obj->Attributes().m_layer_index;

    if (obj->IsReference())
        return { "not_deletable", "Block instance " + id +
            " belongs to a reference file and cannot be changed here. Nothing was changed." };
    if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount() &&
        pDoc->m_layer_table[layerIdx].IsLocked())
        return { "locked", "Block instance " + id + " is on the locked layer '" +
            WideToUtf8(pDoc->m_layer_table[layerIdx].Name()) +
            "'. It was left as it is. Unlock the layer with rhino_layer_lock, then retry." };
    if (obj->Attributes().Mode() == ON::locked_object)
        return { "locked", "Block instance " + id +
            " is locked. It was left as it is. Unlock it, for example with doc.Objects.Unlock in rhino_execute, then retry." };
    if (obj->Attributes().Mode() == ON::hidden_object)
        return { "hidden", "Block instance " + id +
            " is hidden. It was left as it is. Show it with rhino_block_set_instance_visibility, then retry." };
    return { "not_deletable", "Rhino did not delete block instance " + id + ". It was left as it is." };
}

// Deletes the copies a definition was built from. A copy has the attributes of
// its source, so it can be locked, hidden or on a locked layer; it goes anyway.
static void DeleteTemporaryCopies(CRhinoDoc* pDoc, const std::vector<ON_UUID>& tempIds)
{
    for (const ON_UUID& tid : tempIds)
        pDoc->DeleteObject(CRhinoObjRef(pDoc->RuntimeSerialNumber(), tid),
            /*bQuiet*/ true, /*bIgnoreModes*/ true);
}

// Refuses a call that is to delete its originals when Rhino would keep one of
// them: the object would then be both in the model and in the block. Names every
// such object, before anything is changed.
static void RequireDeletableOriginals(CRhinoDoc* pDoc,
    const std::vector<const CRhinoObject*>& sources, const char* option)
{
    std::string kept;
    int count = 0;
    for (const CRhinoObject* obj : sources)
    {
        const int layerIdx = obj->Attributes().m_layer_index;
        std::string why;
        if (obj->IsReference())
            why = "in a reference file";
        else if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount() &&
            pDoc->m_layer_table[layerIdx].IsLocked())
            why = "on the locked layer '" + WideToUtf8(pDoc->m_layer_table[layerIdx].Name()) + "'";
        else if (obj->Attributes().Mode() == ON::locked_object)
            why = "locked";
        else if (obj->Attributes().Mode() == ON::hidden_object)
            why = "hidden";
        else if (!obj->IsDeletable())
            why = "not deletable";
        else
            continue;
        if (++count <= 20)
            kept += (kept.empty() ? "" : "; ") + UuidToString(obj->Attributes().m_uuid) + " is " + why;
    }
    if (count == 0) return;
    if (count > 20) kept += "; and " + std::to_string(count - 20) + " more";

    throw std::invalid_argument(
        "Rhino would not delete these originals: " + kept + ". Nothing was changed. "
        "Unlock or show them, then retry, or send " + option + "=false to keep all originals in the model.");
}

// Deletes the originals. True when none of them is left.
static bool DeleteOriginals(CRhinoDoc* pDoc, const std::vector<ON_UUID>& ids)
{
    bool allGone = true;
    for (const ON_UUID& id : ids)
    {
        pDoc->DeleteObject(CRhinoObjRef(pDoc->RuntimeSerialNumber(), id), /*bQuiet*/ true);
        const CRhinoObject* left = pDoc->LookupObject(id);
        if (left && !left->IsDeleted()) allGone = false;
    }
    return allGone;
}

static std::vector<ON_UUID> ParseUuidsFromAliases(
    const nlohmann::json& body,
    std::initializer_list<const char*> keys)
{
    for (const char* key : keys)
    {
        try
        {
            auto ids = ParseUuids(body, key);
            if (!ids.empty())
                return ids;
        }
        catch (...) {}
    }
    return {};
}

static bool TryParseUuidFromAliases(
    const nlohmann::json& body,
    std::initializer_list<const char*> keys,
    ON_UUID& uuidOut,
    std::string* errorOut = nullptr)
{
    for (const char* key : keys)
    {
        if (!body.contains(key))
            continue;

        try
        {
            uuidOut = ParseUuid(body, key);
            return true;
        }
        catch (const std::invalid_argument& ex)
        {
            if (errorOut)
                *errorOut = ex.what();
            return false;
        }
    }

    if (errorOut)
        *errorOut = "Missing required parameter";
    return false;
}

static ON_3dPoint ParsePoint3dFromAliases(
    const nlohmann::json& body,
    std::initializer_list<const char*> keys,
    const ON_3dPoint& defaultValue)
{
    for (const char* key : keys)
    {
        if (!body.contains(key))
            continue;
        return ParsePoint3dOrDefault(body, key, defaultValue);
    }
    return defaultValue;
}

static bool ParseBoolFromAliases(
    const nlohmann::json& body,
    std::initializer_list<const char*> keys,
    bool defaultValue)
{
    for (const char* key : keys)
    {
        if (body.contains(key) && body[key].is_boolean())
            return body[key].get<bool>();
    }
    return defaultValue;
}

static bool TryParseRgb(const nlohmann::json& value, ON_Color& colorOut)
{
    if (!value.is_array() || value.size() < 3)
        return false;

    int r = std::clamp(value[0].get<int>(), 0, 255);
    int g = std::clamp(value[1].get<int>(), 0, 255);
    int b = std::clamp(value[2].get<int>(), 0, 255);
    colorOut = ON_Color(r, g, b);
    return true;
}

static std::string BlockUserStringKey(const std::string& blockName, const std::string& key)
{
    return "RookBlock::" + blockName + "::" + key;
}

static bool MatchNamePattern(const std::string& value, const std::string& pattern)
{
    if (pattern.empty())
        return true;

    const bool starts = pattern.front() == '*';
    const bool ends = pattern.back() == '*';
    const std::string token = pattern.substr(starts ? 1 : 0, pattern.size() - (starts ? 1 : 0) - (ends ? 1 : 0));

    if (starts && ends)
        return value.find(token) != std::string::npos;
    if (ends)
        return value.rfind(token, 0) == 0;
    if (starts)
    {
        if (value.size() < token.size()) return false;
        return value.compare(value.size() - token.size(), token.size(), token) == 0;
    }
    return _stricmp(value.c_str(), pattern.c_str()) == 0;
}

static std::string GetObjectTypeName(const CRhinoObject* obj)
{
    if (!obj) return "Unknown";
    const ON_Geometry* geom = obj->Geometry();
    if (CRhinoInstanceObject::Cast(obj)) return "InstanceReference";
    if (ON_Brep::Cast(geom)) return "Brep";
    if (ON_Mesh::Cast(geom)) return "Mesh";
    if (ON_Curve::Cast(geom)) return "Curve";
    if (ON_Point::Cast(geom)) return "Point";
    if (ON_Text::Cast(geom)) return "Text";
    return "Other";
}

// Decorate a block-definition JSON with raw linked-block facts. No
// normalization, no identity — those belong to the Python coordinator.
// Shared by SerializeBlockDef (/blocks) and HandleBlockInfo (/block/info)
// so the two surfaces can never drift. Additive: callers keep their fields.
static void DecorateLinkedBlockFields(nlohmann::json& j,
                                      const CRhinoInstanceDefinition* pIdef)
{
    ON_InstanceDefinition::IDEF_UPDATE_TYPE updateType = pIdef->InstanceDefinitionType();

    // EXACT strings — preserve the existing /block/info contract. Default "Embedded".
    std::string blockType = "Embedded";
    if (updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked)
        blockType = "Linked";
    else if (updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
        blockType = "EmbeddedAndLinked";

    ON_wString linked = pIdef->LinkedFilePath();   // raw — no normalization
    bool isLinked =
        (updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked ||
         updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
        && !linked.IsEmpty();

    std::string rawPath = WideToUtf8(linked);   // "" when not linked

    j["blockType"]     = blockType;
    j["isLinked"]      = isLinked;
    j["sourcePath"]    = rawPath;   // preferred raw field (matches /block/link, /block/refresh)
    j["sourceArchive"] = rawPath;   // backward-compatible alias, identical value
}

static nlohmann::json SerializeBlockDef(CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* pIdef)
{
    if (!pIdef) return nullptr;

    ON_SimpleArray<const CRhinoInstanceObject*> refs;
    pIdef->GetReferences(refs);

    nlohmann::json j;
    j["index"] = pIdef->Index();
    j["id"] = UuidToString(pIdef->Id());
    j["name"] = WideToUtf8(pIdef->Name());
    j["description"] = WideToUtf8(pIdef->Description());
    j["objectCount"] = pIdef->ObjectCount();
    j["instanceCount"] = refs.Count();
    DecorateLinkedBlockFields(j, pIdef);
    return j;
}

static nlohmann::json BuildNestedHierarchy(CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* pIdef, std::set<int>& visited)
{
    nlohmann::json result;
    if (!pIdef) return result;

    result["name"] = WideToUtf8(pIdef->Name());
    result["objectCount"] = pIdef->ObjectCount();

    if (visited.count(pIdef->Index()))
    {
        result["circular"] = true;
        result["children"] = nlohmann::json::array();
        return result;
    }

    visited.insert(pIdef->Index());

    nlohmann::json children = nlohmann::json::array();
    for (int i = 0; i < pIdef->ObjectCount(); ++i)
    {
        const CRhinoObject* obj = pIdef->Object(i);
        if (!obj) continue;

        const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(obj);
        if (instObj)
        {
            const CRhinoInstanceDefinition* nestedDef = instObj->InstanceDefinition();
            if (nestedDef)
            {
                std::set<int> childVisited = visited;
                children.push_back(BuildNestedHierarchy(pDoc, nestedDef, childVisited));
            }
        }
    }

    result["children"] = children;
    return result;
}

// Get block name from body (POST) or query params (GET)
static std::string GetBlockName(const httplib::Request& req, const nlohmann::json& body)
{
    if (body.contains("name") && body["name"].is_string())
        return body["name"].get<std::string>();
    if (req.has_param("name"))
        return req.get_param_value("name");
    return "";
}

// Add any geometry type to the document, returns the new object or nullptr
static const CRhinoObject* AddGeometryToDoc(CRhinoDoc* pDoc,
    const ON_Geometry* geom, const ON_3dmObjectAttributes* attrs)
{
    if (const ON_Curve* curve = ON_Curve::Cast(geom))
        return pDoc->AddCurveObject(*curve, attrs);
    if (const ON_Brep* brep = ON_Brep::Cast(geom))
        return pDoc->AddBrepObject(*brep, attrs);
    if (const ON_Mesh* mesh = ON_Mesh::Cast(geom))
        return pDoc->AddMeshObject(*mesh, attrs);
    if (const ON_Extrusion* ext = ON_Extrusion::Cast(geom))
    {
        ON_Brep* brep = ext->BrepForm();
        if (brep)
        {
            const CRhinoObject* obj = pDoc->AddBrepObject(*brep, attrs);
            delete brep;
            return obj;
        }
    }
    if (const ON_Point* pt = ON_Point::Cast(geom))
        return pDoc->AddPointObject(pt->point, attrs);
    if (const ON_Surface* srf = ON_Surface::Cast(geom))
    {
        ON_Brep* brep = srf->BrepForm();
        if (brep)
        {
            const CRhinoObject* obj = pDoc->AddBrepObject(*brep, attrs);
            delete brep;
            return obj;
        }
    }
    return nullptr;
}

// Forward declarations: the type-classification helpers live further down in
// the file (near the rebase helpers) but are referenced by the source-set
// materialization helpers below.
static bool CanMaterializeGeometry(const ON_Geometry* geom);
static std::string GeometryTypeName(const ON_Geometry* geom);

// Rook-reserved user-string key for the block definition's base point.
// Stored as "x,y,z" on the ON_InstanceDefinition so add-objects and
// replace-geometry handlers can preserve the implicit local-coord contract
// established at definition-create time. Legacy/imported definitions with
// no key are treated as origin-based.
static const wchar_t* kRookBlockBasePointKey = L"rook_block_base_point";

static void StoreDefinitionBasePoint(ON_InstanceDefinition& idef, const ON_3dPoint& basePoint)
{
    // New-slot write. Detach-then-attach fresh via the helper, which loops
    // until no pre-existing payload remains — guarantees the "exactly one
    // authoritative payload" invariant from design doc §3.1. Works whether
    // `idef` is a stack-allocated settings object (HandleBlockCreate flow
    // before AddInstanceDefinition) or a slice-copy (UpdateDefinitionBasePoint
    // before ModifyInstanceDefinition). The SDK carries userdata through
    // both Add and Modify paths via ON_Object::operator= when copycount>0
    // (we set copycount=1 in the class ctor).
    CRookBlockBasePointUserData::Attach(idef, basePoint);

    // Transition-window legacy write. Retired in follow-up #34 after the
    // transition window — see design doc §1 non-goals. Preserves .3dm
    // compatibility with pre-migration builds that only know the legacy key.
    wchar_t buf[128];
    swprintf_s(buf, 128, L"%.17g,%.17g,%.17g", basePoint.x, basePoint.y, basePoint.z);
    idef.SetUserString(kRookBlockBasePointKey, buf);
}

// Rewrite the basePoint metadata on an existing definition. Used by rebase
// paths that shift a definition's local frame — the old stored basePoint
// becomes stale and must be adjusted by the inverse of the local-space
// translation, or future add-objects / replace-geometry calls will
// normalize against the wrong origin.
//
// Uses ModifyInstanceDefinition with the userdata-only mask so the rest of
// the definition's settings (name, description, etc.) are preserved.
static bool UpdateDefinitionBasePoint(
    CRhinoDoc* pDoc, int idefIndex, const ON_3dPoint& newBasePoint)
{
    if (!pDoc) return false;
    const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[idefIndex];
    if (!pDef) return false;

    // Slice-copy: ON_Object copy ctor carries user data (our user string).
    ON_InstanceDefinition idef_settings = *pDef;
    StoreDefinitionBasePoint(idef_settings, newBasePoint);

    return pDoc->m_instance_definition_table.ModifyInstanceDefinition(
        idef_settings, idefIndex,
        ON_InstanceDefinition::idef_userdata_setting, false);
}

static ON_3dPoint LookupDefinitionBasePoint(const CRhinoInstanceDefinition* pDef)
{
    if (!pDef) return ON_3dPoint::Origin;

    // New-slot first: once a valid Rook-owned UserData payload is present,
    // the legacy user-string is never consulted. See design doc §3.3.
    ON_3dPoint fromUserData;
    if (CRookBlockBasePointUserData::TryRead(*pDef, fromUserData))
        return fromUserData;

    // Fallback to legacy user-string. Covers:
    //   - pre-migration .3dm files (no UserData slot ever written)
    //   - definitions whose new-slot Read failed on unknown major version
    //     (forward-compat, per §4.1)
    //   - definitions whose new-slot Read failed on malformed payload
    // In all three cases, "return origin on any further parse failure"
    // preserves the existing pre-#28 semantic.
    ON_wString value;
    if (!pDef->GetUserString(kRookBlockBasePointKey, value))
        return ON_3dPoint::Origin;
    double x = 0.0, y = 0.0, z = 0.0;
    if (swscanf_s(value, L"%lf,%lf,%lf", &x, &y, &z) != 3)
        return ON_3dPoint::Origin;
    return ON_3dPoint(x, y, z);
}

// Materialize a transformed duplicate of a source doc object as a new temp
// doc object. Handles:
//   - CRhinoInstanceObject (nested block): re-instance with (xform * oldRefXform)
//     using CreateInstanceObject.
//   - Plain geometry: duplicate -> Transform -> AddGeometryToDoc.
//
// The temp's attribute GUID is reset so the doc assigns a fresh id (the
// original's GUID is preserved on the caller's object). Returns nullptr on
// any failure; callers pair this with RequireMaterializableSources to turn
// unsupported types into a loud error instead of a silent skip.
static const CRhinoObject* MaterializeTransformedSource(
    CRhinoDoc* pDoc, const CRhinoObject* src, const ON_Xform& xform)
{
    if (!pDoc || !src) return nullptr;

    if (const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(src))
    {
        const CRhinoInstanceDefinition* referencedDef = instObj->InstanceDefinition();
        if (!referencedDef) return nullptr;

        // Post-multiply: the nested ref's xform lives in world coords, and
        // we want (xform-in-world) * (ref-to-world) = new-ref-to-world.
        ON_Xform composed = xform * instObj->InstanceXform();
        ON_3dmObjectAttributes attrs = instObj->Attributes();
        attrs.m_uuid = ON_nil_uuid;
        return pDoc->m_instance_definition_table.CreateInstanceObject(
            referencedDef->Index(), composed, &attrs, nullptr, false, false, true);
    }

    const ON_Geometry* srcGeom = src->Geometry();
    if (!srcGeom) return nullptr;
    ON_Geometry* dupGeom = srcGeom->Duplicate();
    if (!dupGeom) return nullptr;
    if (!dupGeom->Transform(xform))
    {
        delete dupGeom;
        return nullptr;
    }
    ON_3dmObjectAttributes attrs = src->Attributes();
    attrs.m_uuid = ON_nil_uuid;
    const CRhinoObject* tempObj = AddGeometryToDoc(pDoc, dupGeom, &attrs);
    delete dupGeom;
    return tempObj;
}

// Pre-flight: throws std::invalid_argument listing any types the
// materialization path cannot handle. InstanceRef is supported (via
// CreateInstanceObject); plain geometry is accepted only if
// CanMaterializeGeometry says so. This replaces the silent-skip behavior
// of the earlier AddTransformedDuplicate path.
static void RequireMaterializableSources(
    const std::vector<const CRhinoObject*>& sources,
    const char* operation)
{
    std::set<std::string> unsupported;
    for (const CRhinoObject* src : sources)
    {
        if (!src)
        {
            unsupported.insert("null");
            continue;
        }
        if (CRhinoInstanceObject::Cast(src))
            continue;
        const ON_Geometry* geom = src->Geometry();
        if (!geom)
        {
            unsupported.insert("no-geometry");
            continue;
        }
        if (!CanMaterializeGeometry(geom))
            unsupported.insert(GeometryTypeName(geom));
    }
    if (unsupported.empty()) return;

    std::string msg = std::string(operation ? operation : "operation") +
        " contains unsupported object types: ";
    bool first = true;
    for (const auto& t : unsupported)
    {
        if (!first) msg += ", ";
        msg += t;
        first = false;
    }
    throw std::invalid_argument(msg);
}

static nlohmann::json SerializeAttributeUserStrings(const ON_3dmObjectAttributes& attrs)
{
    nlohmann::json userStrings = nlohmann::json::object();
    ON_ClassArray<ON_wString> keys;
    attrs.GetUserStringKeys(keys);
    for (int i = 0; i < keys.Count(); ++i)
    {
        ON_wString value;
        if (attrs.GetUserString(keys[i], value))
            userStrings[WideToUtf8(keys[i])] = WideToUtf8(value);
    }
    return userStrings;
}

static bool ModifyBlockDefinitionObjectAttributes(
    CRhinoDoc* pDoc,
    int idefIndex,
    const std::function<void(int, ON_3dmObjectAttributes&)>& mutator)
{
    const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
    if (!def)
        return false;

    ON_SimpleArray<const CRhinoObject*> newObjects;
    std::vector<std::unique_ptr<CRhinoObject>> ownedObjects;
    ownedObjects.reserve(def->ObjectCount());

    for (int i = 0; i < def->ObjectCount(); ++i)
    {
        const CRhinoObject* obj = def->Object(i);
        if (!obj)
            continue;

        std::unique_ptr<CRhinoObject> dup(obj->DuplicateRhinoObject());
        if (!dup)
            return false;

        ON_3dmObjectAttributes attrs = dup->Attributes();
        mutator(i, attrs);
        dup->Attributes() = attrs;

        newObjects.Append(dup.get());
        ownedObjects.push_back(std::move(dup));
    }

    return pDoc->m_instance_definition_table.ModifyInstanceDefinitionGeometry(idefIndex, newObjects, false);
}

struct RebaseAxes
{
    bool x = true;
    bool y = true;
    bool z = true;
};

static RebaseAxes ParseRebaseAxes(const nlohmann::json& body)
{
    RebaseAxes axes;
    if (!body.contains("axes"))
        return axes;

    if (!body["axes"].is_array() || body["axes"].empty())
        throw std::invalid_argument("'axes' must be a non-empty array containing one or more of 'x', 'y', 'z'");

    axes = { false, false, false };
    for (const auto& axisValue : body["axes"])
    {
        if (!axisValue.is_string())
            throw std::invalid_argument("'axes' entries must be strings");

        const std::string axis = axisValue.get<std::string>();
        if (_stricmp(axis.c_str(), "x") == 0)
            axes.x = true;
        else if (_stricmp(axis.c_str(), "y") == 0)
            axes.y = true;
        else if (_stricmp(axis.c_str(), "z") == 0)
            axes.z = true;
        else
            throw std::invalid_argument("Unsupported axis '" + axis + "'. Expected 'x', 'y', or 'z'");
    }

    if (!axes.x && !axes.y && !axes.z)
        throw std::invalid_argument("'axes' must include at least one of 'x', 'y', or 'z'");

    return axes;
}

static nlohmann::json RebaseAxesToJson(const RebaseAxes& axes)
{
    nlohmann::json values = nlohmann::json::array();
    if (axes.x) values.push_back("x");
    if (axes.y) values.push_back("y");
    if (axes.z) values.push_back("z");
    return values;
}

static CombinedBounds ReadDefinitionBounds(const CRhinoInstanceDefinition* pDef)
{
    CombinedBounds bounds;
    if (!pDef)
        return bounds;

    for (int i = 0; i < pDef->ObjectCount(); ++i)
    {
        const CRhinoObject* obj = pDef->Object(i);
        if (!obj || !obj->Geometry())
        {
            bounds.AddMissing(i, obj);
            continue;
        }

        // BoundingBox() returns the control-polygon hull for NURBS Breps, which can
        // change when geometry is deep-copied through AddBrepObject. The shared
        // reader measures the evaluated surface, so the result does not depend on
        // representation history, and it applies the transforms of nested instances.
        bounds.Add(*obj);
    }

    return bounds;
}

static int CountNestedDefinitionUses(CRhinoDoc* pDoc, const CRhinoInstanceDefinition* targetDef)
{
    if (!pDoc || !targetDef)
        return 0;

    int nestedUseCount = 0;
    const CRhinoInstanceDefinitionTable& table = pDoc->m_instance_definition_table;
    for (int i = 0; i < table.InstanceDefinitionCount(); ++i)
    {
        const CRhinoInstanceDefinition* candidateDef = table[i];
        if (!candidateDef || candidateDef->IsDeleted())
            continue;

        for (int objectIndex = 0; objectIndex < candidateDef->ObjectCount(); ++objectIndex)
        {
            const CRhinoObject* obj = candidateDef->Object(objectIndex);
            const CRhinoInstanceObject* nestedInstance = CRhinoInstanceObject::Cast(obj);
            if (!nestedInstance)
                continue;

            const CRhinoInstanceDefinition* nestedDef = nestedInstance->InstanceDefinition();
            if (nestedDef && nestedDef->Index() == targetDef->Index())
                ++nestedUseCount;
        }
    }

    return nestedUseCount;
}

static ON_3dPoint GetRebaseAnchorPoint(const ON_BoundingBox& bbox, const std::string& anchor)
{
    if (_stricmp(anchor.c_str(), "bbox_min") == 0)
        return bbox.Min();
    if (_stricmp(anchor.c_str(), "bbox_center") == 0)
        return bbox.Center();
    if (_stricmp(anchor.c_str(), "bbox_max") == 0)
        return bbox.Max();

    throw std::invalid_argument(
        "Unsupported anchor '" + anchor + "'. Expected 'bbox_min', 'bbox_center', or 'bbox_max'");
}

static nlohmann::json Point3dToJsonRounded(const ON_3dPoint& point)
{
    return { RoundTo(point.x, 4), RoundTo(point.y, 4), RoundTo(point.z, 4) };
}

static nlohmann::json Vector3dToJsonRounded(const ON_3dVector& vector)
{
    return { RoundTo(vector.x, 4), RoundTo(vector.y, 4), RoundTo(vector.z, 4) };
}

static nlohmann::json BoundingBoxToJsonRounded(const ON_BoundingBox& bbox)
{
    // An unset box has min 1 and max -1, which would read as a real one.
    if (!bbox.IsValid())
        return nullptr;
    const ON_3dVector size = bbox.Max() - bbox.Min();
    return {
        {"min", Point3dToJsonRounded(bbox.Min())},
        {"max", Point3dToJsonRounded(bbox.Max())},
        {"size", Vector3dToJsonRounded(size)}
    };
}

static ON_BoundingBox TranslateBoundingBox(const ON_BoundingBox& bbox, const ON_3dVector& delta)
{
    ON_BoundingBox moved = bbox;
    moved.m_min += delta;
    moved.m_max += delta;
    return moved;
}

// Check whether AddGeometryToDoc can handle a given geometry type.
static bool CanMaterializeGeometry(const ON_Geometry* geom)
{
    if (!geom) return false;
    if (ON_Curve::Cast(geom))     return true;
    if (ON_Brep::Cast(geom))      return true;
    if (ON_Mesh::Cast(geom))      return true;
    if (ON_Extrusion::Cast(geom)) return true;
    if (ON_Point::Cast(geom))     return true;
    if (ON_Surface::Cast(geom))   return true;
    return false;
}

static std::string GeometryTypeName(const ON_Geometry* geom)
{
    if (!geom)                     return "null";
    if (ON_Curve::Cast(geom))     return "Curve";
    if (ON_Brep::Cast(geom))      return "Brep";
    if (ON_Mesh::Cast(geom))      return "Mesh";
    if (ON_Extrusion::Cast(geom)) return "Extrusion";
    if (ON_Point::Cast(geom))     return "Point";
    if (ON_Surface::Cast(geom))   return "Surface";
    if (ON_SubD::Cast(geom))      return "SubD";
    if (ON_InstanceRef::Cast(geom)) return "nested block";
    return "Unknown";
}

// Check that all objects in a definition can be materialized into the document.
// Returns empty string on success, or a description of unsupported types on failure.
static std::string CheckDefinitionMaterializability(const CRhinoInstanceDefinition* pDef)
{
    if (!pDef) return "null definition";

    std::set<std::string> unsupported;
    for (int i = 0; i < pDef->ObjectCount(); ++i)
    {
        const CRhinoObject* obj = pDef->Object(i);
        if (!obj || !obj->Geometry())
        {
            unsupported.insert("null");
            continue;
        }
        if (!CanMaterializeGeometry(obj->Geometry()))
            unsupported.insert(GeometryTypeName(obj->Geometry()));
    }

    if (unsupported.empty())
        return "";

    std::string msg = "Definition contains geometry types that cannot be rebased: ";
    bool first = true;
    for (const auto& t : unsupported)
    {
        if (!first) msg += ", ";
        msg += t;
        first = false;
    }
    return msg;
}

// Duplicate definition objects, transform them, and materialize into the document
// as temporary objects. Returns document-resident pointers suitable for
// ModifyInstanceDefinitionGeometry. Caller must soft-delete the tempIds afterward.
//
// This avoids the dangling-pointer crash that occurs when unique_ptr-owned duplicates
// are passed to ModifyInstanceDefinitionGeometry and then freed at scope exit.
static bool MaterializeTransformedBlockObjects(
    CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* pDef,
    const ON_Xform& xform,
    ON_SimpleArray<const CRhinoObject*>& docObjects,
    std::vector<ON_UUID>& tempIds)
{
    if (!pDoc || !pDef)
        return false;

    for (int i = 0; i < pDef->ObjectCount(); ++i)
    {
        const CRhinoObject* obj = pDef->Object(i);
        if (!obj)
            return false;

        const ON_Geometry* srcGeom = obj->Geometry();
        if (!srcGeom)
            return false;

        ON_Geometry* dupGeom = srcGeom->Duplicate();
        if (!dupGeom)
            return false;

        if (!dupGeom->Transform(xform))
        {
            delete dupGeom;
            return false;
        }

        ON_3dmObjectAttributes attrs = obj->Attributes();
        const CRhinoObject* docObj = AddGeometryToDoc(pDoc, dupGeom, &attrs);
        delete dupGeom;

        if (!docObj)
            return false;

        docObjects.Append(docObj);
        tempIds.push_back(docObj->Attributes().m_uuid);
    }

    return docObjects.Count() > 0;
}

// ─── Rebase ─────────────────────────────────────────────────────────
//
// A rebase moves the geometry of a definition and compensates everything that
// uses it, so nothing moves in the model. Half of it leaves the model wrong.
// So both routes go through these two steps:
//
//   StageRebase    checks every definition and instance, and builds every
//                  replacement outside the document. Changes nothing. A dry
//                  run does it too, so it cannot promise what execute refuses.
//   ExecuteRebase  puts them in under one undo record, reads the result back,
//                  and takes everything back if any step fails.

struct StagedDefinition
{
    int                                        index = -1;
    std::string                                name;
    std::vector<std::unique_ptr<CRhinoObject>> members;

    // For a parent: where its references to the leaf have to end up.
    std::vector<std::pair<int, ON_Xform>>      references;
};

struct StagedInstance
{
    ON_UUID     id = ON_nil_uuid;
    ON_Xform    xformAfter;
    ON_3dVector move;  // In the model's coordinates

    // What to keep, read before the first change
    bool hasHistory = false;
    bool copiedHistory = false;
    int  selected = 0;  // As IsSelected(true): 3 when only parts of it are selected
};

struct StagedRebase
{
    StagedDefinition              leaf;
    std::vector<StagedDefinition> parents;    // Hold references to the leaf
    std::vector<StagedInstance>   instances;  // Instances of the leaf in the model
    ON_3dPoint                    newBasePoint;
    ON_BoundingBox                expectedBox;

    // Set by ExecuteRebase: instances that are not selected as they were
    std::vector<std::string>      selectionNotRestored;
};

class RebaseFailed : public std::runtime_error
{
public:
    RebaseFailed(const std::string& what, bool wasRestored)
        : std::runtime_error(what), restored(wasRestored) {}
    const bool restored;
};

// Throws std::invalid_argument if a definition cannot be rewritten.
static void RequireRewritable(const CRhinoInstanceDefinition* pDef, const std::string& label)
{
    const auto updateType = pDef->InstanceDefinitionType();
    if (updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked ||
        updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
        throw std::invalid_argument(label + " is linked; rebase only supports embedded definitions");
    if (pDef->IsInLinkedBlockReferenceModel())
        throw std::invalid_argument(label + " belongs to a linked block and cannot be rewritten");
    if (pDef->IsInWorksessionReferenceModel())
        throw std::invalid_argument(label + " belongs to a worksession reference model and cannot be rewritten");

    std::set<std::string> unsupported;
    for (int i = 0; i < pDef->ObjectCount(); ++i)
    {
        const CRhinoObject* member = pDef->Object(i);
        if (!member || !member->Geometry())
            throw std::invalid_argument(label + " cannot be rewritten, because its member " +
                std::to_string(i) + (member ? " has no geometry" : " holds no object"));
        if (const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(member))
        {
            if (!nested->InstanceDefinition())
                throw std::invalid_argument(label + " cannot be rewritten, because its member " +
                    std::to_string(i) + " is a nested block without a definition");
        }
        else if (!CanMaterializeGeometry(member->Geometry()))
        {
            unsupported.insert(GeometryTypeName(member->Geometry()));
        }
    }
    if (!unsupported.empty())
    {
        std::string types;
        for (const auto& type : unsupported)
            types += (types.empty() ? "" : ", ") + type;
        throw std::invalid_argument(label + " contains unsupported types: " + types);
    }
}

// Build the new members of a definition, in no document. The leaf itself moves
// by definitionDelta. For a parent pass the leaf's index: only references to
// the leaf change, by compensation in the leaf's coordinates.
static StagedDefinition StageDefinition(
    CRhinoDoc* pDoc, const CRhinoInstanceDefinition* pDef, const std::string& label,
    const ON_3dVector& definitionDelta, int leafIndex, const ON_3dVector& compensation)
{
    StagedDefinition staged;
    staged.index = pDef->Index();
    staged.name = WideToUtf8(pDef->Name());
    for (int i = 0; i < pDef->ObjectCount(); ++i)
    {
        const CRhinoObject* member = pDef->Object(i);
        const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(member);
        const bool isLeafRef = nested && leafIndex >= 0 && nested->InstanceDefinition()->Index() == leafIndex;
        const ON_3dVector move = isLeafRef
            ? nested->InstanceXform() * compensation : definitionDelta;

        // Both calls return a copy of the same type with its attributes and
        // user data. TransformObject moves texture mappings too. The copy gets
        // a new id when the definition takes it over.
        std::unique_ptr<CRhinoObject> copy(move.IsZero()
            ? member->DuplicateRhinoObject()
            : pDoc->TransformObject(member, ON_Xform::TranslationTransformation(move),
                /*bAddNewObjectToDoc*/ false, /*bDeleteOriginal*/ false,
                /*bAddTransformHistory*/ false));
        if (!copy)
            throw std::runtime_error(label + " cannot be rewritten, because Rhino could not copy its member " +
                std::to_string(i) + ". Nothing was changed");
        // What the reference shows stays where it is, so its mapping does too.
        if (isLeafRef)
        {
            copy->Attributes().m_rendering_attributes.m_mappings =
                member->Attributes().m_rendering_attributes.m_mappings;
            staged.references.push_back({ i,
                nested->InstanceXform() * ON_Xform::TranslationTransformation(compensation) });
        }
        staged.members.push_back(std::move(copy));
    }
    return staged;
}

// Put staged members into their definition.
static void CommitDefinition(CRhinoDoc* pDoc, StagedDefinition& staged)
{
    ON_SimpleArray<const CRhinoObject*> members;
    std::vector<unsigned int> serials;
    for (const auto& member : staged.members)
    {
        members.Append(member.get());
        serials.push_back(member->RuntimeSerialNumber());
    }
    // In spite of its name, bQuiet = true lets message boxes pop up, says the SDK.
    const bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinitionGeometry(
        staged.index, members, /*bQuiet*/ false);
    // Rhino takes over objects that were in no document, and freeing them here
    // would free them twice. It finds an object by its serial number only once
    // it is in a document. Those of a call it refuses stay ours (tried with a
    // block that would contain itself and with a definition that is not there).
    for (size_t i = 0; i < serials.size(); ++i)
        if (CRhinoObject::FromRuntimeSerialNumber(pDoc->RuntimeSerialNumber(), serials[i]))
            staged.members[i].release();
    staged.members.clear();
    if (!ok)
        throw std::runtime_error("Rhino did not accept the new geometry of definition '" + staged.name + "'");
}

static bool IsSameTransform(const ON_Xform& actual, const ON_Xform& expected)
{
    for (int i = 0; i < 16; ++i)
    {
        const double value = expected[i / 4][i % 4];
        if (!(std::abs(actual[i / 4][i % 4] - value) <= 1e-9 * (std::max)(1.0, std::abs(value))))
            return false;
    }
    return true;
}

// Read back that a parent holds its references to the leaf, each where it has
// to be.
static void RequireReferences(CRhinoDoc* pDoc, const StagedDefinition& parent, int leafIndex)
{
    const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[parent.index];
    size_t found = 0;
    bool same = pDef != nullptr;
    for (int i = 0; same && i < pDef->ObjectCount(); ++i)
    {
        const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(pDef->Object(i));
        if (!nested || !nested->InstanceDefinition() || nested->InstanceDefinition()->Index() != leafIndex)
            continue;
        same = found < parent.references.size() && parent.references[found].first == i &&
            IsSameTransform(nested->InstanceXform(), parent.references[found].second);
        ++found;
    }
    if (!same || found != parent.references.size())
        throw std::runtime_error("the nested blocks of definition '" + parent.name +
            "' are not where they should be after the change");
}

// Move an instance and keep its id, selection, groups, mapping and history.
static void MoveInstance(CRhinoDoc* pDoc, const StagedInstance& staged)
{
    const std::string label = "instance " + UuidToString(staged.id);
    const CRhinoObject* old = pDoc->LookupObject(staged.id);
    if (!old)
        throw std::runtime_error(label + " is no longer in the document");
    const CRhinoObjectAttributes attributes = old->Attributes();

    if (staged.hasHistory)
        old->SetCopyHistoryOnReplace(true);
    CRhinoObjRef ref(pDoc->RuntimeSerialNumber(), staged.id);
    const CRhinoObject* moved = pDoc->TransformObject(
        ref, ON_Xform::TranslationTransformation(staged.move),
        /*bDeleteOriginal*/ true, /*bIgnoreModes*/ true, /*bAddTransformHistory*/ false);
    if (staged.hasHistory)
        old->SetCopyHistoryOnReplace(staged.copiedHistory);
    if (!moved)
        throw std::runtime_error("Rhino could not move " + label);

    // TransformObject moves the mapping along, but what the instance shows
    // stays where it is.
    if (attributes.m_rendering_attributes.m_mappings.Count() > 0)
    {
        if (moved->HistoryRecord())
            moved->SetCopyHistoryOnReplace(true);
        if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(moved), attributes, /*bQuiet*/ true))
            throw std::runtime_error("Rhino could not keep the texture mapping of " + label);
    }

    const CRhinoInstanceObject* now = CRhinoInstanceObject::Cast(pDoc->LookupObject(staged.id));
    if (!now || now->Attributes().m_uuid != staged.id)
        throw std::runtime_error(label + " lost its id");
    if (now->HistoryRecord())
        now->SetCopyHistoryOnReplace(staged.copiedHistory);
    if ((now->HistoryRecord() != nullptr) != staged.hasHistory)
        throw std::runtime_error(label + " lost its history");
    // Selected parts are not restored, only reported; see selectionNotRestored.
    if (staged.selected != 3 && now->IsSelected() != staged.selected)
        const_cast<CRhinoInstanceObject*>(now)->Select(staged.selected != 0, true, staged.selected == 2);
    if (!IsSameTransform(now->InstanceXform(), staged.xformAfter))
        throw std::runtime_error(label + " did not get the transform it needs");
}

static StagedRebase StageRebase(
    CRhinoDoc* pDoc, const CRhinoInstanceDefinition* pLeaf, const ON_3dVector& definitionDelta,
    const ON_BoundingBox& leafBox, const std::vector<int>& parentIndexes)
{
    const ON_3dVector compensation = -definitionDelta;
    StagedRebase staged;

    const std::string leafLabel = "Block definition '" + WideToUtf8(pLeaf->Name()) + "'";
    RequireRewritable(pLeaf, leafLabel);
    staged.leaf = StageDefinition(pDoc, pLeaf, leafLabel, definitionDelta, -1, compensation);
    staged.newBasePoint = LookupDefinitionBasePoint(pLeaf) + compensation;
    staged.expectedBox = TranslateBoundingBox(leafBox, definitionDelta);

    for (const int parentIndex : parentIndexes)
    {
        const CRhinoInstanceDefinition* pParent = pDoc->m_instance_definition_table[parentIndex];
        if (!pParent || pParent->IsDeleted())
            throw std::runtime_error("A parent definition could not be looked up");
        const std::string label = "Parent definition '" + WideToUtf8(pParent->Name()) + "'";
        RequireRewritable(pParent, label);
        staged.parents.push_back(StageDefinition(
            pDoc, pParent, label, ON_3dVector::ZeroVector, pLeaf->Index(), compensation));
    }

    ON_SimpleArray<const CRhinoInstanceObject*> refs;
    pLeaf->GetReferences(refs);
    for (int i = 0; i < refs.Count(); ++i)
    {
        const CRhinoInstanceObject* inst = refs[i];
        if (!inst)
            continue;
        const std::string id = UuidToString(inst->Attributes().m_uuid);
        if (inst->IsReference())
            throw std::invalid_argument(leafLabel + " cannot be rebased, because its instance " + id +
                " belongs to a reference model and cannot be compensated");
        // Outside the instance's transform this is a plain move: its linear
        // part turns and scales the compensation.
        StagedInstance entry;
        entry.id = inst->Attributes().m_uuid;
        entry.move = inst->InstanceXform() * compensation;
        entry.xformAfter = inst->InstanceXform() * ON_Xform::TranslationTransformation(compensation);
        entry.hasHistory = inst->HistoryRecord() != nullptr;
        entry.copiedHistory = inst->CopyHistoryOnReplace();
        entry.selected = inst->IsSelected(true);
        staged.instances.push_back(entry);
    }
    return staged;
}

// Everything a rebase changes, in a form that is equal only if it is unchanged.
struct RebaseState
{
    std::string                        text;
    std::vector<ON_3dmObjectAttributes> attributes;

    bool operator==(const RebaseState& other) const
    {
        return text == other.text && attributes == other.attributes;
    }
};

static RebaseState ReadRebaseState(
    CRhinoDoc* pDoc, const std::vector<int>& definitions, const std::vector<StagedInstance>& instances)
{
    RebaseState state;
    std::ostringstream out;
    out << std::hexfloat;
    auto writeXform = [&out](const ON_Xform& xform)
    {
        for (int i = 0; i < 16; ++i)
            out << ' ' << xform[i / 4][i % 4];
    };
    // Attributes compare by layer, groups, name, mapping, page and so on, but
    // not by user strings.
    auto writeAttributes = [&out, &state](const ON_3dmObjectAttributes& attributes)
    {
        state.attributes.push_back(attributes);
        out << ' ' << SerializeAttributeUserStrings(attributes).dump(
            -1, ' ', false, nlohmann::json::error_handler_t::replace);
    };
    for (const int index : definitions)
    {
        const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[index];
        out << "definition " << index;
        if (!pDef || pDef->IsDeleted()) { out << " missing\n"; continue; }
        const ON_3dPoint base = LookupDefinitionBasePoint(pDef);
        out << ' ' << base.x << ' ' << base.y << ' ' << base.z << ' ' << pDef->ObjectCount() << '\n';
        for (int i = 0; i < pDef->ObjectCount(); ++i)
        {
            const CRhinoObject* member = pDef->Object(i);
            if (!member || !member->Geometry()) { out << " none\n"; continue; }
            out << ' ' << UuidToString(member->Attributes().m_uuid);
            if (const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(member))
            {
                writeXform(nested->InstanceXform());
                const CRhinoInstanceDefinition* shown = nested->InstanceDefinition();
                out << ' ' << (shown ? shown->Index() : -1);
            }
            else
                out << ' ' << member->Geometry()->DataCRC(0);
            writeAttributes(member->Attributes());
            out << '\n';
        }
    }
    for (const auto& entry : instances)
    {
        const CRhinoInstanceObject* inst = CRhinoInstanceObject::Cast(pDoc->LookupObject(entry.id));
        out << "instance " << UuidToString(entry.id);
        if (!inst || inst->IsDeleted()) { out << " missing\n"; continue; }
        writeXform(inst->InstanceXform());
        out << ' ' << inst->IsSelected() << ' ' << (inst->HistoryRecord() != nullptr);
        writeAttributes(inst->Attributes());
        out << '\n';
    }
    int objects = 0;
    CRhinoObjectIterator it(*pDoc, CRhinoObjectIterator::undeleted_objects,
                            CRhinoObjectIterator::active_objects);
    for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        ++objects;
    out << "objects " << objects;
    state.text = out.str();
    return state;
}

// Returns the box of the rebased definition, read back. Throws RebaseFailed
// after taking everything back.
static CombinedBounds ExecuteRebase(CRhinoDoc* pDoc, StagedRebase& rebase, const wchar_t* undoName)
{
    std::vector<int> definitions{ rebase.leaf.index };
    for (const auto& parent : rebase.parents)
        definitions.push_back(parent.index);

    // Rhino can handle window messages during a change. A request let in by one
    // would write into this undo record, and be undone with it.
    DispatchDrainSuspension noOtherRequests;
    const RebaseState before = ReadRebaseState(pDoc, definitions, rebase.instances);

    UndoTransaction transaction(pDoc, undoName);
    try
    {
        CommitDefinition(pDoc, rebase.leaf);
        // Without this, later add-objects and replace-geometry calls would
        // place their geometry by the old origin.
        if (!UpdateDefinitionBasePoint(pDoc, rebase.leaf.index, rebase.newBasePoint))
            throw std::runtime_error("Rhino did not accept the new base point of definition '" +
                rebase.leaf.name + "'");
        for (const auto& instance : rebase.instances)
            MoveInstance(pDoc, instance);
        for (auto& parent : rebase.parents)
            CommitDefinition(pDoc, parent);
        for (const auto& parent : rebase.parents)
            RequireReferences(pDoc, parent, rebase.leaf.index);

        const CombinedBounds after = ReadDefinitionBounds(
            pDoc->m_instance_definition_table[rebase.leaf.index]);
        const ON_BoundingBox& box = after.Box();
        const double size = (std::max)(box.m_min.MaximumCoordinate(), box.m_max.MaximumCoordinate());
        const double tolerance = (std::max)(pDoc->AbsoluteTolerance(), 1e-6 * size);
        if (after.Inexact() || !box.IsValid() ||
            box.m_min.DistanceTo(rebase.expectedBox.m_min) > tolerance ||
            box.m_max.DistanceTo(rebase.expectedBox.m_max) > tolerance)
            throw std::runtime_error("the geometry of definition '" + rebase.leaf.name +
                "' is not where it should be after the change");
        transaction.Commit();
        // Worth saying, but no reason to take a good rebase back.
        for (const auto& instance : rebase.instances)
        {
            const CRhinoObject* now = pDoc->LookupObject(instance.id);
            if (!now || now->IsSelected(true) != instance.selected)
                rebase.selectionNotRestored.push_back(UuidToString(instance.id));
        }
        return after;
    }
    catch (const std::exception& ex)
    {
        const bool restored = transaction.RollBack() && ReadRebaseState(
            pDoc, definitions, rebase.instances) == before;
        pDoc->Redraw();
        throw RebaseFailed(std::string("The rebase failed: ") + ex.what() + (restored
            ? ". Everything was restored to how it was before the rebase, but what was undone before "
              "it can no longer be redone"
            : ". The document could NOT be fully restored. Check this block, its parents and its "
              "instances, or reopen the file, before going on"), restored);
    }
}

static void WriteSelectionNotRestored(const StagedRebase& rebase, nlohmann::json& data)
{
    const auto& ids = rebase.selectionNotRestored;
    if (ids.empty())
        return;
    data["selectionNotRestoredCount"] = ids.size();
    data["selectionNotRestoredIds"] = std::vector<std::string>(
        ids.begin(), ids.begin() + (std::min)(ids.size(), size_t{ 20 }));
}

static WriteResult RebaseFailure(const std::string& blockName, const RebaseFailed& ex)
{
    WriteResult wr;
    wr.success = false;
    wr.error = ex.what();
    wr.data["error"] = wr.error;
    wr.data["errorCode"] = "rebase_failed";
    wr.data["blockName"] = blockName;
    wr.data["executed"] = false;
    wr.data["restored"] = ex.restored;
    return wr;
}

// ─── Core Operations ────────────────────────────────────────────────

// GET /blocks
void HandleGetBlocks(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const CRhinoInstanceDefinitionTable& table = pDoc->m_instance_definition_table;
        nlohmann::json blocks = nlohmann::json::array();

        for (int i = 0; i < table.InstanceDefinitionCount(); ++i)
        {
            const CRhinoInstanceDefinition* pIdef = table[i];
            if (!pIdef || pIdef->IsDeleted()) continue;
            blocks.push_back(SerializeBlockDef(pDoc, pIdef));
        }

        WriteResult wr;
        wr.success = true;
        wr.data["count"] = static_cast<int>(blocks.size());
        wr.data["blocks"] = std::move(blocks);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/create
void HandleBlockCreate(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::vector<ON_UUID> objectIds = ParseUuidsFromAliases(body, { "ids", "objectIds" });
    if (objectIds.empty()) { CRookServer::SendError(res, "No valid object IDs provided"); return; }

    std::string name = body.value("name", "");
    if (name.empty())
    {
        auto t = std::time(nullptr);
        struct tm tm_buf = {};
        localtime_s(&tm_buf, &t);
        char buf[32];
        std::strftime(buf, sizeof(buf), "Block_%Y%m%d%H%M%S", &tm_buf);
        name = buf;
    }

    ON_3dPoint basePoint = ParsePoint3dFromAliases(
        body, { "basePoint", "point", "insertionPoint" }, ON_3dPoint::Origin);
    bool replaceWithInstance = ParseBoolFromAliases(
        body, { "replaceWithInstance", "deleteObjects" }, true);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, objectIds, name, basePoint, replaceWithInstance]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Create block");

        if (FindDefByName(pDoc, name) >= 0)
            throw std::invalid_argument("Block definition '" + name + "' already exists");

        // Resolve source objects in their current world coordinates.
        std::vector<const CRhinoObject*> resolvedSources;
        for (const auto& id : objectIds)
        {
            const CRhinoObject* obj = pDoc->LookupObject(id);
            if (obj && obj->Geometry())
                resolvedSources.push_back(obj);
        }

        if (resolvedSources.empty())
            throw std::invalid_argument("No valid objects found");
        if (replaceWithInstance) RequireDeletableOriginals(pDoc, resolvedSources, "replaceWithInstance");

        // Two paths:
        //  - basePoint at origin: no coord transform is needed, so pass the
        //    original doc objects straight through (preserves full
        //    backward compatibility with the pre-fix handler's accepted type
        //    set — whatever AddInstanceDefinition accepted still works).
        //  - basePoint off origin: materialize each source into the doc as a
        //    local-coord temp via MaterializeTransformedSource. This path
        //    rejects types that can't be safely transformed-and-re-added
        //    (SubD, annotations, etc.) via RequireMaterializableSources —
        //    the old code was silently wrong for those cases anyway.
        ON_Xform worldToLocal = ON_Xform::TranslationTransformation(
            ON_3dVector(-basePoint.x, -basePoint.y, -basePoint.z));
        const bool needsTransform = !worldToLocal.IsIdentity(1e-12);

        ON_SimpleArray<const CRhinoObject*> tempObjects;
        std::vector<ON_UUID> tempIds;

        if (needsTransform)
        {
            RequireMaterializableSources(resolvedSources, "Block create source set");
            tempIds.reserve(resolvedSources.size());
            for (const CRhinoObject* src : resolvedSources)
            {
                const CRhinoObject* tempObj = MaterializeTransformedSource(pDoc, src, worldToLocal);
                if (!tempObj)
                {
                    DeleteTemporaryCopies(pDoc, tempIds);
                    throw std::runtime_error("Failed to materialize source object into local coords");
                }
                tempObjects.Append(tempObj);
                tempIds.push_back(tempObj->Attributes().m_uuid);
            }
        }
        else
        {
            for (const CRhinoObject* src : resolvedSources)
                tempObjects.Append(src);
        }

        // Set up instance definition settings and record basePoint metadata
        // so add-objects / replace-geometry handlers can preserve local coords.
        ON_InstanceDefinition idef_settings;
        idef_settings.SetName(Utf8ToWide(name));
        idef_settings.SetDescription(L"");
        StoreDefinitionBasePoint(idef_settings, basePoint);

        int idefIndex = pDoc->m_instance_definition_table.AddInstanceDefinition(
            idef_settings, tempObjects, false, false);

        if (idefIndex < 0)
        {
            DeleteTemporaryCopies(pDoc, tempIds);
            throw std::runtime_error("Failed to create block definition");
        }

        // Soft-delete temps now that the definition owns the geometry.
        // The undo buffer keeps their bytes alive so the definition's
        // references remain valid.
        DeleteTemporaryCopies(pDoc, tempIds);

        WriteResult wr;
        wr.success = true;
        wr.data["definitionIndex"] = idefIndex;
        wr.data["name"] = name;
        wr.data["objectCount"] = tempObjects.Count();
        wr.data["basePoint"] = { basePoint.x, basePoint.y, basePoint.z };
        wr.data["replaceWithInstance"] = replaceWithInstance;

        if (replaceWithInstance)
        {
            wr.data["originalsDeleted"] = DeleteOriginals(pDoc, objectIds);

            // Definition geometry is stored in local coords; instance transform
            // must translate by basePoint so the visible instance matches the
            // original source world position.
            ON_Xform xform = ON_Xform::TranslationTransformation(
                ON_3dVector(basePoint.x, basePoint.y, basePoint.z));
            CRhinoInstanceObject* pInstObj =
                pDoc->m_instance_definition_table.CreateInstanceObject(
                    idefIndex, xform, nullptr, nullptr, false, false, true);
            if (pInstObj)
                wr.data["instanceId"] = UuidToString(pInstObj->Attributes().m_uuid);
        }

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/insert
void HandleBlockInsert(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    ON_3dPoint insertPoint = ParsePoint3dFromAliases(
        body, { "point", "insertionPoint", "basePoint" }, ON_3dPoint::Origin);
    double scale = body.value("scale", 1.0);
    if (scale == 0.0 || !std::isfinite(scale))
    { CRookServer::SendError(res, "scale must be a finite non-zero value"); return; }
    double rotation = body.value("rotation", 0.0);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, insertPoint, scale, rotation]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Insert block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        // Build composite transform: Translation * Rotation * Scale
        ON_Xform xform = ON_Xform::IdentityTransformation;

        if (std::abs(scale - 1.0) > 0.0001)
        {
            ON_Xform xScale;
            xScale = ON_Xform::ScaleTransformation(ON_3dPoint::Origin, scale);
            xform = xScale;
        }

        if (std::abs(rotation) > 0.0001)
        {
            ON_Xform xRot;
            xRot.Rotation(rotation * ON_PI / 180.0, ON_3dVector::ZAxis, ON_3dPoint::Origin);
            xform = xRot * xform;
        }

        ON_Xform xTrans = ON_Xform::TranslationTransformation(
            ON_3dVector(insertPoint.x, insertPoint.y, insertPoint.z));
        xform = xTrans * xform;

        CRhinoInstanceObject* pInstObj =
            pDoc->m_instance_definition_table.CreateInstanceObject(
                idefIndex, xform, nullptr, nullptr, false, false, true);

        if (!pInstObj)
            throw std::runtime_error("Failed to insert block instance");

        WriteResult wr;
        wr.success = true;
        wr.data["instanceId"] = UuidToString(pInstObj->Attributes().m_uuid);
        wr.data["blockName"] = name;
        wr.data["point"] = { insertPoint.x, insertPoint.y, insertPoint.z };
        wr.data["insertionPoint"] = { insertPoint.x, insertPoint.y, insertPoint.z };
        wr.data["scale"] = scale;
        wr.data["rotation"] = rotation;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/explode
void HandleBlockExplode(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    ON_UUID instanceId;
    try { instanceId = ParseUuid(body, "id"); }
    catch (const std::invalid_argument& ex) { CRookServer::SendError(res, ex.what()); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, instanceId]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Explode block");

        const CRhinoObject* obj = pDoc->LookupObject(instanceId);
        if (!obj) throw std::invalid_argument("Object not found");

        const CRhinoInstanceObject* pInstObj = CRhinoInstanceObject::Cast(obj);
        if (!pInstObj) throw std::invalid_argument("Object is not a block instance");

        const CRhinoInstanceDefinition* pDef = pInstObj->InstanceDefinition();
        if (!pDef) throw std::runtime_error("Could not resolve instance definition");

        ON_Xform instXform = pInstObj->InstanceXform();
        nlohmann::json createdIds = nlohmann::json::array();

        // Before the pieces are made: if the instance stays, so must the model.
        const DeleteRefusal refusal = DeleteInstance(pDoc, obj);
        if (refusal) throw std::invalid_argument(refusal.message);

        for (int i = 0; i < pDef->ObjectCount(); ++i)
        {
            const CRhinoObject* defObj = pDef->Object(i);
            if (!defObj) continue;

            ON_3dmObjectAttributes attrs = defObj->Attributes();
            attrs.m_uuid = ON_nil_uuid;
            if (attrs.Mode() == ON::idef_object)
                attrs.SetMode(ON::normal_object);

            const CRhinoObject* newObj = nullptr;
            if (const CRhinoInstanceObject* childInst = CRhinoInstanceObject::Cast(defObj))
            {
                const CRhinoInstanceDefinition* childDef = childInst->InstanceDefinition();
                if (!childDef) continue;
                ON_Xform nestedXform = instXform * childInst->InstanceXform();
                newObj = pDoc->m_instance_definition_table.CreateInstanceObject(
                    childDef->Index(),
                    nestedXform,
                    &attrs,
                    nullptr,
                    false,
                    false,
                    true);
            }
            else
            {
                if (!defObj->Geometry()) continue;
                ON_Geometry* dupGeom = defObj->Geometry()->Duplicate();
                if (!dupGeom) continue;

                dupGeom->Transform(instXform);
                newObj = AddGeometryToDoc(pDoc, dupGeom, &attrs);
                delete dupGeom;
            }

            if (newObj)
                createdIds.push_back(UuidToString(newObj->Attributes().m_uuid));
        }

        WriteResult wr;
        wr.success = true;
        wr.data["explodedInstanceId"] = UuidToString(instanceId);
        wr.data["createdCount"] = static_cast<int>(createdIds.size());
        wr.data["createdIds"] = std::move(createdIds);

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// DELETE /block
void HandleBlockDelete(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = GetBlockName(req, body);
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }
    bool deleteInstances = body.value("deleteInstances", true);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, deleteInstances]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Delete block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        ON_SimpleArray<const CRhinoInstanceObject*> refs;
        if (pIdef) pIdef->GetReferences(refs);
        int instanceCount = refs.Count();

        bool deleted = pDoc->m_instance_definition_table.DeleteInstanceDefinition(
            idefIndex, deleteInstances, true);

        if (!deleted)
            throw std::runtime_error("Failed to delete block definition '" + name + "'");

        WriteResult wr;
        wr.success = true;
        wr.data["deletedBlock"] = name;
        wr.data["instancesDeleted"] = deleteInstances ? instanceCount : 0;
        wr.data["instancesExisted"] = instanceCount;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Modification ───────────────────────────────────────────────────

// POST /block/rename
void HandleBlockRename(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string oldName = body.value("name", "");
    std::string newName = body.value("newName", "");
    if (oldName.empty()) { CRookServer::SendError(res, "Block name required"); return; }
    if (newName.empty()) { CRookServer::SendError(res, "New name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, oldName, newName]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Rename block");

        int idefIndex = FindDefByName(pDoc, oldName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + oldName + "' not found");

        int existingIdx = FindDefByName(pDoc, newName);
        if (existingIdx >= 0 && existingIdx != idefIndex)
            throw std::invalid_argument("Block definition '" + newName + "' already exists");

        ON_InstanceDefinition idef_settings;
        idef_settings.SetName(Utf8ToWide(newName));

        // #28 audit — UserData preservation:
        // Mask is `idef_name_setting` only. Per the ON_InstanceDefinition
        // contract, ModifyInstanceDefinition under a non-`all_idef_settings`
        // mask rewrites only the named fields on the live entry and leaves
        // everything else — including attached UserData — untouched. Our
        // RookBlockBasePointUserData and the legacy user-string both live
        // on the live entry and are not in the `settings` parameter here,
        // so they survive this call. Covered by design doc §3.4 "rename".
        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinition(
            idef_settings, idefIndex,
            ON_InstanceDefinition::idef_name_setting, true);

        if (!ok)
            throw std::runtime_error("Failed to rename block '" + oldName + "'");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        ON_SimpleArray<const CRhinoInstanceObject*> refs;
        if (pIdef) pIdef->GetReferences(refs);

        WriteResult wr;
        wr.success = true;
        wr.data["oldName"] = oldName;
        wr.data["newName"] = newName;
        wr.data["instanceCount"] = refs.Count();

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/description
void HandleBlockDescription(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Set block description");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block definition lookup failed");

        ON_InstanceDefinition idef_settings(*pIdef);
        unsigned int mask = 0;

        if (body.contains("description") && body["description"].is_string())
        {
            idef_settings.SetDescription(Utf8ToWide(body["description"].get<std::string>()));
            mask |= ON_InstanceDefinition::idef_description_setting;
        }
        if (body.contains("url") && body["url"].is_string())
        {
            idef_settings.SetURL(Utf8ToWide(body["url"].get<std::string>()));
            mask |= ON_InstanceDefinition::idef_url_setting;
        }
        if (body.contains("urlDescription") && body["urlDescription"].is_string())
        {
            idef_settings.SetURL_Tag(Utf8ToWide(body["urlDescription"].get<std::string>()));
            mask |= ON_InstanceDefinition::idef_url_setting;
        }

        if (mask == 0)
            mask = ON_InstanceDefinition::idef_description_setting | ON_InstanceDefinition::idef_url_setting;

        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinition(
            idef_settings, idefIndex, mask, true);

        if (!ok)
            throw std::runtime_error("Failed to modify block '" + name + "'");

        // Re-read updated values
        const CRhinoInstanceDefinition* pUpdated = pDoc->m_instance_definition_table[idefIndex];

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = name;
        wr.data["description"] = pUpdated ? WideToUtf8(pUpdated->Description()) : "";
        wr.data["url"] = pUpdated ? WideToUtf8(pUpdated->URL()) : "";
        wr.data["urlDescription"] = pUpdated ? WideToUtf8(pUpdated->URL_Tag()) : "";

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// GET+POST /block/info
void HandleBlockInfo(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = GetBlockName(req, body);
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        ON_SimpleArray<const CRhinoInstanceObject*> refs;
        pIdef->GetReferences(refs);

        // Constituent object info
        nlohmann::json objectInfos = nlohmann::json::array();
        for (int i = 0; i < pIdef->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = pIdef->Object(i);
            if (!obj) continue;

            nlohmann::json oi;
            oi["id"] = UuidToString(obj->Attributes().m_uuid);

            // Object type as string
            ON::object_type ot = obj->ObjectType();
            if (ot == ON::curve_object) oi["type"] = "Curve";
            else if (ot == ON::brep_object) oi["type"] = "Brep";
            else if (ot == ON::mesh_object) oi["type"] = "Mesh";
            else if (ot == ON::surface_object) oi["type"] = "Surface";
            else if (ot == ON::point_object) oi["type"] = "Point";
            else if (ot == ON::extrusion_object) oi["type"] = "Extrusion";
            else if (ot == ON::instance_reference) oi["type"] = "InstanceReference";
            else oi["type"] = "Other";

            oi["layer"] = GetLayerFullPath(pDoc, obj->Attributes().m_layer_index);
            objectInfos.push_back(oi);
        }

        WriteResult wr;
        wr.success = true;
        wr.data["index"] = pIdef->Index();
        wr.data["id"] = UuidToString(pIdef->Id());
        wr.data["name"] = WideToUtf8(pIdef->Name());
        wr.data["description"] = WideToUtf8(pIdef->Description());
        wr.data["url"] = WideToUtf8(pIdef->URL());
        wr.data["urlDescription"] = WideToUtf8(pIdef->URL_Tag());
        DecorateLinkedBlockFields(wr.data, pIdef);  // blockType, isLinked, sourcePath, sourceArchive
        wr.data["objectCount"] = pIdef->ObjectCount();
        wr.data["instanceCount"] = refs.Count();
        wr.data["objects"] = std::move(objectInfos);

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Geometry Management ────────────────────────────────────────────

// POST /block/add-objects
void HandleBlockAddObjects(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    std::vector<ON_UUID> objectIds;
    try { objectIds = ParseUuids(body, "ids"); }
    catch (...) { }
    if (objectIds.empty()) { CRookServer::SendError(res, "No valid object IDs provided"); return; }

    bool deleteOriginals = body.value("deleteOriginals", true);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, objectIds, deleteOriginals]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Add objects to block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        // Resolve incoming world-coord sources. Filter out null/geometryless
        // objects up front — the old handler did this before appending, and
        // the fast path passes originals straight through to the SDK, so the
        // invariant has to be preserved here as well.
        std::vector<const CRhinoObject*> resolvedSources;
        for (const auto& id : objectIds)
        {
            const CRhinoObject* src = pDoc->LookupObject(id);
            if (src && src->Geometry()) resolvedSources.push_back(src);
        }
        if (resolvedSources.empty())
            throw std::invalid_argument("No valid objects found to add");
        if (deleteOriginals) RequireDeletableOriginals(pDoc, resolvedSources, "deleteOriginals");

        // Existing definition objects are already in local coords. Incoming
        // objects are in world coords and must be normalized via basePoint
        // metadata before joining the definition. Missing metadata (legacy /
        // imported definitions) implies origin — and a zero translation means
        // no materialization is needed, so we pass the originals through and
        // preserve the old handler's full accepted type set.
        ON_3dPoint basePoint = LookupDefinitionBasePoint(pIdef);
        ON_Xform worldToLocal = ON_Xform::TranslationTransformation(
            ON_3dVector(-basePoint.x, -basePoint.y, -basePoint.z));
        const bool needsTransform = !worldToLocal.IsIdentity(1e-12);

        ON_SimpleArray<const CRhinoObject*> allObjects;

        for (int i = 0; i < pIdef->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = pIdef->Object(i);
            if (obj) allObjects.Append(obj);
        }

        std::vector<ON_UUID> tempIds;

        if (needsTransform)
        {
            RequireMaterializableSources(resolvedSources, "Block add-objects source set");
            tempIds.reserve(resolvedSources.size());
            for (const CRhinoObject* src : resolvedSources)
            {
                const CRhinoObject* tempObj = MaterializeTransformedSource(pDoc, src, worldToLocal);
                if (!tempObj)
                {
                    DeleteTemporaryCopies(pDoc, tempIds);
                    throw std::runtime_error("Failed to materialize source object into local coords");
                }
                allObjects.Append(tempObj);
                tempIds.push_back(tempObj->Attributes().m_uuid);
            }
        }
        else
        {
            for (const CRhinoObject* src : resolvedSources)
                allObjects.Append(src);
        }

        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinitionGeometry(
            idefIndex, allObjects, false);

        if (!ok)
        {
            DeleteTemporaryCopies(pDoc, tempIds);
            throw std::runtime_error("Failed to add objects to block '" + name + "'");
        }

        // Soft-delete temps now that the definition owns the geometry
        // (ModifyInstanceDefinitionGeometry references, doesn't consume).
        // Empty in the origin fast-path — nothing to clean up there.
        DeleteTemporaryCopies(pDoc, tempIds);

        int addedCount = static_cast<int>(resolvedSources.size());

        const bool originalsDeleted = deleteOriginals && DeleteOriginals(pDoc, objectIds);

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = name;
        wr.data["addedCount"] = addedCount;
        wr.data["newObjectCount"] = allObjects.Count();
        wr.data["originalsDeleted"] = originalsDeleted;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/remove-objects
void HandleBlockRemoveObjects(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    if (!body.contains("indices") || !body["indices"].is_array())
    { CRookServer::SendError(res, "No indices provided"); return; }

    std::set<int> indicesToRemove;
    for (const auto& idx : body["indices"])
    {
        if (!idx.is_number_integer())
        { CRookServer::SendError(res, "indices must be integers"); return; }
        indicesToRemove.insert(idx.get<int>());
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, indicesToRemove]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Remove objects from block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        int objCount = pIdef->ObjectCount();

        for (int idx : indicesToRemove)
        {
            if (idx < 0 || idx >= objCount)
                throw std::invalid_argument("Invalid index: " + std::to_string(idx) +
                    ". Block has " + std::to_string(objCount) + " objects.");
        }

        if (static_cast<int>(indicesToRemove.size()) >= objCount)
            throw std::invalid_argument("Cannot remove all objects. At least one must remain.");

        ON_SimpleArray<const CRhinoObject*> remaining;
        for (int i = 0; i < objCount; ++i)
        {
            if (indicesToRemove.count(i)) continue;
            const CRhinoObject* obj = pIdef->Object(i);
            if (obj) remaining.Append(obj);
        }

        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinitionGeometry(
            idefIndex, remaining, false);

        if (!ok)
            throw std::runtime_error("Failed to remove objects from block '" + name + "'");

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = name;
        wr.data["removedCount"] = static_cast<int>(indicesToRemove.size());
        wr.data["remainingCount"] = remaining.Count();

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/replace-geometry
void HandleBlockReplaceGeometry(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    std::vector<ON_UUID> objectIds;
    try { objectIds = ParseUuids(body, "ids"); }
    catch (...) { }
    if (objectIds.empty()) { CRookServer::SendError(res, "No valid object IDs provided"); return; }
    bool deleteOriginals = body.value("deleteOriginals", true);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, objectIds, deleteOriginals]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Replace block geometry");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        int oldCount = pIdef ? pIdef->ObjectCount() : 0;

        // Resolve sources. Filter null/geometryless up front — the fast path
        // hands originals straight to the SDK, so the old pre-append guard
        // has to be preserved here too.
        std::vector<const CRhinoObject*> resolvedSources;
        for (const auto& id : objectIds)
        {
            const CRhinoObject* src = pDoc->LookupObject(id);
            if (src && src->Geometry()) resolvedSources.push_back(src);
        }
        if (resolvedSources.empty())
            throw std::invalid_argument("No valid objects found for replacement");
        if (deleteOriginals) RequireDeletableOriginals(pDoc, resolvedSources, "deleteOriginals");

        // Incoming objects are in world coords. Transform to local coords
        // when the definition's basePoint is non-origin; otherwise pass the
        // originals straight through to preserve the full accepted type set.
        ON_3dPoint basePoint = LookupDefinitionBasePoint(pIdef);
        ON_Xform worldToLocal = ON_Xform::TranslationTransformation(
            ON_3dVector(-basePoint.x, -basePoint.y, -basePoint.z));
        const bool needsTransform = !worldToLocal.IsIdentity(1e-12);

        ON_SimpleArray<const CRhinoObject*> newObjects;
        std::vector<ON_UUID> tempIds;

        if (needsTransform)
        {
            RequireMaterializableSources(resolvedSources, "Block replace-geometry source set");
            tempIds.reserve(resolvedSources.size());
            for (const CRhinoObject* src : resolvedSources)
            {
                const CRhinoObject* tempObj = MaterializeTransformedSource(pDoc, src, worldToLocal);
                if (!tempObj)
                {
                    DeleteTemporaryCopies(pDoc, tempIds);
                    throw std::runtime_error("Failed to materialize source object into local coords");
                }
                newObjects.Append(tempObj);
                tempIds.push_back(tempObj->Attributes().m_uuid);
            }
        }
        else
        {
            for (const CRhinoObject* src : resolvedSources)
                newObjects.Append(src);
        }

        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinitionGeometry(
            idefIndex, newObjects, false);

        if (!ok)
        {
            DeleteTemporaryCopies(pDoc, tempIds);
            throw std::runtime_error("Failed to replace geometry in block '" + name + "'");
        }

        // Soft-delete temps now that the definition owns the geometry.
        DeleteTemporaryCopies(pDoc, tempIds);

        const bool originalsDeleted = deleteOriginals && DeleteOriginals(pDoc, objectIds);

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = name;
        wr.data["previousObjectCount"] = oldCount;
        wr.data["newObjectCount"] = newObjects.Count();
        wr.data["originalsDeleted"] = originalsDeleted;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Instance Operations ────────────────────────────────────────────

// GET+POST /block/instances
void HandleBlockInstances(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = GetBlockName(req, body);
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    int depth = body.value("depth", 0);
    if (req.has_param("depth"))
    {
        try { depth = std::stoi(req.get_param_value("depth")); }
        catch (...) { /* ignore invalid, use body/default */ }
    }
    if (depth < 0) depth = 0;

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, depth]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        ON_SimpleArray<const CRhinoInstanceObject*> refs;
        pIdef->GetReferences(refs, depth);

        nlohmann::json instances = nlohmann::json::array();
        for (int i = 0; i < refs.Count(); ++i)
        {
            const CRhinoInstanceObject* inst = refs[i];
            if (!inst) continue;

            ON_Xform xf = inst->InstanceXform();

            nlohmann::json insertPt = { xf[0][3], xf[1][3], xf[2][3] };

            double sx = std::sqrt(xf[0][0]*xf[0][0] + xf[1][0]*xf[1][0] + xf[2][0]*xf[2][0]);
            double sy = std::sqrt(xf[0][1]*xf[0][1] + xf[1][1]*xf[1][1] + xf[2][1]*xf[2][1]);
            double sz = std::sqrt(xf[0][2]*xf[0][2] + xf[1][2]*xf[1][2] + xf[2][2]*xf[2][2]);

            nlohmann::json ji;
            ji["id"] = UuidToString(inst->Attributes().m_uuid);
            ji["insertionPoint"] = insertPt;
            ji["point"] = insertPt;
            ji["scale"] = { sx, sy, sz };
            ji["layer"] = GetLayerFullPath(pDoc, inst->Attributes().m_layer_index);
            ji["name"] = WideToUtf8(inst->Attributes().m_name);

            nlohmann::json xformRows = nlohmann::json::array();
            for (int r = 0; r < 4; ++r)
                xformRows.push_back({ xf[r][0], xf[r][1], xf[r][2], xf[r][3] });
            ji["xform"] = std::move(xformRows);          // nested 4x4 row-major,
                                                          // same convention as
                                                          // director tracks
            ji["definitionId"] = UuidToString(pIdef->Id());
            ji["definitionName"] = WideToUtf8(pIdef->Name());

            instances.push_back(ji);
        }

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = name;
        wr.data["depth"] = depth;
        wr.data["instanceCount"] = static_cast<int>(instances.size());
        wr.data["instances"] = std::move(instances);

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/replace-instance
void HandleBlockReplaceInstance(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    ON_UUID instanceId;
    std::string instanceIdError;
    if (!TryParseUuidFromAliases(body, { "instanceId", "id" }, instanceId, &instanceIdError))
    {
        if (instanceIdError == "Missing required parameter")
            instanceIdError = "Missing required parameter ('instanceId' or 'id')";
        CRookServer::SendError(res, instanceIdError);
        return;
    }

    std::string newBlockName = body.value("newBlockName", "");
    if (newBlockName.empty()) { CRookServer::SendError(res, "New block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, instanceId, newBlockName]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Replace block instance");

        const CRhinoObject* obj = pDoc->LookupObject(instanceId);
        if (!obj) throw std::invalid_argument("Object not found");

        const CRhinoInstanceObject* pInstObj = CRhinoInstanceObject::Cast(obj);
        if (!pInstObj) throw std::invalid_argument("Object is not a block instance");

        int newDefIndex = FindDefByName(pDoc, newBlockName);
        if (newDefIndex < 0)
            throw std::invalid_argument("Block definition '" + newBlockName + "' not found");

        const CRhinoInstanceDefinition* pOldDef = pInstObj->InstanceDefinition();
        if (!pOldDef) throw std::runtime_error("Could not resolve instance definition");
        std::string oldBlockName = WideToUtf8(pOldDef->Name());
        ON_Xform oldXform = pInstObj->InstanceXform();
        ON_3dmObjectAttributes oldAttrs = pInstObj->Attributes();

        // Delete old instance, create new with same transform
        const DeleteRefusal refusal = DeleteInstance(pDoc, pInstObj);
        if (refusal) throw std::invalid_argument(refusal.message);

        CRhinoInstanceObject* pNewInst =
            pDoc->m_instance_definition_table.CreateInstanceObject(
                newDefIndex, oldXform, &oldAttrs, nullptr, false, false, true);

        if (!pNewInst)
            throw std::runtime_error("Failed to replace block instance");

        WriteResult wr;
        wr.success = true;
        wr.data["instanceId"] = UuidToString(pNewInst->Attributes().m_uuid);
        wr.data["oldBlockName"] = oldBlockName;
        wr.data["newBlockName"] = newBlockName;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/replace-instance-batch
void HandleBlockReplaceInstanceBatch(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (body.is_null())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("items") || !body["items"].is_array())
    {
        CRookServer::SendError(res, "'items' array required");
        return;
    }
    if (body.contains("redraw") && !body["redraw"].is_boolean())
    {
        CRookServer::SendError(res, "'redraw' must be a boolean");
        return;
    }

    const bool redraw = !body.contains("redraw") || body["redraw"].get<bool>();
    const nlohmann::json items = body["items"];

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, items, redraw]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Batch Replace Block Instances");

        int routed = 0;
        int skipped = 0;
        nlohmann::json errors = nlohmann::json::array();
        std::unordered_map<std::string, int> targetDefCache;

        for (const auto& item : items)
        {
            nlohmann::json echoId = nullptr;
            if (item.is_object() && item.contains("id"))
                echoId = item["id"];

            try
            {
                if (!item.is_object())
                {
                    errors.push_back({{"id", echoId}, {"error", "invalid_item"},
                                      {"message", "item must be an object"}});
                    ++skipped;
                    continue;
                }

                if (!item.contains("id") || !item["id"].is_string())
                {
                    errors.push_back({{"id", echoId}, {"error", "invalid_id"}});
                    ++skipped;
                    continue;
                }

                const std::string idStr = item["id"].get<std::string>();
                ON_UUID instanceId = ON_UuidFromString(Utf8ToWide(idStr));
                if (ON_UuidIsNil(instanceId))
                {
                    errors.push_back({{"id", echoId}, {"error", "invalid_id"}});
                    ++skipped;
                    continue;
                }

                if (!item.contains("newBlockName") || !item["newBlockName"].is_string() ||
                    item["newBlockName"].get<std::string>().empty())
                {
                    errors.push_back({{"id", echoId}, {"error", "missing_new_block_name"}});
                    ++skipped;
                    continue;
                }

                const std::string newBlockName = item["newBlockName"].get<std::string>();

                const CRhinoObject* obj = pDoc->LookupObject(instanceId);
                if (!obj)
                {
                    errors.push_back({{"id", echoId}, {"error", "not_found"}});
                    ++skipped;
                    continue;
                }

                const CRhinoInstanceObject* pInstObj = CRhinoInstanceObject::Cast(obj);
                if (!pInstObj)
                {
                    errors.push_back({{"id", echoId}, {"error", "not_instance"}});
                    ++skipped;
                    continue;
                }

                int newDefIndex = -1;
                const auto cached = targetDefCache.find(newBlockName);
                if (cached != targetDefCache.end())
                {
                    newDefIndex = cached->second;
                }
                else
                {
                    newDefIndex = FindDefByName(pDoc, newBlockName);
                    targetDefCache.emplace(newBlockName, newDefIndex);
                }

                if (newDefIndex < 0)
                {
                    errors.push_back({{"id", echoId}, {"error", "block_not_found"}});
                    ++skipped;
                    continue;
                }

                const CRhinoInstanceDefinition* pOldDef = pInstObj->InstanceDefinition();
                if (!pOldDef)
                {
                    errors.push_back({{"id", echoId}, {"error", "replace_failed"},
                                      {"message", "Could not resolve instance definition"}});
                    ++skipped;
                    continue;
                }

                if (pOldDef->Index() == newDefIndex)
                {
                    errors.push_back({{"id", echoId}, {"error", "already_target"}});
                    ++skipped;
                    continue;
                }

                const int oldDefIndex = pOldDef->Index();
                ON_Xform oldXform = pInstObj->InstanceXform();
                ON_3dmObjectAttributes oldAttrs = pInstObj->Attributes();

                const DeleteRefusal refusal = DeleteInstance(pDoc, pInstObj);
                if (refusal)
                {
                    errors.push_back({{"id", echoId}, {"error", refusal.reason},
                                      {"message", refusal.message}});
                    ++skipped;
                    continue;
                }

                CRhinoInstanceObject* pNewInst =
                    pDoc->m_instance_definition_table.CreateInstanceObject(
                        newDefIndex, oldXform, &oldAttrs, nullptr, false, false, true);

                if (!pNewInst)
                {
                    CRhinoInstanceObject* pRestoredInst =
                        pDoc->m_instance_definition_table.CreateInstanceObject(
                            oldDefIndex, oldXform, &oldAttrs, nullptr, false, false, true);

                    nlohmann::json entry = {
                        {"id", echoId},
                        {"error", "replace_failed"},
                        {"restored", pRestoredInst != nullptr}
                    };
                    if (!pRestoredInst)
                    {
                        entry["message"] =
                            "Failed to create replacement instance; original instance could not be restored. Use Undo to recover.";
                    }
                    errors.push_back(std::move(entry));
                    ++skipped;
                    continue;
                }

                ++routed;
            }
            catch (const std::exception& ex)
            {
                errors.push_back({{"id", echoId}, {"error", "exception"},
                                  {"message", ex.what()}});
                ++skipped;
            }
        }

        if (redraw)
            pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["routed"] = routed;
        wr.data["skipped"] = skipped;
        wr.data["total"] = static_cast<int>(items.size());
        wr.data["errors"] = std::move(errors);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/reset-scale-batch
//
// Batch variant of /block/reset-scale. Accepts `ids: [uuid-str, ...]`
// and resets each instance's scale to 1.0 in a single UndoScope.
//
// Reference pattern: HandleBlockReplaceInstanceBatch (per-item raw
// UUID validation, best-effort loop with per-element error records,
// request-order preserved in response). Deliberate divergences from
// the ParseInstanceIds family (HandleBlockSetInstanceProperties):
//   - empty `ids: []` is an idempotent success no-op (not invalid_input)
//   - malformed/non-string elements produce per-item `invalid_id`
//     records with the raw value echoed (not silently dropped)
//
// GUID-preservation contract (matches single-instance + batch siblings;
// documented at BlocksHandler.cs:3314): CreateInstanceObject called
// with a copied ON_3dmObjectAttributes preserves the original
// `m_uuid`. Response field `newInstanceId == oldInstanceId` by design;
// fields preserved for parity with the single-instance route.
// Duplicate id in request: both iterations succeed (second finds the
// recreated instance at the same UUID).
//
// Error codes (match HandleBlockReplaceInstanceBatch):
//   invalid_id      — element is not a string, or string is not a UUID
//   not_found       — UUID valid but no object at that id
//   not_instance    — object exists but is not a CRhinoInstanceObject
//   recreate_failed — CreateInstanceObject returned null

void HandleBlockResetScaleBatch(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (body.is_null())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("ids") || !body["ids"].is_array())
    {
        CRookServer::SendError(res, "'ids' array required");
        return;
    }

    const nlohmann::json ids = body["ids"];
    const bool isNoOp = ids.empty();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, ids, isNoOp]() -> WriteResult
    {
        // Declared-no-op: empty `ids: []` returns a success envelope
        // without opening an UndoScope or calling Redraw, so no-ops
        // leave no fingerprint in the undo stack. Matches the rhythm
        // at UserTextHandler.cpp:710 for /usertext/*-delete. Codex
        // review of PR #77 flagged that the no-op path was still
        // opening UndoScope + Redraw unconditionally, violating the
        // documented no-op contract.
        if (isNoOp)
        {
            // Resolve the doc to fail-fast on dispatch setup, but
            // don't touch it — the return shape is constant.
            (void)ResolveDoc(docSn);
            WriteResult wr;
            wr.success = true;
            wr.data["modifiedCount"] = 0;
            wr.data["instances"] = nlohmann::json::array();
            return wr;
        }

        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Batch Reset Block Scale");

        nlohmann::json instances = nlohmann::json::array();
        int modifiedCount = 0;

        for (const auto& el : ids)
        {
            // Echo value for the per-item `id` field: whatever the
            // caller sent (string or not) is mirrored so they can
            // correlate by index even on parse failure. Matches
            // HandleBlockReplaceInstanceBatch's echoId rhythm.
            nlohmann::json echoId = el.is_null() ? nlohmann::json(nullptr) : el;

            if (!el.is_string())
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "invalid_id"},
                });
                continue;
            }

            const std::string idStr = el.get<std::string>();
            ON_UUID instanceId = ON_UuidFromString(Utf8ToWide(idStr));
            if (ON_UuidIsNil(instanceId))
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "invalid_id"},
                });
                continue;
            }

            const CRhinoObject* obj = pDoc->LookupObject(instanceId);
            if (!obj)
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "not_found"},
                });
                continue;
            }

            const CRhinoInstanceObject* pInstObj = CRhinoInstanceObject::Cast(obj);
            if (!pInstObj)
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "not_instance"},
                });
                continue;
            }

            ON_Xform oldXform = pInstObj->InstanceXform();
            const CRhinoInstanceDefinition* pDef = pInstObj->InstanceDefinition();
            if (!pDef)
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "recreate_failed"},
                });
                continue;
            }
            int idefIndex = pDef->Index();
            ON_3dmObjectAttributes attrs = pInstObj->Attributes();

            // Preserve translation + rotation; reset per-axis scale to
            // 1.0. Earlier code here used translation only, which
            // silently destroyed rotation (Codex review of PR #77).
            ON_Xform newXform = BuildResetScaleXform(oldXform);

            // Check DeleteObject return value — if deletion fails but
            // CreateInstanceObject later succeeds, the document is
            // left with duplicate instances AND the handler would
            // report success with the wrong oldInstanceId (Codex
            // review of PR #77 rotation-fixup round). Surface
            // recreate_failed BEFORE attempting the recreate.
            // Stronger-recreate-semantics pattern per BlocksHandler.cpp:657.
            const bool deleted = pDoc->DeleteObject(
                CRhinoObjRef(pDoc->RuntimeSerialNumber(), instanceId));
            if (!deleted)
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "recreate_failed"},
                    {"message", "Failed to delete original instance before recreate"},
                });
                continue;
            }

            CRhinoInstanceObject* pNewInst =
                pDoc->m_instance_definition_table.CreateInstanceObject(
                    idefIndex, newXform, &attrs, nullptr, false, false, true);

            if (!pNewInst)
            {
                instances.push_back({
                    {"id", echoId},
                    {"success", false},
                    {"error", "recreate_failed"},
                    {"message", "CreateInstanceObject returned null after delete"},
                });
                continue;
            }

            // GUID-preservation contract: CreateInstanceObject honors
            // attrs.m_uuid (copied from the deleted instance), so
            // newInstanceId equals oldInstanceId. Both fields kept for
            // shape parity with the single-instance route.
            const std::string oldIdStr = UuidToString(instanceId);
            const std::string newIdStr = UuidToString(pNewInst->Attributes().m_uuid);

            instances.push_back({
                {"id", echoId},
                {"success", true},
                {"oldInstanceId", oldIdStr},
                {"newInstanceId", newIdStr},
                {"scale", {1.0, 1.0, 1.0}},
            });
            modifiedCount++;
        }

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["modifiedCount"] = modifiedCount;
        wr.data["instances"] = std::move(instances);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/reset-scale
void HandleBlockResetScale(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    ON_UUID instanceId;
    try { instanceId = ParseUuid(body, "id"); }
    catch (const std::invalid_argument& ex) { CRookServer::SendError(res, ex.what()); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, instanceId]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Reset block scale");

        const CRhinoObject* obj = pDoc->LookupObject(instanceId);
        if (!obj) throw std::invalid_argument("Object not found");

        const CRhinoInstanceObject* pInstObj = CRhinoInstanceObject::Cast(obj);
        if (!pInstObj) throw std::invalid_argument("Object is not a block instance");

        ON_Xform oldXform = pInstObj->InstanceXform();
        const CRhinoInstanceDefinition* pDef = pInstObj->InstanceDefinition();
        if (!pDef) throw std::runtime_error("Could not resolve instance definition");
        int idefIndex = pDef->Index();
        ON_3dmObjectAttributes attrs = pInstObj->Attributes();

        // Preserve translation + rotation; reset per-axis scale to
        // 1.0. Earlier code here used translation only, which
        // silently destroyed rotation (Codex review of PR #77).
        ON_Xform newXform = BuildResetScaleXform(oldXform);

        // Check DeleteObject return value — if deletion fails but
        // CreateInstanceObject later succeeds, the document is left
        // with duplicate instances AND the handler returns success
        // with the wrong oldInstanceId (Codex review of PR #77
        // rotation-fixup round). Fail loudly BEFORE recreating.
        // Stronger-recreate-semantics pattern per BlocksHandler.cpp:657.
        const bool deleted = pDoc->DeleteObject(
            CRhinoObjRef(pDoc->RuntimeSerialNumber(), instanceId));
        if (!deleted)
            throw std::runtime_error(
                "Failed to delete original instance before reset-scale recreate");

        CRhinoInstanceObject* pNewInst =
            pDoc->m_instance_definition_table.CreateInstanceObject(
                idefIndex, newXform, &attrs, nullptr, false, false, true);

        if (!pNewInst)
            throw std::runtime_error("Failed to reset block scale");

        WriteResult wr;
        wr.success = true;
        wr.data["oldInstanceId"] = UuidToString(instanceId);
        wr.data["newInstanceId"] = UuidToString(pNewInst->Attributes().m_uuid);
        wr.data["scale"] = { 1.0, 1.0, 1.0 };

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-instance-properties
void HandleBlockSetInstanceProperties(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }

    std::vector<ON_UUID> instanceIds = ParseInstanceIds(body);
    if (instanceIds.empty())
    {
        CRookServer::SendError(res, "At least one instance ID required ('id' or 'ids')");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body, instanceIds]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Set Instance Properties");

        int layerIndex = -1;
        if (body.contains("layer") && body["layer"].is_string())
        {
            const auto layerRef = Rook::Infrastructure::ResolveLayerRef(
                pDoc, body["layer"].get<std::string>(), "layer");
            layerIndex = layerRef.index;
        }

        int materialIndex = -1;
        if (body.contains("material") && body["material"].is_string())
        {
            materialIndex = FindMaterialIndex(pDoc, body["material"].get<std::string>());
            if (materialIndex < 0)
                throw std::invalid_argument("Material '" + body["material"].get<std::string>() + "' not found");
        }

        ON_Color color = ON_Color::UnsetColor;
        const bool hasColor = body.contains("color") && TryParseRgb(body["color"], color);
        const bool hasName = body.contains("name") && body["name"].is_string();
        const std::string newName = hasName ? body["name"].get<std::string>() : "";

        nlohmann::json results = nlohmann::json::array();
        int modifiedCount = 0;

        for (const auto& id : instanceIds)
        {
            const CRhinoObject* obj = pDoc->LookupObject(id);
            const CRhinoInstanceObject* inst = CRhinoInstanceObject::Cast(obj);
            if (!inst)
            {
                nlohmann::json item;
                item["id"] = UuidToString(id);
                item["success"] = false;
                item["error"] = "Not found or not a block instance";
                results.push_back(std::move(item));
                continue;
            }

            ON_3dmObjectAttributes attrs = inst->Attributes();
            if (hasName)
                attrs.m_name = Utf8ToWide(newName);
            if (layerIndex >= 0)
                attrs.m_layer_index = layerIndex;
            if (hasColor)
            {
                attrs.SetColorSource(ON::color_from_object);
                attrs.m_color = color;
            }
            if (materialIndex >= 0)
            {
                attrs.SetMaterialSource(ON::material_from_object);
                attrs.m_material_index = materialIndex;
            }
            if (body.contains("userStrings") && body["userStrings"].is_object())
            {
                for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
                {
                    if (it.value().is_string())
                        attrs.SetUserString(Utf8ToWide(it.key()), Utf8ToWide(it.value().get<std::string>()));
                }
            }

            if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs))
            {
                nlohmann::json item;
                item["id"] = UuidToString(id);
                item["success"] = false;
                item["error"] = "Failed to modify instance attributes";
                results.push_back(std::move(item));
                continue;
            }

            const CRhinoObject* updated = pDoc->LookupObject(id);
            const ON_3dmObjectAttributes& updatedAttrs = updated ? updated->Attributes() : attrs;

            nlohmann::json item;
            item["id"] = UuidToString(id);
            item["success"] = true;
            item["name"] = WideToUtf8(updatedAttrs.m_name);
            item["layer"] = GetLayerFullPath(pDoc, updatedAttrs.m_layer_index);
            if (updatedAttrs.ColorSource() == ON::color_from_object)
                item["color"] = { updatedAttrs.m_color.Red(), updatedAttrs.m_color.Green(), updatedAttrs.m_color.Blue() };
            if (updatedAttrs.MaterialSource() == ON::material_from_object && updatedAttrs.m_material_index >= 0)
                item["material"] = WideToUtf8(pDoc->m_material_table[updatedAttrs.m_material_index].Name());

            results.push_back(std::move(item));
            modifiedCount++;
        }

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["modifiedCount"] = modifiedCount;
        wr.data["instances"] = std::move(results);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-instance-visibility
void HandleBlockSetInstanceVisibility(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }

    std::vector<ON_UUID> instanceIds = ParseInstanceIds(body);
    if (instanceIds.empty())
    {
        CRookServer::SendError(res, "At least one instance ID required");
        return;
    }
    if (!body.contains("visible") || !body["visible"].is_boolean())
    {
        CRookServer::SendError(res, "'visible' parameter required (true/false)");
        return;
    }
    const bool visible = body["visible"].get<bool>();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, instanceIds, visible]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Set Instance Visibility");

        int modifiedCount = 0;
        for (const auto& id : instanceIds)
        {
            const CRhinoObject* obj = pDoc->LookupObject(id);
            if (!CRhinoInstanceObject::Cast(obj))
                continue;

            const bool ok = visible
                ? pDoc->ShowObject(CRhinoObjRef(obj), true)
                : pDoc->HideObject(CRhinoObjRef(obj), true);
            if (ok)
                modifiedCount++;
        }

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["visible"] = visible;
        wr.data["modifiedCount"] = modifiedCount;
        wr.data["requestedCount"] = static_cast<int>(instanceIds.size());
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/transform-instance
void HandleBlockTransformInstance(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }

    ON_UUID instanceId;
    try { instanceId = ParseUuid(body, "id"); }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body, instanceId]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const CRhinoObject* obj = pDoc->LookupObject(instanceId);
        const CRhinoInstanceObject* inst = CRhinoInstanceObject::Cast(obj);
        if (!inst)
            throw std::invalid_argument("Object is not a block instance");

        const ON_3dPoint pivot(inst->InstanceXform().m_xform[0][3], inst->InstanceXform().m_xform[1][3], inst->InstanceXform().m_xform[2][3]);
        ON_Xform combined = ON_Xform::IdentityTransformation;
        nlohmann::json ops = nlohmann::json::array();

        if (body.contains("scale"))
        {
            // Reject zero-scale inputs that would produce degenerate instance
            // geometry. Matches the companion batch path's invalid_scale rule
            // (rhino_block_transform_instance_batch) so the two public tools
            // accept the same input set. No epsilon — exact zero only.
            if (body["scale"].is_array() && body["scale"].size() >= 3)
            {
                const double sx = body["scale"][0].get<double>();
                const double sy = body["scale"][1].get<double>();
                const double sz = body["scale"][2].get<double>();
                if (sx == 0.0 || sy == 0.0 || sz == 0.0)
                    throw std::invalid_argument("invalid_scale: zero scale factor produces degenerate instance geometry");
                ON_Xform s = ON_Xform::ScaleTransformation(ON_Plane(pivot, ON_3dVector::XAxis, ON_3dVector::YAxis),
                    sx, sy, sz);
                combined = s * combined;
                ops.push_back("scale");
            }
            else if (body["scale"].is_number())
            {
                const double factor = body["scale"].get<double>();
                if (factor == 0.0)
                    throw std::invalid_argument("invalid_scale: zero scale factor produces degenerate instance geometry");
                ON_Xform s = ON_Xform::ScaleTransformation(pivot, factor);
                combined = s * combined;
                ops.push_back("scale");
            }
        }

        if (body.contains("rotate") && body["rotate"].is_number())
        {
            ON_Xform r;
            r.Rotation(body["rotate"].get<double>() * ON_PI / 180.0, ON_3dVector::ZAxis, pivot);
            combined = r * combined;
            ops.push_back("rotate");
        }

        if (body.contains("move") && body["move"].is_array() && body["move"].size() >= 3)
        {
            ON_Xform t = ON_Xform::TranslationTransformation(ON_3dVector(
                body["move"][0].get<double>(),
                body["move"][1].get<double>(),
                body["move"][2].get<double>()));
            combined = t * combined;
            ops.push_back("move");
        }

        if (body.contains("mirror") && body["mirror"].is_object())
        {
            ON_3dPoint origin = ON_3dPoint::Origin;
            ON_3dVector normal = ON_3dVector::YAxis;
            const auto& mirror = body["mirror"];
            if (mirror.contains("origin") && mirror["origin"].is_array() && mirror["origin"].size() >= 3)
                origin = ON_3dPoint(mirror["origin"][0].get<double>(), mirror["origin"][1].get<double>(), mirror["origin"][2].get<double>());
            if (mirror.contains("normal") && mirror["normal"].is_array() && mirror["normal"].size() >= 3)
                normal = ON_3dVector(mirror["normal"][0].get<double>(), mirror["normal"][1].get<double>(), mirror["normal"][2].get<double>());
            ON_Plane mirrorPlane(origin, normal);
            ON_Xform m = ON_Xform::MirrorTransformation(mirrorPlane.plane_equation);
            combined = m * combined;
            ops.push_back("mirror");
        }

        if (ops.empty())
            throw std::invalid_argument("At least one transform required: 'move', 'rotate', 'scale', or 'mirror'");

        UndoScope undo(pDoc, L"Transform Block Instance");
        ON_3dmObjectAttributes attrs = inst->Attributes();
        const CRhinoInstanceDefinition* def = inst->InstanceDefinition();
        if (!def)
            throw std::runtime_error("Could not resolve instance definition");

        ON_Xform newXform = combined * inst->InstanceXform();
        const DeleteRefusal refusal = DeleteInstance(pDoc, obj);
        if (refusal) throw std::invalid_argument(refusal.message);
        CRhinoInstanceObject* newInst = pDoc->m_instance_definition_table.CreateInstanceObject(
            def->Index(), newXform, &attrs, nullptr, false, false, true);
        if (!newInst)
            throw std::runtime_error("Failed to transform block instance");

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["id"] = UuidToString(newInst->Attributes().m_uuid);
        wr.data["operations"] = std::move(ops);
        wr.data["newPosition"] = { newXform.m_xform[0][3], newXform.m_xform[1][3], newXform.m_xform[2][3] };
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/array-instances
void HandleBlockArrayInstances(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block 'name' required");
        return;
    }
    if (!body.contains("count") || !body["count"].is_number_integer())
    {
        CRookServer::SendError(res, "'count' is required");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const int count = body["count"].get<int>();
        if (count < 1)
            throw std::invalid_argument("'count' must be >= 1");

        const double scale = body.value("scale", 1.0);
        const bool isCircular = body.contains("center");
        nlohmann::json createdIds = nlohmann::json::array();

        UndoScope undo(pDoc, L"Array Block Instances");

        if (isCircular)
        {
            ON_3dPoint center = ON_3dPoint::Origin;
            if (body["center"].is_array() && body["center"].size() >= 3)
                center = ON_3dPoint(body["center"][0].get<double>(), body["center"][1].get<double>(), body["center"][2].get<double>());

            const double radius = body.value("radius", 10.0);
            const double startAngle = body.value("startAngle", 0.0);
            const double endAngle = body.value("endAngle", 360.0);
            const double span = endAngle - startAngle;
            const double step = std::abs(span - 360.0) < 0.001 ? span / count : span / (std::max)(count - 1, 1);

            for (int i = 0; i < count; ++i)
            {
                const double angle = startAngle + i * step;
                const double rad = angle * ON_PI / 180.0;
                ON_3dPoint point(center.x + radius * std::cos(rad), center.y + radius * std::sin(rad), center.z);

                ON_Xform xform = ON_Xform::IdentityTransformation;
                if (std::abs(scale - 1.0) > 0.0001)
                    xform = ON_Xform::ScaleTransformation(ON_3dPoint::Origin, scale);
                ON_Xform rot;
                rot.Rotation(rad, ON_3dVector::ZAxis, ON_3dPoint::Origin);
                xform = rot * xform;
                xform = ON_Xform::TranslationTransformation(point - ON_3dPoint::Origin) * xform;

                CRhinoInstanceObject* inst = pDoc->m_instance_definition_table.CreateInstanceObject(idefIndex, xform, nullptr, nullptr, false, false, true);
                if (inst) createdIds.push_back(UuidToString(inst->Attributes().m_uuid));
            }
        }
        else
        {
            if (!body.contains("direction") || !body["direction"].is_array() || body["direction"].size() < 3)
                throw std::invalid_argument("Either 'direction' (linear) or 'center' (circular) required");

            ON_3dVector direction(body["direction"][0].get<double>(), body["direction"][1].get<double>(), body["direction"][2].get<double>());
            ON_3dPoint basePoint = ON_3dPoint::Origin;
            if (body.contains("basePoint") && body["basePoint"].is_array() && body["basePoint"].size() >= 3)
                basePoint = ON_3dPoint(body["basePoint"][0].get<double>(), body["basePoint"][1].get<double>(), body["basePoint"][2].get<double>());

            for (int i = 0; i < count; ++i)
            {
                ON_3dPoint point(basePoint.x + i * direction.x, basePoint.y + i * direction.y, basePoint.z + i * direction.z);
                ON_Xform xform = ON_Xform::IdentityTransformation;
                if (std::abs(scale - 1.0) > 0.0001)
                    xform = ON_Xform::ScaleTransformation(ON_3dPoint::Origin, scale);
                xform = ON_Xform::TranslationTransformation(point - ON_3dPoint::Origin) * xform;

                CRhinoInstanceObject* inst = pDoc->m_instance_definition_table.CreateInstanceObject(idefIndex, xform, nullptr, nullptr, false, false, true);
                if (inst) createdIds.push_back(UuidToString(inst->Attributes().m_uuid));
            }
        }

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["mode"] = isCircular ? "circular" : "linear";
        wr.data["createdCount"] = static_cast<int>(createdIds.size());
        wr.data["instanceIds"] = std::move(createdIds);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/find-instances
void HandleBlockFindInstances(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        const std::string blockName = body.value("name", "");
        const std::string layerFilter = body.value("layer", "");
        const std::string namePattern = body.value("namePattern", "");
        int filterLayerIdx = -1;
        if (!layerFilter.empty())
        {
            filterLayerIdx = Rook::Infrastructure::ResolveLayerRef(pDoc, layerFilter, "layer").index;
        }

        bool hasBbox = false;
        ON_BoundingBox bboxFilter;
        if (body.contains("bbox") && body["bbox"].is_object()
            && body["bbox"].contains("min") && body["bbox"].contains("max")
            && body["bbox"]["min"].is_array() && body["bbox"]["max"].is_array()
            && body["bbox"]["min"].size() >= 3 && body["bbox"]["max"].size() >= 3)
        {
            bboxFilter = ON_BoundingBox(
                ON_3dPoint(body["bbox"]["min"][0].get<double>(), body["bbox"]["min"][1].get<double>(), body["bbox"]["min"][2].get<double>()),
                ON_3dPoint(body["bbox"]["max"][0].get<double>(), body["bbox"]["max"][1].get<double>(), body["bbox"]["max"][2].get<double>()));
            hasBbox = bboxFilter.IsValid();
        }

        std::vector<const CRhinoInstanceDefinition*> defs;
        if (!blockName.empty())
        {
            int idx = FindDefByName(pDoc, blockName);
            if (idx >= 0)
                defs.push_back(pDoc->m_instance_definition_table[idx]);
        }
        else
        {
            for (int i = 0; i < pDoc->m_instance_definition_table.InstanceDefinitionCount(); ++i)
            {
                const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[i];
                if (def && !def->IsDeleted())
                    defs.push_back(def);
            }
        }

        nlohmann::json matches = nlohmann::json::array();
        CombinedBounds judged;
        for (const CRhinoInstanceDefinition* def : defs)
        {
            ON_SimpleArray<const CRhinoInstanceObject*> refs;
            def->GetReferences(refs);
            for (int i = 0; i < refs.Count(); ++i)
            {
                const CRhinoInstanceObject* inst = refs[i];
                if (!inst) continue;

                if (filterLayerIdx >= 0 && inst->Attributes().m_layer_index != filterLayerIdx)
                    continue;

                const std::string instanceName = WideToUtf8(inst->Attributes().m_name);
                if (!namePattern.empty() && !MatchNamePattern(instanceName, namePattern))
                    continue;

                if (hasBbox)
                {
                    // The instance's own box is cheap and holds the visible
                    // geometry, so it settles all but the ones across the edge.
                    ON_BoundingBox instBox = inst->BoundingBox();
                    if (instBox.IsValid() && bboxFilter.IsDisjoint(instBox)) continue;
                    if (!instBox.IsValid() || !bboxFilter.Includes(instBox))
                        instBox = judged.Add(*inst, EmptyBlocks::List).box;
                    if (!instBox.IsValid() || bboxFilter.IsDisjoint(instBox)) continue;
                }

                const ON_Xform& xf = inst->InstanceXform();
                nlohmann::json item;
                item["id"] = UuidToString(inst->Attributes().m_uuid);
                item["blockName"] = WideToUtf8(def->Name());
                item["insertionPoint"] = { xf.m_xform[0][3], xf.m_xform[1][3], xf.m_xform[2][3] };
                item["point"] = item["insertionPoint"];
                item["layer"] = GetLayerFullPath(pDoc, inst->Attributes().m_layer_index);
                item["name"] = instanceName;
                matches.push_back(std::move(item));
            }
        }

        WriteResult wr;
        wr.success = true;
        wr.data["matchCount"] = static_cast<int>(matches.size());
        judged.WriteTo(wr.data);
        wr.data["instances"] = std::move(matches);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// GET+POST /block/user-strings
void HandleBlockUserStrings(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string blockName;
    if (!body.is_null() && body.contains("name") && body["name"].is_string())
        blockName = body["name"].get<std::string>();
    else if (req.has_param("name"))
        blockName = req.get_param_value("name");
    if (blockName.empty())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    std::string action = "get";
    if (!body.is_null() && body.contains("action") && body["action"].is_string())
        action = body["action"].get<std::string>();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body, blockName, action]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const std::string prefix = "RookBlock::" + blockName + "::";

        if (_stricmp(action.c_str(), "get") == 0)
        {
            ON_ClassArray<ON_wString> keys;
            pDoc->GetUserStringKeys(keys);
            nlohmann::json strings = nlohmann::json::object();
            for (int i = 0; i < keys.Count(); ++i)
            {
                std::string key = WideToUtf8(keys[i]);
                if (key.size() <= prefix.size())
                    continue;
                if (_strnicmp(key.c_str(), prefix.c_str(), prefix.size()) != 0)
                    continue;
                ON_wString value;
                if (pDoc->GetUserString(keys[i], value))
                {
                    strings[key.substr(prefix.size())] = WideToUtf8(value);
                }
            }

            WriteResult wr;
            wr.success = true;
            wr.data["blockName"] = blockName;
            wr.data["userStrings"] = std::move(strings);
            wr.data["count"] = static_cast<int>(wr.data["userStrings"].size());
            return wr;
        }

        UndoScope undo(pDoc, L"Edit Block User Strings");
        if (_stricmp(action.c_str(), "set") == 0)
        {
            if (!body.contains("userStrings") || !body["userStrings"].is_object())
                throw std::invalid_argument("'userStrings' object required for 'set' action");

            int setCount = 0;
            for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
            {
                const std::string key = BlockUserStringKey(blockName, it.key());
                const std::string value = it.value().is_string() ? it.value().get<std::string>() : "";
                pDoc->SetUserString(Utf8ToWide(key), Utf8ToWide(value));
                setCount++;
            }

            WriteResult wr;
            wr.success = true;
            wr.data["blockName"] = blockName;
            wr.data["action"] = "set";
            wr.data["keysSet"] = setCount;
            return wr;
        }

        if (_stricmp(action.c_str(), "delete") == 0)
        {
            if (!body.contains("keys") || !body["keys"].is_array())
                throw std::invalid_argument("'keys' array required for 'delete' action");

            int deletedCount = 0;
            for (const auto& el : body["keys"])
            {
                if (!el.is_string()) continue;
                const std::string key = BlockUserStringKey(blockName, el.get<std::string>());
                if (pDoc->SetUserString(Utf8ToWide(key), nullptr))
                    deletedCount++;
            }

            WriteResult wr;
            wr.success = true;
            wr.data["blockName"] = blockName;
            wr.data["action"] = "delete";
            wr.data["keysDeleted"] = deletedCount;
            return wr;
        }

        throw std::invalid_argument("Unknown action '" + action + "'. Use 'get', 'set', or 'delete'");
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// GET+POST /block/objects-detailed
void HandleBlockObjectsDetailed(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string blockName;
    if (!body.is_null() && body.contains("name") && body["name"].is_string())
        blockName = body["name"].get<std::string>();
    else if (req.has_param("name"))
        blockName = req.get_param_value("name");
    if (blockName.empty())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    bool includeGeometry = false;
    if (!body.is_null() && body.contains("geometry") && body["geometry"].is_boolean())
        includeGeometry = body["geometry"].get<bool>();
    else if (req.has_param("geometry"))
        includeGeometry = (req.get_param_value("geometry") == "true");

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, blockName, includeGeometry]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        if (!def)
            throw std::runtime_error("Block lookup failed");

        nlohmann::json objects = nlohmann::json::array();
        CombinedBounds combined;
        for (int i = 0; i < def->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = def->Object(i);
            if (!obj || !obj->Geometry())
            {
                combined.AddMissing(i, obj);
                continue;
            }

            const ON_3dmObjectAttributes& attrs = obj->Attributes();
            nlohmann::json info;
            info["index"] = i;
            info["id"] = UuidToString(attrs.m_uuid);
            info["type"] = GetObjectTypeName(obj);
            info["name"] = WideToUtf8(attrs.m_name);
            info["layer"] = GetLayerFullPath(pDoc, attrs.m_layer_index);
            info["color"] = { attrs.m_color.Red(), attrs.m_color.Green(), attrs.m_color.Blue() };

            switch (attrs.ColorSource())
            {
            case ON::color_from_object: info["colorSource"] = "ColorFromObject"; break;
            case ON::color_from_parent: info["colorSource"] = "ColorFromParent"; break;
            case ON::color_from_material: info["colorSource"] = "ColorFromMaterial"; break;
            default: info["colorSource"] = "ColorFromLayer"; break;
            }
            switch (attrs.MaterialSource())
            {
            case ON::material_from_object: info["materialSource"] = "MaterialFromObject"; break;
            case ON::material_from_parent: info["materialSource"] = "MaterialFromParent"; break;
            case ON::material_from_layer: info["materialSource"] = "MaterialFromLayer"; break;
            default: info["materialSource"] = "MaterialFromObject"; break;
            }

            info["visible"] = obj->IsVisible();
            {
                // A definition member reports mode "instanceDefinition". Its
                // layer's state is what a caller can act on: geometry on a
                // turned-off layer is not drawn in the block's instances.
                const ObjectState state = ReadObjectState(obj, pDoc);
                info["mode"] = state.mode;
                info["layerVisible"] = state.layerVisible;
                info["layerLocked"] = state.layerLocked;
            }
            if (attrs.MaterialSource() == ON::material_from_object && attrs.m_material_index >= 0 && attrs.m_material_index < pDoc->m_material_table.MaterialCount())
                info["material"] = WideToUtf8(pDoc->m_material_table[attrs.m_material_index].Name());

            ON_ClassArray<ON_wString> keys;
            attrs.GetUserStringKeys(keys);
            if (keys.Count() > 0)
            {
                nlohmann::json userStrings = nlohmann::json::object();
                for (int k = 0; k < keys.Count(); ++k)
                {
                    ON_wString value;
                    if (attrs.GetUserString(keys[k], value))
                        userStrings[WideToUtf8(keys[k])] = WideToUtf8(value);
                }
                if (!userStrings.empty())
                    info["userStrings"] = std::move(userStrings);
            }

            // Director manifests record this box as evidence, and /director/prepare
            // must read the same one: both use the shared reader.
            const ObjectBounds bounds = combined.Add(*obj);
            const ON_BoundingBox& bbox = bounds.box;
            WriteBoundsQuality(info, bounds);
            if (bbox.IsValid())
            {
                info["bbox"]["min"] = { bbox.Min().x, bbox.Min().y, bbox.Min().z };
                info["bbox"]["max"] = { bbox.Max().x, bbox.Max().y, bbox.Max().z };
            }
            else
            {
                info["bbox"] = nullptr;
            }

            if (includeGeometry)
            {
                std::string geomType;
                auto detail = Handlers::CaptureGeometryDetail(obj, obj->Geometry(), pDoc, geomType);
                info["geometryType"] = geomType;
                info["geometry"] = std::visit(Serializer::GeometryDetailVisitor{}, detail);
            }

            objects.push_back(std::move(info));
        }

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        const ON_BoundingBox& defBbox = combined.Box();
        if (defBbox.IsValid())
        {
            wr.data["bbox"]["min"] = { defBbox.Min().x, defBbox.Min().y, defBbox.Min().z };
            wr.data["bbox"]["max"] = { defBbox.Max().x, defBbox.Max().y, defBbox.Max().z };
        }
        else
        {
            wr.data["bbox"] = nullptr;
        }
        combined.WriteTo(wr.data);
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-layers
void HandleBlockSetLayers(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        const int objectCount = def ? def->ObjectCount() : 0;

        int bulkLayerIndex = -1;
        if (body.contains("layer") && body["layer"].is_string())
        {
            bulkLayerIndex = Rook::Infrastructure::ResolveLayerRef(
                pDoc, body["layer"].get<std::string>(), "layer").index;
        }

        std::map<int, int> mappedLayers;
        if (body.contains("mappings") && body["mappings"].is_array())
        {
            for (const auto& mapping : body["mappings"])
            {
                const int idx = mapping.at("index").get<int>();
                if (idx < 0 || idx >= objectCount)
                    throw std::invalid_argument("Object index " + std::to_string(idx) + " out of range (block has " + std::to_string(objectCount) + " objects)");
                const std::string layerName = mapping.at("layer").get<std::string>();
                const int layerIndex = Rook::Infrastructure::ResolveLayerRef(
                    pDoc, layerName, "mappings[].layer").index;
                mappedLayers[idx] = layerIndex;
            }
        }

        if (bulkLayerIndex < 0 && mappedLayers.empty())
            throw std::invalid_argument("Either 'layer' or 'mappings' must be provided");

        UndoScope undo(pDoc, L"Set Block Object Layers");
        const bool modified = ModifyBlockDefinitionObjectAttributes(
            pDoc, idefIndex,
            [bulkLayerIndex, mappedLayers](int index, ON_3dmObjectAttributes& attrs)
            {
                if (bulkLayerIndex >= 0)
                    attrs.m_layer_index = bulkLayerIndex;
                auto it = mappedLayers.find(index);
                if (it != mappedLayers.end())
                    attrs.m_layer_index = it->second;
            });

        if (!modified)
            throw std::runtime_error("Failed to modify block '" + blockName + "'");

        const CRhinoInstanceDefinition* updated = pDoc->m_instance_definition_table[idefIndex];
        nlohmann::json objects = nlohmann::json::array();
        for (int i = 0; updated && i < updated->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = updated->Object(i);
            if (!obj) continue;
            nlohmann::json item;
            item["index"] = i;
            item["id"] = UuidToString(obj->Attributes().m_uuid);
            item["type"] = GetObjectTypeName(obj);
            item["layer"] = GetLayerFullPath(pDoc, obj->Attributes().m_layer_index);
            objects.push_back(std::move(item));
        }

        pDoc->Redraw();
        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-materials
void HandleBlockSetMaterials(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        const int objectCount = def ? def->ObjectCount() : 0;

        int bulkMaterialIndex = -1;
        if (body.contains("material") && body["material"].is_string())
        {
            bulkMaterialIndex = FindMaterialIndex(pDoc, body["material"].get<std::string>());
            if (bulkMaterialIndex < 0)
                throw std::invalid_argument("Material '" + body["material"].get<std::string>() + "' not found");
        }

        std::map<int, int> mappedMaterials;
        if (body.contains("mappings") && body["mappings"].is_array())
        {
            for (const auto& mapping : body["mappings"])
            {
                const int idx = mapping.at("index").get<int>();
                if (idx < 0 || idx >= objectCount)
                    throw std::invalid_argument("Object index " + std::to_string(idx) + " out of range (block has " + std::to_string(objectCount) + " objects)");
                const std::string materialName = mapping.at("material").get<std::string>();
                const int materialIndex = FindMaterialIndex(pDoc, materialName);
                if (materialIndex < 0)
                    throw std::invalid_argument("Material '" + materialName + "' not found (mapping index " + std::to_string(idx) + ")");
                mappedMaterials[idx] = materialIndex;
            }
        }

        if (bulkMaterialIndex < 0 && mappedMaterials.empty())
            throw std::invalid_argument("Either 'material' or 'mappings' must be provided");

        UndoScope undo(pDoc, L"Set Block Object Materials");
        const bool modified = ModifyBlockDefinitionObjectAttributes(
            pDoc, idefIndex,
            [bulkMaterialIndex, mappedMaterials](int index, ON_3dmObjectAttributes& attrs)
            {
                if (bulkMaterialIndex >= 0)
                {
                    attrs.SetMaterialSource(ON::material_from_object);
                    attrs.m_material_index = bulkMaterialIndex;
                }
                auto it = mappedMaterials.find(index);
                if (it != mappedMaterials.end())
                {
                    attrs.SetMaterialSource(ON::material_from_object);
                    attrs.m_material_index = it->second;
                }
            });

        if (!modified)
            throw std::runtime_error("Failed to modify block '" + blockName + "'");

        const CRhinoInstanceDefinition* updated = pDoc->m_instance_definition_table[idefIndex];
        nlohmann::json objects = nlohmann::json::array();
        for (int i = 0; updated && i < updated->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = updated->Object(i);
            if (!obj) continue;
            const ON_3dmObjectAttributes& attrs = obj->Attributes();
            nlohmann::json item;
            item["index"] = i;
            item["id"] = UuidToString(attrs.m_uuid);
            item["type"] = GetObjectTypeName(obj);
            item["layer"] = GetLayerFullPath(pDoc, attrs.m_layer_index);
            switch (attrs.MaterialSource())
            {
            case ON::material_from_object: item["materialSource"] = "MaterialFromObject"; break;
            case ON::material_from_parent: item["materialSource"] = "MaterialFromParent"; break;
            default: item["materialSource"] = "MaterialFromLayer"; break;
            }
            if (attrs.MaterialSource() == ON::material_from_object && attrs.m_material_index >= 0 && attrs.m_material_index < pDoc->m_material_table.MaterialCount())
                item["material"] = WideToUtf8(pDoc->m_material_table[attrs.m_material_index].Name());
            objects.push_back(std::move(item));
        }

        pDoc->Redraw();
        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-object-colors
void HandleBlockSetObjectColors(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        const int objectCount = def ? def->ObjectCount() : 0;

        ON_Color bulkColor = ON_Color::UnsetColor;
        const bool hasBulkColor = body.contains("color") && TryParseRgb(body["color"], bulkColor);

        std::map<int, ON_Color> mappedColors;
        if (body.contains("mappings") && body["mappings"].is_array())
        {
            for (const auto& mapping : body["mappings"])
            {
                const int idx = mapping.at("index").get<int>();
                if (idx < 0 || idx >= objectCount)
                    throw std::invalid_argument("Object index " + std::to_string(idx) + " out of range (block has " + std::to_string(objectCount) + " objects)");
                ON_Color color;
                if (TryParseRgb(mapping.at("color"), color))
                    mappedColors[idx] = color;
            }
        }

        if (!hasBulkColor && mappedColors.empty())
            throw std::invalid_argument("Either 'color' or 'mappings' must be provided");

        UndoScope undo(pDoc, L"Set Block Object Colors");
        const bool modified = ModifyBlockDefinitionObjectAttributes(
            pDoc, idefIndex,
            [hasBulkColor, bulkColor, mappedColors](int index, ON_3dmObjectAttributes& attrs)
            {
                if (hasBulkColor)
                {
                    attrs.SetColorSource(ON::color_from_object);
                    attrs.m_color = bulkColor;
                }
                auto it = mappedColors.find(index);
                if (it != mappedColors.end())
                {
                    attrs.SetColorSource(ON::color_from_object);
                    attrs.m_color = it->second;
                }
            });

        if (!modified)
            throw std::runtime_error("Failed to modify block '" + blockName + "'");

        const CRhinoInstanceDefinition* updated = pDoc->m_instance_definition_table[idefIndex];
        nlohmann::json objects = nlohmann::json::array();
        for (int i = 0; updated && i < updated->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = updated->Object(i);
            if (!obj) continue;
            const ON_3dmObjectAttributes& attrs = obj->Attributes();
            nlohmann::json item;
            item["index"] = i;
            item["type"] = GetObjectTypeName(obj);
            item["color"] = { attrs.m_color.Red(), attrs.m_color.Green(), attrs.m_color.Blue() };
            switch (attrs.ColorSource())
            {
            case ON::color_from_object: item["colorSource"] = "ColorFromObject"; break;
            case ON::color_from_parent: item["colorSource"] = "ColorFromParent"; break;
            case ON::color_from_material: item["colorSource"] = "ColorFromMaterial"; break;
            default: item["colorSource"] = "ColorFromLayer"; break;
            }
            objects.push_back(std::move(item));
        }

        pDoc->Redraw();
        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-object-names
void HandleBlockSetObjectNames(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }
    if (!body.contains("mappings") || !body["mappings"].is_array())
    {
        CRookServer::SendError(res, "'mappings' array required with {index, objectName} entries");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        const int objectCount = def ? def->ObjectCount() : 0;

        std::map<int, std::string> mappedNames;
        for (const auto& mapping : body["mappings"])
        {
            const int idx = mapping.at("index").get<int>();
            if (idx < 0 || idx >= objectCount)
                throw std::invalid_argument("Object index " + std::to_string(idx) + " out of range (block has " + std::to_string(objectCount) + " objects)");
            mappedNames[idx] = mapping.value("objectName", "");
        }

        UndoScope undo(pDoc, L"Set Block Object Names");
        const bool modified = ModifyBlockDefinitionObjectAttributes(
            pDoc, idefIndex,
            [mappedNames](int index, ON_3dmObjectAttributes& attrs)
            {
                auto it = mappedNames.find(index);
                if (it != mappedNames.end())
                    attrs.m_name = Utf8ToWide(it->second);
            });

        if (!modified)
            throw std::runtime_error("Failed to modify block '" + blockName + "'");

        const CRhinoInstanceDefinition* updated = pDoc->m_instance_definition_table[idefIndex];
        nlohmann::json objects = nlohmann::json::array();
        for (int i = 0; updated && i < updated->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = updated->Object(i);
            if (!obj) continue;
            nlohmann::json item;
            item["index"] = i;
            item["type"] = GetObjectTypeName(obj);
            item["name"] = WideToUtf8(obj->Attributes().m_name);
            item["layer"] = GetLayerFullPath(pDoc, obj->Attributes().m_layer_index);
            objects.push_back(std::move(item));
        }

        pDoc->Redraw();
        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/set-object-user-strings
void HandleBlockSetObjectUserStrings(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.is_null() || body.empty())
    {
        CRookServer::SendError(res, "Request body required");
        return;
    }
    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Block name required");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        const std::string blockName = body["name"].get<std::string>();
        const int idefIndex = FindDefByName(pDoc, blockName);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + blockName + "' not found");

        const CRhinoInstanceDefinition* def = pDoc->m_instance_definition_table[idefIndex];
        const int objectCount = def ? def->ObjectCount() : 0;

        std::map<std::string, std::string> bulkStrings;
        if (body.contains("userStrings") && body["userStrings"].is_object())
        {
            for (auto it = body["userStrings"].begin(); it != body["userStrings"].end(); ++it)
                bulkStrings[it.key()] = it.value().is_string() ? it.value().get<std::string>() : "";
        }

        std::map<int, std::map<std::string, std::string>> mappedStrings;
        if (body.contains("mappings") && body["mappings"].is_array())
        {
            for (const auto& mapping : body["mappings"])
            {
                const int idx = mapping.at("index").get<int>();
                if (idx < 0 || idx >= objectCount)
                    throw std::invalid_argument("Object index " + std::to_string(idx) + " out of range (block has " + std::to_string(objectCount) + " objects)");
                std::map<std::string, std::string> strings;
                if (mapping.contains("userStrings") && mapping["userStrings"].is_object())
                {
                    for (auto it = mapping["userStrings"].begin(); it != mapping["userStrings"].end(); ++it)
                        strings[it.key()] = it.value().is_string() ? it.value().get<std::string>() : "";
                }
                mappedStrings[idx] = std::move(strings);
            }
        }

        if (bulkStrings.empty() && mappedStrings.empty())
            throw std::invalid_argument("Either 'userStrings' or 'mappings' with userStrings must be provided");

        UndoScope undo(pDoc, L"Set Block Object User Strings");
        const bool modified = ModifyBlockDefinitionObjectAttributes(
            pDoc, idefIndex,
            [bulkStrings, mappedStrings](int index, ON_3dmObjectAttributes& attrs)
            {
                for (const auto& kv : bulkStrings)
                    attrs.SetUserString(Utf8ToWide(kv.first), Utf8ToWide(kv.second));

                auto it = mappedStrings.find(index);
                if (it != mappedStrings.end())
                {
                    for (const auto& kv : it->second)
                        attrs.SetUserString(Utf8ToWide(kv.first), Utf8ToWide(kv.second));
                }
            });

        if (!modified)
            throw std::runtime_error("Failed to modify block '" + blockName + "'");

        const CRhinoInstanceDefinition* updated = pDoc->m_instance_definition_table[idefIndex];
        nlohmann::json objects = nlohmann::json::array();
        for (int i = 0; updated && i < updated->ObjectCount(); ++i)
        {
            const CRhinoObject* obj = updated->Object(i);
            if (!obj) continue;
            nlohmann::json item;
            item["index"] = i;
            item["type"] = GetObjectTypeName(obj);
            item["userStrings"] = SerializeAttributeUserStrings(obj->Attributes());
            objects.push_back(std::move(item));
        }

        pDoc->Redraw();
        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = blockName;
        wr.data["objectCount"] = static_cast<int>(objects.size());
        wr.data["objects"] = std::move(objects);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Linked Blocks ──────────────────────────────────────────────────

// Does the file hold anything besides the geometry of its own block definitions?
static bool HasOwnGeometry(const ONX_Model& model)
{
    ONX_ModelComponentIterator it(model, ON_ModelComponent::Type::ModelGeometry);
    for (const ON_ModelComponent* component = it.FirstComponent(); component; component = it.NextComponent())
    {
        const ON_ModelGeometryComponent* geometry = ON_ModelGeometryComponent::Cast(component);
        const ON_3dmObjectAttributes* attributes = geometry ? geometry->Attributes(nullptr) : nullptr;
        if (geometry && !(attributes && attributes->Mode() == ON::idef_object))
            return true;
    }
    return false;
}

struct DocumentCounts
{
    int objects = 0;
    int definitions = 0;
    int layers = 0;
    int reference = 0;  // Definitions and layers that belong to a linked file

    bool SameContent(const DocumentCounts& other) const
    {
        return objects == other.objects && definitions == other.definitions && layers == other.layers;
    }
};

static DocumentCounts CountDocument(CRhinoDoc* pDoc)
{
    DocumentCounts counts;
    CRhinoObjectIterator it(*pDoc, CRhinoObjectIterator::undeleted_objects,
                            CRhinoObjectIterator::active_objects);
    for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        ++counts.objects;
    const CRhinoInstanceDefinitionTable& definitions = pDoc->m_instance_definition_table;
    for (int i = 0; i < definitions.InstanceDefinitionCount(); ++i)
        if (definitions[i] && !definitions[i]->IsDeleted())
            ++(definitions[i]->IsReferenceComponent() ? counts.reference : counts.definitions);
    const CRhinoLayerTable& layers = pDoc->m_layer_table;
    for (int i = 0; i < layers.LayerCount(); ++i)
        if (!layers[i].IsDeleted())
            ++(layers[i].IsReference() ? counts.reference : counts.layers);
    return counts;
}

// POST /block/link
// Creates a linked block definition from an external .3dm file.
//
// Creates an empty definition that names the file, then lets Rhino load it
// with the same call as /block/refresh. No RunScript "_-Insert _File=...",
// which could strand Rhino in an interactive prompt with no structured error
// surface back to the caller.
void HandleBlockLink(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string path = body.value("path", "");
    if (path.empty()) { CRookServer::SendError(res, "File path required"); return; }
    {
        std::string pathErr = Rook::ValidateFilePath(path);
        if (!pathErr.empty()) { CRookServer::SendError(res, pathErr); return; }
    }
    ON_wString widePath = Utf8ToWide(path);
    if (!CRhinoFileUtilities::FileExists(widePath))
    { CRookServer::SendError(res, "File not found: " + path); return; }

    std::string name = body.value("name", "");
    const std::string updateTypeStr = body.value("updateType", "linked");

    // Parse optional insertionPoint [x, y, z].
    bool hasInsertionPoint = false;
    ON_3dPoint insertionPoint = ON_3dPoint::Origin;
    if (body.contains("insertionPoint") && body["insertionPoint"].is_array()
        && body["insertionPoint"].size() >= 3)
    {
        hasInsertionPoint = true;
        insertionPoint.x = body["insertionPoint"][0].get<double>();
        insertionPoint.y = body["insertionPoint"][1].get<double>();
        insertionPoint.z = body["insertionPoint"][2].get<double>();
    }

    // Map updateType string to SDK enum (matches managed BlocksHandler.cs).
    ON_InstanceDefinition::IDEF_UPDATE_TYPE updateType =
        ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked;
    if (IEquals(updateTypeStr, "static"))
        updateType = ON_InstanceDefinition::IDEF_UPDATE_TYPE::Static;
    else if (IEquals(updateTypeStr, "linkedandembedded") || IEquals(updateTypeStr, "linked_and_embedded"))
        updateType = ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded;

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, path, name, widePath, updateType, updateTypeStr, hasInsertionPoint, insertionPoint]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        std::string blockName = name;
        if (blockName.empty())
        {
            ON_wString wPath = widePath;
            wPath.TrimRight(L"\\/");
            int lastSlash = wPath.ReverseFind(L'\\');
            int lastFSlash = wPath.ReverseFind(L'/');
            int pos = (std::max)(lastSlash, lastFSlash);
            ON_wString fname = (pos >= 0) ? wPath.Mid(pos + 1) : wPath;
            int dotPos = fname.ReverseFind(L'.');
            if (dotPos > 0) fname = fname.Left(dotPos);
            blockName = WideToUtf8(fname);
        }

        if (FindDefByName(pDoc, blockName) >= 0)
            throw std::invalid_argument("Block definition '" + blockName + "' already exists");

        // Checked before anything changes: Rhino's own loader shows a message
        // box for a damaged file, even when told to be quiet.
        ONX_Model model;
        if (!model.Read(widePath))
            throw std::runtime_error("Failed to read file: " + path);
        if (!HasOwnGeometry(model))
            throw std::invalid_argument("No geometry found in file: " + path);
        model.Reset();

        ON_InstanceDefinition idef_settings;
        idef_settings.SetName(Utf8ToWide(blockName));
        ON_wString desc;
        desc.Format(L"Linked from: %ls", static_cast<const wchar_t*>(widePath));
        idef_settings.SetDescription(desc);
        idef_settings.SetLinkedFileReference(
            updateType,
            static_cast<const wchar_t*>(widePath));

        // Loading a file can let window messages in, see ExecuteRebase.
        DispatchDrainSuspension noOtherRequests;
        const DocumentCounts before = CountDocument(pDoc);
        CRhinoInstanceDefinitionTable& table = pDoc->m_instance_definition_table;
        int newIndex = -1;
        std::string instanceIdStr;
        CombinedBounds loaded;

        UndoTransaction transaction(pDoc, L"Link block");
        try
        {
            // Rhino loads the file itself, as it does at every refresh and
            // reopen. It applies the file's model base point, units, layers and
            // nested blocks, so the block stays where it is put here.
            newIndex = table.AddInstanceDefinition(idef_settings, false, true);
            if (newIndex < 0)
                throw std::runtime_error("Rhino did not accept the block definition");
            if (!table.UpdateLinkedInstanceDefinition(
                    newIndex, static_cast<const wchar_t*>(widePath), true, true) ||
                !table[newIndex] || table[newIndex]->ObjectCount() == 0)
                throw std::runtime_error("Rhino could not load the file");

            if (hasInsertionPoint)
            {
                // The insertion point is where the minimum corner goes.
                loaded = ReadDefinitionBounds(table[newIndex]);
                if (!loaded.Box().IsValid())
                    throw std::runtime_error("the geometry of the file has no measurable box, so it "
                        "cannot be placed by its minimum corner. Link it without insertionPoint, "
                        "then use rhino_block_insert");
                const ON_Xform xform = ON_Xform::TranslationTransformation(insertionPoint - loaded.Box().Min());
                ON_3dmObjectAttributes instAttrs;
                instAttrs.m_uuid = ON_nil_uuid;
                const CRhinoInstanceObject* inst =
                    table.CreateInstanceObject(newIndex, xform, &instAttrs, nullptr, false, false, true);
                if (!inst)
                    throw std::runtime_error("Rhino did not create the block instance");
                instanceIdStr = UuidToString(inst->Attributes().m_uuid);
            }
            transaction.Commit();
        }
        catch (const std::exception& ex)
        {
            const bool undone = transaction.RollBack();
            const DocumentCounts after = CountDocument(pDoc);
            const bool restored = undone && after.SameContent(before);
            pDoc->Redraw();
            throw std::runtime_error("Failed to link " + path + ": " + ex.what() + (!restored
                ? ". The document could NOT be fully restored. Check its objects and block definitions "
                  "before going on"
                : after.reference > before.reference
                ? ". Nothing was added to the document, but Rhino still lists the layers and nested "
                  "blocks it read from the file as reference data. They are not saved with the document"
                : ". The document is as it was, but what was undone before it can no longer be redone"));
        }

        const CRhinoInstanceDefinition* pIdef = table[newIndex];

        // #28 audit — UserData behavior on link:
        // We do NOT call StoreDefinitionBasePoint on the newly-linked
        // idef. This is intentional (design §3.4): externally-authored
        // linked definitions are not given a synthesized origin basePoint
        // UserData — they may or may not carry one already (if the source
        // .3dm was authored by a Rook build that embedded the payload),
        // but either way the linked def inherits whatever the file says.
        // Synthesizing an origin basePoint here would fabricate metadata
        // that doesn't reflect actual authoring intent for externally-
        // owned content, breaking the "exactly one authoritative payload"
        // invariant from §3.1 if the source file later gets re-linked
        // with a different payload.

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = blockName;
        wr.data["sourcePath"] = path;
        wr.data["index"] = newIndex;
        wr.data["objectCount"] = pIdef ? pIdef->ObjectCount() : 0;
        wr.data["updateType"] = updateTypeStr;
        if (!instanceIdStr.empty())
        {
            wr.data["instanceId"] = instanceIdStr;
            loaded.WriteTo(wr.data);
        }

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// Whether a file starts the way every .3dm does. Given one that does not, Rhino
// opens a message box, even when it is asked to be quiet, and waits for a person.
// Only the start is read: Rhino loads some files whose end is missing.
static bool Has3dmStartSection(const wchar_t* path)
{
    ON_BinaryFile file(ON::archive_mode::read3dm, path);
    // Rhino may still get at a file that cannot be opened here.
    if (!file.FileIsOpen()) return true;
    int version = 0;
    ON_String comment;
    return file.Read3dmStartSection(&version, comment);
}

// POST /block/refresh
void HandleBlockRefresh(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Refresh linked block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        ON_wString linkedPath = pIdef->LinkedFilePath();
        if (linkedPath.IsEmpty())
            throw std::invalid_argument("Block '" + name + "' is not a linked block");

        const std::string sourcePath = WideToUtf8(linkedPath);
        if (!CRhinoFileUtilities::FileExists(linkedPath))
            throw std::invalid_argument("Source file not found: " + sourcePath +
                ". Block '" + name + "' was left as it was.");
        if (ON_FileSystemPath::FilePathHas3dmExtension(linkedPath, false) && !Has3dmStartSection(linkedPath))
            throw std::invalid_argument("Source file is not a readable .3dm (damaged, empty or another format): " +
                sourcePath + ". Block '" + name + "' was left as it was.");

        // #28 audit — UserData behavior on refresh:
        // UpdateLinkedInstanceDefinition reloads the linked definition's
        // GEOMETRY from the source .3dm. Linked definitions are wrappers
        // over source-file geometry — idef-level UserData from the source
        // file's internal block definitions is NOT part of the refresh
        // contract. Even if the source .3dm was authored by a Rook build
        // that embedded RookBlockBasePointUserData on its internal idef,
        // the linked definition in the target doc does not inherit that
        // metadata (confirmed by #35 test: assert_no_new_slot passes
        // both pre- and post-refresh on a Rook-authored source file).
        //
        // Intended rule (design §3.4 "refresh"): the refreshed geometry
        // state is whatever the source file says. No RookBlockBasePointUserData
        // is synthesized or accumulated on the linked definition by refresh.
        // Rook does NOT add synthetic UserData to linked defs here.
        bool refreshed = pDoc->m_instance_definition_table.UpdateLinkedInstanceDefinition(
            idefIndex, linkedPath, true, true);

        WriteResult wr;
        wr.success = refreshed;
        wr.data["name"] = name;
        wr.data["sourcePath"] = sourcePath;
        wr.data["refreshed"] = refreshed;
        if (!refreshed)
            wr.data["error"] = "Rhino did not load the source file: " + sourcePath + ". Block '" + name +
                "' was left as it was. The file may be damaged, hold no objects or come from a newer Rhino.";

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/unlink
void HandleBlockUnlink(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Unlink block");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        ON_wString linkedPath = pIdef->LinkedFilePath();
        if (linkedPath.IsEmpty())
            throw std::invalid_argument("Block '" + name + "' is not a linked block");

        // Modify the definition to make it static (embedded)
        ON_InstanceDefinition idef_settings(*pIdef);
        idef_settings.SetInstanceDefinitionType(ON_InstanceDefinition::IDEF_UPDATE_TYPE::Static);

        // #28 audit — UserData preservation:
        // Unlinks a linked/embedded idef into a static one. The copy ctor
        // above slices the full live entry (ON_Object carries UserData
        // through operator= when m_userdata_copycount > 0; our class sets
        // copycount=1), so any already-attached RookBlockBasePointUserData
        // travels into `idef_settings` before ModifyInstanceDefinition
        // rewrites the live entry under the `all_idef_settings` mask.
        // Legacy user-string goes through the same path. Design §3.4:
        // linked → local conversion must not drop metadata.
        //
        // Note: linked defs created via HandleBlockLink do NOT have
        // synthesized RookBlockBasePointUserData to begin with (design
        // §3.4: "externally-authored linked defs are not given origin
        // UserData"), so typically there is nothing to preserve here. The
        // invariant matters only if the source .3dm being linked was
        // itself authored by Rook and thus arrives with an UserData
        // payload embedded in the binary archive — test 6 proves that
        // payload survives save/load, so preserving it on unlink is the
        // right default.
        bool ok = pDoc->m_instance_definition_table.ModifyInstanceDefinition(
            idef_settings, idefIndex,
            ON_InstanceDefinition::all_idef_settings, true);

        WriteResult wr;
        wr.success = ok;
        wr.data["name"] = name;
        wr.data["previousSourcePath"] = WideToUtf8(linkedPath);
        wr.data["unlinked"] = ok;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Utility ────────────────────────────────────────────────────────

// POST /block/purge
void HandleBlockPurge(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    bool purgeUnused = body.value("unused", true);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, purgeUnused]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Purge blocks");

        const CRhinoInstanceDefinitionTable& table = pDoc->m_instance_definition_table;
        nlohmann::json purgedNames = nlohmann::json::array();
        int purgedCount = 0;

        if (purgeUnused)
        {
            std::vector<std::pair<int, std::string>> unused;
            for (int i = 0; i < table.InstanceDefinitionCount(); ++i)
            {
                const CRhinoInstanceDefinition* pIdef = table[i];
                if (pIdef && !pIdef->IsDeleted() && IsUnused(pIdef))
                    unused.emplace_back(i, WideToUtf8(pIdef->Name()));
            }

            const auto isGone = [&table](int index)
            {
                const CRhinoInstanceDefinition* pIdef = table[index];
                return !pIdef || pIdef->IsDeleted();
            };

            // Rhino deletes a block even when another one contains it. So a block
            // goes only after every block that contains it is gone.
            for (bool progress = true; progress;)
            {
                progress = false;
                for (const auto& entry : unused)
                {
                    if (isGone(entry.first)) continue;
                    ON_SimpleArray<const CRhinoInstanceDefinition*> containers;
                    if (table[entry.first]->GetContainers(containers) > 0) continue;
                    pDoc->m_instance_definition_table.DeleteInstanceDefinition(entry.first, false, true);
                    if (isGone(entry.first)) progress = true;
                }
            }

            // Rhino refuses to delete the blocks of a worksession file. Those of a
            // linked file go together with the linked block, in Rhino 8 only the
            // first level of them. So ask the table what is gone.
            for (const auto& entry : unused)
            {
                if (!isGone(entry.first)) continue;
                purgedNames.push_back(entry.second);
                ++purgedCount;
            }
        }

        int remaining = 0;
        for (int i = 0; i < table.InstanceDefinitionCount(); ++i)
        {
            const CRhinoInstanceDefinition* pIdef = table[i];
            if (pIdef && !pIdef->IsDeleted()) ++remaining;
        }

        WriteResult wr;
        wr.success = true;
        wr.data["purgedCount"] = purgedCount;
        wr.data["purgedNames"] = std::move(purgedNames);
        wr.data["remainingCount"] = remaining;

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/duplicate
void HandleBlockDuplicate(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string sourceName = body.value("name", "");
    std::string newName = body.value("newName", "");
    if (sourceName.empty()) { CRookServer::SendError(res, "Source block name required"); return; }
    if (newName.empty()) { CRookServer::SendError(res, "New block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, sourceName, newName]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Duplicate block");

        int srcIndex = FindDefByName(pDoc, sourceName);
        if (srcIndex < 0)
            throw std::invalid_argument("Block definition '" + sourceName + "' not found");

        if (FindDefByName(pDoc, newName) >= 0)
            throw std::invalid_argument("Block definition '" + newName + "' already exists");

        const CRhinoInstanceDefinition* pSrcDef = pDoc->m_instance_definition_table[srcIndex];
        if (!pSrcDef) throw std::runtime_error("Source block lookup failed");

        // Read the source's basePoint so the duplicate preserves it. Rook
        // metadata does NOT automatically transfer through the SDK's
        // AddInstanceDefinition path for a freshly-constructed settings
        // object — we must explicitly read + write. Per design §3.4
        // Duplicate audit: "Do not rely on SDK duplication hooks."
        ON_3dPoint sourceBasePoint = LookupDefinitionBasePoint(pSrcDef);

        // Collect geometry objects from source
        ON_SimpleArray<const CRhinoObject*> srcObjects;
        pSrcDef->GetObjects(srcObjects);

        ON_InstanceDefinition new_idef;
        new_idef.SetName(Utf8ToWide(newName));
        new_idef.SetDescription(pSrcDef->Description());
        StoreDefinitionBasePoint(new_idef, sourceBasePoint);

        int newIndex = pDoc->m_instance_definition_table.AddInstanceDefinition(
            new_idef, srcObjects, false, false);

        if (newIndex < 0)
            throw std::runtime_error("Failed to create duplicate block");

        WriteResult wr;
        wr.success = true;
        wr.data["sourceName"] = sourceName;
        wr.data["newName"] = newName;
        wr.data["newIndex"] = newIndex;
        wr.data["objectCount"] = srcObjects.Count();

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// POST /block/rebase
// Move definition geometry in local space, then compensate every instance so
// world-space geometry stays fixed. Useful for Revit-exported blocks with
// baked absolute offsets (for example per-floor Z baked into the definition).
void HandleBlockRebase(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    const std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    const std::string anchor = body.value("anchor", "bbox_min");
    const ON_3dPoint targetPoint = ParsePoint3dOrDefault(body, "targetPoint", ON_3dPoint::Origin);
    const bool dryRun = body.value("dryRun", true);
    const bool verbose = body.value("verbose", false);

    RebaseAxes axes;
    try
    {
        axes = ParseRebaseAxes(body);
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, anchor, targetPoint, dryRun, verbose, axes]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        const int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[idefIndex];
        if (!pDef)
            throw std::runtime_error("Block definition lookup failed");

        const ON_InstanceDefinition::IDEF_UPDATE_TYPE updateType = pDef->InstanceDefinitionType();
        if (updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked ||
            updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
        {
            throw std::invalid_argument(
                "Block definition '" + name + "' is linked. Rebase only supports embedded definitions");
        }

        const CombinedBounds before = ReadDefinitionBounds(pDef);
        if (before.Inexact())
            throw std::invalid_argument(
                "Block definition '" + name + "' cannot be rebased, because " + before.Describe() +
                ". The anchor would be a guess. Nothing was changed. rhino_block_objects_detailed "
                "shows these objects; fix or remove them, then retry");
        const ON_BoundingBox& bboxBefore = before.Box();
        if (!bboxBefore.IsValid())
            throw std::invalid_argument(
                "Block definition '" + name + "' has no valid geometry bounding box to rebase");

        const ON_3dPoint anchorPoint = GetRebaseAnchorPoint(bboxBefore, anchor);
        ON_3dVector definitionDelta = targetPoint - anchorPoint;
        if (!axes.x) definitionDelta.x = 0.0;
        if (!axes.y) definitionDelta.y = 0.0;
        if (!axes.z) definitionDelta.z = 0.0;

        constexpr double kRebaseEpsilon = 1e-9;
        const bool isNoOp =
            std::abs(definitionDelta.x) <= kRebaseEpsilon &&
            std::abs(definitionDelta.y) <= kRebaseEpsilon &&
            std::abs(definitionDelta.z) <= kRebaseEpsilon;
        if (isNoOp)
            throw std::invalid_argument("Requested rebase is a no-op for the selected axes");

        ON_SimpleArray<const CRhinoInstanceObject*> refs;
        pDef->GetReferences(refs);
        const int nestedUseCount = CountNestedDefinitionUses(pDoc, pDef);
        if (nestedUseCount > 0)
        {
            WriteResult wr;
            wr.success = false;
            wr.error =
                "Block definition '" + name + "' is used as a nested block " +
                std::to_string(nestedUseCount) +
                " time(s). Rebase currently supports top-level uses only";
            wr.data["blockName"] = name;
            wr.data["dryRun"] = dryRun;
            wr.data["executed"] = false;
            wr.data["nestedUseCount"] = nestedUseCount;
            wr.data["preservesWorldGeometry"] = false;
            wr.data["error"] = wr.error;
            return wr;
        }

        // Refuse geometry types we can't safely materialize into the document
        // (nested blocks, SubD, text, etc.) in a dry run too: it must not
        // promise what execute then refuses.
        const std::string materializeCheck = CheckDefinitionMaterializability(pDef);
        if (!materializeCheck.empty())
            throw std::invalid_argument(materializeCheck);

        const ON_BoundingBox bboxAfter = TranslateBoundingBox(bboxBefore, definitionDelta);
        const ON_3dVector instanceCompensation = -definitionDelta;

        WriteResult wr;
        wr.success = true;
        wr.data["blockName"] = name;
        wr.data["dryRun"] = dryRun;
        wr.data["executed"] = !dryRun;
        wr.data["anchor"] = anchor;
        wr.data["axes"] = RebaseAxesToJson(axes);
        wr.data["anchorPoint"] = Point3dToJsonRounded(anchorPoint);
        wr.data["targetPoint"] = Point3dToJsonRounded(targetPoint);
        wr.data["definitionTranslation"] = Vector3dToJsonRounded(definitionDelta);
        wr.data["instanceCompensationTranslation"] = Vector3dToJsonRounded(instanceCompensation);
        wr.data["objectCount"] = pDef->ObjectCount();
        wr.data["instanceCount"] = refs.Count();
        wr.data["nestedUseCount"] = nestedUseCount;
        wr.data["bboxBefore"] = BoundingBoxToJsonRounded(bboxBefore);
        wr.data["bboxAfter"] = BoundingBoxToJsonRounded(bboxAfter);
        wr.data["preservesWorldGeometry"] = (nestedUseCount == 0);
        before.WriteTo(wr.data);

        StagedRebase staged = StageRebase(pDoc, pDef, definitionDelta, bboxBefore, {});

        if (dryRun)
            return wr;

        CombinedBounds after;
        try { after = ExecuteRebase(pDoc, staged, L"Rebase block"); }
        catch (const RebaseFailed& ex) { return RebaseFailure(name, ex); }
        wr.data["recreatedInstanceCount"] = staged.instances.size();
        WriteSelectionNotRestored(staged, wr.data);
        wr.data["bboxAfter"] = BoundingBoxToJsonRounded(after.Box());
        after.WriteTo(wr.data);

        if (verbose)
        {
            nlohmann::json recreatedJson = nlohmann::json::array();
            for (const auto& instance : staged.instances)
            {
                const std::string id = UuidToString(instance.id);
                recreatedJson.push_back({ {"oldId", id}, {"newId", id} });
            }
            wr.data["recreatedInstances"] = std::move(recreatedJson);
        }

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else if (!result.data.empty())
            CRookServer::SendErrorData(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Recursive Rebase Internals ─────────────────────────────────────

struct ParentRefEntry
{
    int parentDefIndex = -1;
    std::string parentDefName;
    std::string referencedChildName;
    int nestedRefsToLeaf = 0;
    int otherNestedRefs = 0;
    int plainObjects = 0;
    int totalObjects = 0;
    std::vector<int> leafRefObjectIndices;
};

struct RecursiveRebasePlan
{
    // Leaf
    int leafDefIndex = -1;
    std::string leafName;
    ON_BoundingBox leafBboxBefore;
    ON_BoundingBox leafBboxAfter;
    ON_3dVector definitionTranslation;
    ON_3dVector instanceCompensation;
    int leafObjectCount = 0;

    // Direct parent definitions referencing the leaf
    std::vector<ParentRefEntry> parentDefinitions;

    // Direct document instances of the leaf
    int directDocumentInstances = 0;

    // Plan hash
    std::string planHash;
};

// Find all definitions that directly contain ON_InstanceRef objects pointing at leafDef.
static std::vector<ParentRefEntry> FindDirectParentDefinitions(
    CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* leafDef,
    const std::string& leafName,
    bool verbose)
{
    std::vector<ParentRefEntry> parents;
    std::set<int> seenParentIndices;

    const int defCount = pDoc->m_instance_definition_table.InstanceDefinitionCount();
    for (int di = 0; di < defCount; ++di)
    {
        const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[di];
        if (!pDef || pDef->IsDeleted())
            continue;
        if (pDef == leafDef)
            continue;

        int refsToLeaf = 0;
        int otherRefs = 0;
        int plainObjs = 0;
        std::vector<int> leafIndices;

        for (int oi = 0; oi < pDef->ObjectCount(); ++oi)
        {
            const CRhinoObject* obj = pDef->Object(oi);
            if (!obj) continue;

            const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(obj);
            if (instObj)
            {
                if (instObj->InstanceDefinition() == leafDef)
                {
                    refsToLeaf++;
                    if (verbose)
                        leafIndices.push_back(oi);
                }
                else
                {
                    otherRefs++;
                }
            }
            else
            {
                plainObjs++;
            }
        }

        if (refsToLeaf > 0 && seenParentIndices.insert(di).second)
        {
            ParentRefEntry entry;
            entry.parentDefIndex = di;
            entry.parentDefName = WideToUtf8(pDef->Name());
            entry.referencedChildName = leafName;
            entry.nestedRefsToLeaf = refsToLeaf;
            entry.otherNestedRefs = otherRefs;
            entry.plainObjects = plainObjs;
            entry.totalObjects = pDef->ObjectCount();
            entry.leafRefObjectIndices = std::move(leafIndices);
            parents.push_back(std::move(entry));
        }
    }

    return parents;
}

// Compute a stable hash over the plan for dry-run / execute verification.
static std::string ComputeRecursivePlanHash(
    CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* pLeaf,
    const std::string& leafName,
    const std::vector<ParentRefEntry>& parents,
    const ON_3dVector& translation,
    const ON_SimpleArray<const CRhinoInstanceObject*>& directInstances)
{
    auto memberIds = [](const CRhinoInstanceDefinition* pDef)
    {
        std::string ids;
        for (int i = 0; pDef && i < pDef->ObjectCount(); ++i)
            if (const CRhinoObject* member = pDef->Object(i))
                ids += "," + UuidToString(member->Attributes().m_uuid);
        return ids;
    };

    // Build a deterministic string: leaf and sorted parents with their members +
    // direct instances + translation. Ids, because counts stay equal when one
    // object replaces another.
    std::string input = leafName + memberIds(pLeaf) + "|";

    std::vector<std::string> parentKeys;
    parentKeys.reserve(parents.size());
    for (const auto& p : parents)
    {
        std::string key = p.parentDefName + ":" + std::to_string(p.nestedRefsToLeaf);
        const CRhinoInstanceDefinition* pParent = pDoc->m_instance_definition_table[p.parentDefIndex];
        key += memberIds(pParent);
        parentKeys.push_back(std::move(key));
    }
    std::sort(parentKeys.begin(), parentKeys.end());

    for (const auto& k : parentKeys)
        input += k + ";";

    std::vector<std::string> instanceIds;
    for (int i = 0; i < directInstances.Count(); ++i)
        if (const CRhinoInstanceObject* instance = directInstances[i])
            instanceIds.push_back(UuidToString(instance->Attributes().m_uuid));
    std::sort(instanceIds.begin(), instanceIds.end());
    input += "|di=" + std::to_string(directInstances.Count());
    for (const auto& id : instanceIds)
        input += "," + id;

    input += "|" + std::to_string(translation.x) + ","
                 + std::to_string(translation.y) + ","
                 + std::to_string(translation.z);

    // Simple hash — FNV-1a 64-bit, formatted as hex
    uint64_t hash = 14695981039346656037ULL;
    for (char c : input)
    {
        hash ^= static_cast<uint64_t>(static_cast<unsigned char>(c));
        hash *= 1099511628211ULL;
    }

    char buf[17];
    snprintf(buf, sizeof(buf), "%016llx", static_cast<unsigned long long>(hash));
    return std::string(buf);
}

static nlohmann::json PlanToJson(const RecursiveRebasePlan& plan, bool verbose)
{
    nlohmann::json j;
    j["planHash"] = plan.planHash;

    j["leaf"] = {
        {"name", plan.leafName},
        {"bboxBefore", BoundingBoxToJsonRounded(plan.leafBboxBefore)},
        {"bboxAfter", BoundingBoxToJsonRounded(plan.leafBboxAfter)},
        {"definitionTranslation", Vector3dToJsonRounded(plan.definitionTranslation)},
        {"objectCount", plan.leafObjectCount}
    };

    nlohmann::json parentsJson = nlohmann::json::array();
    int totalNestedRefsCompensated = 0;
    for (const auto& p : plan.parentDefinitions)
    {
        nlohmann::json pj;
        pj["definitionName"] = p.parentDefName;
        pj["referencedChildName"] = p.referencedChildName;
        pj["nestedRefsToLeaf"] = p.nestedRefsToLeaf;
        pj["otherNestedRefs"] = p.otherNestedRefs;
        pj["plainObjects"] = p.plainObjects;
        pj["totalObjects"] = p.totalObjects;
        pj["compensationTranslation"] = Vector3dToJsonRounded(plan.instanceCompensation);
        if (verbose)
            pj["leafRefObjectIndices"] = p.leafRefObjectIndices;
        parentsJson.push_back(pj);
        totalNestedRefsCompensated += p.nestedRefsToLeaf;
    }
    j["parentDefinitions"] = parentsJson;

    j["directDocumentInstances"] = {
        {"definitionName", plan.leafName},
        {"instancesCompensated", plan.directDocumentInstances}
    };

    j["summary"] = {
        {"parentDefinitionsRewritten", static_cast<int>(plan.parentDefinitions.size())},
        {"totalNestedRefsCompensated", totalNestedRefsCompensated},
        {"directInstancesCompensated", plan.directDocumentInstances}
    };

    return j;
}

// POST /block/rebase-recursive
// Rebase a leaf definition and compensate direct parent definitions that
// reference it as a nested block, plus any direct document instances of the
// leaf. Does NOT walk grandparent or higher ancestors.
void HandleBlockRebaseRecursive(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    const std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    const std::string anchor = body.value("anchor", "bbox_min");
    const ON_3dPoint targetPoint = ParsePoint3dOrDefault(body, "targetPoint", ON_3dPoint::Origin);
    const bool dryRun = body.value("dryRun", true);
    const bool verbose = body.value("verbose", false);
    const std::string expectedPlanHash = body.value("expectedPlanHash", "");

    RebaseAxes axes;
    try
    {
        axes = ParseRebaseAxes(body);
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, anchor, targetPoint, dryRun, verbose, expectedPlanHash, axes]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        // ─── Resolve leaf definition ─────────────────────────────
        const int leafDefIndex = FindDefByName(pDoc, name);
        if (leafDefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pLeafDef = pDoc->m_instance_definition_table[leafDefIndex];
        if (!pLeafDef)
            throw std::runtime_error("Block definition lookup failed");

        // ─── Build direct-referrer plan ──────────────────────────
        auto parentDefs = FindDirectParentDefinitions(pDoc, pLeafDef, name, verbose);

        if (parentDefs.empty())
            throw std::invalid_argument(
                "Definition '" + name + "' has no ancestor definitions; use rhino_block_rebase instead");

        ON_SimpleArray<const CRhinoInstanceObject*> leafDocRefs;
        pLeafDef->GetReferences(leafDocRefs);

        const CombinedBounds leafBounds = ReadDefinitionBounds(pLeafDef);
        if (leafBounds.Inexact())
            throw std::invalid_argument(
                "Block definition '" + name + "' cannot be rebased, because " + leafBounds.Describe() +
                ". The anchor would be a guess. Nothing was changed. rhino_block_objects_detailed "
                "shows these objects; fix or remove them, then retry");
        const ON_BoundingBox& leafBbox = leafBounds.Box();
        if (!leafBbox.IsValid())
            throw std::invalid_argument(
                "Block definition '" + name + "' has no valid geometry bounding box");

        const ON_3dPoint anchorPoint = GetRebaseAnchorPoint(leafBbox, anchor);
        ON_3dVector definitionDelta = targetPoint - anchorPoint;
        if (!axes.x) definitionDelta.x = 0.0;
        if (!axes.y) definitionDelta.y = 0.0;
        if (!axes.z) definitionDelta.z = 0.0;

        constexpr double kRebaseEpsilon = 1e-9;
        const bool isNoOp =
            std::abs(definitionDelta.x) <= kRebaseEpsilon &&
            std::abs(definitionDelta.y) <= kRebaseEpsilon &&
            std::abs(definitionDelta.z) <= kRebaseEpsilon;
        if (isNoOp)
            throw std::invalid_argument("Requested rebase is a no-op for the selected axes");

        RecursiveRebasePlan plan;
        plan.leafDefIndex = leafDefIndex;
        plan.leafName = name;
        plan.leafBboxBefore = leafBbox;
        plan.leafBboxAfter = TranslateBoundingBox(leafBbox, definitionDelta);
        plan.definitionTranslation = definitionDelta;
        plan.instanceCompensation = -definitionDelta;
        plan.leafObjectCount = pLeafDef->ObjectCount();
        plan.parentDefinitions = std::move(parentDefs);
        plan.directDocumentInstances = leafDocRefs.Count();
        plan.planHash = ComputeRecursivePlanHash(
            pDoc, pLeafDef, name, plan.parentDefinitions, definitionDelta, leafDocRefs);

        // ─── Preflight validation ────────────────────────────────

        std::vector<int> parentIndexes;
        for (const auto& parent : plan.parentDefinitions)
            parentIndexes.push_back(parent.parentDefIndex);
        StagedRebase staged = StageRebase(pDoc, pLeafDef, definitionDelta, leafBbox, parentIndexes);

        // ─── Dry-run: return the plan ────────────────────────────
        if (dryRun)
        {
            WriteResult wr;
            wr.success = true;
            wr.data = PlanToJson(plan, verbose);
            leafBounds.WriteTo(wr.data);
            wr.data["dryRun"] = true;
            wr.data["executed"] = false;
            return wr;
        }

        // ─── Execute: verify planHash ────────────────────────────
        if (expectedPlanHash.empty())
            throw std::invalid_argument("expectedPlanHash required for execute; run dry-run first");

        if (expectedPlanHash != plan.planHash)
            throw std::invalid_argument("Plan changed since dry-run; re-run dry-run (expected: " +
                expectedPlanHash + ", got: " + plan.planHash + ")");

        int totalNestedRefsCompensated = 0;
        for (const auto& parent : plan.parentDefinitions)
            totalNestedRefsCompensated += parent.nestedRefsToLeaf;

        CombinedBounds after;
        try { after = ExecuteRebase(pDoc, staged, L"Recursive block rebase"); }
        catch (const RebaseFailed& ex) { return RebaseFailure(name, ex); }

        // ─── Build execute result ────────────────────────────────

        plan.leafBboxAfter = after.Box();

        WriteResult wr;
        wr.success = true;
        wr.data = PlanToJson(plan, verbose);
        after.WriteTo(wr.data);
        wr.data["dryRun"] = false;
        wr.data["executed"] = true;
        wr.data["summary"]["totalNestedRefsCompensated"] = totalNestedRefsCompensated;
        wr.data["summary"]["directInstancesCompensated"] = staged.instances.size();
        WriteSelectionNotRestored(staged, wr.data);

        pDoc->Redraw();
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else if (!result.data.empty())
            CRookServer::SendErrorData(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// GET+POST /block/nested
void HandleBlockNested(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = GetBlockName(req, body);
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        std::set<int> visited;
        nlohmann::json hierarchy = BuildNestedHierarchy(pDoc, pIdef, visited);

        WriteResult wr;
        wr.success = true;
        wr.data = std::move(hierarchy);

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── POST /block/merge ─────────────────────────────────────────
// Repoint instances of source definitions to a single target definition.
// Supports dry-run for review. Execute mode is single-undo recoverable, not transactional.

void HandleBlockMerge(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string targetName = body.value("target", "");
    if (targetName.empty()) { CRookServer::SendError(res, "Missing required parameter 'target'"); return; }

    std::vector<std::string> sourceNames;
    if (body.contains("sources") && body["sources"].is_array())
    {
        std::set<std::string> seen;
        for (const auto& el : body["sources"])
        {
            if (!el.is_string()) continue;
            std::string s = el.get<std::string>();
            if (seen.insert(s).second)
                sourceNames.push_back(s);
        }
    }
    if (sourceNames.empty()) { CRookServer::SendError(res, "Missing or empty 'sources' array"); return; }

    bool dryRun = body.value("dryRun", true);
    bool verbose = body.value("verbose", false);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, targetName, sourceNames, dryRun, verbose]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        // Resolve target
        int targetIdx = FindDefByName(pDoc, targetName);
        if (targetIdx < 0)
            throw std::invalid_argument("Target block definition '" + targetName + "' not found");
        const CRhinoInstanceDefinition* pTargetDef = pDoc->m_instance_definition_table[targetIdx];
        if (!pTargetDef) throw std::runtime_error("Target block lookup failed");

        // Count target instances before merge
        ON_SimpleArray<const CRhinoInstanceObject*> targetRefs;
        pTargetDef->GetReferences(targetRefs);
        int instanceCountBefore = targetRefs.Count();

        // Resolve sources
        nlohmann::json sourcesResult = nlohmann::json::array();
        nlohmann::json errors = nlohmann::json::array();
        int totalInstancesAffected = 0;

        struct SourceInfo {
            std::string name;
            std::string id;
            int defIndex;
            int instanceCount;
            std::vector<std::string> instanceIds;
        };
        std::vector<SourceInfo> validSources;

        // Rhino ignores case in block names, so compare what was found, not the names.
        std::set<int> seenSources;
        for (const auto& srcName : sourceNames)
        {
            int srcIdx = FindDefByName(pDoc, srcName);
            if (srcIdx < 0)
            {
                errors.push_back({ {"name", srcName}, {"error", "not_found"} });
                continue;
            }
            if (srcIdx == targetIdx)
            {
                errors.push_back({ {"name", srcName}, {"error", "target_in_sources"} });
                continue;
            }
            if (!seenSources.insert(srcIdx).second) continue;
            const CRhinoInstanceDefinition* pSrcDef = pDoc->m_instance_definition_table[srcIdx];
            if (!pSrcDef)
            {
                errors.push_back({ {"name", srcName}, {"error", "lookup_failed"} });
                continue;
            }

            ON_SimpleArray<const CRhinoInstanceObject*> srcRefs;
            pSrcDef->GetReferences(srcRefs);

            // Rhino never deletes an object of a reference file, so these
            // instances cannot be pointed at the target.
            int referenceCount = 0;
            for (int i = 0; i < srcRefs.Count(); ++i)
                if (srcRefs[i] && srcRefs[i]->IsReference()) ++referenceCount;
            if (referenceCount > 0)
            {
                errors.push_back({ {"name", srcName}, {"error", "reference_instances"},
                    {"message", "Block '" + srcName + "' has " + std::to_string(referenceCount) +
                        " instance(s) in a reference file, which cannot be changed here. None of its instances is merged."} });
                continue;
            }

            SourceInfo info;
            info.name = srcName;
            info.id = UuidToString(pSrcDef->Id());
            info.defIndex = srcIdx;
            info.instanceCount = srcRefs.Count();

            if (verbose)
            {
                for (int i = 0; i < srcRefs.Count(); ++i)
                {
                    if (srcRefs[i])
                        info.instanceIds.push_back(UuidToString(srcRefs[i]->Attributes().m_uuid));
                }
            }

            validSources.push_back(std::move(info));
        }

        if (validSources.empty())
        {
            WriteResult wr;
            wr.success = false;
            wr.error = "No valid source definitions found";
            for (const auto& e : errors)
                if (e.contains("message")) wr.error += ". " + e["message"].get<std::string>();
            return wr;
        }

        // Dry run: report counts only
        if (dryRun)
        {
            for (const auto& src : validSources)
                totalInstancesAffected += src.instanceCount;

            // The blocks that are placed in the document once the instances of all
            // sources show the target.
            const auto isPlacedAfterMerge = [&](const CRhinoInstanceDefinition* def)
            {
                if (def->Index() == targetIdx) return def->InUse(0) || totalInstancesAffected > 0;
                for (const auto& src : validSources)
                    if (def->Index() == src.defIndex) return false;
                return def->InUse(0);
            };

            for (const auto& src : validSources)
            {
                const CRhinoInstanceDefinition* pSrcDef = pDoc->m_instance_definition_table[src.defIndex];
                ON_SimpleArray<const CRhinoInstanceDefinition*> containers;
                pSrcDef->GetContainers(containers);
                bool purgeable = !pSrcDef->IsInWorksessionReferenceModel();
                for (int i = 0; purgeable && i < containers.Count(); ++i)
                    if (containers[i] && isPlacedAfterMerge(containers[i])) purgeable = false;

                nlohmann::json sj;
                sj["name"] = src.name;
                sj["id"] = src.id;
                sj["instanceCount"] = src.instanceCount;
                sj["purgeable"] = purgeable;
                if (verbose)
                    sj["instanceIds"] = src.instanceIds;
                sourcesResult.push_back(sj);
            }

            WriteResult wr;
            wr.data["dryRun"] = true;
            wr.data["executed"] = false;
            wr.data["target"] = {
                {"name", targetName},
                {"id", UuidToString(pTargetDef->Id())},
                {"instanceCountBefore", instanceCountBefore},
                {"instanceCountAfter", instanceCountBefore + totalInstancesAffected}
            };
            wr.data["sources"] = sourcesResult;
            wr.data["totalInstancesAffected"] = totalInstancesAffected;
            wr.data["errors"] = errors;
            return wr;
        }

        // Execute: repoint instances under a single UndoScope.
        // This is single-undo recoverable, not transactional — if a replacement
        // fails mid-way, partial mutations remain but can be undone as one step
        // via Rhino's undo system.
        //
        // #28 audit — UserData behavior on merge (design §3.4):
        // - Surviving TARGET idef is never modified here. Its attached
        //   RookBlockBasePointUserData and legacy user-string are
        //   preserved by construction — we only DeleteObject/CreateInstanceObject
        //   on instance refs, never touch the target definition itself.
        // - DISCARDED source idefs keep their UserData until the caller
        //   purges them (standard Rook convention: merge leaves sources
        //   orphaned but intact; a subsequent purge removes them along
        //   with all their metadata). This prevents duplicate payloads
        //   on the surviving target.
        UndoScope undo(pDoc, L"Block merge");
        bool replacedAny = false;

        for (auto& src : validSources)
        {
            const CRhinoInstanceDefinition* pSrcDef = pDoc->m_instance_definition_table[src.defIndex];
            if (!pSrcDef) continue;

            ON_SimpleArray<const CRhinoInstanceObject*> srcRefs;
            pSrcDef->GetReferences(srcRefs);
            src.instanceCount = srcRefs.Count();

            // Collect instance data before mutation (refs become invalid after delete)
            struct InstanceData {
                ON_UUID id;
                ON_Xform xform;
                ON_3dmObjectAttributes attrs;
            };
            std::vector<InstanceData> instData;
            instData.reserve(srcRefs.Count());
            for (int i = 0; i < srcRefs.Count(); ++i)
            {
                const CRhinoInstanceObject* inst = srcRefs[i];
                if (!inst) continue;
                InstanceData d;
                d.id = inst->Attributes().m_uuid;
                d.xform = inst->InstanceXform();
                d.attrs = inst->Attributes();
                instData.push_back(d);
            }

            if (verbose)
            {
                src.instanceIds.clear();
                for (const auto& d : instData)
                    src.instanceIds.push_back(UuidToString(d.id));
            }

            // Delete old, create new. Locked and hidden instances are merged
            // too: the new one takes over the layer, the lock and the hidden
            // state with the attributes.
            for (const auto& d : instData)
            {
                if (!pDoc->DeleteObject(CRhinoObjRef(pDoc->RuntimeSerialNumber(), d.id),
                    /*bQuiet*/ true, /*bIgnoreModes*/ true))
                {
                    WriteResult wr;
                    wr.success = false;
                    wr.error = "Rhino did not delete instance " + UuidToString(d.id) +
                        " of source '" + src.name + "'. It was left as it is and the merge stopped there.";
                    wr.data["partialMerge"] = replacedAny;
                    wr.data["error"] = wr.error;
                    return wr;
                }

                CRhinoInstanceObject* pNewInst =
                    pDoc->m_instance_definition_table.CreateInstanceObject(
                        targetIdx, d.xform, &d.attrs, nullptr, false, false, true);

                if (!pNewInst)
                {
                    // Stop on failure. Partial mutations are single-undo recoverable.
                    WriteResult wr;
                    wr.success = false;
                    wr.error = "Failed to create replacement instance for source '" + src.name + "'";
                    wr.data["partialMerge"] = true;
                    wr.data["error"] = wr.error;
                    return wr;
                }
                replacedAny = true;
            }

            totalInstancesAffected += src.instanceCount;
        }

        pDoc->Redraw();

        // Build response — re-check purgeable status after mutation
        for (const auto& src : validSources)
        {
            const CRhinoInstanceDefinition* pSrcDef = pDoc->m_instance_definition_table[src.defIndex];

            nlohmann::json sj;
            sj["name"] = src.name;
            sj["id"] = src.id;
            sj["instanceCount"] = src.instanceCount;
            sj["purgeable"] = pSrcDef && IsUnused(pSrcDef) && !pSrcDef->IsInWorksessionReferenceModel();
            if (verbose)
                sj["instanceIds"] = src.instanceIds;
            sourcesResult.push_back(sj);
        }

        // Re-count target instances after merge
        ON_SimpleArray<const CRhinoInstanceObject*> targetRefsAfter;
        pTargetDef->GetReferences(targetRefsAfter);

        WriteResult wr;
        wr.data["dryRun"] = false;
        wr.data["executed"] = true;
        wr.data["target"] = {
            {"name", targetName},
            {"id", UuidToString(pTargetDef->Id())},
            {"instanceCountBefore", instanceCountBefore},
            {"instanceCountAfter", targetRefsAfter.Count()}
        };
        wr.data["sources"] = sourcesResult;
        wr.data["totalInstancesAffected"] = totalInstancesAffected;
        wr.data["errors"] = errors;
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else if (!result.data.empty())
            CRookServer::SendErrorData(res, result.data);  // partial merge with context
        else
            CRookServer::SendError(res, result.error);      // simple error message
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── POST /block/compare ───────────────────────────────────────
// Bulk geometric comparison of block definitions in a single main-thread pass.
// Returns shape metrics, type histograms, area/volume, and nested instance data.

// FNV-1a hash for deterministic, cheap hashing of sorted ID strings.
static uint64_t FnvHash(const std::string& str)
{
    uint64_t hash = 14695981039346656037ULL;
    for (char c : str)
    {
        hash ^= static_cast<uint64_t>(static_cast<unsigned char>(c));
        hash *= 1099511628211ULL;
    }
    return hash;
}

void HandleBlockCompare(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    // Parse and deduplicate names (preserve input order for first occurrence)
    std::vector<std::string> names;
    if (body.contains("names") && body["names"].is_array())
    {
        std::set<std::string> seen;
        for (const auto& el : body["names"])
        {
            if (!el.is_string()) continue;
            std::string s = el.get<std::string>();
            if (seen.insert(s).second)
                names.push_back(s);
        }
    }
    if (names.empty()) { CRookServer::SendError(res, "Missing or empty 'names' array"); return; }

    bool includeNestedOriginalIds = body.value("includeNestedOriginalIds", false);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, names, includeNestedOriginalIds]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        nlohmann::json definitions = nlohmann::json::array();
        nlohmann::json errors = nlohmann::json::array();

        for (const auto& name : names)
        {
            int idefIndex = FindDefByName(pDoc, name);
            if (idefIndex < 0)
            {
                errors.push_back({ {"name", name}, {"error", "not_found"} });
                continue;
            }

            const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[idefIndex];
            if (!pDef)
            {
                errors.push_back({ {"name", name}, {"error", "lookup_failed"} });
                continue;
            }

            // Instance count
            ON_SimpleArray<const CRhinoInstanceObject*> refs;
            pDef->GetReferences(refs);
            int instanceCount = refs.Count();

            // Iterate constituent objects
            int objectCount = pDef->ObjectCount();
            std::map<std::string, int> typeHistogram;
            CombinedBounds combined;
            double totalArea = 0;
            double totalVolume = 0;
            int areaMeasuredCount = 0;
            int volumeMeasuredCount = 0;
            bool hasAnyArea = false;
            bool hasAnyVolume = false;
            int nestedInstanceCount = 0;
            std::vector<std::string> nestedOriginalIds;

            for (int i = 0; i < objectCount; ++i)
            {
                const CRhinoObject* obj = pDef->Object(i);

                // Type histogram
                if (obj)
                    typeHistogram[GetObjectTypeName(obj)]++;

                if (!obj || !obj->Geometry())
                {
                    combined.AddMissing(i, obj);
                    continue;
                }
                const ON_Geometry* geom = obj->Geometry();

                // Bbox union — the visible geometry, so that definitions compare equal
                // whatever their representation. Nested block refs are included.
                combined.Add(*obj);

                // Brep area/volume (matching GeometryHandler.cpp pattern)
                if (const ON_Brep* brep = ON_Brep::Cast(geom))
                {
                    {
                        ON_MassProperties mp;
                        if (brep->AreaMassProperties(mp, true, false, false, false))
                        {
                            double a = mp.Area();
                            if (!std::isnan(a))
                            {
                                totalArea += a;
                                areaMeasuredCount++;
                                hasAnyArea = true;
                            }
                        }
                    }

                    if (brep->IsSolid())
                    {
                        ON_MassProperties mp;
                        if (brep->VolumeMassProperties(mp, true, false, false, false))
                        {
                            double v = mp.Volume();
                            if (!std::isnan(v))
                            {
                                totalVolume += v;
                                volumeMeasuredCount++;
                                hasAnyVolume = true;
                            }
                        }
                    }
                }

                // Nested instance tracking
                if (CRhinoInstanceObject::Cast(obj))
                {
                    nestedInstanceCount++;

                    // Read $block-instance-original-object-id$ user string
                    ON_wString origIdValue;
                    if (obj->Attributes().GetUserString(
                        L"$block-instance-original-object-id$", origIdValue))
                    {
                        std::string idStr = WideToUtf8(origIdValue);
                        if (!idStr.empty())
                            nestedOriginalIds.push_back(idStr);
                    }
                }
            }

            // Shape metrics from aggregate bbox
            nlohmann::json metricsJson = nullptr;
            std::string shapeClass = "unknown";
            const ON_BoundingBox& aggBbox = combined.Box();
            if (aggBbox.IsValid())
            {
                std::array<double, 3> bmin = {
                    aggBbox.Min().x, aggBbox.Min().y, aggBbox.Min().z };
                std::array<double, 3> bmax = {
                    aggBbox.Max().x, aggBbox.Max().y, aggBbox.Max().z };

                Rook::ShapeMetrics m = Rook::ComputeMetrics(bmin, bmax);
                shapeClass = Rook::DetermineShapeClass(m);

                metricsJson = {
                    {"maxDim", RoundTo(m.maxDim, 2)},
                    {"midDim", RoundTo(m.midDim, 2)},
                    {"minDim", RoundTo(m.minDim, 2)},
                    {"elongation", RoundTo(m.elongation, 2)},
                    {"flatness", RoundTo(m.flatness, 2)},
                    {"thinness", RoundTo(m.thinness, 3)},
                    {"primaryAxis", m.primaryAxis},
                    {"thinAxis", m.thinAxis},
                    {"isVertical", m.isVertical},
                    {"isHorizontal", m.isHorizontal}
                };
            }

            // Nested original IDs hash — deterministic FNV-1a over sorted IDs
            std::sort(nestedOriginalIds.begin(), nestedOriginalIds.end());
            std::string nestedOriginalIdsHash;
            if (!nestedOriginalIds.empty())
            {
                std::string concat;
                for (const auto& id : nestedOriginalIds)
                {
                    if (!concat.empty()) concat += ',';
                    concat += id;
                }
                uint64_t hash = FnvHash(concat);
                char buf[17];
                snprintf(buf, sizeof(buf), "%016llx", static_cast<unsigned long long>(hash));
                nestedOriginalIdsHash = buf;
            }

            // Build definition output
            nlohmann::json defJson;
            defJson["name"] = name;
            defJson["id"] = UuidToString(pDef->Id());
            defJson["objectCount"] = objectCount;
            defJson["instanceCount"] = instanceCount;

            if (aggBbox.IsValid())
            {
                defJson["bbox"] = {
                    {"min", {RoundTo(aggBbox.Min().x, 4), RoundTo(aggBbox.Min().y, 4), RoundTo(aggBbox.Min().z, 4)}},
                    {"max", {RoundTo(aggBbox.Max().x, 4), RoundTo(aggBbox.Max().y, 4), RoundTo(aggBbox.Max().z, 4)}}
                };
            }
            else
            {
                defJson["bbox"] = nullptr;
            }
            combined.WriteTo(defJson);

            defJson["typeHistogram"] = typeHistogram;
            defJson["totalArea"] = hasAnyArea ? nlohmann::json(RoundTo(totalArea, 4)) : nlohmann::json(nullptr);
            defJson["totalVolume"] = hasAnyVolume ? nlohmann::json(RoundTo(totalVolume, 4)) : nlohmann::json(nullptr);
            defJson["areaMeasuredObjectCount"] = areaMeasuredCount;
            defJson["volumeMeasuredObjectCount"] = volumeMeasuredCount;
            defJson["nestedInstanceCount"] = nestedInstanceCount;
            defJson["nestedOriginalIdsCount"] = static_cast<int>(nestedOriginalIds.size());
            defJson["nestedOriginalIdsHash"] = nestedOriginalIdsHash.empty() ? nlohmann::json(nullptr) : nlohmann::json(nestedOriginalIdsHash);
            defJson["nestedOriginalIds"] = includeNestedOriginalIds
                ? nlohmann::json(nestedOriginalIds)
                : nlohmann::json(nullptr);
            defJson["metrics"] = metricsJson;
            defJson["shapeClass"] = shapeClass;

            definitions.push_back(std::move(defJson));
        }

        // Call succeeds as long as at least one definition resolved
        if (definitions.empty() && !errors.empty())
        {
            WriteResult wr;
            wr.success = false;
            wr.error = "No valid block definitions found";
            return wr;
        }

        WriteResult wr;
        wr.data["definitions"] = std::move(definitions);
        wr.data["count"] = static_cast<int>(wr.data["definitions"].size());
        wr.data["errors"] = std::move(errors);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── GET /block/layer-census — Layer usage across all block definitions ──

void HandleBlockLayerCensus(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> nlohmann::json
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        const CRhinoInstanceDefinitionTable& idefTable = pDoc->m_instance_definition_table;
        nlohmann::json blocks = nlohmann::json::array();

        for (int d = 0; d < idefTable.InstanceDefinitionCount(); ++d)
        {
            const CRhinoInstanceDefinition* idef = idefTable[d];
            if (!idef || idef->IsDeleted()) continue;

            ON_SimpleArray<const CRhinoObject*> objArray;
            idef->GetObjects(objArray);

            if (objArray.Count() == 0) continue;

            // Count objects per layer within this block
            std::map<int, int> layerCounts;
            for (int j = 0; j < objArray.Count(); ++j)
            {
                if (!objArray[j]) continue;
                layerCounts[objArray[j]->Attributes().m_layer_index]++;
            }

            // Resolve layer indices to full paths
            nlohmann::json layerUsage = nlohmann::json::array();
            for (const auto& [layerIdx, count] : layerCounts)
            {
                nlohmann::json entry;
                if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount())
                {
                    ON_wString fullPath;
                    pDoc->m_layer_table.GetLayerPathName(layerIdx, fullPath);
                    entry["layer"] = WideToUtf8(fullPath);
                    entry["layerIndex"] = layerIdx;
                }
                else
                {
                    entry["layer"] = "(invalid index " + std::to_string(layerIdx) + ")";
                    entry["layerIndex"] = layerIdx;
                }
                entry["objectCount"] = count;
                layerUsage.push_back(std::move(entry));
            }

            // Get instance count
            ON_SimpleArray<const CRhinoInstanceObject*> refs;
            idef->GetReferences(refs);

            nlohmann::json block;
            block["name"] = WideToUtf8(idef->Name());
            block["objectCount"] = objArray.Count();
            block["instanceCount"] = refs.Count();
            block["layerCount"] = static_cast<int>(layerCounts.size());
            block["layers"] = std::move(layerUsage);
            blocks.push_back(std::move(block));
        }

        nlohmann::json result;
        result["blockCount"] = static_cast<int>(blocks.size());
        result["blocks"] = std::move(blocks);
        return result;
    });

    try
    {
        auto result = future.get();
        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ───────────────────────────────────────────────────────────────────────────
// Internal / test-only. NOT an MCP tool. Not exposed through the Python
// bridge. Live-Rhino regression tests (#28 Phase B) hit this directly via
// httpx against the native HTTP port to distinguish real new-slot writes
// from legacy user-string fallback during the dual-write transition window.
//
// Public contract: none. Subject to change without notice. Product code
// MUST NOT call this; any caller outside tests/ is an abuse.
//
// Gated on the `ROOK_ENABLE_DEBUG_ROUTES=1` environment variable (exact
// string "1"; other truthy-ish values are rejected to avoid accidental
// enablement from inherited env noise). Absent or any other value → 403.
// The env var is read at handler entry (NOT registration time) so that
// the routes exist on every build but only respond when the operator
// explicitly opts in — keeping test builds and prod builds binary-
// identical while still removing the default local attack surface.
// Per Codex review on PR #33.
// ───────────────────────────────────────────────────────────────────────────

// Returns true iff ROOK_ENABLE_DEBUG_ROUTES is set to exactly "1" in the
// process environment. Writes a 403 "debug routes disabled" response to
// `res` and returns false otherwise.
static bool DebugRoutesEnabledOrRefuse(httplib::Response& res)
{
    const char* env = std::getenv("ROOK_ENABLE_DEBUG_ROUTES");
    if (env != nullptr && std::string(env) == "1")
        return true;

    res.status = 403;
    res.set_header("Content-Type", "application/json");
    res.body = R"({"success":false,"data":"Debug routes disabled. Set ROOK_ENABLE_DEBUG_ROUTES=1 in the Rhino process environment and restart Rhino to enable /block/_debug/* routes. These routes are test-only and have no stable contract."})";
    return false;
}

// POST /block/_debug/basepoint-userdata
// Body: {"name": "<block name>"}
// Response: {"attached": bool, "basePoint": [x,y,z] | null}
// ───────────────────────────────────────────────────────────────────────────
void HandleBlockTestDebugBasePointUserData(const httplib::Request& req, httplib::Response& res)
{
    if (!DebugRoutesEnabledOrRefuse(res)) return;

    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pIdef = pDoc->m_instance_definition_table[idefIndex];
        if (!pIdef) throw std::runtime_error("Block lookup failed");

        WriteResult wr;
        wr.success = true;

        ON_3dPoint userDataBasePoint;
        if (CRookBlockBasePointUserData::TryRead(*pIdef, userDataBasePoint))
        {
            wr.data["attached"] = true;
            wr.data["basePoint"] = { userDataBasePoint.x, userDataBasePoint.y, userDataBasePoint.z };
        }
        else
        {
            wr.data["attached"] = false;
            wr.data["basePoint"] = nullptr;
        }

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ───────────────────────────────────────────────────────────────────────────
// Internal / test-only. NOT an MCP tool.
//
// POST /block/_debug/set-legacy-basepoint
// Body: {"name": "<block name>", "basePoint": [x, y, z]}
// Response: {"success": true, "data": {"name": ..., "basePoint": [...]}}
//
// Writes ONLY the legacy `rook_block_base_point` user-string on the named
// idef via the standard ON_Object::SetUserString path. Does NOT touch the
// new CRookBlockBasePointUserData slot.
//
// Exists so Phase C's disagreement test can produce a state the production
// write path cannot: new slot and legacy user-string holding DIFFERENT
// values. Any caller outside tests/ is an abuse.
//
// Gated on ROOK_ENABLE_DEBUG_ROUTES=1 — see handler above for rationale.
// ───────────────────────────────────────────────────────────────────────────
void HandleBlockTestDebugSetLegacyBasePoint(const httplib::Request& req, httplib::Response& res)
{
    if (!DebugRoutesEnabledOrRefuse(res)) return;

    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string name = body.value("name", "");
    if (name.empty()) { CRookServer::SendError(res, "Block name required"); return; }

    if (!body.contains("basePoint") || !body["basePoint"].is_array() || body["basePoint"].size() != 3)
    {
        CRookServer::SendError(res, "basePoint [x,y,z] required");
        return;
    }
    double bx = body["basePoint"][0].get<double>();
    double by = body["basePoint"][1].get<double>();
    double bz = body["basePoint"][2].get<double>();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, name, bx, by, bz]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Test-only: set legacy basePoint user-string");

        int idefIndex = FindDefByName(pDoc, name);
        if (idefIndex < 0)
            throw std::invalid_argument("Block definition '" + name + "' not found");

        const CRhinoInstanceDefinition* pDef = pDoc->m_instance_definition_table[idefIndex];
        if (!pDef) throw std::runtime_error("Block lookup failed");

        // Slice-copy + ModifyInstanceDefinition with userdata mask — same
        // pattern UpdateDefinitionBasePoint uses for the legacy string.
        // The new UserData slot is untouched because we don't call Attach.
        ON_InstanceDefinition idef_settings = *pDef;
        wchar_t buf[128];
        swprintf_s(buf, 128, L"%.17g,%.17g,%.17g", bx, by, bz);
        idef_settings.SetUserString(kRookBlockBasePointKey, buf);

        if (!pDoc->m_instance_definition_table.ModifyInstanceDefinition(
                idef_settings, idefIndex,
                ON_InstanceDefinition::idef_userdata_setting, false))
            throw std::runtime_error("ModifyInstanceDefinition failed");

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = name;
        wr.data["basePoint"] = { bx, by, bz };
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success) CRookServer::SendSuccess(res, result.data);
        else CRookServer::SendErrorData(res, result.data);
    }
    catch (const std::exception& ex) { CRookServer::SendError(res, ex.what()); }
}

// ─── Distribute Along Curve ─────────────────────────────────────────
//
// POST /block/distribute-along-curve
//
// Substrate: direct-sdk native C++. Block instance creation via
// m_instance_definition_table.CreateInstanceObject — the same path used by
// HandleBlockArrayInstances above. No bridge crossing, no ABI bump.
//
// Atomicity contract:
//   - One UndoScope per request groups the operation into a single undo
//     record.
//   - UndoScope is NOT transactional rollback. On mid-loop failure the
//     handler explicitly deletes any instances created earlier in the
//     request, then throws operation_failed. Matches the ArrayHandler
//     pattern.
//
// Error codes (closed set for this handler):
//   invalid_input, not_found, invalid_geometry, empty_pool,
//   span_exceeds_curve, operation_failed, rollback_failed.
//
// Randomness:
//   std::mt19937 seeded with user-supplied seed or std::random_device{}().
//   The seed actually used is echoed as seedUsed in the success payload,
//   enabling deterministic replay.
//
// Note on helpers: StructuredError, MakeErrorData, SendStructuredError,
// DebugRoutesEnabledOrRefuse, and ShouldSyntheticFailInstanceAttempt are
// replicated locally here because the versions in ArrayHandler.cpp are
// file-local (anonymous-namespace) and not directly reusable across
// translation units. A future refactor may extract these into
// Infrastructure/ as shared helpers; that refactor is out of scope for
// this PR per 2026-04-22-exotic-capability-pr1-scope.md.

namespace {

struct DistStructuredError : public std::exception
{
    DistStructuredError(std::string codeIn, std::string messageIn)
        : code(std::move(codeIn)), message(std::move(messageIn)),
          whatCache(code + ": " + message)
    {
    }

    const char* what() const noexcept override { return whatCache.c_str(); }

    std::string code;
    std::string message;

private:
    std::string whatCache;
};

nlohmann::json DistMakeErrorData(const std::string& errorCode, const std::string& errorMessage)
{
    return {
        {"errorCode", errorCode},
        {"errorMessage", errorMessage},
    };
}

void DistSendStructuredError(httplib::Response& res, const std::string& errorCode, const std::string& errorMessage)
{
    CRookServer::SendErrorData(res, DistMakeErrorData(errorCode, errorMessage));
}

std::atomic<int> g_debugFailInstanceIndex{ 0 };

struct ScopedDistDebugArmReset
{
    ~ScopedDistDebugArmReset() { g_debugFailInstanceIndex.store(0); }
};

bool ShouldSyntheticFailInstanceAttempt(int ordinal)
{
    int expected = ordinal;
    return g_debugFailInstanceIndex.compare_exchange_strong(expected, 0);
}

bool DistDebugRoutesEnabledOrRefuse(httplib::Response& res)
{
    const char* env = std::getenv("ROOK_ENABLE_DEBUG_ROUTES");
    if (env != nullptr && std::string(env) == "1")
        return true;

    res.status = 403;
    res.set_header("Content-Type", "application/json");
    res.body = R"({"success":false,"data":"Debug routes disabled. Set ROOK_ENABLE_DEBUG_ROUTES=1 in the Rhino process environment and restart Rhino to enable /block/_debug/* routes. These routes are test-only and have no stable contract."})";
    return false;
}

enum class DistMethodEnum { Fill, FixedSpacing, FixedCount };
enum class DistTypeEnum { Even, Random };
enum class PlacementEnum { Start, Center, End };
enum class OrientationEnum { FollowCurve, World };
enum class RotationModeEnum { None, Random };
enum class ScaleModeEnum { Fixed, RandomRange };

struct DistributeParams
{
    ON_UUID curveId = ON_nil_uuid;
    std::vector<std::string> blockNames;
    DistMethodEnum method = DistMethodEnum::Fill;
    // method-specific
    int count = 0;
    double spacing = 0.0;
    double spacingVariation = 0.0;
    DistTypeEnum distribution = DistTypeEnum::Even;
    PlacementEnum placement = PlacementEnum::Start;
    // orientation
    OrientationEnum orientation = OrientationEnum::FollowCurve;
    bool keepUpright = true;
    // rotation + scale
    RotationModeEnum rotationMode = RotationModeEnum::None;
    ScaleModeEnum scaleMode = ScaleModeEnum::Fixed;
    double minScale = 1.0;
    double maxScale = 1.0;
    // seed
    bool seedProvided = false;
    std::uint32_t seed = 0;
};

bool TryParseDistributeParams(const nlohmann::json& body, DistributeParams& p, httplib::Response& res)
{
    // curveId
    if (!body.contains("curveId") || !body["curveId"].is_string())
    {
        DistSendStructuredError(res, "invalid_input", "Field 'curveId' is required (string UUID)");
        return false;
    }
    try
    {
        p.curveId = ParseUuid(body, "curveId");
    }
    catch (const std::invalid_argument& ex)
    {
        DistSendStructuredError(res, "invalid_input", ex.what());
        return false;
    }

    // blockNames
    if (!body.contains("blockNames") || !body["blockNames"].is_array())
    {
        DistSendStructuredError(res, "invalid_input", "Field 'blockNames' is required (array of strings)");
        return false;
    }
    for (const auto& n : body["blockNames"])
    {
        if (!n.is_string())
        {
            DistSendStructuredError(res, "invalid_input", "'blockNames' entries must be strings");
            return false;
        }
        p.blockNames.push_back(n.get<std::string>());
    }
    if (p.blockNames.empty())
    {
        DistSendStructuredError(res, "invalid_input", "'blockNames' must contain at least one name");
        return false;
    }

    // method
    if (!body.contains("method") || !body["method"].is_string())
    {
        DistSendStructuredError(res, "invalid_input", "Field 'method' is required (enum: fill|fixedSpacing|fixedCount)");
        return false;
    }
    {
        const std::string m = body["method"].get<std::string>();
        if (m == "fill") p.method = DistMethodEnum::Fill;
        else if (m == "fixedSpacing") p.method = DistMethodEnum::FixedSpacing;
        else if (m == "fixedCount") p.method = DistMethodEnum::FixedCount;
        else
        {
            DistSendStructuredError(res, "invalid_input", "Field 'method' must be one of: fill, fixedSpacing, fixedCount");
            return false;
        }
    }

    // Method-specific presence rules. Reject accepted-but-ignored fields per
    // the scope doc's doctrine (no documented-no-op parameters).
    const bool hasCount = body.contains("count");
    const bool hasSpacing = body.contains("spacing");
    const bool hasPlacement = body.contains("placement");
    const bool hasDistribution = body.contains("distribution");
    const bool hasSpacingVariation = body.contains("spacingVariation");

    switch (p.method)
    {
    case DistMethodEnum::Fill:
        if (!hasCount)
        { DistSendStructuredError(res, "invalid_input", "Method 'fill' requires 'count'"); return false; }
        if (hasSpacing)
        { DistSendStructuredError(res, "invalid_input", "Method 'fill' does not accept 'spacing'"); return false; }
        if (hasPlacement)
        { DistSendStructuredError(res, "invalid_input", "Method 'fill' does not accept 'placement'"); return false; }
        if (hasSpacingVariation)
        { DistSendStructuredError(res, "invalid_input", "Method 'fill' does not accept 'spacingVariation'"); return false; }
        break;
    case DistMethodEnum::FixedSpacing:
        if (!hasSpacing)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedSpacing' requires 'spacing'"); return false; }
        if (hasCount)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedSpacing' does not accept 'count'"); return false; }
        if (hasPlacement)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedSpacing' does not accept 'placement'"); return false; }
        if (hasDistribution)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedSpacing' does not accept 'distribution'"); return false; }
        break;
    case DistMethodEnum::FixedCount:
        if (!hasCount)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedCount' requires 'count'"); return false; }
        if (!hasSpacing)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedCount' requires 'spacing'"); return false; }
        if (hasDistribution)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedCount' does not accept 'distribution'"); return false; }
        if (hasSpacingVariation)
        { DistSendStructuredError(res, "invalid_input", "Method 'fixedCount' does not accept 'spacingVariation'"); return false; }
        break;
    }

    // Parse method-relevant numeric fields
    if (hasCount)
    {
        if (!body["count"].is_number_integer() || body["count"].get<int>() < 1)
        {
            DistSendStructuredError(res, "invalid_input", "Field 'count' must be an integer >= 1");
            return false;
        }
        p.count = body["count"].get<int>();
    }
    if (hasSpacing)
    {
        if (!body["spacing"].is_number() || !(body["spacing"].get<double>() > 0.0))
        {
            DistSendStructuredError(res, "invalid_input", "Field 'spacing' must be a number > 0");
            return false;
        }
        p.spacing = body["spacing"].get<double>();
    }
    if (hasSpacingVariation)
    {
        if (!body["spacingVariation"].is_number() || body["spacingVariation"].get<double>() < 0.0)
        {
            DistSendStructuredError(res, "invalid_input", "Field 'spacingVariation' must be a number >= 0");
            return false;
        }
        p.spacingVariation = body["spacingVariation"].get<double>();
        if (p.spacingVariation >= p.spacing)
        {
            DistSendStructuredError(res, "invalid_input", "'spacingVariation' must be less than 'spacing'");
            return false;
        }
    }
    if (hasDistribution)
    {
        if (!body["distribution"].is_string())
        { DistSendStructuredError(res, "invalid_input", "'distribution' must be a string"); return false; }
        const std::string d = body["distribution"].get<std::string>();
        if (d == "even") p.distribution = DistTypeEnum::Even;
        else if (d == "random") p.distribution = DistTypeEnum::Random;
        else
        { DistSendStructuredError(res, "invalid_input", "'distribution' must be 'even' or 'random'"); return false; }
    }
    if (hasPlacement)
    {
        if (!body["placement"].is_string())
        { DistSendStructuredError(res, "invalid_input", "'placement' must be a string"); return false; }
        const std::string pl = body["placement"].get<std::string>();
        if (pl == "start") p.placement = PlacementEnum::Start;
        else if (pl == "center") p.placement = PlacementEnum::Center;
        else if (pl == "end") p.placement = PlacementEnum::End;
        else
        { DistSendStructuredError(res, "invalid_input", "'placement' must be 'start', 'center', or 'end'"); return false; }
    }

    // orientation
    if (body.contains("orientation"))
    {
        if (!body["orientation"].is_string())
        { DistSendStructuredError(res, "invalid_input", "'orientation' must be a string"); return false; }
        const std::string o = body["orientation"].get<std::string>();
        if (o == "followCurve") p.orientation = OrientationEnum::FollowCurve;
        else if (o == "world") p.orientation = OrientationEnum::World;
        else
        { DistSendStructuredError(res, "invalid_input", "'orientation' must be 'followCurve' or 'world'"); return false; }
    }

    // keepUpright — reject under orientation=world (no documented-no-op)
    if (body.contains("keepUpright"))
    {
        if (!body["keepUpright"].is_boolean())
        { DistSendStructuredError(res, "invalid_input", "'keepUpright' must be boolean"); return false; }
        if (p.orientation == OrientationEnum::World)
        {
            DistSendStructuredError(res, "invalid_input",
                "'keepUpright' is only valid with orientation='followCurve'; "
                "under orientation='world' the field has no effect and is rejected "
                "to avoid accepted-but-ignored-parameter footguns");
            return false;
        }
        p.keepUpright = body["keepUpright"].get<bool>();
    }

    // rotation mode
    if (body.contains("rotationMode"))
    {
        if (!body["rotationMode"].is_string())
        { DistSendStructuredError(res, "invalid_input", "'rotationMode' must be a string"); return false; }
        const std::string r = body["rotationMode"].get<std::string>();
        if (r == "none") p.rotationMode = RotationModeEnum::None;
        else if (r == "random") p.rotationMode = RotationModeEnum::Random;
        else
        { DistSendStructuredError(res, "invalid_input", "'rotationMode' must be 'none' or 'random'"); return false; }
    }

    // scale mode
    if (body.contains("scaleMode"))
    {
        if (!body["scaleMode"].is_string())
        { DistSendStructuredError(res, "invalid_input", "'scaleMode' must be a string"); return false; }
        const std::string s = body["scaleMode"].get<std::string>();
        if (s == "fixed") p.scaleMode = ScaleModeEnum::Fixed;
        else if (s == "randomRange") p.scaleMode = ScaleModeEnum::RandomRange;
        else
        { DistSendStructuredError(res, "invalid_input", "'scaleMode' must be 'fixed' or 'randomRange'"); return false; }
    }
    if (p.scaleMode == ScaleModeEnum::RandomRange)
    {
        if (!body.contains("minScale") || !body.contains("maxScale"))
        {
            DistSendStructuredError(res, "invalid_input", "scaleMode='randomRange' requires both 'minScale' and 'maxScale'");
            return false;
        }
        if (!body["minScale"].is_number() || !body["maxScale"].is_number())
        {
            DistSendStructuredError(res, "invalid_input", "'minScale' and 'maxScale' must be numbers");
            return false;
        }
        p.minScale = body["minScale"].get<double>();
        p.maxScale = body["maxScale"].get<double>();
        if (!(p.minScale > 0.0))
        { DistSendStructuredError(res, "invalid_input", "'minScale' must be > 0"); return false; }
        if (p.maxScale < p.minScale)
        { DistSendStructuredError(res, "invalid_input", "'maxScale' must be >= 'minScale'"); return false; }
    }
    else
    {
        // Scale-range fields are only meaningful under randomRange; reject
        // accepted-but-ignored values.
        if (body.contains("minScale") || body.contains("maxScale"))
        {
            DistSendStructuredError(res, "invalid_input",
                "'minScale'/'maxScale' are only valid with scaleMode='randomRange'");
            return false;
        }
    }

    // seed
    if (body.contains("seed"))
    {
        if (!body["seed"].is_number_integer())
        { DistSendStructuredError(res, "invalid_input", "'seed' must be an integer"); return false; }
        p.seedProvided = true;
        p.seed = body["seed"].get<std::uint32_t>();
    }

    return true;
}

nlohmann::json DistPointToJson(const ON_3dPoint& pt)
{
    return nlohmann::json::array({ RoundTo(pt.x, 4), RoundTo(pt.y, 4), RoundTo(pt.z, 4) });
}

std::vector<double> ComputeArcLengthPositions(const DistributeParams& p, double length, std::mt19937& rng)
{
    std::vector<double> positions;
    switch (p.method)
    {
    case DistMethodEnum::Fill:
        if (p.distribution == DistTypeEnum::Even)
        {
            if (p.count == 1)
            {
                positions.push_back(0.0);
            }
            else
            {
                const double step = length / static_cast<double>(p.count - 1);
                for (int i = 0; i < p.count; ++i)
                    positions.push_back(i * step);
            }
        }
        else
        {
            std::uniform_real_distribution<double> dist(0.0, length);
            for (int i = 0; i < p.count; ++i)
                positions.push_back(dist(rng));
            std::sort(positions.begin(), positions.end());
        }
        break;
    case DistMethodEnum::FixedSpacing:
    {
        std::uniform_real_distribution<double> jitter(-p.spacingVariation, p.spacingVariation);
        double current = 0.0;
        while (current <= length)
        {
            positions.push_back(current);
            double step = p.spacing;
            if (p.spacingVariation > 0.0) step += jitter(rng);
            if (!(step > 0.0)) step = p.spacing;  // safety: jitter cannot stall the loop
            current += step;
        }
        break;
    }
    case DistMethodEnum::FixedCount:
    {
        const double total = static_cast<double>(p.count - 1) * p.spacing;
        double start = 0.0;
        if (p.placement == PlacementEnum::Center)
            start = (std::max)(0.0, (length - total) / 2.0);
        else if (p.placement == PlacementEnum::End)
            start = (std::max)(0.0, length - total);
        for (int i = 0; i < p.count; ++i)
        {
            const double pos = start + i * p.spacing;
            if (pos >= 0.0 && pos <= length)
                positions.push_back(pos);
        }
        break;
    }
    }
    return positions;
}

const char* DistMethodToString(DistMethodEnum m)
{
    switch (m)
    {
    case DistMethodEnum::Fill: return "fill";
    case DistMethodEnum::FixedSpacing: return "fixedSpacing";
    case DistMethodEnum::FixedCount: return "fixedCount";
    }
    return "unknown";
}

nlohmann::json MakeDistributeParametersUsed(const DistributeParams& p)
{
    nlohmann::json out = nlohmann::json::object();
    switch (p.method)
    {
    case DistMethodEnum::Fill:
        out["distribution"] = (p.distribution == DistTypeEnum::Even ? "even" : "random");
        break;
    case DistMethodEnum::FixedSpacing:
        out["spacingVariation"] = p.spacingVariation;
        break;
    case DistMethodEnum::FixedCount:
        out["placement"] =
            p.placement == PlacementEnum::Start ? "start" :
            p.placement == PlacementEnum::Center ? "center" : "end";
        break;
    }
    out["orientation"] = (p.orientation == OrientationEnum::FollowCurve ? "followCurve" : "world");
    if (p.orientation == OrientationEnum::FollowCurve)
        out["keepUpright"] = p.keepUpright;
    out["rotationMode"] = (p.rotationMode == RotationModeEnum::None ? "none" : "random");
    out["scaleMode"] = (p.scaleMode == ScaleModeEnum::Fixed ? "fixed" : "randomRange");
    if (p.scaleMode == ScaleModeEnum::RandomRange)
    {
        out["minScale"] = p.minScale;
        out["maxScale"] = p.maxScale;
    }
    return out;
}

constexpr int kDistSampledEchoThreshold = 1000;

struct RollbackOutcome
{
    int attempted = 0;
    int deleted = 0;
    bool complete() const { return attempted == deleted; }
};

RollbackOutcome RollBackCreatedInstances(CRhinoDoc* pDoc, const std::vector<ON_UUID>& createdIds)
{
    RollbackOutcome outcome;
    for (const ON_UUID& id : createdIds)
    {
        ++outcome.attempted;
        const CRhinoObject* obj = pDoc->LookupObject(id);
        if (obj && pDoc->DeleteObject(CRhinoObjRef(obj), true))
            ++outcome.deleted;
    }
    return outcome;
}

// Compose the rollback-failure message once so both mid-loop failure paths
// produce a consistent payload.
std::string FormatRollbackFailedMessage(int attemptOrdinal,
                                        const RollbackOutcome& outcome,
                                        const std::string& cause)
{
    return cause + " at instance " + std::to_string(attemptOrdinal) +
        "; rollback deleted " + std::to_string(outcome.deleted) + "/" +
        std::to_string(outcome.attempted) + " created instances";
}

} // namespace

// POST /block/distribute-along-curve
void HandleBlockDistributeAlongCurve(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);
    ScopedDistDebugArmReset debugArmReset;

    DistributeParams params;
    if (!TryParseDistributeParams(body, params, res))
        return;

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, params]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        // Resolve curve
        const CRhinoObject* curveObj = pDoc->LookupObject(params.curveId);
        if (!curveObj)
            throw DistStructuredError("not_found", "Curve not found: " + UuidToString(params.curveId));
        const ON_Curve* curve = ON_Curve::Cast(curveObj->Geometry());
        if (!curve)
            throw DistStructuredError("not_found", "Object is not a curve: " + UuidToString(params.curveId));

        // Curve length + degeneracy check
        double length = 0.0;
        if (!curve->GetLength(&length))
            throw DistStructuredError("invalid_geometry", "Failed to compute curve length");
        const double tol = pDoc->AbsoluteTolerance();
        if (!(length > tol))
            throw DistStructuredError("invalid_geometry", "Curve has zero or near-zero length");

        // Resolve block pool; collect warnings for missing names
        std::vector<int> idefIndices;
        std::vector<std::string> warnings;
        for (const std::string& name : params.blockNames)
        {
            const int idx = FindDefByName(pDoc, name);
            if (idx >= 0) idefIndices.push_back(idx);
            else warnings.push_back("missing_block_definition: '" + name + "' not found, removed from pool");
        }
        if (idefIndices.empty())
            throw DistStructuredError("empty_pool",
                "No 'blockNames' entry resolved to a live block definition");

        // fixedCount span-vs-curve check. (count-1)*spacing is the total
        // span the N copies will occupy end-to-end. If that exceeds the
        // curve length, silently dropping out-of-range samples would
        // under-deliver on the contract ("N copies at fixed spacing")
        // without the caller observing the discrepancy — the same
        // accepted-but-ignored-parameter family the doctrine rejects.
        // Reject explicitly with an actionable message. Only fixedCount
        // has this constraint; fill scales to curve length, and
        // fixedSpacing is by-definition "as many as fit".
        if (params.method == DistMethodEnum::FixedCount)
        {
            const double totalSpan = static_cast<double>(params.count - 1) * params.spacing;
            if (totalSpan > length)
            {
                std::ostringstream oss;
                oss << "fixedCount requested total span "
                    << "(count-1)*spacing = (" << params.count << "-1)*"
                    << params.spacing << " = " << totalSpan
                    << " but curve length is " << length
                    << ". Reduce count, reduce spacing, or use method='fixedSpacing' "
                    << "to place as many copies as fit.";
                throw DistStructuredError("span_exceeds_curve", oss.str());
            }
        }

        // Seed RNG and record seed actually used
        std::uint32_t seedUsed;
        if (params.seedProvided)
        {
            seedUsed = params.seed;
        }
        else
        {
            std::random_device rd;
            seedUsed = rd();
        }
        std::mt19937 rng(seedUsed);

        // Compute arc-length sample positions per method
        const std::vector<double> arcPositions = ComputeArcLengthPositions(params, length, rng);

        // Resolve positions to (t, point). Skip samples whose arc-length
        // lookup fails; record a structured warning.
        std::vector<double> parameters;
        std::vector<ON_3dPoint> points;
        parameters.reserve(arcPositions.size());
        points.reserve(arcPositions.size());
        for (std::size_t k = 0; k < arcPositions.size(); ++k)
        {
            const double s = arcPositions[k];
            double t = 0.0;
            if (!curve->GetNormalizedArcLengthPoint(s / length, &t))
            {
                warnings.push_back("parameter_lookup_failed: sample_" + std::to_string(k) +
                                   " arc-length lookup failed, sample skipped");
                continue;
            }
            parameters.push_back(t);
            points.push_back(curve->PointAt(t));
        }

        // RNG distributions for optional modes
        std::uniform_int_distribution<std::size_t> poolPick(0, idefIndices.size() - 1);
        std::uniform_real_distribution<double> yawDist(0.0, 2.0 * ON_PI);
        std::uniform_real_distribution<double> scaleDist(params.minScale, params.maxScale);

        // Instance creation loop, atomic with explicit rollback
        std::vector<ON_UUID> createdIds;
        createdIds.reserve(points.size());
        int attemptOrdinal = 0;
        {
            UndoScope undo(pDoc, L"Distribute Blocks Along Curve");

            for (std::size_t k = 0; k < points.size(); ++k)
            {
                const ON_3dPoint& point = points[k];
                const double t = parameters[k];

                ON_Xform xform = ON_Xform::IdentityTransformation;

                // Orientation: follow-curve frame or world-aligned translation.
                // Under followCurve:
                //   keepUpright=true  → project tangent to world XY and keep
                //                       world Z as the up axis. Instances stay
                //                       upright even on 3D curves (trees, cars,
                //                       people). Vertical-tangent samples fall
                //                       back to world X.
                //   keepUpright=false → align X axis to the full 3D tangent;
                //                       Y axis is any perpendicular. Instances
                //                       tilt with the curve. The vertical-tangent
                //                       guard does not apply — a zero-length
                //                       tangent is a geometric error.
                if (params.orientation == OrientationEnum::FollowCurve)
                {
                    const ON_3dVector tangent = curve->TangentAt(t);
                    ON_3dVector xAxis;
                    ON_3dVector yAxis;

                    if (params.keepUpright)
                    {
                        xAxis = ON_3dVector(tangent.x, tangent.y, 0.0);
                        if (xAxis.Length() < 0.001)
                        {
                            xAxis = ON_3dVector::XAxis;
                            warnings.push_back("vertical_tangent_guard: sample_" +
                                               std::to_string(k) + " used world X fallback");
                        }
                        else
                        {
                            xAxis.Unitize();
                        }
                        yAxis = ON_CrossProduct(ON_3dVector::ZAxis, xAxis);
                    }
                    else
                    {
                        xAxis = tangent;
                        if (!xAxis.Unitize())
                            throw DistStructuredError("invalid_geometry",
                                "Curve tangent is zero at sample " + std::to_string(k) +
                                " and keepUpright=false requires a non-zero tangent");
                        yAxis.PerpendicularTo(xAxis);
                        yAxis.Unitize();
                    }

                    const ON_Plane targetPlane(point, xAxis, yAxis);
                    ON_Xform align;
                    align.Rotation(ON_Plane::World_xy, targetPlane);
                    xform = align;
                }
                else
                {
                    xform = ON_Xform::TranslationTransformation(point - ON_3dPoint::Origin);
                }

                // Random yaw around world Z through placement point
                if (params.rotationMode == RotationModeEnum::Random)
                {
                    ON_Xform rotZ;
                    rotZ.Rotation(yawDist(rng), ON_3dVector::ZAxis, point);
                    xform = rotZ * xform;
                }

                // Scale from placement point
                if (params.scaleMode == ScaleModeEnum::RandomRange)
                {
                    const double factor = scaleDist(rng);
                    const ON_Xform scale = ON_Xform::ScaleTransformation(point, factor);
                    xform = scale * xform;
                }

                const int idefIdx = idefIndices[poolPick(rng)];

                ++attemptOrdinal;
                if (ShouldSyntheticFailInstanceAttempt(attemptOrdinal))
                {
                    const RollbackOutcome rb = RollBackCreatedInstances(pDoc, createdIds);
                    pDoc->Redraw();
                    if (!rb.complete())
                        throw DistStructuredError("rollback_failed",
                            FormatRollbackFailedMessage(attemptOrdinal, rb,
                                "Synthetic distribute test failure"));
                    throw std::runtime_error("Synthetic distribute test failure at instance attempt " +
                                             std::to_string(attemptOrdinal));
                }

                CRhinoInstanceObject* inst = pDoc->m_instance_definition_table.CreateInstanceObject(
                    idefIdx, xform, nullptr, nullptr, false, false, true);
                if (!inst)
                {
                    const RollbackOutcome rb = RollBackCreatedInstances(pDoc, createdIds);
                    pDoc->Redraw();
                    if (!rb.complete())
                        throw DistStructuredError("rollback_failed",
                            FormatRollbackFailedMessage(attemptOrdinal, rb,
                                "CreateInstanceObject returned null"));
                    throw std::runtime_error("CreateInstanceObject returned null at instance attempt " +
                                             std::to_string(attemptOrdinal));
                }
                createdIds.push_back(inst->Attributes().m_uuid);
            }
        }

        pDoc->Redraw();

        // Build success payload
        nlohmann::json idsJson = nlohmann::json::array();
        for (const ON_UUID& id : createdIds) idsJson.push_back(UuidToString(id));

        nlohmann::json data;
        data["createdCount"] = static_cast<int>(createdIds.size());
        data["instanceIds"] = std::move(idsJson);
        data["mode"] = DistMethodToString(params.method);
        data["parametersUsed"] = MakeDistributeParametersUsed(params);
        data["seedUsed"] = seedUsed;

        if (static_cast<int>(points.size()) <= kDistSampledEchoThreshold)
        {
            nlohmann::json posJson = nlohmann::json::array();
            for (const ON_3dPoint& pt : points) posJson.push_back(DistPointToJson(pt));
            data["sampledPositions"] = std::move(posJson);

            nlohmann::json paramsJson = nlohmann::json::array();
            for (double tv : parameters) paramsJson.push_back(RoundTo(tv, 6));
            data["sampledParameters"] = std::move(paramsJson);
        }
        else
        {
            data["sampledPositions"] = nullptr;
            data["sampledParameters"] = nullptr;
            data["sampledPositionsOmittedReason"] = "count_exceeds_echo_limit";
        }

        nlohmann::json warnJson = nlohmann::json::array();
        for (const std::string& w : warnings) warnJson.push_back(w);
        data["warnings"] = std::move(warnJson);

        WriteResult wr;
        wr.success = true;
        wr.data = std::move(data);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendErrorData(res, result.data);
    }
    catch (const DistStructuredError& ex)
    {
        CRookServer::SendErrorData(res, DistMakeErrorData(ex.code, ex.message));
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, DistMakeErrorData(ex.code, ex.what()));
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendErrorData(res, DistMakeErrorData("invalid_input", ex.what()));
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendErrorData(res, DistMakeErrorData("operation_failed", ex.what()));
    }
}

// POST /block/_debug/fail-next-instance — internal, test-only, env-gated
void HandleBlockDebugFailNextInstance(const httplib::Request& req, httplib::Response& res)
{
    if (!DistDebugRoutesEnabledOrRefuse(res)) return;

    auto [docSn, body] = ParseBodyAndDocSn(req);
    (void)docSn;

    if (!body.contains("index") || !body["index"].is_number_integer())
    {
        DistSendStructuredError(res, "invalid_input", "Field 'index' must be an integer >= 1");
        return;
    }

    const int index = body["index"].get<int>();
    if (index < 1)
    {
        DistSendStructuredError(res, "invalid_input", "Field 'index' must be >= 1");
        return;
    }

    g_debugFailInstanceIndex.store(index);

    nlohmann::json data = {
        {"armed", true},
        {"index", index},
    };
    CRookServer::SendSuccess(res, data);
}

} // namespace Handlers
} // namespace Rook
