// SceneGraphWatcher.cpp
//
// CRhinoEventWatcher implementation that captures per-object events
// (add, delete, replace, modify-attributes) and feeds them to CSceneGraph.
//
// All callbacks fire on Rhino's main thread. We do minimal work here:
// read object attributes, bounding box, and layer path, then enqueue.

#include "stdafx.h"
#include "SceneGraph/SceneGraphWatcher.h"
#include "SceneGraph/ReconcileOverlayConduit.h"
#include "SceneGraph/SceneGraph.h"
#include "SceneGraph/SceneGraphModels.h"
#include "SceneGraph/SceneGeometryCapture.h"
#include "Models/DocumentHelpers.h"

CSceneGraphWatcher::CSceneGraphWatcher(Rook::CSceneGraph& owner)
    : m_owner(owner)
{
}

// ================================================================
// Type Filter
// ================================================================

bool CSceneGraphWatcher::IsTrackableType(ON::object_type type)
{
    // Track core geometry and instance reference types with meaningful bounding boxes.
    switch (type)
    {
    case ON::point_object:
    case ON::pointset_object:
    case ON::curve_object:
    case ON::surface_object:
    case ON::brep_object:
    case ON::mesh_object:
    case ON::subd_object:
    case ON::extrusion_object:
    case ON::instance_reference:
        return true;
    default:
        return false;
    }
}

bool CSceneGraphWatcher::IsTrackableObject(const CRhinoObject& obj)
{
    if (!IsTrackableType(obj.ObjectType()))
        return false;
    if (obj.IsInstanceDefinitionGeometry())
        return false;
    if (obj.IsDeleted() || obj.IsReference())
        return false;
    if (!obj.IsNormal() && !obj.IsLocked())
        return false;
    return true;
}

// ================================================================
// Event Capture
// ================================================================

Rook::ObjectEvent CSceneGraphWatcher::CaptureEvent(
    CRhinoDoc& doc, CRhinoObject& object, Rook::ObjectEvent::Type eventType)
{
    Rook::ObjectEvent ev;
    ev.type = eventType;

    // UUID
    ev.id = Rook::UuidToString(object.Attributes().m_uuid);

    // Name
    ON_wString wName = object.Attributes().m_name;
    if (!wName.IsEmpty())
        ev.name = Rook::WideToUtf8(wName);

    // Layer full path
    int layerIdx = object.Attributes().m_layer_index;
    if (layerIdx >= 0 && layerIdx < doc.m_layer_table.LayerCount())
    {
        ON_wString wPath;
        doc.m_layer_table.GetLayerPathName(layerIdx, wPath);
        if (!wPath.IsEmpty())
            ev.layerPath = Rook::WideToUtf8(wPath);
    }

    // Geometry type
    ev.geometryType = Rook::ObjectTypeToString(object.ObjectType());

    // Bounded world tight bbox, OBB, topology, & unit scale
    Rook::CaptureObjectSceneFeatures(doc, object, ev);

    return ev;
}

// ================================================================
// CRhinoEventWatcher Overrides
// ================================================================

void CSceneGraphWatcher::OnAddObject(CRhinoDoc& doc, CRhinoObject& object)
{
    if (m_openDepth > 0) return;
    if (!IsTrackableObject(object)) return;
    auto ev = CaptureEvent(doc, object, Rook::ObjectEvent::Type::Created);
    m_owner.EnqueueEvent(std::move(ev));
}

void CSceneGraphWatcher::OnDeleteObject(CRhinoDoc& doc, CRhinoObject& object)
{
    if (m_openDepth > 0) return;
    if (!IsTrackableType(object.ObjectType()) || object.IsInstanceDefinitionGeometry()) return;

    // For deletes, we only need the UUID. No geometry access needed.
    Rook::ObjectEvent ev;
    ev.type = Rook::ObjectEvent::Type::Deleted;
    ev.id = Rook::UuidToString(object.Attributes().m_uuid);
    m_owner.EnqueueEvent(std::move(ev));
}

void CSceneGraphWatcher::OnUnDeleteObject(CRhinoDoc& doc, CRhinoObject& object)
{
    if (m_openDepth > 0) return;
    if (!IsTrackableObject(object)) return;
    auto ev = CaptureEvent(doc, object, Rook::ObjectEvent::Type::Created);
    m_owner.EnqueueEvent(std::move(ev));
}

void CSceneGraphWatcher::OnReplaceObject(
    CRhinoDoc& doc, CRhinoObject& /*oldObject*/, CRhinoObject& newObject)
{
    if (m_openDepth > 0) return;
    if (!IsTrackableObject(newObject)) return;
    auto ev = CaptureEvent(doc, newObject, Rook::ObjectEvent::Type::Modified);
    m_owner.EnqueueEvent(std::move(ev));
}

void CSceneGraphWatcher::OnModifyObjectAttributes(
    CRhinoDoc& doc, CRhinoObject& object, const CRhinoObjectAttributes& /*oldAtts*/)
{
    if (m_openDepth > 0) return;
    if (!IsTrackableType(object.ObjectType()) || object.IsInstanceDefinitionGeometry()) return;
    if (!IsTrackableObject(object))
    {
        // Hidden/phantom/deleted/reference transition removes any previously tracked node.
        Rook::ObjectEvent ev;
        ev.type = Rook::ObjectEvent::Type::Deleted;
        ev.id = Rook::UuidToString(object.Attributes().m_uuid);
        m_owner.EnqueueEvent(std::move(ev));
        return;
    }
    // Attribute changes (name, layer, color, etc.) — re-capture full data
    auto ev = CaptureEvent(doc, object, Rook::ObjectEvent::Type::Modified);
    m_owner.EnqueueEvent(std::move(ev));
}

// ================================================================
// Document Lifecycle
// ================================================================

void CSceneGraphWatcher::OnBeginOpenDocument(
    CRhinoDoc& /*doc*/, const wchar_t* /*filename*/, BOOL /*bMerge*/, BOOL /*bReference*/)
{
    ++m_openDepth;
}

void CSceneGraphWatcher::OnEndOpenDocument(
    CRhinoDoc& doc, const wchar_t* /*filename*/, BOOL /*bMerge*/, BOOL /*bReference*/)
{
    if (m_openDepth > 0)
        --m_openDepth;
    if (m_openDepth == 0)
        m_owner.ReconcileAsync(doc);
}

void CSceneGraphWatcher::OnCloseDocument(CRhinoDoc& doc)
{
    m_openDepth = 0;
    Rook::CReconcileOverlayConduit::Instance().ClearForDocument(doc.RuntimeSerialNumber());
    Rook::InvalidateIdefPcaCache(doc.RuntimeSerialNumber(), -1);
    m_owner.ClearAsync();
}

void CSceneGraphWatcher::InstanceDefinitionTableEvent(
    CRhinoEventWatcher::idef_event /*event*/,
    const CRhinoInstanceDefinitionTable& idef_table,
    int /*idef_index*/,
    const ON_InstanceDefinition* /*old_settings*/)
{
    Rook::InvalidateIdefPcaCache(idef_table.Document().RuntimeSerialNumber(), -1);
}
