// CombinedBounds.h
//
// Reads the boxes of several objects for one request and keeps what is known
// about them together: their union, and which objects have no exact box or
// could not be read at all. A route that combines boxes, or acts on them, takes
// this rather than a bare box, so that it can say what the box is worth.

#pragma once

#include "Models/DocumentHelpers.h"
#include "Models/ObjectBounds.h"

#include <nlohmann/json.hpp>

#include <string>

namespace Rook {

// How a box was read, for any response that carries one box. bboxSampled and
// bboxIssue are left out when there is nothing to say.
inline void WriteBoundsQuality(nlohmann::json& data, const ObjectBounds& bounds)
{
    data["bboxMethod"] = bounds.method;
    if (bounds.sampled)
        data["bboxSampled"] = true;
    if (!bounds.incomplete.empty())
        data["bboxIssue"] = bounds.incomplete;
}

enum class EmptyBlocks
{
    Ignore,  // Leaves nothing out of a union
    List     // Could not be tested, where objects are tested one by one
};

class CombinedBounds
{
public:
    // Pass a frame to combine boxes along other axes; see ReadObjectBounds. It
    // has to outlive this object.
    explicit CombinedBounds(const ON_Xform* frame = nullptr) : m_frame(frame) {}

    ObjectBounds Add(const CRhinoObject& obj, EmptyBlocks empty = EmptyBlocks::Ignore)
    {
        const ObjectBounds bounds = ReadObjectBounds(&obj, BlockBounds::Tight, &m_work, m_frame);
        if (bounds.box.IsValid())
            m_box.Union(bounds.box);
        m_sampled = m_sampled || bounds.sampled;
        if (!bounds.tight && (!bounds.empty || empty == EmptyBlocks::List))
        {
            nlohmann::json entry = { {"id", UuidToString(obj.Attributes().m_uuid)} };
            WriteBoundsQuality(entry, bounds);
            List(std::move(entry));
        }
        return bounds;
    }

    // A definition slot that holds no object, or an object without geometry.
    void AddMissing(int index, const CRhinoObject* obj)
    {
        List({
            {"id", obj ? nlohmann::json(UuidToString(obj->Attributes().m_uuid)) : nlohmann::json(nullptr)},
            {"index", index}, {"bboxMethod", "missing"} });
    }

    const ON_BoundingBox& Box() const { return m_box; }  // Check IsValid()

    // Some object had a loose box, an incomplete one or none, or was missing.
    // Sampled boxes are not counted: ordinary curved parts have them.
    bool Inexact() const { return m_count > 0; }

    // Adds nothing when every box was exact.
    void WriteTo(nlohmann::json& data) const
    {
        if (m_sampled)
            data["bboxSampled"] = true;
        if (!Inexact())
            return;
        data["bboxInexactCount"] = m_count;
        data["bboxInexactObjects"] = m_objects;
    }

    // "2 object(s) have no exact bounding box: <id> (loose_fallback), ..."
    std::string Describe() const
    {
        std::string text = std::to_string(m_count) + " object(s) have no exact bounding box: ";
        for (size_t i = 0; i < m_objects.size(); ++i)
        {
            const nlohmann::json& entry = m_objects[i];
            text += (i ? ", " : "") +
                (entry["id"].is_null() ? "index " + std::to_string(entry["index"].get<int>())
                                       : entry["id"].get<std::string>()) +
                " (" + entry["bboxMethod"].get<std::string>() +
                (entry.contains("bboxIssue") ? ": " + entry["bboxIssue"].get<std::string>() : "") + ")";
        }
        if (m_count > static_cast<int>(m_objects.size()))
            text += ", ...";
        return text;
    }

private:
    static constexpr size_t kMaxListed = 20;

    void List(nlohmann::json entry)
    {
        ++m_count;
        if (m_objects.size() < kMaxListed)
            m_objects.push_back(std::move(entry));
    }

    const ON_Xform* m_frame;
    BoundsWork m_work;
    ON_BoundingBox m_box;
    bool m_sampled = false;
    int m_count = 0;
    nlohmann::json m_objects = nlohmann::json::array();
};

} // namespace Rook
