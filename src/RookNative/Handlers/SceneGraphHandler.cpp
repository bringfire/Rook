// SceneGraphHandler.cpp
//
// HTTP endpoints for the scene graph spatial intelligence system.
// Most handlers are lock-free readers — they grab the immutable snapshot
// and serialize to JSON. Only reconcile (main-thread dispatch), overlay
// (conduit toggle) and the check of a named document need thread marshalling.

#include "stdafx.h"
#include "Handlers/SceneGraphHandler.h"
#include "RookServer.h"
#include "SceneGraph/SceneGraph.h"
#include "SceneGraph/SceneGraphConduit.h"
#include "SceneGraph/ExactAdjacencyService.h"
#include "SceneGraph/GeometryFeaturesService.h"
#include "SceneGraph/ExactAdjacencyTypes.h"   // broad-phase query types (CandidateQueryOptions)
#include "SceneGraph/OcctAdjacencyTypes.h"    // Rook::occt exact-adjacency result contract
#include "Threading/MainThreadDispatcher.h"
#include "Infrastructure/JsonHelpers.h"

#include <unordered_map>
#include <mutex>
#include <cmath>
#include <memory>
#include <vector>
#include <string>

using json = nlohmann::json;

namespace Rook {
namespace Handlers {

namespace ro = ::Rook::occt;   // OCCT exact-adjacency result contract (ODR-isolated; see OcctAdjacencyTypes.h)

// ================================================================
// JSON Serialization Helpers
// ================================================================

namespace {

// sampled and issue are left out when there is nothing to say.
void WriteQuality(json& j, const char* method, const char* sampled, const char* issue,
    const BoxQuality& quality)
{
    j[method] = quality.method;
    if (quality.sampled)
        j[sampled] = true;
    if (!quality.issue.empty())
        j[issue] = quality.issue;
}

// Objects of the document that have no box and so no current node.
json WriteUnmeasured(json j, const SceneGraphSnapshot& snapshot)
{
    if (snapshot.unmeasuredIds.empty())
        return j;
    j["unmeasuredCount"] = snapshot.unmeasuredIds.size();
    json ids = json::array();
    for (const std::string& id : snapshot.unmeasuredIds)
    {
        if (ids.size() == 20)
            break;
        ids.push_back(id);
    }
    j["unmeasuredIds"] = std::move(ids);
    return j;
}

json SerializeNodeCompact(const SceneNode& n)
{
    return {
        {"id", n.id},
        {"name", n.name},
        {"layer", n.layer},
        {"label", !n.domainLabel.empty() ? n.domainLabel : n.shapeClass},
        {"shapeClass", n.shapeClass},
        {"domainLabel", n.domainLabel}
    };
}

json SerializeNodeFull(const SceneNode& n)
{
    json j = {
        {"id", n.id},
        {"name", n.name},
        {"layer", n.layer},
        {"geometryType", n.geometryType},
        {"bboxMin", {n.bboxMin[0], n.bboxMin[1], n.bboxMin[2]}},
        {"bboxMax", {n.bboxMax[0], n.bboxMax[1], n.bboxMax[2]}},
        {"shapeClass", n.shapeClass},
        {"domainLabel", n.domainLabel},
        {"classConfidence", n.classConfidence},
        {"metrics", {
            {"maxDim", n.metrics.maxDim},
            {"midDim", n.metrics.midDim},
            {"minDim", n.metrics.minDim},
            {"elongation", n.metrics.elongation},
            {"flatness", n.metrics.flatness},
            {"thinness", n.metrics.thinness},
            {"centroidZ", n.metrics.centroidZ},
            {"baseZ", n.metrics.baseZ},
            {"topZ", n.metrics.topZ},
            {"primaryAxis", n.metrics.primaryAxis},
            {"thinAxis", n.metrics.thinAxis},
            {"isVertical", n.metrics.isVertical},
            {"isHorizontal", n.metrics.isHorizontal},
            {"volume", n.metrics.volume},
            {"floorArea", n.metrics.floorArea}
        }},
        {"createdBy", n.createdBy},
        {"creationIntent", n.creationIntent},
        {"creationCommand", n.creationCommand},
        {"sessionSequence", n.sessionSequence}
    };
    WriteQuality(j, "bboxMethod", "bboxSampled", "bboxIssue", n.bboxQuality);
    if (n.obb.valid)
    {
        j["obb"] = {
            {"valid", true},
            {"extents", {n.obb.extents[0], n.obb.extents[1], n.obb.extents[2]}},
            {"primaryAxis", {n.obb.primaryAxis[0], n.obb.primaryAxis[1], n.obb.primaryAxis[2]}},
            {"normalAxis", {n.obb.normalAxis[0], n.obb.normalAxis[1], n.obb.normalAxis[2]}},
            {"pitchDeg", n.obb.pitchDeg},
            {"normalPitchDeg", n.obb.normalPitchDeg},
            {"yawDeg", n.obb.yawDeg},
            {"volume", n.obb.volume},
            {"idefTruncated", n.obb.idefTruncated}
        };
        WriteQuality(j["obb"], "method", "sampled", "issue", n.obb.quality);
    }
    if (n.topology.valid)
    {
        j["topology"] = {
            {"valid", true},
            {"isSolid", n.topology.isSolid},
            {"isClosed", n.topology.isClosed},
            {"isExtrusion", n.topology.isExtrusion},
            {"isSubD", n.topology.isSubD},
            {"isLocked", n.topology.isLocked},
            {"sampled", n.topology.sampled},
            {"idefTruncated", n.topology.idefTruncated},
            {"faceCount", n.topology.faceCount},
            {"facePlanarityKnown", n.topology.facePlanarityKnown},
            {"planarFaceCount", n.topology.planarFaceCount},
            {"curvedFaceCount", n.topology.curvedFaceCount},
            {"planarFaceRatio", n.topology.planarFaceRatio},
            {"curvedFaceRatio", n.topology.curvedFaceRatio}
        };
    }
    return j;
}

json SerializeEdge(const SceneEdge& e)
{
    return {
        {"source", e.sourceId},
        {"target", e.targetId},
        {"rel", e.relationship},
        {"distance", e.distance}
    };
}

json SerializeEdgeFull(const SceneEdge& e)
{
    return {
        {"sourceId", e.sourceId},
        {"targetId", e.targetId},
        {"relationship", e.relationship},
        {"distance", e.distance},
        {"overlap", e.overlap},
        {"direction", e.direction}
    };
}

} // anonymous namespace

// ================================================================
// GET /scene/graph — Full/compact/summary snapshot
// ================================================================

void HandleSceneGraph(const httplib::Request& req, httplib::Response& res)
{
    auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
    if (!snapshot)
    {
        CRookServer::SendError(res, "Scene graph not initialized");
        return;
    }

    // depth param from query string or body
    std::string depth = "compact";
    if (req.has_param("depth"))
        depth = req.get_param_value("depth");
    else if (!req.body.empty())
    {
        try {
            auto body = json::parse(req.body);
            if (body.contains("depth") && body["depth"].is_string())
                depth = body["depth"].get<std::string>();
        } catch (...) {}
    }

    if (depth == "summary")
    {
        CRookServer::SendSuccess(res, WriteUnmeasured({
            {"nodeCount", snapshot->nodes.size()},
            {"edgeCount", snapshot->edges.size()},
            {"classifications", snapshot->classificationCounts},
            {"relationships", snapshot->relationshipCounts},
            {"sequence", snapshot->sequence}
        }, *snapshot));
    }
    else if (depth == "full")
    {
        json nodesArr = json::array();
        for (const auto& [id, node] : snapshot->nodes)
            nodesArr.push_back(SerializeNodeFull(node));

        json edgesArr = json::array();
        for (const auto& edge : snapshot->edges)
            edgesArr.push_back(SerializeEdgeFull(edge));

        CRookServer::SendSuccess(res, WriteUnmeasured({
            {"nodes", nodesArr},
            {"edges", edgesArr},
            {"profile", snapshot->profileName},
            {"sequence", snapshot->sequence}
        }, *snapshot));
    }
    else // compact (default)
    {
        json nodesArr = json::array();
        for (const auto& [id, node] : snapshot->nodes)
            nodesArr.push_back(SerializeNodeCompact(node));

        json edgesArr = json::array();
        for (const auto& edge : snapshot->edges)
            edgesArr.push_back(SerializeEdge(edge));

        CRookServer::SendSuccess(res, WriteUnmeasured({
            {"nodes", nodesArr},
            {"edges", edgesArr},
            {"sequence", snapshot->sequence}
        }, *snapshot));
    }
}

// ================================================================
// GET/POST /scene/graph/node — Single node + 1-hop neighborhood
// ================================================================

void HandleSceneGraphNode(const httplib::Request& req, httplib::Response& res)
{
    // Get node ID from query param or body
    std::string nodeId;
    if (req.has_param("id"))
        nodeId = req.get_param_value("id");
    else if (!req.body.empty())
    {
        try {
            auto body = json::parse(req.body);
            if (body.contains("id") && body["id"].is_string())
                nodeId = body["id"].get<std::string>();
        } catch (...) {}
    }

    if (nodeId.empty())
    {
        CRookServer::SendError(res, "Missing 'id' parameter");
        return;
    }

    auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
    if (!snapshot)
    {
        CRookServer::SendError(res, "Scene graph not initialized");
        return;
    }

    auto nodeIt = snapshot->nodes.find(nodeId);
    if (nodeIt == snapshot->nodes.end())
    {
        CRookServer::SendError(res, "Node '" + nodeId + "' not found in scene graph");
        return;
    }

    // Get edges for this node
    json edgesArr = json::array();
    auto edgeIt = snapshot->edgesByNode.find(nodeId);
    if (edgeIt != snapshot->edgesByNode.end())
    {
        for (const auto& edge : edgeIt->second)
            edgesArr.push_back(SerializeEdgeFull(edge));
    }

    // Get neighbors
    std::set<std::string> neighborIds;
    if (edgeIt != snapshot->edgesByNode.end())
    {
        for (const auto& edge : edgeIt->second)
        {
            if (edge.sourceId != nodeId) neighborIds.insert(edge.sourceId);
            if (edge.targetId != nodeId) neighborIds.insert(edge.targetId);
        }
    }

    json neighborsArr = json::array();
    for (const auto& nid : neighborIds)
    {
        auto nIt = snapshot->nodes.find(nid);
        if (nIt != snapshot->nodes.end())
            neighborsArr.push_back(SerializeNodeCompact(nIt->second));
    }

    // Summary (pass the already-acquired snapshot to avoid a second snapshot read)
    std::string summary = CSceneGraph::Instance().GetNodeSummary(nodeId, snapshot);

    CRookServer::SendSuccess(res, {
        {"node", SerializeNodeFull(nodeIt->second)},
        {"edges", edgesArr},
        {"neighbors", neighborsArr},
        {"summary", summary}
    });
}

// ================================================================
// POST /scene/graph/query — Filtered subgraph
// ================================================================

void HandleSceneGraphQuery(const httplib::Request& req, httplib::Response& res)
{
    auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
    if (!snapshot)
    {
        CRookServer::SendError(res, "Scene graph not initialized");
        return;
    }

    // Parse filter parameters
    std::string depth = "compact";
    std::vector<std::string> filterIds;
    std::vector<std::string> filterLayers;
    std::vector<std::string> filterRelTypes;
    std::vector<std::string> filterShapeClasses;
    std::array<double, 3> bboxMin{}, bboxMax{};
    bool hasBboxFilter = false;

    if (!req.body.empty())
    {
        try {
            auto body = json::parse(req.body);
            if (body.contains("depth") && body["depth"].is_string())
                depth = body["depth"].get<std::string>();
            if (body.contains("object_ids") && body["object_ids"].is_array())
                for (const auto& v : body["object_ids"])
                    if (v.is_string()) filterIds.push_back(v.get<std::string>());
            if (body.contains("layers") && body["layers"].is_array())
                for (const auto& v : body["layers"])
                    if (v.is_string()) filterLayers.push_back(v.get<std::string>());
            if (body.contains("relationship_types") && body["relationship_types"].is_array())
                for (const auto& v : body["relationship_types"])
                    if (v.is_string()) filterRelTypes.push_back(v.get<std::string>());
            if (body.contains("shape_classes") && body["shape_classes"].is_array())
                for (const auto& v : body["shape_classes"])
                    if (v.is_string()) filterShapeClasses.push_back(v.get<std::string>());
            if (body.contains("bbox") && body["bbox"].is_object())
            {
                auto& bb = body["bbox"];
                if (bb.contains("min") && bb["min"].is_array() && bb["min"].size() == 3 &&
                    bb.contains("max") && bb["max"].is_array() && bb["max"].size() == 3)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        bboxMin[i] = bb["min"][i].get<double>();
                        bboxMax[i] = bb["max"][i].get<double>();
                    }
                    hasBboxFilter = true;
                }
            }
        } catch (...) {}
    }

    // Convert filter lists to sets for O(1) lookup
    std::unordered_set<std::string> idSet(filterIds.begin(), filterIds.end());
    std::unordered_set<std::string> scSet(filterShapeClasses.begin(), filterShapeClasses.end());
    std::unordered_set<std::string> relSet(filterRelTypes.begin(), filterRelTypes.end());

    // Filter nodes
    std::vector<const SceneNode*> filteredNodes;
    for (const auto& [id, node] : snapshot->nodes)
    {
        // ID filter
        if (!idSet.empty() && idSet.find(id) == idSet.end())
            continue;

        // Layer filter (substring match, case-insensitive)
        if (!filterLayers.empty())
        {
            bool layerMatch = false;
            for (const auto& l : filterLayers)
            {
                // Case-insensitive substring search
                std::string nodeLower = node.layer;
                std::string filterLower = l;
                for (auto& c : nodeLower) c = static_cast<char>(tolower(static_cast<unsigned char>(c)));
                for (auto& c : filterLower) c = static_cast<char>(tolower(static_cast<unsigned char>(c)));
                if (nodeLower.find(filterLower) != std::string::npos)
                {
                    layerMatch = true;
                    break;
                }
            }
            if (!layerMatch) continue;
        }

        // Shape class filter (matches shapeClass or domainLabel)
        if (!scSet.empty())
        {
            if (scSet.find(node.shapeClass) == scSet.end() &&
                scSet.find(node.domainLabel) == scSet.end())
                continue;
        }

        // Bbox filter (AABB overlap test)
        if (hasBboxFilter)
        {
            if (node.bboxMax[0] < bboxMin[0] || node.bboxMin[0] > bboxMax[0] ||
                node.bboxMax[1] < bboxMin[1] || node.bboxMin[1] > bboxMax[1] ||
                node.bboxMax[2] < bboxMin[2] || node.bboxMin[2] > bboxMax[2])
                continue;
        }

        filteredNodes.push_back(&node);
    }

    // Collect filtered node IDs
    std::unordered_set<std::string> nodeIdSet;
    for (const auto* n : filteredNodes)
        nodeIdSet.insert(n->id);

    // Filter edges (at least one endpoint in filtered set)
    std::vector<const SceneEdge*> filteredEdges;
    for (const auto& edge : snapshot->edges)
    {
        if (nodeIdSet.find(edge.sourceId) == nodeIdSet.end() &&
            nodeIdSet.find(edge.targetId) == nodeIdSet.end())
            continue;

        // Relationship type filter
        if (!relSet.empty() && relSet.find(edge.relationship) == relSet.end())
            continue;

        filteredEdges.push_back(&edge);
    }

    // Serialize response
    if (depth == "summary")
    {
        // Classification breakdown
        std::unordered_map<std::string, int> counts;
        for (const auto* n : filteredNodes)
        {
            std::string key = !n->domainLabel.empty() ? n->domainLabel : n->shapeClass;
            counts[key]++;
        }

        CRookServer::SendSuccess(res, {
            {"nodeCount", filteredNodes.size()},
            {"edgeCount", filteredEdges.size()},
            {"classifications", counts},
            {"sequence", snapshot->sequence}
        });
    }
    else
    {
        json nodesArr = json::array();
        for (const auto* n : filteredNodes)
            nodesArr.push_back(depth == "full" ? SerializeNodeFull(*n) : SerializeNodeCompact(*n));

        json edgesArr = json::array();
        for (const auto* e : filteredEdges)
            edgesArr.push_back(SerializeEdge(*e));

        CRookServer::SendSuccess(res, {
            {"nodes", nodesArr},
            {"edges", edgesArr},
            {"sequence", snapshot->sequence}
        });
    }
}

// ================================================================
// GET /scene/graph/stats — Graph statistics
// ================================================================

void HandleSceneGraphStats(const httplib::Request& /*req*/, httplib::Response& res)
{
    auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
    if (!snapshot)
    {
        CRookServer::SendSuccess(res, {
            {"nodeCount", 0},
            {"edgeCount", 0},
            {"classifications", json::object()},
            {"relationships", json::object()},
            {"profile", "general"},
            {"sequence", 0}
        });
        return;
    }

    CRookServer::SendSuccess(res, WriteUnmeasured({
        {"nodeCount", snapshot->nodes.size()},
        {"edgeCount", snapshot->edges.size()},
        {"classifications", snapshot->classificationCounts},
        {"relationships", snapshot->relationshipCounts},
        {"profile", snapshot->profileName},
        {"sequence", snapshot->sequence}
    }, *snapshot));
}

// ================================================================
// POST /scene/graph/diff — Incremental changes since sequence N
// ================================================================

void HandleSceneGraphDiff(const httplib::Request& req, httplib::Response& res)
{
    int sinceSequence = 0;
    if (!req.body.empty())
    {
        try {
            auto body = json::parse(req.body);
            if (body.contains("since_sequence") && body["since_sequence"].is_number_integer())
                sinceSequence = body["since_sequence"].get<int>();
        } catch (...) {}
    }

    CSceneGraph::Instance().FlushPendingEvents();
    auto diff = CSceneGraph::Instance().GetDiff(sinceSequence);

    json addedArr = json::array();
    for (const auto& n : diff.addedNodes)
        addedArr.push_back(SerializeNodeCompact(n));

    json modifiedArr = json::array();
    for (const auto& n : diff.modifiedNodes)
        modifiedArr.push_back(SerializeNodeCompact(n));

    json addedEdgesArr = json::array();
    for (const auto& e : diff.addedEdges)
        addedEdgesArr.push_back(SerializeEdge(e));

    json removedEdgesArr = json::array();
    for (const auto& e : diff.removedEdges)
        removedEdgesArr.push_back(SerializeEdge(e));

    json result = {
        {"currentSequence", diff.currentSequence},
        {"addedNodes", addedArr},
        {"removedNodeIds", diff.removedNodeIds},
        {"modifiedNodes", modifiedArr},
        {"addedEdges", addedEdgesArr},
        {"removedEdges", removedEdgesArr}
    };
    if (diff.truncated)
        result["truncated"] = true;

    CRookServer::SendSuccess(res, result);
}

// ================================================================
// POST /scene/graph/reconcile — Force full-scene reconciliation
// ================================================================

void HandleSceneGraphReconcile(const httplib::Request& req, httplib::Response& res)
{
    const unsigned int docSn = ParseBodyAndDocSn(req).first;
    int changes = CSceneGraph::Instance().Reconcile(docSn);

    auto snapshot = CSceneGraph::Instance().ReadSnapshot();
    int nodeCount = snapshot ? static_cast<int>(snapshot->nodes.size()) : 0;
    int edgeCount = snapshot ? static_cast<int>(snapshot->edges.size()) : 0;
    int sequence = snapshot ? snapshot->sequence : 0;

    CRookServer::SendSuccess(res, {
        {"changes", changes},
        {"nodeCount", nodeCount},
        {"edgeCount", edgeCount},
        {"sequence", sequence}
    });
}

// ================================================================
// POST /scene/graph/classify — Force reclassification
// ================================================================

void HandleSceneGraphClassify(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::vector<std::string> objectIds;
    std::string profileName;
    if (body.contains("object_ids") && body["object_ids"].is_array())
        for (const auto& v : body["object_ids"])
            if (v.is_string()) objectIds.push_back(v.get<std::string>());
    if (body.contains("profile") && body["profile"].is_string())
        profileName = body["profile"].get<std::string>();

    // The work below never goes to the main thread, so without a named document
    // it stays possible while a command runs.
    if (docSn > 0)
    {
        CMainThreadDispatcher::Instance().Dispatch([docSn]() {
            ResolveActiveDoc(docSn, kSceneGraphNotUsed);
        }).get();
    }

    // Switch profile if requested
    if (!profileName.empty())
    {
        // Case-insensitive compare
        std::string lower = profileName;
        for (auto& c : lower) c = static_cast<char>(tolower(static_cast<unsigned char>(c)));

        if (lower == "architecture")
        {
            CSceneGraph::Instance().SetProfile(CSceneGraph::BuildArchitectureProfile());
        }
        else if (lower == "general")
        {
            CSceneGraph::Instance().SetProfile(CSceneGraph::BuildGeneralProfile());
        }
        else
        {
            CRookServer::SendError(res, "Unknown profile: " + profileName + ". Use general|architecture.");
            return;
        }
    }

    int count = CSceneGraph::Instance().Reclassify(objectIds.empty() ? nullptr : &objectIds);

    auto snapshot = CSceneGraph::Instance().ReadSnapshot();

    CRookServer::SendSuccess(res, {
        {"reclassified", count},
        {"profile", snapshot ? snapshot->profileName : "general"},
        {"classifications", snapshot ? snapshot->classificationCounts : json::object()}
    });
}

// ================================================================
// POST /scene/graph/overlay — Toggle viewport conduit
// ================================================================

void HandleSceneGraphOverlay(const httplib::Request& req, httplib::Response& res)
{
    bool hasEnabled = false;
    bool enabled = false;
    bool hasShowLabels = false;
    bool showLabels = false;
    bool hasShowEdges = false;
    bool showEdges = false;

    auto [docSn, body] = ParseBodyAndDocSn(req);
    if (body.contains("enabled") && body["enabled"].is_boolean())
    {
        hasEnabled = true;
        enabled = body["enabled"].get<bool>();
    }
    if (body.contains("show_labels") && body["show_labels"].is_boolean())
    {
        hasShowLabels = true;
        showLabels = body["show_labels"].get<bool>();
    }
    if (body.contains("show_edges") && body["show_edges"].is_boolean())
    {
        hasShowEdges = true;
        showEdges = body["show_edges"].get<bool>();
    }

    // Conduit operations must happen on the main thread
    struct OverlayResult {
        bool enabled = false;
        bool showLabels = true;
        bool showEdges = true;
        int nodeCount = 0;
        int edgeCount = 0;
    };

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, hasEnabled, enabled, hasShowLabels, showLabels, hasShowEdges, showEdges]() -> OverlayResult
        {
            if (docSn > 0)
                ResolveActiveDoc(docSn, kSceneGraphNotUsed);

            // Conduit owned by CSceneGraph — created on demand, torn down in Stop()
            auto* conduit = Rook::CSceneGraph::Instance().GetOrCreateConduit();

            if (hasShowLabels) conduit->ShowLabels = showLabels;
            if (hasShowEdges) conduit->ShowEdges = showEdges;

            if (hasEnabled)
            {
                if (enabled)
                    conduit->Enable();
                else
                    conduit->Disable();
            }
            else if (conduit->IsActive())
            {
                // No explicit toggle — just refresh
                conduit->RefreshSnapshot();
                CRhinoDoc* doc = RhinoApp().ActiveDoc();
                if (doc) doc->Redraw();
            }

            OverlayResult r;
            r.enabled = conduit->IsActive();
            r.showLabels = conduit->ShowLabels;
            r.showEdges = conduit->ShowEdges;

            auto snap = CSceneGraph::Instance().ReadSnapshot();
            if (snap)
            {
                r.nodeCount = static_cast<int>(snap->nodes.size());
                r.edgeCount = static_cast<int>(snap->edges.size());
            }
            return r;
        });
    auto result = future.get();

    CRookServer::SendSuccess(res, {
        {"enabled", result.enabled},
        {"showLabels", result.showLabels},
        {"showEdges", result.showEdges},
        {"nodeCount", result.nodeCount},
        {"edgeCount", result.edgeCount}
    });
}

// ================================================================
// POST /scene/graph/adjacency/exact — Exact OCCT/Brep adjacency (shared-face area)
//   + optional coarse decoration (live, never cached)
// ================================================================

void HandleSceneGraphExactAdjacency(const httplib::Request& req, httplib::Response& res)
{
    // 1) Parse body.
    auto [docSn, body] = ParseBodyAndDocSn(req);
    std::string objectId;
    CandidateQueryOptions opts;          // defaults: maxCandidates=64, tolerance=1e-3 (broad-phase)
    double fuzzMm = ro::kDefaultFuzzMm;  // OCCT coincidence fuzzy (mm); DISTINCT from opts.tolerance
    int budgetMs = ro::kDefaultBudgetMs; // wall-clock budget per probe (ms)
    bool includeCoarse = false;
    try {
        if (!body.contains("objectId") || !body["objectId"].is_string())
        {
            CRookServer::SendError(res, "Missing 'objectId' (string)");
            return;
        }
        objectId = body["objectId"].get<std::string>();
        if (body.contains("maxCandidates") && body["maxCandidates"].is_number_integer())
            opts.maxCandidates = body["maxCandidates"].get<int>();
        if (body.contains("tolerance") && body["tolerance"].is_number())
            opts.tolerance = body["tolerance"].get<double>();
        if (body.contains("fuzzMm") && body["fuzzMm"].is_number())
            fuzzMm = body["fuzzMm"].get<double>();
        if (body.contains("budgetMs"))
        {
            if (!body["budgetMs"].is_number_integer())
            {
                CRookServer::SendError(res, "Invalid 'budgetMs' (expected integer)");
                return;
            }
            const int64_t rawBudget = body["budgetMs"].get<int64_t>();
            budgetMs = static_cast<int>((std::max)(int64_t{10}, (std::min)(rawBudget, int64_t{ro::kMaxBudgetMs})));
        }
        if (body.contains("includeCoarse") && body["includeCoarse"].is_boolean())
            includeCoarse = body["includeCoarse"].get<bool>();
    } catch (const std::exception& e) {
        CRookServer::SendError(res, std::string("Invalid JSON body: ") + e.what());
        return;
    }

    // 2) Compute exact CORE (worker thread; safe to block).
    ro::ExactAdjacencyCore core = ExactAdjacencyService::Instance().Compute(docSn, objectId, opts, fuzzMm, budgetMs);

    // 3) Optional coarse decoration — AFTER compute, from the LIVE snapshot,
    //    NEVER cached. Look up the existing bbox relationship between objectId
    //    and each candidate from snapshot->edgesByNode[objectId].
    std::unordered_map<std::string, std::string> coarseByCandidate;  // candidateId -> relationship
    if (includeCoarse)
    {
        auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
        if (snapshot)
        {
            auto it = snapshot->edgesByNode.find(objectId);
            if (it != snapshot->edgesByNode.end())
            {
                for (const SceneEdge& e : it->second)
                {
                    const std::string& other = (e.sourceId == objectId) ? e.targetId : e.sourceId;
                    // First relationship found for a candidate wins (deterministic).
                    coarseByCandidate.emplace(other, e.relationship);
                }
            }
        }
    }

    // 4) Serialize per spec §9.
    json out;
    out["objectId"]         = core.objectId;
    out["graphSequence"]    = core.graphSequence;
    out["sourceCapability"] = ro::CapabilityToString(core.sourceCapability);
    out["lengthUnit"]       = core.lengthUnit;
    out["areaUnit"]         = core.areaUnit;

    json edgesJson = json::array();
    for (const ro::ExactEdge& e : core.edges)
    {
        json fps = json::array();
        for (const ro::FacePair& fp : e.facePairs)
        {
            fps.push_back({
                {"sourceFaceIndex",    fp.sourceFaceIndex},
                {"candidateFaceIndex", fp.candidateFaceIndex},
                {"sharedArea",         fp.sharedArea}
            });
        }
        edgesJson.push_back({
            {"targetId",     e.targetId},
            {"relationship", e.relationship},   // "adjacent_exact"
            {"sharedArea",   e.sharedArea},
            {"facePairs",    fps}
        });
    }
    out["edges"] = edgesJson;

    json candsJson = json::array();
    for (const ro::ExactCandidate& c : core.candidates)
    {
        json cj;
        cj["id"]         = c.id;
        cj["capability"] = ro::CapabilityToString(c.capability);
        if (includeCoarse)
        {
            auto cit = coarseByCandidate.find(c.id);
            if (cit != coarseByCandidate.end()) cj["coarseRelationship"] = cit->second;
            else                                cj["coarseRelationship"] = nullptr;
        }
        candsJson.push_back(std::move(cj));
    }
    out["candidates"]          = candsJson;
    out["capped"]              = core.capped;
    out["candidateCount"]      = core.candidateCount;
    out["candidateLimit"]      = core.candidateLimit;
    out["totalCandidateCount"] = core.totalCandidateCount;
    out["diagnostics"]         = core.diagnostics;

    CRookServer::SendSuccess(res, out);
}

// ================================================================
// POST /scene/graph/geometry/features — Bounded Tier-2 exact mass properties
// ================================================================

void HandleSceneGraphGeometryFeatures(const httplib::Request& req, httplib::Response& res)
{
    std::vector<std::string> objectIds;
    int maxObjects = GeometryFeaturesService::kMaxBatchObjects;
    json body;

    try
    {
        body = json::parse(req.body.empty() ? "{}" : req.body);
        if (!body.is_object() || !body.contains("objectIds") || !body["objectIds"].is_array())
        {
            CRookServer::SendError(res, "Missing or invalid 'objectIds' (array of UUID strings)");
            return;
        }
        for (const auto& item : body["objectIds"])
        {
            if (!item.is_string())
            {
                CRookServer::SendError(res, "'objectIds' must contain only UUID strings");
                return;
            }
            objectIds.push_back(item.get<std::string>());
        }
        if (body.contains("maxObjects"))
        {
            if (!body["maxObjects"].is_number_integer())
            {
                CRookServer::SendError(res, "'maxObjects' must be an integer");
                return;
            }
            maxObjects = body["maxObjects"].get<int>();
        }
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, std::string("Invalid JSON body: ") + ex.what());
        return;
    }

    StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
    const std::string liveGenId = CRookServer::Instance().HostGenerationId();

    try
    {
        GeometryFeaturesBatchResult result = GeometryFeaturesService::Instance().ComputeBatch(
            objectIds, maxObjects, strictReq, liveGenId);

        json itemsJson = json::array();
        for (const auto& item : result.items)
        {
            json ij = {
                {"objectId", item.objectId},
                {"geometryType", item.geometryType},
                {"isSolid", item.isSolid},
                {"isClosed", item.isClosed},
                {"status", item.status},
                {"hasVolume", item.hasVolume},
                {"trueVolume", item.hasVolume ? json(item.trueVolume) : json(nullptr)},
                {"hasArea", item.hasArea},
                {"trueArea", item.hasArea ? json(item.trueArea) : json(nullptr)},
                {"obbVolume", item.obbVolume},
                {"aabbVolume", item.aabbVolume},
                {"obbMethod", item.obbMethod},
                {"aabbMethod", item.aabbMethod},
                {"hasFillRatio", item.hasFillRatio},
                {"fillRatio", item.hasFillRatio ? json(item.fillRatio) : json(nullptr)},
                {"hasAabbFillRatio", item.hasAabbFillRatio},
                {"aabbFillRatio", item.hasAabbFillRatio ? json(item.aabbFillRatio) : json(nullptr)}
            };
            itemsJson.push_back(std::move(ij));
        }

        json out = {
            {"documentSerialNumber", result.documentSerialNumber},
            {"graphSequence", result.graphSequence},
            {"lengthUnit", result.lengthUnit},
            {"count", static_cast<int>(result.items.size())},
            {"items", std::move(itemsJson)}
        };
        CRookServer::SendSuccess(res, out);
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
