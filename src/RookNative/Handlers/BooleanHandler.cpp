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
#include <utility>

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

bool IsNear(const ON_Brep& brep, const ON_3dPoint& point, double distance)
{
    ON_COMPONENT_INDEX component;
    double s = 0.0;
    double t = 0.0;
    return RhinoBrepClosestPoint(brep, point, &component, &s, &t, nullptr, distance);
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
        if (box.IsPointIn(point) && IsNear(input, point, distance))
            return true;
    }
    return false;
}

// The points of 'edge' at which it is compared with something else.
std::vector<ON_3dPoint> PointsOn(const ON_BrepEdge& edge)
{
    std::vector<ON_3dPoint> points;
    for (double at : {0.0, 0.25, 0.5, 0.75, 1.0})
        points.push_back(edge.PointAt(edge.Domain().ParameterAt(at)));
    return points;
}

// The edge of 'input' that runs along 'edge', or -1. Both breps have the same
// vertices in the same order.
int SameEdge(const ON_BrepEdge& edge, const ON_Brep& input, double distance)
{
    // An edge that is no longer used has the index -1.
    if (edge.m_edge_index < 0 || edge.m_edge_index >= input.m_E.Count() ||
        edge.m_vi[0] < 0 || edge.m_vi[0] >= input.m_V.Count() ||
        edge.m_vi[1] < 0 || edge.m_vi[1] >= input.m_V.Count())
        return -1;
    const std::vector<ON_3dPoint> points = PointsOn(edge);
    const auto isSame = [&](int index)
    {
        if (index < 0 || index >= input.m_E.Count())
            return false;
        const ON_BrepEdge& other = input.m_E[index];
        if (!(other.m_vi[0] == edge.m_vi[0] && other.m_vi[1] == edge.m_vi[1]) &&
            !(other.m_vi[0] == edge.m_vi[1] && other.m_vi[1] == edge.m_vi[0]))
            return false;
        return std::all_of(points.begin(), points.end(), [&](const ON_3dPoint& point)
        {
            double t = 0.0;
            return other.GetClosestPoint(point, &t, distance) && other.PointAt(t).DistanceTo(point) <= distance;
        });
    };
    if (isSame(edge.m_edge_index))
        return edge.m_edge_index;
    const ON_SimpleArray<int>& atStart = input.m_V[edge.m_vi[0]].m_ei;
    const ON_SimpleArray<int>& atEnd = input.m_V[edge.m_vi[1]].m_ei;
    const ON_SimpleArray<int>& nearby = atStart.Count() <= atEnd.Count() ? atStart : atEnd;
    for (int i = 0; i < nearby.Count(); ++i)
    {
        if (isSame(nearby[i]))
            return nearby[i];
    }
    return -1;
}

// True if points inside 'face' lie on 'other'. The grid gets finer until it has
// a point inside. False if there is none: then nothing was compared.
bool IsSameSurface(const ON_BrepFace& face, const ON_BrepFace& other, double distance)
{
    const ON_BrepLoop* loop = face.OuterLoop();
    if (!loop)
        return false;
    const ON_BoundingBox& box = loop->m_pbox;
    bool compared = false;
    for (int count = 4; count <= 64 && !compared; count *= 4)
    {
        for (int i = 1; i <= count; ++i)
        {
            for (int j = 1; j <= count; ++j)
            {
                double s = box.m_min.x + i * (box.m_max.x - box.m_min.x) / (count + 1);
                double t = box.m_min.y + j * (box.m_max.y - box.m_min.y) / (count + 1);
                if (!RhinoIsPointOnFace(face, distance, false, s, t))
                    continue;
                compared = true;
                // A copy has the point at the same parameters. The search for
                // the closest point can miss it on a steep surface.
                const ON_3dPoint point = face.PointAt(s, t);
                if (other.PointAt(s, t).DistanceTo(point) <= distance)
                    continue;
                if (!other.GetClosestPoint(point, &s, &t, distance) ||
                    other.PointAt(s, t).DistanceTo(point) > distance)
                    return false;
            }
        }
    }
    return compared;
}

// True if 'piece' is 'input' as it was. The SDK returns an input that it left
// alone as an exact copy. The vertices keep their order; edges and faces may not.
bool IsUnchanged(const ON_Brep& piece, const ON_Brep& input, double tolerance)
{
    const double distance = 0.01 * tolerance;
    if (piece.m_V.Count() != input.m_V.Count() || piece.m_E.Count() != input.m_E.Count() ||
        piece.m_F.Count() != input.m_F.Count())
        return false;
    for (int i = 0; i < piece.m_V.Count(); ++i)
    {
        if (piece.m_V[i].Point().DistanceTo(input.m_V[i].Point()) > distance)
            return false;
    }
    std::vector<int> sameEdge;
    for (int i = 0; i < piece.m_E.Count(); ++i)
    {
        sameEdge.push_back(SameEdge(piece.m_E[i], input, distance));
        if (sameEdge.back() < 0)
            return false;
    }
    for (int i = 0; i < piece.m_F.Count(); ++i)
    {
        const ON_BrepFace& face = piece.m_F[i];
        const ON_BrepLoop* loop = face.OuterLoop();
        const ON_BrepEdge* edge = nullptr;
        for (int j = 0; loop && j < loop->TrimCount() && !edge; ++j)
            edge = loop->Trim(j) ? loop->Trim(j)->Edge() : nullptr;
        if (!edge || edge->m_edge_index < 0 || edge->m_edge_index >= piece.m_E.Count())
            return false;
        // The same face of the input is one of those at the same edge.
        const ON_BrepEdge& inputEdge = input.m_E[sameEdge[edge->m_edge_index]];
        bool found = false;
        for (int j = 0; j < inputEdge.TrimCount() && !found; ++j)
        {
            const ON_BrepTrim* trim = inputEdge.Trim(j);
            const ON_BrepFace* other = trim ? trim->Face() : nullptr;
            found = other && IsSameSurface(face, *other, distance);
        }
        if (!found)
            return false;
    }
    return true;
}

// True if all of 'inner' is in 'outer' or on its surface.
bool LiesIn(const ON_Brep& inner, const ON_Brep& outer, double tolerance)
{
    const bool isSolid = outer.IsSolid();
    for (int i = 0; i < inner.m_E.Count(); ++i)
    {
        for (const ON_3dPoint& point : PointsOn(inner.m_E[i]))
        {
            if (!(isSolid && RhinoIsPointInBrep(&outer, point, tolerance)) && !IsNear(outer, point, tolerance))
                return false;
        }
    }
    return true;
}

// Takes the inputs that did not take part out of a union, with the copies of
// them that the SDK returns. An input that comes back unchanged took part only
// if it took in another input that lies inside it.
void LeaveOutUnchanged(const std::vector<BooleanInput>& inputs, std::vector<size_t>& inReach,
                       BrepPieces& pieces, double tolerance)
{
    std::vector<size_t> joined;
    std::vector<std::pair<size_t, size_t>> unchanged; // input and its piece
    std::vector<bool> taken(pieces.size(), false);    // a piece is the copy of one input at most
    for (size_t index : inReach)
    {
        size_t piece = 0;
        while (piece < pieces.size() &&
               (taken[piece] || !IsUnchanged(*pieces[piece], *inputs[index].brep, tolerance)))
            ++piece;
        if (piece == pieces.size())
        {
            joined.push_back(index);
            continue;
        }
        taken[piece] = true;
        unchanged.emplace_back(index, piece);
    }

    const std::vector<size_t> changed = joined;
    for (const auto& [index, piece] : unchanged)
    {
        const ON_Brep& outer = *inputs[index].brep;
        const bool tookInAnother = std::any_of(changed.begin(), changed.end(),
            [&](size_t other) { return LiesIn(*inputs[other].brep, outer, tolerance); });
        if (tookInAnother)
            joined.push_back(index);
        else
            pieces[piece].reset();
    }
    pieces.erase(std::remove(pieces.begin(), pieces.end(), nullptr), pieces.end());
    std::sort(joined.begin(), joined.end());
    inReach = std::move(joined);
}

// True if some face of the pieces lies on 'tool': its whole border does.
bool LeftAFace(const ON_Brep& tool, const BrepPieces& pieces, double tolerance)
{
    const double distance = 2.0 * tolerance;
    const auto isOnTool = [&](const ON_BrepEdge& edge)
    {
        const std::vector<ON_3dPoint> points = PointsOn(edge);
        return std::all_of(points.begin(), points.end(),
            [&](const ON_3dPoint& point) { return IsNear(tool, point, distance); });
    };
    for (const auto& piece : pieces)
    {
        for (int i = 0; i < piece->m_F.Count(); ++i)
        {
            const ON_BrepFace& face = piece->m_F[i];
            bool hasEdge = false;
            bool isOn = true;
            for (int j = 0; j < face.LoopCount() && isOn; ++j)
            {
                const ON_BrepLoop* loop = face.Loop(j);
                for (int k = 0; loop && k < loop->TrimCount() && isOn; ++k)
                {
                    const ON_BrepTrim* trim = loop->Trim(k);
                    const ON_BrepEdge* edge = trim ? trim->Edge() : nullptr;
                    if (!edge) // the pole of a sphere
                        continue;
                    hasEdge = true;
                    isOn = isOnTool(*edge);
                }
            }
            if (hasEdge && isOn)
                return true;
        }
    }
    return false;
}

// True if this tool changed the result: it has some volume (or area) in common
// with the target. Touching at a corner, an edge or a face is not enough.
bool ToolTookPart(const std::vector<BooleanInput>& inputs, size_t index,
                  const BrepPieces& pieces, double tolerance)
{
    if (!ComputeBoolean("intersection", inputs, {0, index}, tolerance).empty())
        return true;
    // Rhino gives no intersection for a tool that lies entirely inside, and it
    // does not always cut such a tool out.
    const ON_Brep& target = *inputs[0].brep;
    const ON_Brep& tool = *inputs[index].brep;
    if (!target.IsSolid())
        return false;
    for (int i = 0; i < tool.m_V.Count(); ++i)
    {
        if (RhinoIsPointInBrep(&target, tool.m_V[i].Point(), tolerance, true))
            return LeftAFace(tool, pieces, tolerance);
    }
    return false;
}

// The inputs that the result replaces. A split keeps its cutters. A tool that
// did not take part stays too.
std::vector<const BooleanInput*> InputsUsedUp(const std::string& operation,
    const std::vector<BooleanInput>& inputs, const std::vector<size_t>& inReach,
    const BrepPieces& pieces, double tolerance)
{
    const bool isUnion = IEquals(operation, "union");
    const bool isSplit = IEquals(operation, "split");
    // With one tool there is a result only if that tool took part.
    const bool isOnlyTool = inReach.size() == 2;
    std::vector<const BooleanInput*> usedUp;
    for (size_t index : inReach)
    {
        if (isUnion || index == 0 ||
            (!isSplit && (isOnlyTool || ToolTookPart(inputs, index, pieces, tolerance))))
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
            LeaveOutUnchanged(inputs, inReach, pieces, tolerance);
        // Tools that only touch the target cut nothing.
        if (IEquals(operation, "difference") && pieces.size() == 1 &&
            IsUnchanged(*pieces.front(), *inputs[0].brep, tolerance))
            pieces.clear();

        WriteResult wr;
        if (pieces.empty())
        {
            wr.success = false;
            wr.data["error"] = "Boolean " + operation + " produced no results. Nothing was changed. "
                "The objects may not meet, may only touch, or one may lie entirely inside another, "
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
