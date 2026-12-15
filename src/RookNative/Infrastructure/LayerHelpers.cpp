// LayerHelpers.cpp
//
// Shared layer resolution utilities.

#include "stdafx.h"
#include "Infrastructure/LayerHelpers.h"
#include "Infrastructure/JsonHelpers.h"

#include <algorithm>
#include <cctype>
#include <stdexcept>

namespace Rook {
namespace Infrastructure {

static constexpr const char* kLayerPathSeparator = "::";

static std::string SummarizeLayerMatches(CRhinoDoc* pDoc, const std::vector<int>& matches)
{
    std::string summary;
    constexpr size_t kPreviewCount = 3;

    for (size_t i = 0; i < matches.size() && i < kPreviewCount; ++i)
    {
        if (!summary.empty())
            summary += ", ";
        summary += "'" + GetLayerFullPath(pDoc, matches[i]) + "'";
    }

    if (matches.size() > kPreviewCount)
        summary += ", ...";

    return summary;
}

std::string GetLayerFullPath(CRhinoDoc* pDoc, int layerIndex)
{
    ON_wString fullPath;
    pDoc->m_layer_table.GetLayerPathName(layerIndex, fullPath);
    return WideToUtf8(fullPath);
}

std::string JoinLayerPath(const std::string& parentPath, const std::string& name)
{
    if (parentPath.empty())
        return name;
    return parentPath + kLayerPathSeparator + name;
}

bool ContainsPathSeparator(const std::string& value)
{
    return value.find(kLayerPathSeparator) != std::string::npos;
}

int FindLayerIndexByFullPath(CRhinoDoc* pDoc, const std::string& fullPath)
{
    ON_wString wPath = Utf8ToWide(fullPath);
    const int idx = pDoc->m_layer_table.FindLayerFromFullPathName(
        static_cast<const wchar_t*>(wPath), -1);
    if (idx >= 0 && !pDoc->m_layer_table[idx].IsDeleted())
        return idx;
    return -1;
}

bool LayerExistsByFullPath(CRhinoDoc* pDoc, const std::string& fullPath)
{
    return FindLayerIndexByFullPath(pDoc, fullPath) >= 0;
}

std::vector<int> CollectLayerWithDescendants(CRhinoDoc* pDoc, int layerIndex)
{
    std::vector<int> result;
    result.push_back(layerIndex);

    const int layerCount = pDoc->m_layer_table.LayerCount();
    // Breadth-first over parent ids. `result` doubles as the work queue, so a
    // layer is visited once and a malformed parent cycle cannot loop forever.
    for (size_t next = 0; next < result.size(); ++next)
    {
        const ON_UUID parentId = pDoc->m_layer_table[result[next]].Id();
        for (int i = 0; i < layerCount; ++i)
        {
            const CRhinoLayer& layer = pDoc->m_layer_table[i];
            if (layer.IsDeleted())
                continue;
            if (ON_UuidCompare(layer.ParentLayerId(), parentId) != 0)
                continue;
            if (std::find(result.begin(), result.end(), i) == result.end())
                result.push_back(i);
        }
    }

    return result;
}

void ValidateNewLayerName(const std::string& name)
{
    if (name.empty())
        throw std::invalid_argument("Layer name cannot be empty");

    if (ContainsPathSeparator(name))
    {
        throw std::invalid_argument(
            "Layer name cannot contain '::'. Use the 'parent' field or "
            "the batch layer API to define hierarchy.");
    }
}

bool TryResolveLayerRef(
    CRhinoDoc* pDoc,
    const std::string& value,
    const char* fieldName,
    ResolvedLayerRef& outRef,
    std::string& outError,
    bool& outNotFound)
{
    outNotFound = false;
    outError.clear();

    if (value.empty())
    {
        outError = std::string("'") + fieldName + "' cannot be empty";
        return false;
    }

    ON_wString wValue = Utf8ToWide(value);
    const int exactIdx = pDoc->m_layer_table.FindLayerFromFullPathName(
        static_cast<const wchar_t*>(wValue), -1);
    if (exactIdx >= 0 && !pDoc->m_layer_table[exactIdx].IsDeleted())
    {
        outRef = { exactIdx, GetLayerFullPath(pDoc, exactIdx) };
        return true;
    }

    std::vector<int> leafMatches;
    for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[i];
        if (layer.IsDeleted())
            continue;
        if (layer.Name().CompareNoCase(wValue) == 0)
            leafMatches.push_back(i);
    }

    if (leafMatches.empty())
    {
        outNotFound = true;
        outError = std::string("Layer '") + value + "' not found";
        return false;
    }

    if (leafMatches.size() > 1)
    {
        outError = std::string("'") + fieldName + "' value '" + value +
            "' is ambiguous; use the full layer path. Matches: " +
            SummarizeLayerMatches(pDoc, leafMatches);
        return false;
    }

    outRef = { leafMatches.front(), GetLayerFullPath(pDoc, leafMatches.front()) };
    return true;
}

ResolvedLayerRef ResolveLayerRef(CRhinoDoc* pDoc, const std::string& value, const char* fieldName)
{
    ResolvedLayerRef resolved;
    std::string err;
    bool notFound = false;
    if (!TryResolveLayerRef(pDoc, value, fieldName, resolved, err, notFound))
        throw std::invalid_argument(err);
    return resolved;
}

} // namespace Infrastructure
} // namespace Rook
