// DocumentHandler.cpp
//
// GET /document — returns document metadata.

#include "stdafx.h"
#include "Handlers/DocumentHandler.h"
#include "Models/Snapshots.h"
#include "Models/DocumentHelpers.h"
#include "Infrastructure/JsonHelpers.h"
#include "Serialization/RhinoSerializer.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

namespace Rook {
namespace Handlers {

void HandleDocument(const httplib::Request& req, httplib::Response& res)
{
    const StrictDocRequest strictReq = ParseStrictDocRequest(req);
    const std::string liveGenId = CRookServer::Instance().HostGenerationId();

    auto future = CMainThreadDispatcher::Instance().Dispatch([strictReq, liveGenId]() -> DocumentSnapshot
    {
        CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId, false, true);

        DocumentSnapshot snap;
        snap.documentSerialNumber = pDoc->RuntimeSerialNumber();
        snap.hostGenerationId = liveGenId;

        // Name — use the title, fall back to "Untitled"
        ON_wString title = pDoc->GetTitle();
        snap.name = WideToUtf8(title);
        if (snap.name.empty())
            snap.name = "Untitled";

        snap.path = WideToUtf8(pDoc->GetPathName());

        // Unit system
        const ON_3dmUnitsAndTolerances& ut = pDoc->Properties().ModelUnitsAndTolerances();
        ON_wString unitName = ut.m_unit_system.ToString();
        snap.units = WideToUtf8(unitName);

        snap.tolerance = ut.m_absolute_tolerance;
        // Rhino stores angle tolerance in radians; C# returns degrees
        snap.angleTolerance = RoundTo(ut.m_angle_tolerance * (180.0 / ON_PI), 2);

        // Object count: every undeleted object, including hidden objects,
        // lights and objects on turned-off layers. unlistedObjectCount is the
        // part of it that GET /objects leaves out unless includeUnlisted is
        // passed.
        {
            const ObjectCounts counts = CountObjects(pDoc);
            snap.objectCount = counts.all;
            snap.unlistedObjectCount = counts.Unlisted();
        }

        // Layer count (excluding deleted)
        int layerCount = 0;
        for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
        {
            if (!pDoc->m_layer_table[i].IsDeleted())
                ++layerCount;
        }
        snap.layerCount = layerCount;

        // Active layer
        int curIdx = pDoc->m_layer_table.CurrentLayerIndex();
        if (curIdx >= 0 && curIdx < pDoc->m_layer_table.LayerCount())
        {
            ON_wString layerPath;
            pDoc->m_layer_table.GetLayerPathName(curIdx, layerPath);
            snap.activeLayer = WideToUtf8(layerPath);
        }
        else
        {
            snap.activeLayer = "Default";
        }

        snap.modified = pDoc->IsModified();

        return snap;
    });

    try
    {
        auto snapshot = future.get();
        CRookServer::SendSuccess(res, Serializer::SerializeDocument(snapshot));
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
