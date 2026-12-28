// SceneGraphWatcher.h
//
// CRhinoEventWatcher subclass that captures per-object events
// and enqueues lightweight ObjectEvent data to the scene graph.
//
// Callbacks fire on Rhino's main thread. We NEVER modify the document
// inside these callbacks — just capture data and enqueue.

#pragma once

#include <unordered_map>

#include "SceneGraph/SceneGraphModels.h"

namespace Rook { class CSceneGraph; }

class CSceneGraphWatcher : public CRhinoEventWatcher
{
public:
    explicit CSceneGraphWatcher(Rook::CSceneGraph& owner);

    // CRhinoEventWatcher overrides — per-object events
    void OnAddObject(CRhinoDoc& doc, CRhinoObject& object) override;
    void OnDeleteObject(CRhinoDoc& doc, CRhinoObject& object) override;
    void OnUnDeleteObject(CRhinoDoc& doc, CRhinoObject& object) override;
    // OnReplaceObject is left out on purpose. Rhino always follows it with
    // OnDeleteObject for the old object and OnAddObject (OnUnDeleteObject during
    // undo and redo) for the new one, so capturing there measures every moved
    // object twice. When geometry is swapped in place the new object also has no
    // id yet at that point, which left a stray node under the nil id.
    void OnModifyObjectAttributes(CRhinoDoc& doc, CRhinoObject& object, const CRhinoObjectAttributes& oldAtts) override;

    // CRhinoEventWatcher overrides — document lifecycle
    void OnNewDocument(CRhinoDoc& doc) override;
    void OnBeginOpenDocument(CRhinoDoc& doc, const wchar_t* filename,
                             BOOL bMerge, BOOL bReference) override;
    void OnEndOpenDocument(CRhinoDoc& doc, const wchar_t* filename,
                           BOOL bMerge, BOOL bReference) override;
    void OnCloseDocument(CRhinoDoc& doc) override;
    void OnEndCommand(const CRhinoCommand& command,
                      const CRhinoCommandContext& context,
                      CRhinoCommand::result rc) override;
    void InstanceDefinitionTableEvent(
        CRhinoEventWatcher::idef_event event,
        const CRhinoInstanceDefinitionTable& idef_table,
        int idef_index,
        const ON_InstanceDefinition* old_settings) override;

    // Main-thread-only recovery helper invoked by CSceneGraph::Reconcile()
    // when no Rhino command is active, ensuring a cancelled/abnormal open
    // cannot permanently suppress watcher events for a document.
    void ClearStaleOpenDepth(unsigned int docSerialNumber);

    // Returns true if this object type should be tracked by the scene graph.
    // Filters out annotations, hatches, text dots, grips, etc.
    // Public so CaptureReconcileData can share the same allow-list.
    static bool IsTrackableType(ON::object_type type);

    // Returns true if this live CRhinoObject should be represented as a SceneGraph node.
    // Excludes instance-definition internal geometry, deleted/reference objects, and hidden/phantom objects.
    static bool IsTrackableObject(const CRhinoObject& obj);

private:

    // Capture lightweight data from a CRhinoObject into an ObjectEvent.
    static Rook::ObjectEvent CaptureEvent(CRhinoDoc& doc, CRhinoObject& object,
                                           Rook::ObjectEvent::Type eventType);

    Rook::CSceneGraph& m_owner;
    std::unordered_map<unsigned int, int> m_openDepthByDoc; // Main-thread-only per-doc nesting guard
};
