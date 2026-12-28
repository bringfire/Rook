// SceneGraphModels.h
//
// Plain-data structs for the scene graph system.
// No Rhino SDK pointers — safe to pass across thread boundaries.
// Mirrors C# SceneGraphModels.cs + ObjectEvent/ReconcileData.

#pragma once

#include <set>
#include <string>
#include <vector>
#include <array>
#include <unordered_map>
#include <optional>
#include <memory>

// ShapeMetrics struct and utilities — shared with BlocksHandler and others.
#include "Infrastructure/ShapeMetrics.h"

namespace Rook {

// ─── Scene Node ────────────────────────────────────────────────
// Represents a single Rhino object in the scene graph.

// ─── Bounded Tier-1 OBB & Topology Metrics ───────────────────────

// How a box was measured. The world box carries a method of ObjectBounds, or
// "sdk_block" for Rhino's own box of a block instance. The oriented box carries
// a method of ObjectBounds, "sample_points" (spans of points sampled from the
// geometry, which can be too small) or "world_box" (the world box again).
struct BoxQuality {
    std::string method;
    bool sampled = false;  // See ObjectBounds
    std::string issue;     // Why geometry may lie outside the box

    bool operator!=(const BoxQuality& other) const
    {
        return method != other.method || sampled != other.sampled || issue != other.issue;
    }
};

struct ObbMetrics {
    bool valid = false;
    BoxQuality quality;
    std::array<double, 3> extents{ 0.0, 0.0, 0.0 };       // (dMin, dMid, dMax) in model units
    std::array<double, 3> primaryAxis{ 0.0, 0.0, 1.0 };   // canonicalized (z >= 0, +x, +y)
    std::array<double, 3> normalAxis{ 0.0, 0.0, 1.0 };    // canonicalized (z >= 0, +x, +y)
    double pitchDeg = 0.0;        // [0, 90] angle between primaryAxis and WorldZ
    double normalPitchDeg = 0.0;  // [0, 90] angle between normalAxis and WorldZ
    double yawDeg = 0.0;          // [0, 180) plan azimuth of primaryAxis
    double volume = 0.0;          // dMin * dMid * dMax in model units^3
    // true if not every member of a block was seen: the traversal hit
    // kMaxIdefObjects or kMaxIdefDepth, or a member is missing
    bool idefTruncated = false;
};

struct TopologyMetrics {
    bool valid = false;
    bool isSolid = false;
    bool isClosed = false;
    bool isExtrusion = false;
    bool isSubD = false;
    bool isLocked = false;
    bool sampled = false;
    // true if not every member of a block was seen: the traversal hit
    // kMaxIdefObjects or kMaxIdefDepth, or a member is missing
    bool idefTruncated = false;
    int faceCount = 0;
    bool facePlanarityKnown = false;
    int planarFaceCount = 0;
    int curvedFaceCount = 0;
    double planarFaceRatio = 0.0;
    double curvedFaceRatio = 0.0;
};

struct SceneNode {
    // Identity
    std::string id;
    std::string name;
    std::string layer;
    std::string geometryType;

    // Bounding box (axis-aligned)
    std::array<double, 3> bboxMin{};
    std::array<double, 3> bboxMax{};
    BoxQuality bboxQuality;

    // Universal metrics
    ShapeMetrics metrics;
    ObbMetrics obb;
    TopologyMetrics topology;

    // Classification
    std::string shapeClass;
    std::string domainLabel;
    double classConfidence = 0;

    // Provenance
    std::string createdBy;
    std::string creationIntent;
    std::string creationCommand;
    int sessionSequence = 0;
};

// ─── Scene Edge ────────────────────────────────────────────────
// Directed spatial relationship between two nodes.

struct SceneEdge {
    std::string sourceId;
    std::string targetId;
    std::string relationship;  // "contains","supports","adjacent","near","intersects","above"
    double distance = 0;
    double overlap = 0;
    std::string direction;     // "above","below","north","south","east","west"
};

// ─── Classification Rules ──────────────────────────────────────

struct ClassificationRule {
    std::string label;
    std::string shapeClass;
    std::optional<double> minElongation, maxElongation;
    std::optional<double> minFlatness, maxFlatness;
    std::optional<double> maxThinness;
    std::optional<double> minHeight;
    std::optional<bool> mustBeVertical;
    std::optional<bool> mustBeHorizontal;
    int priority = 0;
};

struct DomainProfile {
    std::string name = "general";
    std::vector<ClassificationRule> rules;
};

// ─── Immutable Snapshot ────────────────────────────────────────
// Published atomically by the background thread.
// Readers grab a shared_ptr<const SceneGraphSnapshot> — never lock.

struct SceneGraphSnapshot {
    std::unordered_map<std::string, SceneNode> nodes;
    std::vector<SceneEdge> edges;
    std::unordered_map<std::string, std::vector<SceneEdge>> edgesByNode;
    int sequence = 0;
    std::unordered_map<std::string, int> classificationCounts;
    std::unordered_map<std::string, int> relationshipCounts;
    std::string profileName = "general";
    std::set<std::string> unmeasuredIds;  // Objects without a box: no node, or the node of an earlier state
};

// ─── Diff ──────────────────────────────────────────────────────
// Change record for incremental sync (since a given sequence number).

struct SceneGraphDiff {
    int currentSequence = 0;
    bool truncated = false;  // True when sinceSequence is older than available history
    std::vector<SceneNode> addedNodes;
    std::vector<std::string> removedNodeIds;
    std::vector<SceneNode> modifiedNodes;
    std::vector<SceneEdge> addedEdges;
    std::vector<SceneEdge> removedEdges;
};

// ─── Lightweight event data captured on main thread ────────────
// CRhinoEventWatcher callbacks enqueue these to the background thread.

struct ObjectEvent {
    enum class Type { Created, Modified, Deleted };
    Type type = Type::Created;
    std::string id;          // UUID string
    std::string name;
    std::string layerPath;
    std::string geometryType;
    std::array<double, 3> bboxMin{};
    std::array<double, 3> bboxMax{};
    bool bboxValid = false;
    BoxQuality bboxQuality;
    double unitScale = 1.0;
    ObbMetrics obb;
    TopologyMetrics topology;
};

// ─── Reconcile data (full scene snapshot from main thread) ─────

struct ReconcileData {
    std::vector<ObjectEvent> liveObjects;
    std::set<std::string> unmeasuredIds;  // See SceneGraphSnapshot
    double unitScale = 1.0;
};

} // namespace Rook
