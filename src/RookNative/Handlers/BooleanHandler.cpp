// BooleanHandler.cpp
//
// POST /boolean — Boolean union, difference, intersection, or split
//
// Uses the SDK boolean functions, not the scripted commands. Rhino remembers a
// command's DeleteInput option, so scripting one changes what the user's own
// next boolean does.

#include "stdafx.h"
#include "Handlers/BooleanHandler.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <algorithm>
#include <memory>

namespace Rook {
namespace Handlers {

namespace {

struct BooleanInput
{
    ON_UUID id = ON_nil_uuid;
    const CRhinoObject* object = nullptr;
    const ON_Brep* brep = nullptr;
    std::unique_ptr<ON_Brep> converted;  // the brep form of an extrusion
};

using BrepPieces = std::vector<std::unique_ptr<ON_Brep>>;

std::vector<BooleanInput> ReadInputs(CRhinoDoc* pDoc, const std::vector<ON_UUID>& ids)
{
    std::vector<BooleanInput> inputs;
    for (const auto& id : ids)
    {
        for (const auto& earlier : inputs)
        {
            if (ON_UuidCompare(earlier.id, id) == 0)
                throw std::invalid_argument("Object listed twice: " + UuidToString(id));
        }

        BooleanInput input;
        input.id = id;
        input.object = pDoc->LookupObject(id);
        if (!input.object || input.object->IsDeleted())
            throw std::invalid_argument("Object not found: " + UuidToString(id));

        const ON_Geometry* geometry = input.object->Geometry();
        input.brep = ON_Brep::Cast(geometry);
        if (const ON_Extrusion* extrusion = ON_Extrusion::Cast(geometry))
        {
            input.converted.reset(extrusion->BrepForm(nullptr));
            input.brep = input.converted.get();
        }
        if (!input.brep)
            throw std::invalid_argument("Object " + UuidToString(id) +
                " is not a Brep or Extrusion (type: " +
                ObjectTypeToString(input.object->ObjectType()) + ")");
        inputs.push_back(std::move(input));
    }
    return inputs;
}

bool BoxesMeet(const ON_Brep& a, const ON_Brep& b, double tolerance)
{
    const ON_BoundingBox boxA = a.BoundingBox();
    const ON_BoundingBox boxB = b.BoundingBox();
    for (int axis = 0; axis < 3; ++axis)
    {
        if (boxA.m_min[axis] > boxB.m_max[axis] + tolerance ||
            boxB.m_min[axis] > boxA.m_max[axis] + tolerance)
            return false;
    }
    return true;
}

// The inputs that can take part. Rhino's commands leave the others alone, but
// the SDK functions return copies of them.
std::vector<size_t> InputsInReach(const std::vector<BooleanInput>& inputs, bool isUnion, double tolerance)
{
    std::vector<size_t> inReach;
    for (size_t i = 0; i < inputs.size(); ++i)
    {
        for (size_t j = 0; j < inputs.size(); ++j)
        {
            // Apart from a union, only meeting the target counts.
            if (i == j || (!isUnion && i != 0 && j != 0))
                continue;
            if (BoxesMeet(*inputs[i].brep, *inputs[j].brep, tolerance))
            {
                inReach.push_back(i);
                break;
            }
        }
    }
    return inReach;
}

// Empty when the inputs do not meet or Rhino cannot compute the result.
BrepPieces ComputeBoolean(const std::string& operation, const std::vector<BooleanInput>& inputs,
                          const std::vector<size_t>& inReach, double tolerance)
{
    const bool isUnion = IEquals(operation, "union");
    ON_SimpleArray<const ON_Brep*> first;
    ON_SimpleArray<const ON_Brep*> second;
    for (size_t index : inReach)
        (isUnion || index == 0 ? first : second).Append(inputs[index].brep);

    // Non-manifold inputs are used too: left out, they would be missing from
    // the result without a word.
    const bool manifoldOnly = false;
    bool met = false;
    bool ok = false;
    ON_SimpleArray<ON_Brep*> output;
    ON_SimpleArray<int> inputIndexForOutput;
    if (isUnion)
        ok = RhinoBooleanUnion(first, tolerance, &met, output, manifoldOnly);
    else if (IEquals(operation, "difference"))
        ok = RhinoBooleanDifference(first, second, tolerance, &met, output, inputIndexForOutput, manifoldOnly);
    else if (IEquals(operation, "intersection"))
        ok = RhinoBooleanIntersection(first, second, tolerance, &met, output, manifoldOnly);
    else
    {
        ok = RhinoBooleanSplit(first, second, tolerance, output);
    }

    BrepPieces pieces;
    for (int i = 0; i < output.Count(); ++i)
    {
        std::unique_ptr<ON_Brep> piece(output[i]);
        // Where faces lie in one plane, a split also returns breps without any faces.
        if (piece && piece->m_F.Count() > 0)
            pieces.push_back(std::move(piece));
    }
    if (IEquals(operation, "split"))
        met = pieces.size() > 1;
    if (!ok || !met)
        pieces.clear();
    return pieces;
}

// True if part of 'piece' comes from 'input': the ends of every edge a boolean
// makes lie on both inputs that made it.
bool ShowsInput(const ON_Brep& piece, const ON_Brep& input, double distance)
{
    ON_BoundingBox box = input.BoundingBox();
    box.Expand(ON_3dVector(distance, distance, distance));
    for (int i = 0; i < piece.m_V.Count(); ++i)
    {
        const ON_3dPoint point = piece.m_V[i].Point();
        ON_COMPONENT_INDEX component;
        double s = 0.0;
        double t = 0.0;
        if (box.IsPointIn(point) &&
            RhinoBrepClosestPoint(input, point, &component, &s, &t, nullptr, distance))
            return true;
    }
    return false;
}

bool SurfacesMeet(const ON_Brep& a, const ON_Brep& b, double tolerance)
{
    ON_SimpleArray<ON_Curve*> curves;
    ON_3dPointArray points;
    RhinoIntersectBreps(a, b, tolerance, false, curves, &points);
    const bool meet = curves.Count() > 0 || points.Count() > 0;
    for (int i = 0; i < curves.Count(); ++i)
        delete curves[i];
    return meet;
}

// Takes the inputs that did not take part out of a union, with the copies of
// them that the SDK returns. Their boxes overlap that of another input, but
// they touch no other input and none lies inside them.
void LeaveOutUntouched(const std::vector<BooleanInput>& inputs, std::vector<size_t>& inReach,
                       BrepPieces& pieces, double tolerance)
{
    const auto touchesAnother = [&](size_t index)
    {
        return std::any_of(inReach.begin(), inReach.end(), [&](size_t other)
        {
            return other != index && BoxesMeet(*inputs[index].brep, *inputs[other].brep, tolerance) &&
                SurfacesMeet(*inputs[index].brep, *inputs[other].brep, tolerance);
        });
    };
    const auto copyOf = [&](size_t index)
    {
        const ON_Brep& input = *inputs[index].brep;
        const ON_BoundingBox box = input.BoundingBox();
        return std::find_if(pieces.begin(), pieces.end(), [&](const std::unique_ptr<ON_Brep>& piece)
        {
            const ON_BoundingBox pieceBox = piece->BoundingBox();
            return pieceBox.m_min.DistanceTo(box.m_min) <= 2.0 * tolerance &&
                pieceBox.m_max.DistanceTo(box.m_max) <= 2.0 * tolerance &&
                ShowsInput(*piece, input, 2.0 * tolerance);
        });
    };

    std::vector<size_t> joined;
    std::vector<size_t> copied;
    std::vector<ON_3dPoint> swallowed;
    for (size_t index : inReach)
    {
        const bool touches = touchesAnother(index);
        if (!touches && copyOf(index) != pieces.end())
        {
            copied.push_back(index);
            continue;
        }
        joined.push_back(index);
        // Touches nothing and is not in the result: it lies inside another input.
        if (!touches && inputs[index].brep->m_V.Count() > 0)
            swallowed.push_back(inputs[index].brep->m_V[0].Point());
    }
    for (size_t index : copied)
    {
        const bool holdsAnother = std::any_of(swallowed.begin(), swallowed.end(),
            [&](const ON_3dPoint& point) { return RhinoIsPointInBrep(inputs[index].brep, point, tolerance); });
        if (holdsAnother)
            joined.push_back(index);
        else
            pieces.erase(copyOf(index));
    }
    std::sort(joined.begin(), joined.end());
    inReach = std::move(joined);
}

// The inputs that the result replaces. A split keeps its cutters. A tool that
// did not touch the target stays too.
std::vector<const BooleanInput*> InputsUsedUp(const std::string& operation,
    const std::vector<BooleanInput>& inputs, const std::vector<size_t>& inReach,
    const BrepPieces& pieces, double tolerance)
{
    const bool isUnion = IEquals(operation, "union");
    const bool isSplit = IEquals(operation, "split");
    std::vector<const BooleanInput*> usedUp;
    for (size_t index : inReach)
    {
        bool isUsedUp = isUnion || index == 0;
        if (!isUsedUp && !isSplit)
        {
            for (const auto& piece : pieces)
                isUsedUp = isUsedUp || ShowsInput(*piece, *inputs[index].brep, tolerance);
            isUsedUp = isUsedUp || SurfacesMeet(*inputs[0].brep, *inputs[index].brep, tolerance);
        }
        if (isUsedUp)
            usedUp.push_back(&inputs[index]);
    }
    return usedUp;
}

// Adds the pieces and deletes what they replace. If either fails, everything
// is put back and this throws.
std::vector<ON_UUID> CommitBoolean(CRhinoDoc* pDoc, const std::string& operation,
    const std::vector<BooleanInput>& inputs, const std::vector<size_t>& inReach,
    const BrepPieces& pieces, const std::vector<const BooleanInput*>& toDelete, double tolerance)
{
    // The target gives its layer, name and other attributes to the result, as
    // in Rhino. Pieces of a union or intersection can come from other inputs.
    const bool fromTarget = IEquals(operation, "difference") || IEquals(operation, "split");

    UndoScope undo(pDoc, L"Boolean");
    std::vector<ON_UUID> added;
    std::vector<const CRhinoObject*> deleted;
    std::string failure;
    for (const auto& piece : pieces)
    {
        size_t source = inReach.front();
        for (size_t index : inReach)
        {
            if (fromTarget)
                break;
            if (ShowsInput(*piece, *inputs[index].brep, 2.0 * tolerance))
            {
                source = index;
                break;
            }
        }
        ON_3dmObjectAttributes attributes = inputs[source].object->Attributes();
        attributes.m_uuid = ON_nil_uuid;
        const CRhinoBrepObject* object = pDoc->AddBrepObject(*piece, &attributes);
        if (!object)
        {
            failure = "Rhino did not accept the result";
            break;
        }
        added.push_back(object->Attributes().m_uuid);
    }
    for (const BooleanInput* input : toDelete)
    {
        if (!failure.empty())
            break;
        if (pDoc->DeleteObject(CRhinoObjRef(input->object), true))
            deleted.push_back(input->object);
        else
            failure = "Rhino did not delete input " + UuidToString(input->id);
    }
    if (failure.empty())
        return added;

    bool restored = true;
    for (const CRhinoObject* object : deleted)
        restored = pDoc->UndeleteObject(object) && restored;
    for (const auto& id : added)
    {
        const CRhinoObject* object = pDoc->LookupObject(id);
        restored = object && pDoc->DeleteObject(CRhinoObjRef(object), true) && restored;
    }
    pDoc->Redraw();
    throw std::runtime_error("Boolean " + operation + " failed: " + failure + (restored
        ? ". The objects are as they were, but what was undone before can no longer be redone"
        : ". The document could NOT be fully restored. Check its objects before going on"));
}

} // namespace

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
        const double tolerance = pDoc->AbsoluteTolerance();
        const std::vector<BooleanInput> inputs = ReadInputs(pDoc, ids);

        const bool isUnion = IEquals(operation, "union");
        std::vector<size_t> inReach = InputsInReach(inputs, isUnion, tolerance);
        BrepPieces pieces;
        if (inReach.size() > 1)
            pieces = ComputeBoolean(operation, inputs, inReach, tolerance);
        if (isUnion && !pieces.empty())
            LeaveOutUntouched(inputs, inReach, pieces, tolerance);

        WriteResult wr;
        if (pieces.empty())
        {
            wr.success = false;
            wr.data["error"] = "Boolean " + operation + " produced no results. Nothing was changed. "
                "The surfaces may not meet (one object may lie entirely inside another), "
                "or an object may not be a valid solid.";
            wr.data["operation"] = operation;
            wr.data["inputCount"] = static_cast<int>(ids.size());
            return wr;
        }

        std::vector<const BooleanInput*> toDelete;
        if (!keepOriginals)
            toDelete = InputsUsedUp(operation, inputs, inReach, pieces, tolerance);
        for (const BooleanInput* input : toDelete)
        {
            if (!input->object->IsNormal() || input->object->IsReference())
                throw std::invalid_argument("Cannot delete input " + UuidToString(input->id) +
                    ": it is locked, hidden, on a locked or hidden layer, or reference geometry. "
                    "Nothing was changed. Unlock or show it, or send deleteInputs: false.");
        }

        const std::vector<ON_UUID> newIds =
            CommitBoolean(pDoc, operation, inputs, inReach, pieces, toDelete, tolerance);

        nlohmann::json resultIds = nlohmann::json::array();
        for (const auto& uuid : newIds)
            resultIds.push_back(UuidToString(uuid));

        // Read from the document which inputs are still there.
        nlohmann::json remainingInputIds = nlohmann::json::array();
        for (const auto& uuid : ids)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (obj && !obj->IsDeleted())
                remainingInputIds.push_back(UuidToString(uuid));
        }

        wr.success = true;
        wr.data["operation"] = operation;
        wr.data["resultCount"] = static_cast<int>(newIds.size());
        wr.data["resultIds"] = std::move(resultIds);
        wr.data["deletedOriginals"] = remainingInputIds.size() < ids.size();
        wr.data["remainingInputIds"] = std::move(remainingInputIds);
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
