// InexactBounds.h
//
// Lists the objects whose box from ReadObjectBounds does not fit their visible
// geometry, and the definition members that could not be read at all, so that a
// route which combines or acts on boxes can say so.

#pragma once

#include "Models/DocumentHelpers.h"
#include "Models/ObjectBounds.h"

#include <nlohmann/json.hpp>

#include <string>

namespace Rook {

class InexactBounds
{
public:
    void Note(const CRhinoObject& obj, const ObjectBounds& bounds)
    {
        if (bounds.tight || bounds.empty)
            return;
        ++m_count;
        if (m_objects.size() < kMaxListed)
            m_objects.push_back({ {"id", UuidToString(obj.Attributes().m_uuid)}, {"bboxMethod", bounds.method} });
    }

    // A definition slot that holds no object, or an object without geometry.
    void NoteMissing(int index, const CRhinoObject* obj)
    {
        ++m_count;
        if (m_objects.size() < kMaxListed)
            m_objects.push_back({
                {"id", obj ? nlohmann::json(UuidToString(obj->Attributes().m_uuid)) : nlohmann::json(nullptr)},
                {"index", index}, {"bboxMethod", "missing"} });
    }

    bool Any() const { return m_count > 0; }

    // Adds nothing when every box was exact.
    void WriteTo(nlohmann::json& data) const
    {
        if (!Any())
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
            const nlohmann::json& id = m_objects[i]["id"];
            text += (i ? ", " : "") +
                (id.is_null() ? "index " + std::to_string(m_objects[i]["index"].get<int>())
                              : id.get<std::string>()) +
                " (" + m_objects[i]["bboxMethod"].get<std::string>() + ")";
        }
        if (m_count > static_cast<int>(m_objects.size()))
            text += ", ...";
        return text;
    }

private:
    static constexpr size_t kMaxListed = 20;
    int m_count = 0;
    nlohmann::json m_objects = nlohmann::json::array();
};

} // namespace Rook
