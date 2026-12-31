// BooleanHandler.cpp
//
// POST /boolean — Boolean union, difference, intersection, or split
//
// Uses RunScript with ObjectDiffTracker to capture results.
// This is more reliable than direct C++ SDK boolean functions, which
// have tricky memory ownership and uncertain signatures across SDK versions.

#include "stdafx.h"
#include "Handlers/BooleanHandler.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Infrastructure/ObjectDiffTracker.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

namespace Rook {
namespace Handlers {

// ─── POST /boolean ──────────────────────────────────────────────────

void HandleBoolean(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("operation") || !body["operation"].is_string())
    {
        CRookServer::SendError(res, "Missing 'operation' field (union|difference|intersection|split)");
        return;
    }
    // {targetId, toolIds} is the documented form for difference. It means the
    // same as 'ids' with the target first.
    if (!body.contains("ids") && body.contains("targetId"))
    {
        nlohmann::json ordered = nlohmann::json::array({body["targetId"]});
        if (body.contains("toolIds") && body["toolIds"].is_array())
        {
            for (const auto& toolId : body["toolIds"])
                ordered.push_back(toolId);
        }
        body["ids"] = std::move(ordered);
    }
    if (!body.contains("ids") || !body["ids"].is_array() || body["ids"].size() < 2)
    {
        CRookServer::SendError(res, "Need at least 2 object IDs: 'ids' with the target first, "
            "or 'targetId' plus a non-empty 'toolIds'");
        return;
    }

    std::string operation = body["operation"].get<std::string>();
    std::vector<ON_UUID> ids;
    try { ids = ParseUuids(body, "ids"); }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    // 'deleteInputs' (default true) is the documented field. 'keepOriginals' is
    // its older inverse and still accepted.
    for (const char* field : {"deleteInputs", "keepOriginals"})
    {
        if (body.contains(field) && !body[field].is_boolean())
        {
            CRookServer::SendError(res, std::string("'") + field + "' must be true or false");
            return;
        }
    }
    bool keepOriginals = body.value("keepOriginals", false);
    if (body.contains("deleteInputs"))
    {
        const bool deleteInputs = body["deleteInputs"].get<bool>();
        if (body.contains("keepOriginals") && keepOriginals == deleteInputs)
        {
            CRookServer::SendError(res, "'deleteInputs' and 'keepOriginals' contradict each other. "
                "Send only 'deleteInputs'.");
            return;
        }
        keepOriginals = !deleteInputs;
    }

    // Validate operation name
    if (!IEquals(operation, "union") && !IEquals(operation, "difference") &&
        !IEquals(operation, "intersection") && !IEquals(operation, "split"))
    {
        CRookServer::SendError(res, "Unknown operation '" + operation +
            "'. Use: union, difference, intersection, split");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, operation, ids = std::move(ids), keepOriginals]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Boolean");

        // Validate all objects exist and are brep-like
        for (const auto& uuid : ids)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj)
                throw std::invalid_argument("Object not found: " + UuidToString(uuid));

            const ON_Geometry* geom = obj->Geometry();
            if (!ON_Brep::Cast(geom) && !ON_Extrusion::Cast(geom))
                throw std::invalid_argument("Object " + UuidToString(uuid) +
                    " is not a Brep or Extrusion (type: " + ObjectTypeToString(obj->ObjectType()) + ")");
        }

        // Deselect all
        CRhinoObjectIterator clearIt(*pDoc,
            CRhinoObjectIterator::normal_or_locked_objects,
            CRhinoObjectIterator::active_objects);
        for (const CRhinoObject* obj = clearIt.First(); obj; obj = clearIt.Next())
            const_cast<CRhinoObject*>(obj)->Select(false);

        // To keep the inputs, run the command on copies. Rhino remembers its
        // DeleteInput option between runs, so passing _No would also change
        // what the user's own next boolean does.
        std::vector<ON_UUID> operands = ids;
        auto deleteCopies = [&]()
        {
            if (!keepOriginals)
                return;
            for (const auto& uuid : operands)
            {
                const CRhinoObject* copy = pDoc->LookupObject(uuid);
                if (copy && !copy->IsDeleted())
                    pDoc->DeleteObject(CRhinoObjRef(copy));
            }
        };
        if (keepOriginals)
        {
            operands.clear();
            for (const auto& uuid : ids)
            {
                const CRhinoObject* copy = pDoc->TransformObject(
                    pDoc->LookupObject(uuid), ON_Xform::IdentityTransformation, true, false, false);
                if (!copy)
                {
                    deleteCopies();
                    throw std::runtime_error("Could not copy object " + UuidToString(uuid) +
                        " to keep the original. It may be locked or on a locked layer. "
                        "Nothing was changed.");
                }
                operands.push_back(copy->Attributes().m_uuid);
            }
        }

        // Build the boolean command string. DeleteInput is always given, because
        // the remembered value may be No.
        // Union takes a single set. Difference, intersection, and split take two:
        //   Set 1 = target (first), Set 2 = cutters (the rest).
        //   Keep everything deselected and pass explicit _SelId prompts
        //   so Set 1 and Set 2 are delimited unambiguously.
        const bool isUnion = IEquals(operation, "union");
        ON_wString command;
        if (isUnion)
            command = L"_-BooleanUnion _DeleteInput=_Yes";
        else if (IEquals(operation, "difference"))
            command = L"_-BooleanDifference _DeleteInput=_Yes _DeleteCutters=_Yes";
        else if (IEquals(operation, "intersection"))
            command = L"_-BooleanIntersection _DeleteInput=_Yes";
        else if (IEquals(operation, "split"))
            command = L"_-BooleanSplit _DeleteInput=_Yes";

        for (size_t i = 0; i < operands.size(); ++i)
        {
            command += L" _SelId ";
            command += Utf8ToWide(UuidToString(operands[i]));
            if (i == 0 && !isUnion)
                command += L" _Enter";
        }
        command += L" _Enter";

        // Track new objects
        ObjectDiffTracker tracker(pDoc);

        RhinoApp().RunScript(pDoc->RuntimeSerialNumber(),
            static_cast<const wchar_t*>(command), 0);

        std::vector<ON_UUID> newIds = tracker.GetNewObjects();
        deleteCopies();

        // Read from the document whether originals were deleted
        bool deletedOriginals = false;
        for (const auto& uuid : ids)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj || obj->IsDeleted())
            {
                deletedOriginals = true;
                break;
            }
        }

        WriteResult wr;
        if (newIds.empty() && !deletedOriginals)
        {
            wr.success = false;
            wr.data["error"] = "Boolean " + operation + " produced no results. "
                "Objects may not overlap or may not be valid solids.";
            wr.data["operation"] = operation;
            wr.data["inputCount"] = static_cast<int>(ids.size());
            return wr;
        }

        nlohmann::json resultIds = nlohmann::json::array();
        for (const auto& uuid : newIds)
            resultIds.push_back(UuidToString(uuid));

        wr.success = true;
        wr.data["operation"] = operation;
        wr.data["resultCount"] = static_cast<int>(newIds.size());
        wr.data["resultIds"] = std::move(resultIds);
        wr.data["deletedOriginals"] = deletedOriginals;
        wr.data["inputCount"] = static_cast<int>(ids.size());

        pDoc->Redraw();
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
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

} // namespace Handlers
} // namespace Rook
