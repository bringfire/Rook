// DocumentHelpers.h
//
// Header-only utilities shared by all Phase 2+ handlers.
// String conversion, UUID formatting, document resolution, rounding.
// All functions that touch CRhinoDoc must only be called on the main thread.

#pragma once

#include "Handlers/ScriptDocument.h"
#include "Threading/MainThreadDispatcher.h"
#include "Threading/RequestContext.h"
#include "Models/Snapshots.h"
#include "Models/ObjectBounds.h"
#include <optional>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <vector>
#include <cmath>

namespace Rook {

// --- String conversion ---

// Convert UTF-8 std::string to ON_wString (UTF-16 on Windows).
// Uses MultiByteToWideChar — the counterpart of WideToUtf8.
inline ON_wString Utf8ToWide(const std::string& utf8)
{
    if (utf8.empty())
        return ON_wString();

    int wlen = ::MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, nullptr, 0);
    if (wlen <= 0)
        return ON_wString();

    ON_wString result;
    result.SetLength(wlen - 1);
    ::MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, result.Array(), wlen);
    return result;
}

// Convert ON_wString (UTF-16 on Windows) to UTF-8 std::string.
// Uses WideCharToMultiByte — never wcstombs (locale-dependent).
inline std::string WideToUtf8(const ON_wString& ws)
{
    if (ws.IsEmpty())
        return {};

    const wchar_t* wstr = static_cast<const wchar_t*>(ws);
    int len = ::WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 0)
        return {};

    std::string result(static_cast<size_t>(len - 1), '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, wstr, -1, result.data(), len, nullptr, nullptr);
    return result;
}

inline std::string WideToUtf8(const wchar_t* wstr)
{
    if (!wstr || !*wstr)
        return {};

    int len = ::WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 0)
        return {};

    std::string result(static_cast<size_t>(len - 1), '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, wstr, -1, result.data(), len, nullptr, nullptr);
    return result;
}

// --- UUID ---

// Convert ON_UUID to standard 36-char string "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx".
inline std::string UuidToString(const ON_UUID& uuid)
{
    char buf[64];  // 37 needed; extra headroom for SDK safety
    ON_UuidToString(uuid, buf);
    return std::string(buf);
}

// --- Document resolution ---

// Resolve CRhinoDoc* from the per-request context.
// Checks g_request_doc_serial first, falls back to active document.
// Returns nullptr if no document is available.
// MUST only be called on the main thread (inside a Dispatch lambda).
inline CRhinoDoc* GetDocument()
{
    if (g_request_doc_serial != 0)
    {
        CRhinoDoc* pDoc = CRhinoDoc::FromRuntimeSerialNumber(g_request_doc_serial);
        if (pDoc)
            return pDoc;
    }

    unsigned int sn = CRhinoDoc::TargetDocSerialNumber();
    return CRhinoDoc::FromRuntimeSerialNumber(sn);
}

// What a message says about a document, or nothing for nullptr.
inline std::optional<Handlers::ActiveDocument> DescribeDocument(const CRhinoDoc* pDoc)
{
    if (!pDoc)
        return std::nullopt;
    return Handlers::ActiveDocument{
        pDoc->RuntimeSerialNumber(),
        WideToUtf8(pDoc->GetTitle()),
        WideToUtf8(pDoc->GetPathName()),
    };
}

struct StrictDocError : public std::runtime_error
{
    std::string code;
    StrictDocError(std::string codeIn, const std::string& messageIn)
        : std::runtime_error(messageIn), code(std::move(codeIn))
    {
    }
};

// Resolve the CRhinoDoc* a request works in: the one it names, or GetDocument()
// if it names none (0). A named document that is not open is refused and never
// replaced by the active one, which would change the wrong file.
// Throws StrictDocError for that, std::runtime_error if no document is active.
inline CRhinoDoc* ResolveDoc(unsigned int docSn)
{
    if (docSn > 0)
    {
        CRhinoDoc* pDoc = CRhinoDoc::FromRuntimeSerialNumber(docSn);
        if (pDoc)
            return pDoc;
        throw StrictDocError("stale_document_serial",
            Handlers::ClosedDocumentText(docSn, DescribeDocument(GetDocument())));
    }

    CRhinoDoc* pDoc = GetDocument();
    if (!pDoc)
        throw std::runtime_error("No active document");
    return pDoc;
}

// ResolveDoc for work that Rhino does only in the active document. Call it in
// the same Dispatch lambda as the work. nothingDone starts the refusal and says
// what did not happen, e.g. "The gumball was not activated".
inline CRhinoDoc* ResolveActiveDoc(unsigned int docSn, const std::string& nothingDone)
{
    CRhinoDoc* pDoc = ResolveDoc(docSn);
    CRhinoDoc* pActive = GetDocument();
    if (pDoc != pActive)
    {
        const auto active = DescribeDocument(pActive);
        throw StrictDocError(
            "document_not_active",
            nothingDone + ": it works only in the active document, and this call names another "
                "one (documentSerialNumber " + std::to_string(docSn) + "). Ask the user to make "
                "that document active, then repeat the call. " +
                (active ? "The active document is " + Handlers::DescribeActiveDocument(*active) + "."
                        : std::string("No document is active.")));
    }
    return pDoc;
}

// For a worker thread that is about to touch files: throws what ResolveDoc
// throws if the named document is not open. The work itself resolves it again.
// MUST NOT be called on the main thread, which it waits for.
inline void RequireNamedDocument(unsigned int docSn)
{
    if (docSn == 0)
        return;
    CMainThreadDispatcher::Instance().Dispatch([docSn]() { ResolveDoc(docSn); }).get();
}

struct StrictDocRequest
{
    unsigned int docSn = 0;
    bool strictDocumentSerial = false;
    std::string expectedHostGenerationId;
    std::string parseErrorCode;
    std::string parseErrorMessage;
};

// Resolve CRhinoDoc* enforcing Speckle-scoped strict custody when requested.
// Callers omitting strictDocumentSerial and expectedHostGenerationId get what
// ResolveDoc() gives. requireExistingPositiveSerial no longer makes a difference:
// ResolveDoc() itself refuses a named document that is not open.
inline CRhinoDoc* ResolveDocStrict(
    const StrictDocRequest& spec,
    const std::string& liveHostGenerationId,
    bool /*requireExistingPositiveSerial*/ = false,
    bool allowActiveDiscoveryWithoutSerial = false)
{
    if (!spec.parseErrorCode.empty())
    {
        throw StrictDocError(spec.parseErrorCode, spec.parseErrorMessage);
    }

    if (!spec.expectedHostGenerationId.empty() &&
        spec.expectedHostGenerationId != liveHostGenerationId)
    {
        throw StrictDocError(
            "host_generation_mismatch",
            "Expected hostGenerationId '" + spec.expectedHostGenerationId +
                "' does not match live RookNative listener");
    }

    if (spec.strictDocumentSerial || (!spec.expectedHostGenerationId.empty() &&
        !(allowActiveDiscoveryWithoutSerial && spec.docSn == 0)))
    {
        if (spec.docSn == 0)
        {
            throw StrictDocError(
                "stale_document_serial",
                "strictDocumentSerial requires a positive documentSerialNumber");
        }
        return ResolveDoc(spec.docSn);
    }

    return ResolveDoc(spec.docSn);
}

// Resolve a non-deleted layer index by GUID string, or -1 if invalid/absent.
inline int FindLayerIndexByUuid(CRhinoDoc* pDoc, const std::string& layerIdStr)
{
    if (!pDoc || layerIdStr.empty())
        return -1;
    ON_UUID targetId = ON_UuidFromString(layerIdStr.c_str());
    if (ON_UuidIsNil(targetId))
        return -1;
    const int layerCount = pDoc->m_layer_table.LayerCount();
    for (int i = 0; i < layerCount; ++i)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[i];
        if (layer.IsDeleted())
            continue;
        if (layer.Id() == targetId)
            return i;
    }
    return -1;
}

// Capture attribute user strings from an object on the main thread,
// optionally filtered by key prefix and bounded to maxBytes.
inline std::unordered_map<std::string, std::string> CaptureObjectUserStrings(
    const CRhinoObject* obj,
    const std::string& keyPrefix = "",
    size_t maxBytes = 65536)
{
    std::unordered_map<std::string, std::string> out;
    if (!obj)
        return out;
    ON_ClassArray<ON_wString> keys;
    obj->Attributes().GetUserStringKeys(keys);
    size_t totalBytes = 0;
    for (int i = 0; i < keys.Count(); ++i)
    {
        const std::string keyUtf8 = WideToUtf8(keys[i]);
        if (!keyPrefix.empty() &&
            keyUtf8.compare(0, keyPrefix.size(), keyPrefix) != 0)
        {
            continue;
        }
        ON_wString val;
        if (obj->Attributes().GetUserString(keys[i], val))
        {
            const std::string valUtf8 = WideToUtf8(val);
            const size_t entryBytes = keyUtf8.size() + valUtf8.size();
            if (maxBytes > 0 && totalBytes + entryBytes > maxBytes)
            {
                throw StrictDocError(
                    "user_strings_budget_exceeded",
                    "Object userStrings exceed maxBytes budget");
            }
            totalBytes += entryBytes;
            out.emplace(keyUtf8, valUtf8);
        }
    }
    return out;
}

// --- Object type mapping ---

// Map ON::object_type enum to the string name used in JSON responses.
// Must match C#'s ObjectType.ToString() exactly.
inline std::string ObjectTypeToString(ON::object_type type)
{
    switch (type)
    {
    case ON::point_object:         return "Point";
    case ON::pointset_object:      return "PointSet";
    case ON::curve_object:         return "Curve";
    case ON::surface_object:       return "Surface";
    case ON::brep_object:          return "Brep";
    case ON::mesh_object:          return "Mesh";
    case ON::light_object:         return "Light";
    case ON::annotation_object:    return "Annotation";
    case ON::instance_reference:   return "InstanceReference";
    case ON::text_dot:             return "TextDot";
    case ON::hatch_object:         return "Hatch";
    case ON::subd_object:          return "SubD";
    case ON::extrusion_object:     return "Extrusion";
    case ON::clipplane_object:     return "ClipPlane";
    case ON::detail_object:        return "Detail";
    default:                       return "Unknown";
    }
}

// The object type names accepted as a `type` filter, with their bitmask.
// Single source for ParseObjectTypeFilter and for the "accepted values" list
// in the error a caller gets for an unrecognized type, so the two cannot drift.
//
// Every name ObjectTypeToString can print for a document object is here, so a
// type read from a listing can be passed back as a filter. "Light" matches
// only when the query includes lights (GET /objects with includeUnlisted); a
// default query reports the lights it left out in unlistedCount.
struct ObjectTypeFilterEntry
{
    const char* name;
    unsigned int type;
};

inline const std::vector<ObjectTypeFilterEntry>& ObjectTypeFilterEntries()
{
    static const std::vector<ObjectTypeFilterEntry> entries = {
        {"Point",             ON::point_object},
        {"PointSet",          ON::pointset_object},
        {"Curve",             ON::curve_object},
        {"Surface",           ON::surface_object},
        {"Brep",              ON::brep_object},
        {"Mesh",              ON::mesh_object},
        {"Light",             ON::light_object},
        {"Annotation",        ON::annotation_object},
        {"InstanceReference", ON::instance_reference},
        {"TextDot",           ON::text_dot},
        {"Hatch",             ON::hatch_object},
        {"SubD",              ON::subd_object},
        {"Extrusion",         ON::extrusion_object},
        {"ClipPlane",         ON::clipplane_object},
        {"Detail",            ON::detail_object},
    };
    return entries;
}

// "Point, PointSet, Curve, ..." — for error messages.
inline std::string ObjectTypeFilterNames()
{
    std::string names;
    for (const auto& entry : ObjectTypeFilterEntries())
    {
        if (!names.empty()) names += ", ";
        names += entry.name;
    }
    return names;
}

// Parse a type filter string (e.g. "Brep") to ON::object_type bitmask.
// Returns 0 if typeStr is empty (no filter requested) OR unrecognized.
// A caller that received a non-empty typeStr must treat 0 as an error:
// 0 handed to an object iterator means "no filter", i.e. every object.
// Case-insensitive.
inline unsigned int ParseObjectTypeFilter(const std::string& typeStr)
{
    if (typeStr.empty())
        return 0;

    auto iequals = [](const std::string& a, const std::string& b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i)
            if (std::tolower(static_cast<unsigned char>(a[i])) !=
                std::tolower(static_cast<unsigned char>(b[i])))
                return false;
        return true;
    };

    for (const auto& entry : ObjectTypeFilterEntries())
    {
        if (iequals(typeStr, entry.name))
            return entry.type;
    }

    return 0;
}

// --- Object counts ---

// Two object sets are in use, and a count must say which one it is:
//
//   listed — what the default CRhinoObjectIterator returns
//            (normal_or_locked_objects, lights excluded): normal and locked
//            objects on layers that are turned on. GET /objects lists this set
//            unless includeUnlisted is passed.
//   all    — every undeleted object: the listed set plus objects in hidden
//            mode, objects on a turned-off layer (Rhino's iterator treats
//            those as hidden) and lights. This is the set that holds a layer
//            (rhino_layer_dependencies.directObjects).
//
// objectCount in GET /layers and GET /document is `all`; unlistedObjectCount
// is `all - listed`, so the two sets stay reconcilable from one response.
// Objects in the deleted state (kept for undo) are in neither. Nor are the
// two kinds no pass here iterates: geometry inside block definitions (the
// instance references are counted, the definition's members are not) and
// worksession reference objects (both passes use active_objects). A layer
// used only by block-definition geometry therefore counts 0;
// rhino_layer_dependencies reports that use separately, as blockReferences.
struct ObjectCounts
{
    int all = 0;
    int listed = 0;

    int Unlisted() const { return all - listed; }
};

// Count the objects on one layer, or in the whole document when layerIndex
// is negative. MUST only be called on the main thread.
inline ObjectCounts CountObjects(CRhinoDoc* pDoc, int layerIndex = -1)
{
    ObjectCounts counts;
    {
        CRhinoObjectIterator it(*pDoc,
            CRhinoObjectIterator::undeleted_objects,
            CRhinoObjectIterator::active_objects);
        it.IncludeLights(true);
        for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        {
            if (layerIndex < 0 || obj->Attributes().m_layer_index == layerIndex)
                ++counts.all;
        }
    }
    {
        CRhinoObjectIterator it(*pDoc,
            CRhinoObjectIterator::normal_or_locked_objects,
            CRhinoObjectIterator::active_objects);
        for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        {
            if (layerIndex < 0 || obj->Attributes().m_layer_index == layerIndex)
                ++counts.listed;
        }
    }
    return counts;
}

// The same two counts for every layer in one pass each, keyed by layer index.
// MUST only be called on the main thread.
inline std::unordered_map<int, ObjectCounts> CountObjectsByLayer(CRhinoDoc* pDoc)
{
    std::unordered_map<int, ObjectCounts> perLayer;
    {
        CRhinoObjectIterator it(*pDoc,
            CRhinoObjectIterator::undeleted_objects,
            CRhinoObjectIterator::active_objects);
        it.IncludeLights(true);
        for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
            ++perLayer[obj->Attributes().m_layer_index].all;
    }
    {
        CRhinoObjectIterator it(*pDoc,
            CRhinoObjectIterator::normal_or_locked_objects,
            CRhinoObjectIterator::active_objects);
        for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
            ++perLayer[obj->Attributes().m_layer_index].listed;
    }
    return perLayer;
}

// --- Rounding ---

// Round a double to N decimal places. Coordinates → 4, angles → 2.
// Returns 0.0 for NaN/Inf to prevent invalid JSON output.
inline double RoundTo(double value, int decimals)
{
    if (!std::isfinite(value))
        return 0.0;
    double factor = std::pow(10.0, decimals);
    return std::round(value * factor) / factor;
}

// --- Layer lookup ---

// Find a layer by full path first, then by case-insensitive name.
// Returns layer index or -1 if not found.
// MUST only be called on the main thread.
inline int FindLayerIndex(CRhinoDoc* pDoc, const std::string& name)
{
    ON_wString wName = Utf8ToWide(name);

    int idx = pDoc->m_layer_table.FindLayerFromFullPathName(
        static_cast<const wchar_t*>(wName), -1);
    if (idx >= 0)
        return idx;

    for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[i];
        if (layer.IsDeleted())
            continue;
        if (layer.Name().CompareNoCase(wName) == 0)
            return i;
    }

    return -1;
}

// --- Object state ---

// An object's own mode. It says nothing about the object's layer: an object
// on a turned-off or locked layer keeps mode normal. The members of a block
// definition are in a fourth mode of their own: they are not model objects
// and cannot be hidden, locked, selected or deleted one by one.
inline const char* ObjectModeToString(ON::object_mode mode)
{
    switch (mode)
    {
    case ON::locked_object: return "locked";
    case ON::hidden_object: return "hidden";
    case ON::idef_object:   return "instanceDefinition";
    default:                return "normal";
    }
}

// Why an object is or is not visible and what it will accept: its own mode
// plus its layer's visibility and lock. `visible` (IsVisible) folds the first
// two into one bit and leaves the lock out, so a caller cannot tell a hidden
// object from one on a turned-off layer, nor predict that a delete or a
// selection will be refused. With these three fields it can, without trying.
struct ObjectState
{
    std::string mode;          // "normal", "locked", "hidden" or "instanceDefinition"
    bool layerVisible = true;  // false when the object's layer is turned off
    bool layerLocked = false;  // true when the object's layer is locked
};

// The one place object state is read, so every record that reports it — the
// object snapshot, the geometry detail, a block definition's member list —
// reports the same thing. MUST only be called on the main thread.
inline ObjectState ReadObjectState(const CRhinoObject* obj, CRhinoDoc* pDoc)
{
    ObjectState state;
    state.mode = ObjectModeToString(obj->Attributes().Mode());

    const int layerIdx = obj->Attributes().m_layer_index;
    if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount())
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[layerIdx];
        state.layerVisible = layer.IsVisible();
        state.layerLocked = layer.IsLocked();
    }
    return state;
}

// MUST only be called on the main thread.
inline void CaptureObjectState(const CRhinoObject* obj, CRhinoDoc* pDoc, ObjectSnapshot& snap)
{
    const ObjectState state = ReadObjectState(obj, pDoc);
    snap.mode = state.mode;
    snap.layerVisible = state.layerVisible;
    snap.layerLocked = state.layerLocked;
}

// --- Object bounds ---

// Fill a snapshot's box and how it was read. MUST only be called on the main thread.
inline void CaptureObjectBounds(const CRhinoObject* obj, BBoxSnapshot& bbox,
    BlockBounds blocks = BlockBounds::Tight, BoundsWork* work = nullptr)
{
    const ObjectBounds bounds = ReadObjectBounds(obj, blocks, work);
    bbox.method = bounds.method;
    bbox.sampled = bounds.sampled;
    bbox.issue = bounds.incomplete;
    bbox.valid = bounds.box.IsValid();
    if (bbox.valid)
    {
        const ON_3dPoint& lo = bounds.box.m_min;
        const ON_3dPoint& hi = bounds.box.m_max;
        bbox.min = { RoundTo(lo.x, 4), RoundTo(lo.y, 4), RoundTo(lo.z, 4) };
        bbox.max = { RoundTo(hi.x, 4), RoundTo(hi.y, 4), RoundTo(hi.z, 4) };
    }
}

// --- Object snapshot capture ---

// Capture an ObjectSnapshot from a CRhinoObject on the main thread.
// Shared by ObjectsHandler (GET /objects) and SelectionHandler (GET /selection).
// Requires Snapshots.h to be included by the calling .cpp file.
inline ObjectSnapshot CaptureObjectSnapshot(const CRhinoObject* obj, CRhinoDoc* pDoc)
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
    if (const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(obj))
    {
        if (const CRhinoInstanceDefinition* instDef = instObj->InstanceDefinition())
        {
            snap.blockName = WideToUtf8(instDef->Name());
            snap.blockDefinitionId = UuidToString(instDef->Id());
        }
    }
    CaptureObjectState(obj, pDoc, snap);

    // A listing can hold hundreds of instances of large blocks, so they keep
    // their own box here and are marked loose_block.
    CaptureObjectBounds(obj, snap.bbox, BlockBounds::Loose);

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

} // namespace Rook
