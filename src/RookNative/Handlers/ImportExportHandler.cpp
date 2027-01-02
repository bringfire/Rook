// ImportExportHandler.cpp
//
// POST /import — Import geometry from file
// POST /export — Export geometry to file

#include "stdafx.h"
#include "Handlers/ImportExportHandler.h"
#include "Handlers/CreateHandler.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Infrastructure/LayerHelpers.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Infrastructure/PathValidation.h"
#include "Infrastructure/ObjectDiffTracker.h"
#include "Models/CombinedBounds.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <memory>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <fcntl.h>
#include <filesystem>
#include <io.h>
#include <map>
#include <memory>
#include <set>
#include <sstream>
#include <stdexcept>
#include <unordered_set>
#include <vector>
namespace fs = std::filesystem;

namespace Rook {
namespace Handlers {

// ─── Helpers ────────────────────────────────────────────────────────

static std::string GetExtension(const std::string& path)
{
    auto ext = fs::path(path).extension().string();
    // lowercase
    for (auto& c : ext)
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return ext; // includes the dot: ".3dm", ".obj", etc.
}

static nlohmann::json StructuredFailure(
    const std::string& code,
    const std::string& message,
    bool retryable,
    const nlohmann::json& field = nullptr,
    const nlohmann::json& details = nlohmann::json::object())
{
    return {
        {"success", false},
        {"data", {
            {"code", code},
            {"message", message},
            {"retryable", retryable},
            {"field", field},
            {"details", details}
        }}
    };
}

static std::string JsonStringOr(
    const nlohmann::json& obj,
    const char* field,
    const std::string& fallback = "")
{
    if (obj.contains(field) && obj[field].is_string())
        return obj[field].get<std::string>();
    return fallback;
}

static void SendReconstructionImportFailure(
    httplib::Response& res,
    int status,
    const std::string& code,
    const std::string& message,
    bool retryable,
    const nlohmann::json& field = nullptr,
    const nlohmann::json& details = nlohmann::json::object())
{
    res.status = status;
    res.set_content(StructuredFailure(
        code,
        message,
        retryable,
        field,
        details).dump(), "application/json");
    res.set_header("X-Rook-Reconstruction-Op", "import_package");
}

static bool TryPrepareReconstructionImport(
    const nlohmann::json& requestBody,
    httplib::Response& res,
    nlohmann::json& data)
{
    nlohmann::json prepareBody = requestBody;
    prepareBody["op"] = "prepare_import";

    std::string responseJson;
    int statusCode = 0;
    std::string error;
    const auto result = InvokeReconstructionDispatchWithBody(
        prepareBody.dump(),
        responseJson,
        statusCode,
        error);

    if (result == ManagedCreateInvokeResult::Unavailable)
    {
        SendReconstructionImportFailure(
            res,
            503,
            "companion_unavailable",
            "Reconstruction import requires the Rook companion plugin. "
            "Ensure Rook.rhp is loaded in Rhino, then retry.",
            true);
        return false;
    }
    if (result != ManagedCreateInvokeResult::Ok)
    {
        SendReconstructionImportFailure(
            res,
            500,
            "prepare_failed",
            "Reconstruction import prepare failed: " + error,
            true);
        return false;
    }

    nlohmann::json envelope;
    try
    {
        envelope = nlohmann::json::parse(responseJson);
    }
    catch (const std::exception& ex)
    {
        SendReconstructionImportFailure(
            res,
            500,
            "prepare_failed",
            std::string("Reconstruction import prepare returned invalid JSON: ") + ex.what(),
            true);
        return false;
    }

    if (!envelope.value("success", false))
    {
        res.status = statusCode == 0 ? 400 : statusCode;
        res.set_content(responseJson, "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return false;
    }

    if (!envelope.contains("data") || !envelope["data"].is_object())
    {
        SendReconstructionImportFailure(
            res,
            500,
            "prepare_failed",
            "Reconstruction import prepare response was missing data.",
            true);
        return false;
    }

    data = envelope["data"];
    return true;
}

static bool RecordReconstructionImportHistory(
    const nlohmann::json& body,
    std::string& responseJson,
    int& statusCode,
    std::string& error)
{
    nlohmann::json recordBody = body;
    recordBody["op"] = "record_import";
    const auto result = InvokeReconstructionDispatchWithBody(
        recordBody.dump(),
        responseJson,
        statusCode,
        error);
    if (result != ManagedCreateInvokeResult::Ok)
        return false;

    try
    {
        const auto envelope = nlohmann::json::parse(responseJson);
        if (!envelope.value("success", false))
        {
            error = responseJson;
            return false;
        }
    }
    catch (const std::exception& ex)
    {
        error = std::string("record_import returned invalid JSON: ") + ex.what();
        return false;
    }

    return true;
}

static void CleanupPreparedReconstructionImport(const nlohmann::json& plan)
{
    if (!plan.contains("source_path") && !plan.contains("bundle_path"))
        return;

    const std::string packageId = JsonStringOr(plan, "package_id");
    const std::string importId = JsonStringOr(plan, "import_id");
    const std::string path = JsonStringOr(plan, "bundle_path", JsonStringOr(plan, "path"));
    if (packageId.empty() || importId.empty() || path.empty())
        return;

    nlohmann::json cleanupBody = {
        {"op", "cleanup_prepared_import"},
        {"package_id", packageId},
        {"import_id", importId},
        {"path", path}
    };
    if (plan.contains("bundle_path") && plan["bundle_path"].is_string())
        cleanupBody["bundle_path"] = plan["bundle_path"];

    std::string responseJson;
    int statusCode = 0;
    std::string error;
    (void)InvokeReconstructionDispatchWithBody(
        cleanupBody.dump(),
        responseJson,
        statusCode,
        error);
}

static std::string NormalizeWindowsPathSeparators(std::string path)
{
    std::replace(path.begin(), path.end(), '/', '\\');
    return path;
}

static std::set<ON_UUID, Rook::UuidLess> CaptureActiveObjectUuids(CRhinoDoc* pDoc)
{
    std::set<ON_UUID, Rook::UuidLess> ids;
    CRhinoObjectIterator it(
        *pDoc,
        CRhinoObjectIterator::undeleted_objects,
        CRhinoObjectIterator::active_objects);
    it.IncludeLights(true);
    for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        ids.insert(obj->Attributes().m_uuid);
    return ids;
}

static std::set<ON_UUID, Rook::UuidLess> CaptureInstanceDefinitionUuids(CRhinoDoc* pDoc)
{
    std::set<ON_UUID, Rook::UuidLess> ids;
    const CRhinoInstanceDefinitionTable& table = pDoc->m_instance_definition_table;
    for (int i = 0; i < table.InstanceDefinitionCount(); ++i)
    {
        const CRhinoInstanceDefinition* idef = table[i];
        if (!idef || idef->IsDeleted()) continue;
        ids.insert(idef->Id());
    }
    return ids;
}

static std::set<ON_UUID, Rook::UuidLess> CaptureMaterialUuids(CRhinoDoc* pDoc)
{
    std::set<ON_UUID, Rook::UuidLess> ids;
    const CRhinoMaterialTable& table = pDoc->m_material_table;
    for (int i = 0; i < table.MaterialCount(); ++i)
    {
        const CRhinoMaterial& mat = table[i];
        if (mat.IsDeleted()) continue;
        ids.insert(mat.Id());
    }
    return ids;
}

static std::set<ON_UUID, Rook::UuidLess> CaptureLayerUuids(CRhinoDoc* pDoc)
{
    std::set<ON_UUID, Rook::UuidLess> ids;
    const CRhinoLayerTable& table = pDoc->m_layer_table;
    for (int i = 0; i < table.LayerCount(); ++i)
    {
        const CRhinoLayer& layer = table[i];
        if (layer.IsDeleted()) continue;
        ids.insert(layer.Id());
    }
    return ids;
}

static void ReplaceTrackedUuid(
    std::vector<ON_UUID>& vec,
    const ON_UUID& oldId,
    const ON_UUID& newId)
{
    for (auto& entry : vec)
    {
        if (entry == oldId)
            entry = newId;
    }
}

static int CountMaterialReferences(CRhinoDoc* pDoc, int matIdx)
{
    int refs = 0;
    {
        CRhinoObjectIterator it(
            *pDoc,
            CRhinoObjectIterator::undeleted_objects,
            CRhinoObjectIterator::active_and_reference_objects);
        it.IncludeLights(true);
        for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
        {
            const auto& attrs = obj->Attributes();
            if (attrs.MaterialSource() == ON::material_from_object && attrs.m_material_index == matIdx)
                ++refs;
        }
    }
    for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[i];
        if (!layer.IsDeleted() && layer.RenderMaterialIndex() == matIdx)
            ++refs;
    }
    for (int d = 0; d < pDoc->m_instance_definition_table.InstanceDefinitionCount(); ++d)
    {
        const CRhinoInstanceDefinition* idef = pDoc->m_instance_definition_table[d];
        if (!idef || idef->IsDeleted()) continue;
        ON_SimpleArray<const CRhinoObject*> objArray;
        idef->GetObjects(objArray);
        for (int j = 0; j < objArray.Count(); ++j)
        {
            if (!objArray[j]) continue;
            const auto& attrs = objArray[j]->Attributes();
            if (attrs.MaterialSource() == ON::material_from_object && attrs.m_material_index == matIdx)
                ++refs;
        }
    }
    return refs;
}

static bool IsRdkMaterialReferenced(CRhinoDoc* pDoc, const ON_UUID& rdkId)
{
    if (!pDoc || ON_UuidIsNil(rdkId)) return false;
    for (int i = 0; i < pDoc->m_material_table.MaterialCount(); ++i)
    {
        const CRhinoMaterial& mat = pDoc->m_material_table[i];
        if (!mat.IsDeleted() && ON_UuidCompare(mat.RdkMaterialInstanceId(), rdkId) == 0)
            return true;
    }
    CRhinoObjectIterator it(
        *pDoc,
        CRhinoObjectIterator::undeleted_objects,
        CRhinoObjectIterator::active_and_reference_objects);
    it.IncludeLights(true);
    for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
    {
        if (ON_UuidCompare(CRhRdkObjectDataAccess(obj).MaterialInstanceId(), rdkId) == 0)
            return true;
    }
    return false;
}

static void DetachUnreferencedRdkMaterials(
    CRhinoDoc* pDoc,
    const std::vector<ON_UUID>& candidateRdkIds)
{
    if (!pDoc || candidateRdkIds.empty()) return;
    std::set<ON_UUID, Rook::UuidLess> uniqueRdkIds(candidateRdkIds.begin(), candidateRdkIds.end());
    for (const auto& rdkId : uniqueRdkIds)
    {
        if (ON_UuidIsNil(rdkId)) continue;
        if (IsRdkMaterialReferenced(pDoc, rdkId)) continue;
        if (const CRhRdkContent* pOld = pDoc->Contents().Find(rdkId))
        {
            auto& contents = pDoc->Contents().BeginChange(RhRdkChangeContext::Program);
            CRhRdkContent* pDetached = contents.Detach(*pOld);
            contents.EndChange();
            if (pDetached)
                CRhRdkContent::UninitializeAndDelete(pDetached);
        }
    }
}

static bool DeleteOrphanedImportMaterials(
    CRhinoDoc* pDoc,
    const std::vector<ON_UUID>& candidateMaterialIds,
    std::string* deleteError = nullptr)
{
    if (candidateMaterialIds.empty()) return true;
    bool allDeleted = true;
    std::vector<ON_UUID> candidateRdkIds;
    std::set<ON_UUID, Rook::UuidLess> targets(candidateMaterialIds.begin(), candidateMaterialIds.end());
    for (int i = pDoc->m_material_table.MaterialCount() - 1; i >= 0; --i)
    {
        const CRhinoMaterial& mat = pDoc->m_material_table[i];
        if (mat.IsDeleted()) continue;
        if (targets.find(mat.Id()) == targets.end()) continue;
        if (CountMaterialReferences(pDoc, i) == 0)
        {
            const ON_UUID rdkId = mat.RdkMaterialInstanceId();
            if (!ON_UuidIsNil(rdkId))
                candidateRdkIds.push_back(rdkId);
            if (!pDoc->m_material_table.DeleteMaterial(i))
            {
                allDeleted = false;
                if (deleteError && deleteError->empty())
                    *deleteError = "Failed to delete newly created material during rollback.";
            }
        }
    }
    DetachUnreferencedRdkMaterials(pDoc, candidateRdkIds);
    return allDeleted;
}

static bool RollbackImportedObjects(
    CRhinoDoc* pDoc,
    const std::vector<ON_UUID>& allImportedIds,
    const std::vector<ON_UUID>& newIdefIds,
    const std::vector<ON_UUID>& newMatIds,
    const std::vector<ON_UUID>& newLayerIds,
    const ON_UUID& restoreCurrentLayerId,
    std::string& rollbackError)
{
    bool ok = true;

    for (const auto& idefId : newIdefIds)
    {
        for (int i = pDoc->m_instance_definition_table.InstanceDefinitionCount() - 1; i >= 0; --i)
        {
            const CRhinoInstanceDefinition* idef = pDoc->m_instance_definition_table[i];
            if (!idef || idef->IsDeleted() || idef->Id() != idefId) continue;
            if (!pDoc->m_instance_definition_table.DeleteInstanceDefinition(i, true, true))
            {
                ok = false;
                rollbackError = "Failed to delete newly created instance definition during rollback.";
            }
            break;
        }
    }

    for (const auto& objId : allImportedIds)
    {
        const CRhinoObject* obj = pDoc->LookupObject(objId);
        if (!obj || obj->IsDeleted()) continue;
        if (!pDoc->DeleteObject(CRhinoObjRef(obj), true, true))
        {
            ok = false;
            rollbackError = "Failed to delete imported object during rollback.";
        }
    }

    // Restore the pre-import current layer before deleting newly created layers, checking return status.
    std::set<ON_UUID, Rook::UuidLess> layerTargets(newLayerIds.begin(), newLayerIds.end());
    ON_UUID curLayerId = ON_nil_uuid;
    const int curLayerIdx = pDoc->m_layer_table.CurrentLayerIndex();
    if (curLayerIdx >= 0 && curLayerIdx < pDoc->m_layer_table.LayerCount())
    {
        const CRhinoLayer& curLayer = pDoc->m_layer_table[curLayerIdx];
        if (!curLayer.IsDeleted())
            curLayerId = curLayer.Id();
    }

    if (restoreCurrentLayerId != ON_nil_uuid)
    {
        if (curLayerId != restoreCurrentLayerId)
        {
            int restoreIdx = -1;
            for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
            {
                const CRhinoLayer& candidate = pDoc->m_layer_table[i];
                if (!candidate.IsDeleted() && candidate.Id() == restoreCurrentLayerId)
                {
                    restoreIdx = i;
                    break;
                }
            }
            if (restoreIdx < 0)
            {
                ok = false;
                if (rollbackError.empty())
                    rollbackError = "Pre-import current layer could not be found during rollback.";
            }
            else if (!pDoc->m_layer_table.SetCurrentLayerIndex(restoreIdx, true))
            {
                ok = false;
                if (rollbackError.empty())
                    rollbackError = "Failed to restore pre-import current layer during rollback.";
            }
        }
    }
    else if (!newLayerIds.empty() && curLayerId != ON_nil_uuid && layerTargets.find(curLayerId) != layerTargets.end())
    {
        int fallbackIdx = -1;
        for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
        {
            const CRhinoLayer& candidate = pDoc->m_layer_table[i];
            if (candidate.IsDeleted() || layerTargets.find(candidate.Id()) != layerTargets.end())
                continue;
            if (candidate.IsVisible() && !candidate.IsLocked())
            {
                fallbackIdx = i;
                break;
            }
        }
        if (fallbackIdx < 0)
        {
            ok = false;
            if (rollbackError.empty())
                rollbackError = "No visible, unlocked pre-existing layer available to restore current layer during rollback.";
        }
        else if (!pDoc->m_layer_table.SetCurrentLayerIndex(fallbackIdx, true))
        {
            ok = false;
            if (rollbackError.empty())
                rollbackError = "Failed to move current layer off imported layers during rollback.";
        }
    }

    // Delete newly created layers child-first BEFORE deleting materials so layer-held material references drop to zero.
    if (!newLayerIds.empty())
    {
        for (size_t pass = 0; pass < newLayerIds.size(); ++pass)
        {
            bool deletedAny = false;
            for (int i = pDoc->m_layer_table.LayerCount() - 1; i >= 0; --i)
            {
                const CRhinoLayer& layer = pDoc->m_layer_table[i];
                if (layer.IsDeleted() || layerTargets.find(layer.Id()) == layerTargets.end())
                    continue;
                if (pDoc->m_layer_table.DeleteLayer(i, true))
                    deletedAny = true;
            }
            if (!deletedAny) break;
        }

        for (int i = 0; i < pDoc->m_layer_table.LayerCount(); ++i)
        {
            const CRhinoLayer& layer = pDoc->m_layer_table[i];
            if (!layer.IsDeleted() && layerTargets.find(layer.Id()) != layerTargets.end())
            {
                ok = false;
                if (rollbackError.empty())
                    rollbackError = "Imported layer survived rollback verification.";
                break;
            }
        }
    }

    std::string matDeleteErr;
    if (!DeleteOrphanedImportMaterials(pDoc, newMatIds, &matDeleteErr))
    {
        ok = false;
        if (rollbackError.empty() && !matDeleteErr.empty())
            rollbackError = matDeleteErr;
    }

    for (const auto& objId : allImportedIds)
    {
        const CRhinoObject* obj = pDoc->LookupObject(objId);
        if (obj && !obj->IsDeleted())
        {
            ok = false;
            if (rollbackError.empty())
                rollbackError = "Imported object survived rollback verification.";
        }
    }

    for (const auto& idefId : newIdefIds)
    {
        for (int i = 0; i < pDoc->m_instance_definition_table.InstanceDefinitionCount(); ++i)
        {
            const CRhinoInstanceDefinition* idef = pDoc->m_instance_definition_table[i];
            if (idef && !idef->IsDeleted() && idef->Id() == idefId)
            {
                ok = false;
                if (rollbackError.empty())
                    rollbackError = "Imported instance definition survived rollback verification.";
                break;
            }
        }
    }

    if (!newMatIds.empty())
    {
        std::set<ON_UUID, Rook::UuidLess> matTargets(newMatIds.begin(), newMatIds.end());
        for (int i = 0; i < pDoc->m_material_table.MaterialCount(); ++i)
        {
            const CRhinoMaterial& mat = pDoc->m_material_table[i];
            if (!mat.IsDeleted() && matTargets.find(mat.Id()) != matTargets.end())
            {
                ok = false;
                if (rollbackError.empty())
                    rollbackError = "Imported material survived rollback verification.";
                break;
            }
        }
    }

    return ok;
}

static bool TransformTrackedObjects(
    CRhinoDoc* pDoc,
    const ON_Xform& xform,
    std::vector<ON_UUID>& allImportedIds,
    std::vector<ON_UUID>& geomIds,
    std::vector<ON_UUID>& newIds,
    std::string& error)
{
    const std::vector<ON_UUID> snapshot = allImportedIds;
    for (const auto& oldId : snapshot)
    {
        const CRhinoObject* obj = pDoc->LookupObject(oldId);
        if (!obj || obj->IsDeleted())
        {
            error = "Imported object disappeared prior to placement transform.";
            return false;
        }
        CRhinoObjRef objRef(obj);
        CRhinoObject* moved = pDoc->TransformObject(objRef, xform, true, true, false);
        if (!moved)
        {
            error = "TransformObject failed for imported object.";
            return false;
        }
        const ON_UUID updatedId = moved->ModelObjectId();
        if (updatedId != oldId)
        {
            ReplaceTrackedUuid(allImportedIds, oldId, updatedId);
            ReplaceTrackedUuid(geomIds, oldId, updatedId);
            ReplaceTrackedUuid(newIds, oldId, updatedId);
        }
    }
    return true;
}

static bool ComputeLimitSurfacePlaneBox(
    CRhinoDoc* pDoc,
    const std::vector<ON_UUID>& geomIds,
    CombinedBounds& bounds,  // Made for the target plane, w2p
    const ON_Xform& w2p,
    ON_BoundingBox& outBox,
    std::string& error)
{
    outBox = ON_BoundingBox::EmptyBoundingBox;
    for (const auto& id : geomIds)
    {
        const CRhinoObject* obj = pDoc->LookupObject(id);
        if (!obj || obj->IsDeleted() || !obj->Geometry())
        {
            error = "Imported object " + UuidToString(id) +
                " is missing or has no geometry, so the placement bounds would leave it out.";
            return false;
        }

        if (const ON_SubD* subd = ON_SubD::Cast(obj->Geometry()))
        {
            std::unique_ptr<ON_Mesh> limitMesh(
                subd->GetSurfaceMesh(ON_SubDDisplayParameters::CreateFromDisplayDensity(2), nullptr));
            if (!limitMesh || limitMesh->VertexCount() == 0)
            {
                error = "Failed to evaluate SubD limit-surface mesh for placement bounds.";
                return false;
            }
            if (!limitMesh->GetTightBoundingBox(outBox, true, &w2p))
            {
                error = "Failed to compute tight bounding box for SubD limit surface.";
                return false;
            }
        }
        else
        {
            const ObjectBounds read = bounds.Add(*obj);
            if (!read.incomplete.empty() || (!read.box.IsValid() && !read.empty))
            {
                error = "Failed to compute the bounding box of imported object " + UuidToString(id) +
                    (read.incomplete.empty() ? "." : ": " + read.incomplete + ".");
                return false;
            }
        }
    }
    outBox.Union(bounds.Box());

    if (!outBox.IsValid())
    {
        error = "Imported geometry produced an invalid placement bounding box.";
        return false;
    }
    return true;
}

// File-local PBR channel binding table for reconstruction material repair. Each row maps a
// material_repair.maps[] channel to its Rhino PBR texture slot, color-space treatment
// (base color = sRGB; normal/roughness/metallic = linear data maps), and whether it also gets
// a legacy bitmap_texture mirror for non-PBR display modes (base color only).
struct PbrChannelBinding
{
    const char* channel;
    ON_Texture::TYPE type;
    bool treatAsLinear;
    bool legacyMirror;
};

static const PbrChannelBinding kPbrChannelBindings[] = {
    { "base_color", ON_Texture::TYPE::pbr_base_color_texture, false, true  },
    { "normal",     ON_Texture::TYPE::pbr_bump_texture,       true,  false },
    { "roughness",  ON_Texture::TYPE::pbr_roughness_texture,  true,  false },
    { "metallic",   ON_Texture::TYPE::pbr_metallic_texture,   true,  false },
};

static bool ApplyReconstructionMaterialRepair(
    CRhinoDoc* pDoc,
    const std::vector<ON_UUID>& objectIds,
    const nlohmann::json& materialRepair,
    std::string& error)
{
    if (!materialRepair.is_object() || materialRepair.empty())
        return false;

    if (!materialRepair.contains("maps")
        || !materialRepair["maps"].is_array()
        || materialRepair["maps"].empty())
    {
        error = "Prepared material repair was missing maps.";
        return false;
    }

    const std::string materialName = JsonStringOr(
        materialRepair,
        "material_name",
        "Rook Reconstruction Material");

    std::set<int> distinctMatIndices;
    for (const auto& uuid : objectIds)
    {
        const CRhinoObject* obj = pDoc->LookupObject(uuid);
        if (!obj) continue;
        const auto& attrs = obj->Attributes();
        if (attrs.MaterialSource() == ON::material_from_object && attrs.m_material_index >= 0)
            distinctMatIndices.insert(attrs.m_material_index);
    }
    if (distinctMatIndices.size() > 1)
    {
        error = "Skipped single-material PBR repair because imported objects already carry multiple distinct materials.";
        return false;
    }

    ON_Material mat;
    mat.SetName(Utf8ToWide(materialName));
    mat.SetDiffuse(ON_Color::White);
    mat.SetSpecular(ON_Color::Black);
    mat.SetShine(0.0);
    mat.ToPhysicallyBased();

    auto pbr = mat.PhysicallyBased();
    if (!pbr)
    {
        error = "Failed to initialize physically based material for repair.";
        return false;
    }
    pbr->SetBaseColor(ON_4fColor(1.0f, 1.0f, 1.0f, 1.0f));
    pbr->SetRoughness(0.5);

    // The legacy bitmap_texture mirror (for non-PBR display modes) is added AFTER
    // SynchronizeLegacyMaterial(), matching the original ordering — synchronize may rewrite
    // legacy material state and would otherwise clobber a bitmap added inside the loop.
    std::string baseColorLegacyPath;

    for (const auto& entry : materialRepair["maps"])
    {
        if (!entry.is_object())
        {
            error = "Material repair map entry was not an object.";
            return false;
        }

        const std::string channel = JsonStringOr(entry, "channel");
        const std::string texturePath = JsonStringOr(entry, "path");

        const PbrChannelBinding* binding = nullptr;
        for (const auto& candidate : kPbrChannelBindings)
        {
            if (channel == candidate.channel)
            {
                binding = &candidate;
                break;
            }
        }
        if (binding == nullptr)
        {
            error = "Unknown material repair channel: " + channel;
            return false;
        }

        if (texturePath.empty())
        {
            error = "Material repair map for channel '" + channel + "' was missing path.";
            return false;
        }
        const std::string pathErr = Rook::ValidateFilePath(texturePath);
        if (!pathErr.empty())
        {
            error = pathErr;
            return false;
        }
        if (!fs::exists(texturePath))
        {
            error = "Material repair texture was not found: " + texturePath;
            return false;
        }

        const ON_wString texturePathW = Utf8ToWide(texturePath);

        ON_Texture tex;
        tex.m_image_file_reference = ON_FileReference::CreateFromFullPath(
            static_cast<const wchar_t*>(texturePathW), false, true);
        tex.m_type = binding->type;
        tex.m_bTreatAsLinear = binding->treatAsLinear;
        tex.m_bOn = true;
        pbr->AddTexture(tex);

        if (binding->legacyMirror)
            baseColorLegacyPath = texturePath;
    }

    pbr->SynchronizeLegacyMaterial();

    if (!baseColorLegacyPath.empty())
        mat.AddTexture(
            static_cast<const wchar_t*>(Utf8ToWide(baseColorLegacyPath)),
            ON_Texture::TYPE::bitmap_texture);

    CRhRdkMaterial* pRdkMat = CRhRdkMaterial::FromOnMaterial(mat, pDoc);
    if (pRdkMat != nullptr)
    {
        pRdkMat->SetInstanceName(Utf8ToWide(materialName));
        auto& contents = pDoc->Contents().BeginChange(RhRdkChangeContext::Program);
        const bool attached = contents.Attach(*pRdkMat);
        contents.EndChange();
        if (!attached)
        {
            CRhRdkContent::UninitializeAndDelete(pRdkMat);
            pRdkMat = nullptr;
        }
    }

    int assignedCount = 0;
    if (pRdkMat != nullptr)
    {
        for (const auto& uuid : objectIds)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj) continue;

            if (!CRhRdkObjectDataAccess(obj).SetMaterialInstanceId(pRdkMat, true))
                continue;

            if (const CRhinoObject* updatedObj = pDoc->LookupObject(uuid))
            {
                if (updatedObj->Attributes().MaterialSource() != ON::material_from_object)
                {
                    ON_3dmObjectAttributes attrs = updatedObj->Attributes();
                    attrs.SetMaterialSource(ON::material_from_object);
                    pDoc->ModifyObjectAttributes(CRhinoObjRef(updatedObj), attrs);
                }
            }
            ++assignedCount;
        }

        if (assignedCount == 0)
        {
            auto& contents = pDoc->Contents().BeginChange(RhRdkChangeContext::Program);
            CRhRdkContent* pDetached = contents.Detach(*pRdkMat);
            contents.EndChange();
            if (pDetached)
                CRhRdkContent::UninitializeAndDelete(pDetached);
            error = "Prepared material repair found no imported objects to assign.";
            return false;
        }

        return true;
    }

    const int matIdx = pDoc->m_material_table.AddMaterial(mat);
    if (matIdx < 0)
    {
        error = "Failed to create reconstruction import material.";
        return false;
    }

    for (const auto& uuid : objectIds)
    {
        const CRhinoObject* obj = pDoc->LookupObject(uuid);
        if (!obj) continue;

        ON_3dmObjectAttributes attrs = obj->Attributes();
        attrs.SetMaterialSource(ON::material_from_object);
        attrs.m_material_index = matIdx;
        if (pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs))
            ++assignedCount;
    }

    if (assignedCount == 0)
    {
        error = "Prepared material repair found no imported objects to assign.";
        return false;
    }

    return true;
}

// ─── POST /import ───────────────────────────────────────────────────

void HandleImport(const httplib::Request& req, httplib::Response& res)
{
    const nlohmann::json body = ParseJsonBody(req);
    const StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
    if (!strictReq.parseErrorCode.empty())
    {
        nlohmann::json err = {
            {"errorCode", strictReq.parseErrorCode},
            {"errorMessage", strictReq.parseErrorMessage},
        };
        CRookServer::SendErrorData(res, err);
        return;
    }
    const std::string liveGenId = CRookServer::Instance().HostGenerationId();

    if (!body.contains("path") || !body["path"].is_string())
    {
        CRookServer::SendError(res, "Missing 'path' field (string)");
        return;
    }

    std::string path = body["path"].get<std::string>();
    if (path.find('"') != std::string::npos)
    {
        CRookServer::SendError(res, "Import path cannot contain double quotes");
        return;
    }
    std::string targetLayer;
    if (body.contains("targetLayer") && body["targetLayer"].is_string())
        targetLayer = body["targetLayer"].get<std::string>();

    bool preserveTolerance = false;
    if (body.contains("preserveTolerance"))
    {
        if (!body["preserveTolerance"].is_boolean())
        {
            CRookServer::SendError(res, "Invalid 'preserveTolerance' field (expected boolean)");
            return;
        }
        preserveTolerance = body["preserveTolerance"].get<bool>();
    }

    std::string pathErr = Rook::ValidateFilePath(path);
    if (!pathErr.empty())
    {
        CRookServer::SendError(res, pathErr);
        return;
    }

    if (!fs::exists(path))
    {
        CRookServer::SendError(res, "File not found: " + path);
        return;
    }

    std::string ext = GetExtension(path);
    std::string format = ext.empty() ? "unknown" : ext.substr(1); // remove dot

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [strictReq, liveGenId, path, targetLayer, ext, format, preserveTolerance]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId, true);
        UndoScope undo(pDoc, L"Import");

        const ON_wString wPath = Utf8ToWide(NormalizeWindowsPathSeparators(path));

        // Pre-validate import format dynamically against Rhino's registered file-read plug-ins
        // so unsupported formats fail fast without popping a blocking modal dialog.
        const bool is3dm = (ext == ".3dm");
        if (!is3dm)
        {
            ON_UUID fileTypeId = ON_nil_uuid;
            unsigned int fileTypeIndex = 0;
            if (!CRhinoFileReadOptions::GetFileTypeIdAndIndexFromFileName(
                    static_cast<const wchar_t*>(wPath), fileTypeId, fileTypeIndex))
            {
                WriteResult wr;
                wr.success = false;
                wr.error = "No Rhino import plug-in supports format '" + format +
                    "'. Export as DWG (ACIS Solids), STEP (.step/.stp), or .3dm instead.";
                wr.data = {
                    {"errorCode", "unsupported_import_format"},
                    {"errorMessage", wr.error},
                    {"format", format},
                };
                return wr;
            }
        }

        const double tolBefore = pDoc->AbsoluteTolerance();
        ObjectDiffTracker tracker(pDoc);

        // Headless import: use native RhinoReadFile for .3dm (avoids trailing _Enter
        // repeating Import). For validated plug-in formats (e.g. .dwg, .dxf, .step, .obj),
        // route through scripted "_-Import" with a single _Enter because McNeel's DWG plug-in
        // (import_ACAD.rhp) ignores ModeFlag::BatchMode and blocks in GetStringProxy when
        // OptionsDictionary() is empty.
        bool readOk = false;
        pDoc->ClearReadFileResult();
        if (is3dm)
        {
            CRhinoFileReadOptions fro = CRhinoFileReadOptions::ImportModelDefaults;
            fro.SetMode(CRhinoFileReadOptions::ModeFlag::ImportMode, true);
            fro.SetMode(CRhinoFileReadOptions::ModeFlag::BatchMode, true);
            fro.SetMode(CRhinoFileReadOptions::ModeFlag::UseScaleGeometry, true);
            fro.SetMode(CRhinoFileReadOptions::ModeFlag::ScaleGeometry, true);
            fro.SetDestinationDocument(pDoc);
            readOk = RhinoReadFile(static_cast<const wchar_t*>(wPath), *pDoc, fro);
        }
        else
        {
            ON_wString script = L"_-Import \"";
            script += wPath;
            script += L"\" _Enter";
            readOk = RhinoApp().RunScript(pDoc->RuntimeSerialNumber(),
                static_cast<const wchar_t*>(script), 0);
        }
        const int readResultCode = static_cast<int>(pDoc->ReadFileResult());
        const double tolAfter = pDoc->AbsoluteTolerance();

        std::vector<ON_UUID> newIds = tracker.GetNewObjects();

        auto restoreTol = [&](double targetTol) {
            ON_3dmUnitsAndTolerances ut = pDoc->Properties().ModelUnitsAndTolerances();
            ut.m_absolute_tolerance = targetTol;
            pDoc->Properties().SetModelUnitsAndTolerances(ut, false);
        };

        // Detect failed or empty import and restore document tolerance if the reader mutated it.
        if (!readOk || newIds.empty())
        {
            if (tolBefore > 0.0 && std::fabs(tolAfter - tolBefore) > 0.0)
                restoreTol(tolBefore);

            WriteResult wr;
            wr.success = false;
            wr.error = "Import failed or produced no objects (readFileResult=" +
                std::to_string(readResultCode) + "). For Revit models, prefer DWG (ACIS Solids), STEP, or .3dm: " + path;
            wr.data = {
                {"errorCode", "import_failed"},
                {"errorMessage", wr.error},
                {"format", format},
                {"readFileResult", readResultCode},
            };
            return wr;
        }

        // Tolerance-drift guardrail: warn when >10% drift or non-positive/non-finite; restore only if opted in.
        const bool tolDrifted = (tolBefore > 0.0 &&
            (!std::isfinite(tolAfter) || tolAfter <= 0.0 ||
             (std::fabs(tolAfter - tolBefore) / tolBefore) > 0.10));
        bool tolRestored = false;
        nlohmann::json warnings = nlohmann::json::array();
        if (tolDrifted)
        {
            if (preserveTolerance)
            {
                restoreTol(tolBefore);
                tolRestored = true;
                warnings.push_back(
                    "Import changed absolute tolerance from " + std::to_string(tolBefore) +
                    " to " + std::to_string(tolAfter) + "; restored to " +
                    std::to_string(tolBefore) + " (preserveTolerance=true).");
            }
            else
            {
                warnings.push_back(
                    "Import drifted document absolute tolerance from " + std::to_string(tolBefore) +
                    " to " + std::to_string(tolAfter) +
                    " (>10%); pass preserveTolerance=true to keep the original tolerance.");
            }
        }

        // Move to target layer if specified
        if (!targetLayer.empty())
        {
            int layerIdx = -1;
            try
            {
                layerIdx = Rook::Infrastructure::ResolveLayerRef(
                    pDoc, targetLayer, "targetLayer").index;
            }
            catch (const std::invalid_argument& ex)
            {
                const std::string error = ex.what();
                if (error.find("not found") == std::string::npos)
                    throw;

                Rook::Infrastructure::ValidateNewLayerName(targetLayer);

                // Create the layer when the target does not exist yet.
                ON_Layer newLayer;
                newLayer.SetName(Utf8ToWide(targetLayer));
                layerIdx = pDoc->m_layer_table.AddLayer(newLayer);
            }

            if (layerIdx >= 0)
            {
                for (const auto& uuid : newIds)
                {
                    const CRhinoObject* obj = pDoc->LookupObject(uuid);
                    if (!obj) continue;

                    ON_3dmObjectAttributes attrs = obj->Attributes();
                    attrs.m_layer_index = layerIdx;
                    pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs);
                }
            }
        }

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["path"] = path;
        wr.data["format"] = format;
        wr.data["importedCount"] = static_cast<int>(newIds.size());
        wr.data["toleranceBefore"] = tolBefore;
        wr.data["toleranceAfter"] = tolAfter;
        wr.data["toleranceDrifted"] = tolDrifted;
        wr.data["toleranceRestored"] = tolRestored;
        wr.data["warnings"] = std::move(warnings);

        nlohmann::json importedIds = nlohmann::json::array();
        for (const auto& uuid : newIds)
            importedIds.push_back(UuidToString(uuid));
        wr.data["importedIds"] = std::move(importedIds);

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else if (result.data.is_object() && result.data.contains("errorCode"))
            CRookServer::SendErrorData(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const StrictDocError& ex)
    {
        nlohmann::json err = {
            {"errorCode", ex.code},
            {"errorMessage", ex.what()},
        };
        CRookServer::SendErrorData(res, err);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /reconstruction/2d-to-3d/import ───────────────────────────

void HandleReconstructionImport(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("package_id") || !body["package_id"].is_string())
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "package_id is required.", false, "package_id");
        return;
    }

    if (body.contains("targetLayer") && !body["targetLayer"].is_null() && !body["targetLayer"].is_string())
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "targetLayer must be a string.", false, "targetLayer");
        return;
    }

    const std::string importMode = JsonStringOr(body, "import_mode", "mesh");
    if (body.contains("import_mode") && !body["import_mode"].is_null()
        && (!body["import_mode"].is_string() || (importMode != "mesh" && importMode != "subd")))
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "import_mode must be 'mesh' or 'subd'.", false, "import_mode");
        return;
    }

    bool hasTargetSize = false;
    double targetSize = 0.0;
    if (body.contains("target_size") && !body["target_size"].is_null())
    {
        if (!body["target_size"].is_number())
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "target_size must be a positive finite number.", false, "target_size");
            return;
        }
        targetSize = body["target_size"].get<double>();
        if (!std::isfinite(targetSize) || targetSize <= 0.0)
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "target_size must be a positive finite number.", false, "target_size");
            return;
        }
        hasTargetSize = true;
    }

    const std::string sizeAxis = JsonStringOr(body, "size_axis", "height");
    if (body.contains("size_axis") && !body["size_axis"].is_null()
        && (!body["size_axis"].is_string() || (sizeAxis != "height" && sizeAxis != "max_dimension")))
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "size_axis must be 'height' or 'max_dimension'.", false, "size_axis");
        return;
    }

    const bool callerProvidedUpAxisFix = body.contains("up_axis_fix") && !body["up_axis_fix"].is_null();
    const std::string upAxisFix = JsonStringOr(body, "up_axis_fix", "none");
    if (callerProvidedUpAxisFix
        && (!body["up_axis_fix"].is_string() || (upAxisFix != "none" && upAxisFix != "y_to_z")))
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "up_axis_fix must be 'none' or 'y_to_z'.", false, "up_axis_fix");
        return;
    }

    const std::string grounding = JsonStringOr(body, "grounding", "none");
    if (body.contains("grounding") && !body["grounding"].is_null()
        && (!body["grounding"].is_string() || (grounding != "none" && grounding != "world_z0" && grounding != "cplane")))
    {
        SendReconstructionImportFailure(
            res, 400, "invalid_request", "grounding must be 'none', 'world_z0', or 'cplane'.", false, "grounding");
        return;
    }

    ON_UUID importUuid = ON_nil_uuid;
    const bool callerProvidedImportId = body.contains("import_id") && !body["import_id"].is_null();
    if (callerProvidedImportId)
    {
        if (!body["import_id"].is_string())
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "import_id must be a valid UUID string.", false, "import_id");
            return;
        }
        const std::string rawImportId = body["import_id"].get<std::string>();
        importUuid = ON_UuidFromString(rawImportId.c_str());
        if (ON_UuidIsNil(importUuid))
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "import_id must be a non-empty valid UUID.", false, "import_id");
            return;
        }
    }
    else if (FAILED(CoCreateGuid(&importUuid)))
    {
        SendReconstructionImportFailure(
            res, 500, "import_failed", "Could not allocate reconstruction import id.", true);
        return;
    }
    const std::string importId = UuidToString(importUuid);
    body["import_id"] = importId;

    // Before the first file is touched. The import itself resolves the document again.
    try
    {
        RequireNamedDocument(docSn);
    }
    catch (const StrictDocError& ex)
    {
        SendReconstructionImportFailure(
            res, 400, ex.code, ex.what(), false, "documentSerialNumber");
        return;
    }
    catch (const std::exception& ex)
    {
        SendReconstructionImportFailure(res, 500, "import_failed", ex.what(), true);
        return;
    }

    // Idempotent post-import repair path: when a previous call returned retryable: false on
    // association_failed or import_history_failed, repair UserText + record_import using the
    // surviving imported_ids and original import_id without re-running _-Import.
    if (body.contains("repair_imported_ids") && !body["repair_imported_ids"].is_null())
    {
        if (!callerProvidedImportId)
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "import_id is required when repair_imported_ids is supplied.", false, "import_id");
            return;
        }
        if (!body["repair_imported_ids"].is_array() || body["repair_imported_ids"].empty())
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "repair_imported_ids must be a non-empty array of object UUIDs.", false, "repair_imported_ids");
            return;
        }
        std::vector<ON_UUID> repairIds;
        for (const auto& item : body["repair_imported_ids"])
        {
            if (!item.is_string())
            {
                SendReconstructionImportFailure(
                    res, 400, "invalid_request", "repair_imported_ids entries must be UUID strings.", false, "repair_imported_ids");
                return;
            }
            const ON_UUID u = ON_UuidFromString(item.get<std::string>().c_str());
            if (ON_UuidIsNil(u))
            {
                SendReconstructionImportFailure(
                    res, 400, "invalid_request", "repair_imported_ids contains an invalid UUID.", false, "repair_imported_ids");
                return;
            }
            repairIds.push_back(u);
        }

        const std::string rawPackageId = body["package_id"].get<std::string>();
        const ON_UUID packageUuid = ON_UuidFromString(rawPackageId.c_str());
        if (ON_UuidIsNil(packageUuid))
        {
            SendReconstructionImportFailure(
                res, 400, "invalid_request", "package_id must be a non-empty valid UUID.", false, "package_id");
            return;
        }
        const std::string packageId = UuidToString(packageUuid);
        std::string validateResponse;
        int validateStatus = 0;
        std::string validateError;
        if (!RecordReconstructionImportHistory(
                nlohmann::json({{"package_id", packageId}, {"validate_only", true}}),
                validateResponse,
                validateStatus,
                validateError))
        {
            const int status = validateStatus >= 400 ? validateStatus : 400;
            const std::string code = status == 404 ? "not_found" : "invalid_request";
            SendReconstructionImportFailure(
                res,
                status,
                code,
                validateError.empty() ? "Reconstruction package validation failed." : validateError,
                false,
                "package_id");
            return;
        }

        const bool hasExplicitJobId = body.contains("job_id") && body["job_id"].is_string() && !body["job_id"].get<std::string>().empty();
        const std::string explicitJobId = hasExplicitJobId ? body["job_id"].get<std::string>() : "";
        const bool hasExplicitAssetRole = (body.contains("asset_role") && body["asset_role"].is_string() && !body["asset_role"].get<std::string>().empty())
            || (body.contains("assetRole") && body["assetRole"].is_string() && !body["assetRole"].get<std::string>().empty());
        const std::string explicitAssetRole = hasExplicitAssetRole
            ? JsonStringOr(body, "asset_role", JsonStringOr(body, "assetRole"))
            : "";
        const bool hasExplicitMode = body.contains("import_mode_applied") && body["import_mode_applied"].is_string() && !body["import_mode_applied"].get<std::string>().empty();
        const std::string explicitMode = hasExplicitMode ? body["import_mode_applied"].get<std::string>() : "";
        const std::string explicitPath = JsonStringOr(body, "path");
        const std::string explicitSourcePath = JsonStringOr(body, "source_path");
        const nlohmann::json explicitTransform = body.contains("applied_transform") ? body["applied_transform"] : nlohmann::json(nullptr);
        const nlohmann::json explicitWarnings = (body.contains("warnings") && body["warnings"].is_array()) ? body["warnings"] : nlohmann::json(nullptr);

        auto repairFuture = CMainThreadDispatcher::Instance().Dispatch(
            [docSn, repairIds, packageId, packageUuid, importId, importUuid, hasExplicitJobId, explicitJobId, hasExplicitAssetRole, explicitAssetRole, hasExplicitMode, explicitMode, explicitPath, explicitSourcePath, explicitTransform, explicitWarnings]() -> WriteResult
        {
            CRhinoDoc* pDoc = ResolveDoc(docSn);
            UndoScope undo(pDoc, L"Repair Reconstruction Provenance");
            nlohmann::json survived = nlohmann::json::array();
            bool associated = true;
            std::string associationError;

            std::string resolvedJobId = explicitJobId;
            std::string resolvedAssetRole = explicitAssetRole;
            std::string resolvedMode = explicitMode;
            for (const auto& uuid : repairIds)
            {
                const CRhinoObject* obj = pDoc->LookupObject(uuid);
                if (!obj || obj->IsDeleted()) continue;
                const auto& existingAttrs = obj->Attributes();
                if (!hasExplicitJobId && resolvedJobId.empty())
                {
                    ON_wString val;
                    if (existingAttrs.GetUserString(L"rook.reconstruction.job_id", val) && !val.IsEmpty())
                        resolvedJobId = WideToUtf8(static_cast<const wchar_t*>(val));
                }
                if (!hasExplicitAssetRole && resolvedAssetRole.empty())
                {
                    ON_wString val;
                    if (existingAttrs.GetUserString(L"rook.reconstruction.asset_role", val) && !val.IsEmpty())
                        resolvedAssetRole = WideToUtf8(static_cast<const wchar_t*>(val));
                }
                if (!hasExplicitMode && resolvedMode.empty())
                {
                    ON_wString val;
                    if (existingAttrs.GetUserString(L"rook.reconstruction.import_mode", val) && !val.IsEmpty())
                        resolvedMode = WideToUtf8(static_cast<const wchar_t*>(val));
                }
                if (!resolvedJobId.empty() && !resolvedAssetRole.empty() && !resolvedMode.empty())
                    break;
            }

            // Validate every target object and confirm no conflicting provenance before mutating anything.
            std::vector<std::pair<ON_UUID, ON_3dmObjectAttributes>> repairTargets;
            repairTargets.reserve(repairIds.size());
            for (const auto& uuid : repairIds)
            {
                const CRhinoObject* obj = pDoc->LookupObject(uuid);
                if (!obj || obj->IsDeleted())
                {
                    associated = false;
                    associationError = "One or more imported objects could not be found for repair.";
                    break;
                }
                const ON_3dmObjectAttributes& existingAttrs = obj->Attributes();
                ON_wString existingPkg;
                if (existingAttrs.GetUserString(L"rook.reconstruction.package_id", existingPkg)
                    && !existingPkg.IsEmpty())
                {
                    const ON_UUID existingPkgUuid = ON_UuidFromString(
                        WideToUtf8(static_cast<const wchar_t*>(existingPkg)).c_str());
                    if (ON_UuidIsNil(existingPkgUuid) || existingPkgUuid != packageUuid)
                    {
                        associated = false;
                        associationError = "Object provenance belongs to a different reconstruction package.";
                        break;
                    }
                }
                ON_wString existingImp;
                if (existingAttrs.GetUserString(L"rook.reconstruction.import_id", existingImp)
                    && !existingImp.IsEmpty())
                {
                    const ON_UUID existingImpUuid = ON_UuidFromString(
                        WideToUtf8(static_cast<const wchar_t*>(existingImp)).c_str());
                    if (ON_UuidIsNil(existingImpUuid) || existingImpUuid != importUuid)
                    {
                        associated = false;
                        associationError = "Object provenance belongs to a different reconstruction import.";
                        break;
                    }
                }
                repairTargets.emplace_back(uuid, existingAttrs);
            }

            if (associated)
            {
                std::vector<std::pair<ON_UUID, ON_3dmObjectAttributes>> appliedBackups;
                appliedBackups.reserve(repairTargets.size());
                for (const auto& entry : repairTargets)
                {
                    const CRhinoObject* obj = pDoc->LookupObject(entry.first);
                    if (!obj || obj->IsDeleted())
                    {
                        associated = false;
                        associationError = "One or more imported objects disappeared during repair.";
                        break;
                    }
                    ON_3dmObjectAttributes attrs = entry.second;
                    attrs.SetUserString(L"rook.reconstruction.package_id", Utf8ToWide(packageId));
                    if (!resolvedJobId.empty())
                        attrs.SetUserString(L"rook.reconstruction.job_id", Utf8ToWide(resolvedJobId));
                    attrs.SetUserString(L"rook.reconstruction.import_id", Utf8ToWide(importId));
                    if (!resolvedAssetRole.empty())
                        attrs.SetUserString(L"rook.reconstruction.asset_role", Utf8ToWide(resolvedAssetRole));
                    if (!resolvedMode.empty())
                        attrs.SetUserString(L"rook.reconstruction.import_mode", Utf8ToWide(resolvedMode));
                    if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs))
                    {
                        associated = false;
                        associationError = "Object association user text write failed during repair.";
                        break;
                    }
                    appliedBackups.push_back(entry);
                    survived.push_back(UuidToString(entry.first));
                }
                if (!associated)
                {
                    for (auto it = appliedBackups.rbegin(); it != appliedBackups.rend(); ++it)
                    {
                        const CRhinoObject* undoObj = pDoc->LookupObject(it->first);
                        if (undoObj && !undoObj->IsDeleted())
                            pDoc->ModifyObjectAttributes(CRhinoObjRef(undoObj), it->second);
                    }
                    survived.clear();
                }
            }
            WriteResult wr;
            wr.success = associated && !survived.empty();
            wr.error = associationError;
            wr.data = nlohmann::json::object();
            wr.data["package_id"] = packageId;
            if (!resolvedJobId.empty())
                wr.data["job_id"] = resolvedJobId;
            wr.data["import_id"] = importId;
            if (!resolvedAssetRole.empty())
                wr.data["asset_role"] = resolvedAssetRole;
            if (!resolvedMode.empty())
                wr.data["import_mode_applied"] = resolvedMode;
            if (!explicitPath.empty())
                wr.data["path"] = explicitPath;
            if (!explicitSourcePath.empty())
                wr.data["source_path"] = explicitSourcePath;
            if (!explicitTransform.is_null())
                wr.data["applied_transform"] = explicitTransform;
            if (!explicitWarnings.is_null())
                wr.data["warnings"] = explicitWarnings;
            wr.data["imported_ids"] = std::move(survived);
            wr.data["associated"] = wr.success;
            return wr;
        });

        WriteResult repairResult;
        try
        {
            repairResult = repairFuture.get();
        }
        catch (const StrictDocError& ex)
        {
            SendReconstructionImportFailure(
                res, 400, ex.code,
                std::string("No imported object was repaired and no import history was recorded. ") + ex.what(),
                false, "documentSerialNumber",
                {{"package_id", packageId}, {"import_id", importId}, {"associated", false}});
            return;
        }
        catch (const std::exception& ex)
        {
            SendReconstructionImportFailure(res, 500, "association_failed", ex.what(), false);
            return;
        }

        if (!repairResult.success)
        {
            SendReconstructionImportFailure(
                res,
                500,
                "association_failed",
                repairResult.error.empty() ? "Reconstruction provenance repair failed." : repairResult.error,
                false,
                nullptr,
                repairResult.data);
            return;
        }

        nlohmann::json recordBody = {
            {"package_id", packageId},
            {"import_id", importId},
            {"imported_ids", repairResult.data["imported_ids"]},
            {"associated", true},
        };
        if (repairResult.data.contains("job_id"))
            recordBody["job_id"] = repairResult.data["job_id"];
        if (repairResult.data.contains("asset_role"))
            recordBody["asset_role"] = repairResult.data["asset_role"];
        if (repairResult.data.contains("path"))
            recordBody["path"] = repairResult.data["path"];
        if (repairResult.data.contains("import_mode_applied"))
            recordBody["import_mode_applied"] = repairResult.data["import_mode_applied"];
        if (repairResult.data.contains("source_path"))
            recordBody["source_path"] = repairResult.data["source_path"];
        if (repairResult.data.contains("applied_transform"))
            recordBody["applied_transform"] = repairResult.data["applied_transform"];
        if (repairResult.data.contains("warnings"))
            recordBody["warnings"] = repairResult.data["warnings"];

        std::string recordResponse;
        int recordStatus = 0;
        std::string recordError;
        if (!RecordReconstructionImportHistory(recordBody, recordResponse, recordStatus, recordError))
        {
            auto details = repairResult.data;
            details["record_error"] = recordError;
            SendReconstructionImportFailure(
                res, 500, "import_history_failed",
                "Provenance repaired, but import history could not be recorded.",
                false, nullptr, details);
            return;
        }

        res.status = 200;
        res.set_content(nlohmann::json({{"success", true}, {"data", repairResult.data}}).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    nlohmann::json plan;
    if (!TryPrepareReconstructionImport(body, res, plan))
        return;

    const std::string packageId = JsonStringOr(
        plan,
        "package_id",
        body["package_id"].get<std::string>());
    const std::string jobId = JsonStringOr(plan, "job_id");
    const std::string assetRole = JsonStringOr(plan, "asset_role");
    const std::string path = JsonStringOr(plan, "path");
    const std::string sourcePath = JsonStringOr(plan, "source_path");
    const std::string targetLayer = JsonStringOr(body, "targetLayer");
    const nlohmann::json materialRepair = plan.value(
        "material_repair",
        nlohmann::json::object());

    if (path.empty() || assetRole.empty())
    {
        CleanupPreparedReconstructionImport(plan);
        res.status = 500;
        res.set_content(StructuredFailure(
            "invalid_package",
            "Reconstruction import plan was missing path or asset_role.",
            false).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    std::string pathErr = Rook::ValidateFilePath(path);
    if (!pathErr.empty() || !fs::exists(path))
    {
        CleanupPreparedReconstructionImport(plan);
        res.status = 400;
        res.set_content(StructuredFailure(
            "invalid_package",
            pathErr.empty() ? "Reconstruction package asset file was not found." : pathErr,
            false).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    const std::string format = GetExtension(path).empty()
        ? "unknown"
        : GetExtension(path).substr(1);
    const std::string effectiveUpAxisFix = callerProvidedUpAxisFix
        ? upAxisFix
        : JsonStringOr(plan, "default_up_axis_fix", "none");
    const nlohmann::json prepareWarnings = (plan.contains("warnings") && plan["warnings"].is_array())
        ? plan["warnings"]
        : nlohmann::json::array();

    auto importScriptStarted = std::make_shared<std::atomic<bool>>(false);
    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, path, sourcePath, targetLayer, packageId, jobId, importId, assetRole, format, materialRepair,
         prepareWarnings, importMode, hasTargetSize, targetSize, sizeAxis, upAxisFix = effectiveUpAxisFix, grounding, importScriptStarted]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Reconstruction Import");

        // Pre-Import targetLayer resolution/validation BEFORE _-Import runs so invalid or ambiguous
        // layer references fail cleanly with 400 invalid_request and enter zero geometry.
        int preResolvedLayerIdx = -1;
        bool createTargetLayer = false;
        if (!targetLayer.empty())
        {
            Rook::Infrastructure::ResolvedLayerRef preResolved;
            std::string preResolveErr;
            bool preNotFound = false;
            if (Rook::Infrastructure::TryResolveLayerRef(
                pDoc, targetLayer, "targetLayer", preResolved, preResolveErr, preNotFound))
            {
                preResolvedLayerIdx = preResolved.index;
            }
            else if (!preNotFound)
            {
                WriteResult wr;
                wr.success = false;
                wr.error = preResolveErr;
                wr.data["failure_code"] = "invalid_request";
                wr.data["failure_status"] = 400;
                wr.data["failure_field"] = "targetLayer";
                wr.data["retryable"] = false;
                return wr;
            }
            else
            {
                try
                {
                    Rook::Infrastructure::ValidateNewLayerName(targetLayer);
                    createTargetLayer = true;
                }
                catch (const std::invalid_argument& nameEx)
                {
                    WriteResult wr;
                    wr.success = false;
                    wr.error = nameEx.what();
                    wr.data["failure_code"] = "invalid_request";
                    wr.data["failure_status"] = 400;
                    wr.data["failure_field"] = "targetLayer";
                    wr.data["retryable"] = false;
                    return wr;
                }
            }
        }

        ON_UUID beforeCurrentLayerId = ON_nil_uuid;
        const int beforeCurLayerIdx = pDoc->m_layer_table.CurrentLayerIndex();
        if (beforeCurLayerIdx >= 0 && beforeCurLayerIdx < pDoc->m_layer_table.LayerCount())
        {
            const CRhinoLayer& preCurLayer = pDoc->m_layer_table[beforeCurLayerIdx];
            if (!preCurLayer.IsDeleted())
                beforeCurrentLayerId = preCurLayer.Id();
        }
        const auto beforeObjects = CaptureActiveObjectUuids(pDoc);
        const auto beforeIdefs = CaptureInstanceDefinitionUuids(pDoc);
        const auto beforeMaterials = CaptureMaterialUuids(pDoc);
        const auto beforeLayers = CaptureLayerUuids(pDoc);

        const std::string winImportPath = NormalizeWindowsPathSeparators(path);
        ON_wString script = L"_-Import \"";
        script += Utf8ToWide(winImportPath);
        script += (format == "obj") ? L"\" _MapYtoZ=_No _Enter" : L"\" _Enter";

        importScriptStarted->store(true);
        RhinoApp().RunScript(
            pDoc->RuntimeSerialNumber(),
            static_cast<const wchar_t*>(script),
            0);

        const auto afterObjects = CaptureActiveObjectUuids(pDoc);
        const auto afterIdefs = CaptureInstanceDefinitionUuids(pDoc);
        const auto afterMaterials = CaptureMaterialUuids(pDoc);
        const auto afterLayers = CaptureLayerUuids(pDoc);

        std::vector<ON_UUID> allImportedIds;
        std::vector<ON_UUID> geomIds;
        for (const auto& uuid : afterObjects)
        {
            if (beforeObjects.find(uuid) != beforeObjects.end())
                continue;
            allImportedIds.push_back(uuid);
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (obj && obj->ObjectType() != ON::light_object)
                geomIds.push_back(uuid);
        }

        std::vector<ON_UUID> newIdefIds;
        for (const auto& idefId : afterIdefs)
        {
            if (beforeIdefs.find(idefId) == beforeIdefs.end())
                newIdefIds.push_back(idefId);
        }

        std::vector<ON_UUID> newMatIds;
        for (const auto& matId : afterMaterials)
        {
            if (beforeMaterials.find(matId) == beforeMaterials.end())
                newMatIds.push_back(matId);
        }

        std::vector<ON_UUID> newLayerIds;
        for (const auto& layerId : afterLayers)
        {
            if (beforeLayers.find(layerId) == beforeLayers.end())
                newLayerIds.push_back(layerId);
        }

        if (allImportedIds.empty())
        {
            std::string rbErr;
            const bool rbOk = RollbackImportedObjects(
                pDoc, allImportedIds, newIdefIds, newMatIds, newLayerIds, beforeCurrentLayerId, rbErr);
            WriteResult wr;
            wr.success = false;
            wr.error = "Reconstruction import produced no objects.";
            wr.data = nlohmann::json::object();
            wr.data["failure_code"] = rbOk ? "import_failed" : "import_failed_rolled_back";
            wr.data["failure_status"] = 500;
            wr.data["retryable"] = false;
            wr.data["rolled_back"] = rbOk;
            if (!rbErr.empty())
                wr.data["rollback_error"] = rbErr;
            return wr;
        }

        std::vector<ON_UUID> newIds = allImportedIds;
        nlohmann::json warnings = prepareWarnings;
        std::string importModeApplied = "mesh";
        nlohmann::json appliedTransform = nullptr;

        auto makeRolledBackFailure = [&](const std::string& reason) -> WriteResult
        {
            std::string rbErr;
            const bool rbOk = RollbackImportedObjects(
                pDoc, allImportedIds, newIdefIds, newMatIds, newLayerIds, beforeCurrentLayerId, rbErr);
            WriteResult wr;
            wr.success = false;
            wr.error = reason;
            wr.data["failure_code"] = "import_failed_rolled_back";
            wr.data["failure_status"] = 500;
            wr.data["retryable"] = false;
            wr.data["rolled_back"] = rbOk;
            if (!rbErr.empty())
                wr.data["rollback_error"] = rbErr;
            return wr;
        };

        try
        {
            // Optional Quad -> SubD conversion BEFORE placement so bounds & grounding measure the
            // smooth SubD limit surface rather than the source polygon control cage.
            if (importMode == "subd")
            {
                static constexpr int kMaxSubDFacesPerMesh = 50000;
                int subdCount = 0;
                int meshCount = 0;
                const std::vector<ON_UUID> geomSnapshot = geomIds;
                for (const auto& uuid : geomSnapshot)
                {
                    const CRhinoObject* obj = pDoc->LookupObject(uuid);
                    if (!obj || obj->IsDeleted()) continue;

                    if (ON_SubD::Cast(obj->Geometry()) != nullptr)
                    {
                        ++subdCount;
                        continue;
                    }

                    const ON_Mesh* mesh = ON_Mesh::Cast(obj->Geometry());
                    if (!mesh)
                    {
                        ++meshCount;
                        continue;
                    }

                    if (mesh->FaceCount() > kMaxSubDFacesPerMesh || mesh->QuadCount() == 0)
                    {
                        ++meshCount;
                        warnings.push_back({
                            {"code", "subd_fallback_to_mesh"},
                            {"message", mesh->QuadCount() == 0
                                ? "Imported mesh has no quad faces; kept as Mesh instead of SubD."
                                : "Imported mesh exceeds 50,000 faces; kept as Mesh instead of SubD."},
                            {"object_id", UuidToString(uuid)}
                        });
                        continue;
                    }

                    ON_SubDFromMeshParameters subdParams = ON_SubDFromMeshParameters::Smooth;
                    if (mesh->HasTextureCoordinates())
                        subdParams.SetTextureCoordinatesOption(
                            ON_SubDFromMeshParameters::TextureCoordinatesOption::CopyCoordinates);
                    std::unique_ptr<ON_SubD> subd(ON_SubD::CreateFromMesh(mesh, &subdParams, nullptr));
                    if (!subd)
                    {
                        ++meshCount;
                        warnings.push_back({
                            {"code", "subd_fallback_to_mesh"},
                            {"message", "ON_SubD::CreateFromMesh returned null; kept as Mesh."},
                            {"object_id", UuidToString(uuid)}
                        });
                        continue;
                    }

                    const ON_3dmObjectAttributes savedAttrs = obj->Attributes();
                    const CRhinoSubDObject* replaced = pDoc->ReplaceObject(CRhinoObjRef(obj), *subd);
                    if (!replaced)
                    {
                        ++meshCount;
                        warnings.push_back({
                            {"code", "subd_fallback_to_mesh"},
                            {"message", "Rhino failed to replace Mesh with SubD; kept original Mesh."},
                            {"object_id", UuidToString(uuid)}
                        });
                        continue;
                    }

                    ON_3dmObjectAttributes updatedAttrs = replaced->Attributes();
                    updatedAttrs.m_layer_index = savedAttrs.m_layer_index;
                    updatedAttrs.SetMaterialSource(savedAttrs.MaterialSource());
                    updatedAttrs.m_material_index = savedAttrs.m_material_index;
                    if (!savedAttrs.m_name.IsEmpty())
                        updatedAttrs.m_name = savedAttrs.m_name;
                    pDoc->ModifyObjectAttributes(CRhinoObjRef(replaced), updatedAttrs);

                    const ON_UUID newSubdId = replaced->ModelObjectId();
                    ReplaceTrackedUuid(geomIds, uuid, newSubdId);
                    ReplaceTrackedUuid(allImportedIds, uuid, newSubdId);
                    ReplaceTrackedUuid(newIds, uuid, newSubdId);
                    ++subdCount;
                }

                if (subdCount > 0 && meshCount == 0)
                    importModeApplied = "subd";
                else if (subdCount > 0 && meshCount > 0)
                    importModeApplied = "mixed";
                else
                    importModeApplied = "mesh";
            }

            // Final-geometry limit-surface placement (identity path when all controls omitted/none).
            if (upAxisFix != "none" || hasTargetSize || grounding != "none")
            {
                if (geomIds.empty())
                    return makeRolledBackFailure("No geometric objects remain for requested placement transform.");

                nlohmann::json transformRecord = {
                    {"up_axis_fix", upAxisFix},
                    {"size_axis", sizeAxis},
                    {"grounding", grounding},
                    {"scale_factor", 1.0}
                };

                if (upAxisFix == "y_to_z")
                {
                    ON_Xform rotX;
                    rotX.Rotation(ON_PI * 0.5, ON_3dVector::XAxis, ON_3dPoint::Origin);
                    std::string xformErr;
                    if (!TransformTrackedObjects(pDoc, rotX, allImportedIds, geomIds, newIds, xformErr))
                        return makeRolledBackFailure(xformErr);
                }

                if (hasTargetSize || grounding != "none")
                {
                    ON_Plane targetPlane = ON_Plane::World_xy;
                    if (grounding == "cplane")
                    {
                        CRhinoView* pView = pDoc->ActiveView();
                        if (!pView) pView = RhinoApp().ActiveView();
                        if (pView)
                            targetPlane = pView->ActiveViewport().ConstructionPlane().m_plane;
                    }

                    ON_Xform w2p;
                    if (!w2p.ChangeBasis(ON_Plane::World_xy, targetPlane))
                        return makeRolledBackFailure("Failed to compute target plane change-of-basis transform.");

                    ON_BoundingBox pbox;
                    std::string bboxErr;
                    CombinedBounds placement(&w2p);
                    if (!ComputeLimitSurfacePlaneBox(pDoc, geomIds, placement, w2p, pbox, bboxErr))
                        return makeRolledBackFailure(bboxErr);
                    placement.WriteTo(transformRecord);

                    double appliedScale = 1.0;
                    if (hasTargetSize)
                    {
                        const ON_3dVector diag = pbox.Diagonal();
                        const double extent = (sizeAxis == "height")
                            ? diag.z
                            : (std::max)(diag.x, (std::max)(diag.y, diag.z));
                        if (!std::isfinite(extent) || extent <= ON_ZERO_TOLERANCE)
                            return makeRolledBackFailure("Imported object extent is zero along target size axis.");

                        appliedScale = targetSize / extent;
                        const ON_3dPoint pCenter = pbox.Center();
                        const ON_3dPoint worldCenter = targetPlane.PointAt(pCenter.x, pCenter.y, pCenter.z);
                        const ON_Xform scaleXform = ON_Xform::ScaleTransformation(worldCenter, appliedScale);
                        std::string scaleErr;
                        if (!TransformTrackedObjects(pDoc, scaleXform, allImportedIds, geomIds, newIds, scaleErr))
                            return makeRolledBackFailure(scaleErr);

                        CombinedBounds scaled(&w2p);
                        if (!ComputeLimitSurfacePlaneBox(pDoc, geomIds, scaled, w2p, pbox, bboxErr))
                            return makeRolledBackFailure(bboxErr);
                        // Grounding goes by this box, the scale by the first one.
                        scaled.WriteTo(transformRecord);
                    }
                    transformRecord["scale_factor"] = appliedScale;

                    if (grounding == "world_z0" || grounding == "cplane")
                    {
                        const ON_3dPoint pCenter = pbox.Center();
                        const ON_3dPoint baseW = targetPlane.PointAt(pCenter.x, pCenter.y, pbox.Min().z);
                        const ON_3dVector translation = targetPlane.Origin() - baseW;
                        const ON_Xform translateXform = ON_Xform::TranslationTransformation(translation);
                        std::string moveErr;
                        if (!TransformTrackedObjects(pDoc, translateXform, allImportedIds, geomIds, newIds, moveErr))
                            return makeRolledBackFailure(moveErr);
                        transformRecord["translation"] = { translation.x, translation.y, translation.z };
                    }
                }

                appliedTransform = std::move(transformRecord);
            }

            if (!targetLayer.empty())
            {
                int layerIdx = preResolvedLayerIdx;
                if (createTargetLayer)
                {
                    Rook::Infrastructure::ResolvedLayerRef postResolved;
                    std::string resolveErr;
                    bool layerNotFound = false;
                    if (Rook::Infrastructure::TryResolveLayerRef(
                        pDoc, targetLayer, "targetLayer", postResolved, resolveErr, layerNotFound))
                    {
                        layerIdx = postResolved.index;
                    }
                    else if (!layerNotFound)
                    {
                        return makeRolledBackFailure(resolveErr);
                    }
                    else
                    {
                        layerIdx = -1;
                    }
                    if (layerIdx < 0)
                    {
                        ON_Layer newLayer;
                        newLayer.SetName(Utf8ToWide(targetLayer));
                        layerIdx = pDoc->m_layer_table.AddLayer(newLayer);
                        if (layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount())
                            newLayerIds.push_back(pDoc->m_layer_table[layerIdx].Id());
                    }
                }

                if (layerIdx < 0 || layerIdx >= pDoc->m_layer_table.LayerCount())
                    return makeRolledBackFailure("Failed to resolve or create target layer '" + targetLayer + "'.");

                for (const auto& uuid : newIds)
                {
                    const CRhinoObject* obj = pDoc->LookupObject(uuid);
                    if (!obj || obj->IsDeleted())
                        return makeRolledBackFailure("Imported object missing during target layer assignment.");

                    ON_3dmObjectAttributes attrs = obj->Attributes();
                    attrs.m_layer_index = layerIdx;
                    if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs))
                        return makeRolledBackFailure("Failed to assign imported object to target layer '" + targetLayer + "'.");
                }
            }

            bool materialRepairApplied = false;
            std::string materialRepairError;
            if (materialRepair.is_object() && !materialRepair.empty())
            {
                materialRepairApplied = ApplyReconstructionMaterialRepair(
                    pDoc,
                    newIds,
                    materialRepair,
                    materialRepairError);
                if (materialRepairApplied)
                    DeleteOrphanedImportMaterials(pDoc, newMatIds);
                else if (!materialRepairError.empty())
                    warnings.push_back(materialRepairError);
            }

            bool associated = true;
            std::string associationError;
            for (const auto& uuid : newIds)
            {
                const CRhinoObject* obj = pDoc->LookupObject(uuid);
                if (!obj)
                {
                    associated = false;
                    associationError = "Imported object could not be found for association.";
                    continue;
                }

                ON_3dmObjectAttributes attrs = obj->Attributes();
                attrs.SetUserString(L"rook.reconstruction.package_id", Utf8ToWide(packageId));
                if (!jobId.empty())
                    attrs.SetUserString(L"rook.reconstruction.job_id", Utf8ToWide(jobId));
                attrs.SetUserString(L"rook.reconstruction.import_id", Utf8ToWide(importId));
                attrs.SetUserString(L"rook.reconstruction.asset_role", Utf8ToWide(assetRole));
                attrs.SetUserString(L"rook.reconstruction.import_mode", Utf8ToWide(importModeApplied));

                if (!pDoc->ModifyObjectAttributes(CRhinoObjRef(obj), attrs))
                {
                    associated = false;
                    associationError = "Object association user text write failed.";
                }
            }

            pDoc->Redraw();

            nlohmann::json importedIds = nlohmann::json::array();
            for (const auto& uuid : newIds)
                importedIds.push_back(UuidToString(uuid));

            WriteResult wr;
            wr.success = associated;
            wr.error = associationError;
            wr.data["package_id"] = packageId;
            wr.data["job_id"] = jobId;
            wr.data["import_id"] = importId;
            wr.data["asset_role"] = assetRole;
            wr.data["path"] = path;
            if (!sourcePath.empty())
                wr.data["source_path"] = sourcePath;
            wr.data["format"] = format;
            wr.data["imported_ids"] = importedIds;
            wr.data["associated"] = associated;
            wr.data["import_mode_applied"] = importModeApplied;
            if (!appliedTransform.is_null())
                wr.data["applied_transform"] = appliedTransform;
            wr.data["warnings"] = warnings;
            if (materialRepair.is_object() && !materialRepair.empty())
            {
                wr.data["material_repair_applied"] = materialRepairApplied;
                if (!materialRepairError.empty())
                    wr.data["material_repair_error"] = materialRepairError;
            }
            if (!associationError.empty())
                wr.data["association_error"] = associationError;
            return wr;
        }
        catch (const std::exception& ex)
        {
            return makeRolledBackFailure(std::string("Post-import processing failed: ") + ex.what());
        }
    });

    WriteResult importResult;
    try
    {
        importResult = future.get();
    }
    catch (const StrictDocError& ex)
    {
        // The document is looked up before Rhino reads the prepared files.
        CleanupPreparedReconstructionImport(plan);
        SendReconstructionImportFailure(
            res, 400, ex.code, ex.what(), false, "documentSerialNumber",
            {{"package_id", packageId}, {"import_id", importId}});
        return;
    }
    catch (const std::exception& ex)
    {
        if (!importScriptStarted->load())
            CleanupPreparedReconstructionImport(plan);
        res.status = 500;
        res.set_content(StructuredFailure(
            "import_failed",
            ex.what(),
            false).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    if (!importResult.data.is_object())
        importResult.data = nlohmann::json::object();

    if (!importResult.data.contains("imported_ids"))
    {
        if (importResult.data.value("rolled_back", true))
            CleanupPreparedReconstructionImport(plan);
        const int errStatus = importResult.data.value("failure_status", 500);
        const std::string errCode = JsonStringOr(importResult.data, "failure_code", "import_failed");
        const bool errRetryable = importResult.data.value("retryable", true);
        nlohmann::json errField = nullptr;
        if (importResult.data.contains("failure_field") && importResult.data["failure_field"].is_string())
            errField = importResult.data["failure_field"];
        nlohmann::json errDetails = nlohmann::json::object();
        if (importResult.data.contains("rolled_back"))
            errDetails["rolled_back"] = importResult.data["rolled_back"];
        if (importResult.data.contains("rollback_error"))
            errDetails["rollback_error"] = importResult.data["rollback_error"];
        errDetails["import_id"] = importId;
        errDetails["package_id"] = packageId;

        res.status = errStatus;
        res.set_content(StructuredFailure(
            errCode,
            importResult.error.empty() ? "Reconstruction import failed." : importResult.error,
            errRetryable,
            errField,
            errDetails).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    nlohmann::json recordBody = {
        {"package_id", packageId},
        {"import_id", importId},
        {"imported_ids", importResult.data["imported_ids"]},
        {"associated", importResult.data.value("associated", false)},
    };
    if (importResult.data.contains("job_id") && importResult.data["job_id"].is_string() && !importResult.data["job_id"].get<std::string>().empty())
        recordBody["job_id"] = importResult.data["job_id"];
    if (importResult.data.contains("asset_role") && importResult.data["asset_role"].is_string() && !importResult.data["asset_role"].get<std::string>().empty())
        recordBody["asset_role"] = importResult.data["asset_role"];
    if (importResult.data.contains("path") && importResult.data["path"].is_string() && !importResult.data["path"].get<std::string>().empty())
        recordBody["path"] = importResult.data["path"];
    if (importResult.data.contains("import_mode_applied") && importResult.data["import_mode_applied"].is_string() && !importResult.data["import_mode_applied"].get<std::string>().empty())
        recordBody["import_mode_applied"] = importResult.data["import_mode_applied"];
    if (importResult.data.contains("source_path"))
        recordBody["source_path"] = importResult.data["source_path"];
    if (importResult.data.contains("applied_transform"))
        recordBody["applied_transform"] = importResult.data["applied_transform"];
    if (importResult.data.contains("warnings"))
        recordBody["warnings"] = importResult.data["warnings"];
    if (importResult.data.contains("association_error"))
        recordBody["association_error"] = importResult.data["association_error"];

    std::string recordResponse;
    int recordStatus = 0;
    std::string recordError;
    const bool recorded = RecordReconstructionImportHistory(
        recordBody,
        recordResponse,
        recordStatus,
        recordError);

    if (!recorded)
    {
        auto details = importResult.data;
        details["record_error"] = recordError;
        res.status = 500;
        res.set_content(StructuredFailure(
            "import_history_failed",
            "Import completed, but import history could not be recorded.",
            false,
            nullptr,
            details).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    if (!importResult.success)
    {
        res.status = 500;
        res.set_content(StructuredFailure(
            "association_failed",
            "Import completed, but object association failed.",
            false,
            nullptr,
            importResult.data).dump(), "application/json");
        res.set_header("X-Rook-Reconstruction-Op", "import_package");
        return;
    }

    nlohmann::json response = {
        {"success", true},
        {"data", importResult.data}
    };
    res.status = 200;
    res.set_content(response.dump(), "application/json");
    res.set_header("X-Rook-Reconstruction-Op", "import_package");
}

// ─── POST /export ───────────────────────────────────────────────────

void HandleExport(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("path") || !body["path"].is_string())
    {
        CRookServer::SendError(res, "Missing 'path' field (string)");
        return;
    }

    std::string path = body["path"].get<std::string>();
    std::string ext = GetExtension(path);
    std::string format = ext.empty() ? "unknown" : ext.substr(1);

    std::string pathErr = Rook::ValidateFilePath(path);
    if (!pathErr.empty())
    {
        CRookServer::SendError(res, pathErr);
        return;
    }

    // Collect object IDs to export (optional)
    std::vector<ON_UUID> ids;
    try
    {
        if (body.contains("ids"))
            ids = ParseUuids(body, "ids");
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    bool selection = body.value("selection", false);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, path, format, ids = std::move(ids), selection]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        int exportedCount = 0;

        if (!ids.empty())
        {
            // Deselect all, then select specific objects
            CRhinoObjectIterator clearIt(*pDoc,
                CRhinoObjectIterator::normal_or_locked_objects,
                CRhinoObjectIterator::active_objects);
            for (const CRhinoObject* obj = clearIt.First(); obj; obj = clearIt.Next())
                const_cast<CRhinoObject*>(obj)->Select(false);

            for (const auto& uuid : ids)
            {
                const CRhinoObject* obj = pDoc->LookupObject(uuid);
                if (!obj) continue;
                const_cast<CRhinoObject*>(obj)->Select(true);
                ++exportedCount;
            }
        }
        else if (selection)
        {
            // Count currently selected objects
            CRhinoObjectIterator it(*pDoc,
                CRhinoObjectIterator::normal_or_locked_objects,
                CRhinoObjectIterator::active_objects);
            for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
            {
                if (obj->IsSelected())
                    ++exportedCount;
            }
        }
        else
        {
            // Select all for export
            CRhinoObjectIterator it(*pDoc,
                CRhinoObjectIterator::normal_or_locked_objects,
                CRhinoObjectIterator::active_objects);
            for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
            {
                const_cast<CRhinoObject*>(obj)->Select(true);
                ++exportedCount;
            }
        }

        // Run export command
        ON_wString script = L"_-Export \"";
        script += Utf8ToWide(path);
        script += L"\" _Enter";

        RhinoApp().RunScript(pDoc->RuntimeSerialNumber(),
            static_cast<const wchar_t*>(script), 0);

        // Deselect all after export
        CRhinoObjectIterator clearIt(*pDoc,
            CRhinoObjectIterator::normal_or_locked_objects,
            CRhinoObjectIterator::active_objects);
        for (const CRhinoObject* obj = clearIt.First(); obj; obj = clearIt.Next())
            const_cast<CRhinoObject*>(obj)->Select(false);

        WriteResult wr;
        wr.success = true;
        wr.data["path"] = path;
        wr.data["format"] = format;
        wr.data["exportedCount"] = exportedCount;

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
        {
            // Check file size on worker thread (avoids blocking Rhino main thread)
            try
            {
                if (fs::exists(path))
                    result.data["fileSize"] = static_cast<int64_t>(fs::file_size(path));
            }
            catch (...) {}
            CRookServer::SendSuccess(res, result.data);
        }
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /speckle/prepare-publish ──────────────────────────────────

namespace {

struct SpecklePrepareError : std::runtime_error
{
    int httpStatus;
    std::string errorCode;
    nlohmann::json extra;

    SpecklePrepareError(
        int status,
        std::string code,
        const std::string& msg,
        nlohmann::json extraData = nlohmann::json::object())
        : std::runtime_error(msg)
        , httpStatus(status)
        , errorCode(std::move(code))
        , extra(std::move(extraData))
    {
    }
};

void SendSpecklePrepareError(httplib::Response& res, const SpecklePrepareError& ex)
{
    nlohmann::json data = ex.extra.is_object() ? ex.extra : nlohmann::json::object();
    data["errorCode"] = ex.errorCode;
    data["error"] = ex.what();
    CRookServer::SendErrorData(res, data);
    res.status = ex.httpStatus;
}

std::string AsciiLowerCopy(std::string s)
{
    for (char& ch : s)
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    return s;
}

const char* LengthUnitSystemToLowerString(ON::LengthUnitSystem unit)
{
    switch (unit)
    {
    case ON::LengthUnitSystem::Millimeters:      return "millimeters";
    case ON::LengthUnitSystem::Centimeters:      return "centimeters";
    case ON::LengthUnitSystem::Meters:           return "meters";
    case ON::LengthUnitSystem::Kilometers:       return "kilometers";
    case ON::LengthUnitSystem::Inches:           return "inches";
    case ON::LengthUnitSystem::Feet:             return "feet";
    case ON::LengthUnitSystem::Miles:            return "miles";
    case ON::LengthUnitSystem::Microns:          return "microns";
    case ON::LengthUnitSystem::Microinches:      return "microinches";
    case ON::LengthUnitSystem::Mils:             return "mils";
    case ON::LengthUnitSystem::Yards:            return "yards";
    case ON::LengthUnitSystem::Angstroms:        return "angstroms";
    case ON::LengthUnitSystem::Nanometers:       return "nanometers";
    case ON::LengthUnitSystem::Decimeters:       return "decimeters";
    case ON::LengthUnitSystem::Dekameters:       return "dekameters";
    case ON::LengthUnitSystem::Hectometers:      return "hectometers";
    case ON::LengthUnitSystem::Megameters:       return "megameters";
    case ON::LengthUnitSystem::Gigameters:       return "gigameters";
    case ON::LengthUnitSystem::NauticalMiles:    return "nauticalmiles";
    case ON::LengthUnitSystem::AstronomicalUnits:return "astronomicalunits";
    case ON::LengthUnitSystem::LightYears:       return "lightyears";
    case ON::LengthUnitSystem::Parsecs:          return "parsecs";
    case ON::LengthUnitSystem::PrinterPoints:    return "printerpoints";
    case ON::LengthUnitSystem::PrinterPicas:     return "printerpicas";
    case ON::LengthUnitSystem::CustomUnits:      return "custom";
    case ON::LengthUnitSystem::None:             return "none";
    case ON::LengthUnitSystem::Unset:
    default:                                     return "unset";
    }
}

std::wstring AsciiLowerWide(std::wstring s)
{
    for (wchar_t& ch : s)
    {
        if (ch >= L'A' && ch <= L'Z')
            ch = static_cast<wchar_t>(ch - L'A' + L'a');
    }
    return s;
}

// Self-contained RFC 6234 SHA-256 hasher (avoids external crypto linkage)
class Sha256Hasher
{
public:
    Sha256Hasher()
    {
        m_state = {
            0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
            0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u
        };
    }

    void Update(const void* data, size_t len)
    {
        const auto* bytes = static_cast<const uint8_t*>(data);
        m_totalBits += static_cast<uint64_t>(len) * 8ULL;
        size_t i = 0;
        while (i < len)
        {
            const size_t take = (std::min)(size_t{64} - m_bufLen, len - i);
            std::memcpy(m_buf.data() + m_bufLen, bytes + i, take);
            m_bufLen += take;
            i += take;
            if (m_bufLen == 64)
            {
                Transform(m_buf.data());
                m_bufLen = 0;
            }
        }
    }

    void UpdateStr(const std::string& s)
    {
        uint32_t n = static_cast<uint32_t>(s.size());
        Update(&n, sizeof(n));
        if (n > 0)
            Update(s.data(), n);
    }

    void UpdateBuffer(ON_Buffer& onBuf, ON__UINT64 bytesWritten)
    {
        Update(&bytesWritten, sizeof(bytesWritten));
        if (bytesWritten == 0)
            return;
        if (!onBuf.SeekFromStart(0))
            throw SpecklePrepareError(500, "digest_failed", "Failed seeking serialized component buffer");
        uint8_t chunk[4096];
        ON__UINT64 remaining = bytesWritten;
        while (remaining > 0)
        {
            const ON__UINT64 toRead = remaining < sizeof(chunk) ? remaining : sizeof(chunk);
            const ON__UINT64 got = onBuf.Read(toRead, chunk);
            if (got == 0)
                throw SpecklePrepareError(500, "digest_failed", "Incomplete read from serialized component buffer");
            Update(chunk, static_cast<size_t>(got));
            remaining -= got;
        }
    }

    std::string HexDigest()
    {
        std::array<uint8_t, 64> pad{};
        size_t idx = m_bufLen;
        std::memcpy(pad.data(), m_buf.data(), idx);
        pad[idx++] = 0x80;
        if (idx > 56)
        {
            while (idx < 64)
                pad[idx++] = 0;
            Transform(pad.data());
            std::fill(pad.begin(), pad.end(), uint8_t{0});
        }
        for (int shift = 0; shift < 8; ++shift)
            pad[63 - shift] = static_cast<uint8_t>((m_totalBits >> (shift * 8)) & 0xFFu);
        Transform(pad.data());

        static constexpr char kHex[] = "0123456789abcdef";
        std::string out(64, '0');
        for (size_t i = 0; i < 8; ++i)
        {
            uint32_t w = m_state[i];
            for (int b = 0; b < 8; ++b)
                out[i * 8 + (7 - b)] = kHex[(w >> (b * 4)) & 0xFu];
        }
        return out;
    }

private:
    static uint32_t RotR(uint32_t x, uint32_t n) { return (x >> n) | (x << (32 - n)); }

    void Transform(const uint8_t block[64])
    {
        static constexpr uint32_t kK[64] = {
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
        };
        uint32_t w[64]{};
        for (int i = 0; i < 16; ++i)
        {
            w[i] = (static_cast<uint32_t>(block[i * 4]) << 24) |
                   (static_cast<uint32_t>(block[i * 4 + 1]) << 16) |
                   (static_cast<uint32_t>(block[i * 4 + 2]) << 8) |
                   static_cast<uint32_t>(block[i * 4 + 3]);
        }
        for (int i = 16; i < 64; ++i)
        {
            const uint32_t s0 = RotR(w[i - 15], 7) ^ RotR(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = RotR(w[i - 2], 17) ^ RotR(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = m_state[0], b = m_state[1], c = m_state[2], d = m_state[3];
        uint32_t e = m_state[4], f = m_state[5], g = m_state[6], h = m_state[7];
        for (int i = 0; i < 64; ++i)
        {
            const uint32_t S1 = RotR(e, 6) ^ RotR(e, 11) ^ RotR(e, 25);
            const uint32_t ch = (e & f) ^ ((~e) & g);
            const uint32_t temp1 = h + S1 + ch + kK[i] + w[i];
            const uint32_t S0 = RotR(a, 2) ^ RotR(a, 13) ^ RotR(a, 22);
            const uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            const uint32_t temp2 = S0 + maj;
            h = g; g = f; f = e; e = d + temp1;
            d = c; c = b; b = a; a = temp1 + temp2;
        }
        m_state[0] += a; m_state[1] += b; m_state[2] += c; m_state[3] += d;
        m_state[4] += e; m_state[5] += f; m_state[6] += g; m_state[7] += h;
    }

    std::array<uint32_t, 8> m_state{};
    std::array<uint8_t, 64> m_buf{};
    size_t m_bufLen = 0;
    uint64_t m_totalBits = 0;
};

struct RookUnicodeString
{
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
};

struct RookObjectAttributes
{
    ULONG Length;
    HANDLE RootDirectory;
    RookUnicodeString* ObjectName;
    ULONG Attributes;
    PVOID SecurityDescriptor;
    PVOID SecurityQualityOfService;
};

struct RookIoStatusBlock
{
    union
    {
        LONG Status;
        PVOID Pointer;
    };
    ULONG_PTR Information;
};

using NtCreateFileFn = LONG(NTAPI*)(
    PHANDLE FileHandle,
    ACCESS_MASK DesiredAccess,
    RookObjectAttributes* ObjectAttributes,
    RookIoStatusBlock* IoStatusBlock,
    PLARGE_INTEGER AllocationSize,
    ULONG FileAttributes,
    ULONG ShareAccess,
    ULONG CreateDisposition,
    ULONG CreateOptions,
    PVOID EaBuffer,
    ULONG EaLength);

using NtSetInformationFileFn = LONG(NTAPI*)(
    HANDLE FileHandle,
    RookIoStatusBlock* IoStatusBlock,
    PVOID FileInformation,
    ULONG Length,
    ULONG FileInformationClass);

struct RookFileRenameInformation
{
    BOOLEAN ReplaceIfExists;
    HANDLE RootDirectory;
    ULONG FileNameLength;
    WCHAR FileName[1];
};

struct ScopedWinHandle
{
    HANDLE h = INVALID_HANDLE_VALUE;
    ~ScopedWinHandle() { Close(); }
    void Close()
    {
        if (h != INVALID_HANDLE_VALUE && h != nullptr)
        {
            ::CloseHandle(h);
            h = INVALID_HANDLE_VALUE;
        }
    }
};

std::wstring GetEnvVarWide(const wchar_t* name)
{
    DWORD len = ::GetEnvironmentVariableW(name, nullptr, 0);
    if (len == 0)
        return {};
    std::wstring buf(len, L'\0');
    DWORD written = ::GetEnvironmentVariableW(name, buf.data(), len);
    if (written == 0 || written >= len)
        return {};
    buf.resize(written);
    return buf;
}

std::wstring StripExtendedPrefix(std::wstring p)
{
    if (p.rfind(L"\\\\?\\UNC\\", 0) == 0)
        p = L"\\\\" + p.substr(8);
    else if (p.rfind(L"\\\\?\\", 0) == 0)
        p = p.substr(4);
    while (p.size() > 3 && (p.back() == L'\\' || p.back() == L'/'))
        p.pop_back();
    std::replace(p.begin(), p.end(), L'/', L'\\');
    return p;
}

bool IsValidBare3dmFileName(const std::string& name)
{
    if (name.size() < 5 || name.size() > 160)
        return false;
    for (unsigned char ch : name)
    {
        const bool ok = (ch >= 'A' && ch <= 'Z') ||
                        (ch >= 'a' && ch <= 'z') ||
                        (ch >= '0' && ch <= '9') ||
                        ch == '.' || ch == '_' || ch == '-';
        if (!ok)
            return false;
    }
    if (name.find("..") != std::string::npos || name.front() == '.')
        return false;
    return AsciiLowerCopy(name.substr(name.size() - 4)) == ".3dm";
}

bool CheckAllPathAncestorsNoReparse(const fs::path& absPath)
{
    std::error_code ec;
    fs::path cur = absPath.root_path();
    if (cur.empty())
        return false;
    for (const auto& part : absPath.relative_path())
    {
        cur /= part;
        const DWORD attrs = ::GetFileAttributesW(cur.c_str());
        if (attrs == INVALID_FILE_ATTRIBUTES)
            return false;
        if (attrs & FILE_ATTRIBUTE_REPARSE_POINT)
            return false;
    }
    return true;
}

bool IsHex32(const std::wstring& s)
{
    if (s.size() != 32)
        return false;
    for (wchar_t ch : s)
    {
        const bool ok = (ch >= L'0' && ch <= L'9') ||
                        (ch >= L'a' && ch <= L'f') ||
                        (ch >= L'A' && ch <= L'F');
        if (!ok)
            return false;
    }
    return true;
}

std::wstring TrustedSpeckleRoot()
{
    auto normRoot = [](const fs::path& dataRoot) -> std::wstring {
        if (dataRoot.empty())
            return {};
        const std::wstring rawSpeckle = StripExtendedPrefix((dataRoot / L"speckle").lexically_normal().wstring());
        const fs::path speckleDir(rawSpeckle);
        if (!speckleDir.is_absolute() || !CheckAllPathAncestorsNoReparse(speckleDir))
            return {};
        std::error_code ec;
        fs::path norm = fs::weakly_canonical(speckleDir, ec);
        if (ec)
            return {};
        return AsciiLowerWide(StripExtendedPrefix(norm.wstring()));
    };

    // Match mcp_server/src/rook/runtime_paths.py: honor ROOK_DATA_DIR only with ROOK_INSTALL_ROOT.
    const std::wstring installRoot = GetEnvVarWide(L"ROOK_INSTALL_ROOT");
    const std::wstring dataDir = GetEnvVarWide(L"ROOK_DATA_DIR");
    if (!installRoot.empty() && !dataDir.empty())
        return normRoot(fs::path(dataDir));

    // Dev checkout fallback when RookNative.rhp is loaded from inside the repo tree.
    HMODULE hSelf = nullptr;
    if (::GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&TrustedSpeckleRoot),
            &hSelf) && hSelf)
    {
        wchar_t modPath[MAX_PATH * 4]{};
        DWORD len = ::GetModuleFileNameW(hSelf, modPath, MAX_PATH * 4);
        if (len > 0)
        {
            fs::path cur = fs::path(modPath).parent_path();
            for (int i = 0; i < 8 && !cur.empty(); ++i)
            {
                if (fs::exists(cur / L"src" / L"RookNative") && fs::exists(cur / L"mcp_server"))
                    return normRoot(cur / L"knowledge");
                if (cur == cur.parent_path())
                    break;
                cur = cur.parent_path();
            }
        }
    }

    // Installed release runtime default (%LOCALAPPDATA%\Rook\data).
    const std::wstring localAppData = GetEnvVarWide(L"LOCALAPPDATA");
    if (!localAppData.empty())
        return normRoot(fs::path(localAppData) / L"Rook" / L"data");

    return {};
}

void ValidateAndOpenStagingDir(
    const std::string& stagingDirUtf8,
    std::wstring& canonDirOut,
    ScopedWinHandle& hDirOut)
{
    const std::string lexErr = Rook::ValidateFilePath(stagingDirUtf8);
    if (!lexErr.empty())
        throw SpecklePrepareError(400, "invalid_staging_path", lexErr);

    const std::wstring wideInput = Rook::Utf8ToWide(stagingDirUtf8);
    if (wideInput.empty())
        throw SpecklePrepareError(400, "invalid_staging_path", "Empty stagingDir");

    fs::path inputPath(wideInput);
    if (!inputPath.is_absolute())
        throw SpecklePrepareError(400, "invalid_staging_path", "stagingDir must be an absolute path");

    if (!CheckAllPathAncestorsNoReparse(inputPath.lexically_normal()))
    {
        throw SpecklePrepareError(
            400,
            "invalid_staging_path",
            "stagingDir is missing or contains a symlink/reparse point");
    }

    // Open WITHOUT FILE_SHARE_DELETE so verified stagingDir cannot be moved/swapped while held.
    HANDLE hRaw = ::CreateFileW(
        wideInput.c_str(),
        FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_ADD_FILE,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (hRaw == INVALID_HANDLE_VALUE)
    {
        throw SpecklePrepareError(
            400,
            "invalid_staging_path",
            "Failed to open stagingDir exclusively without reparse points");
    }
    hDirOut.h = hRaw;

    BY_HANDLE_FILE_INFORMATION bhfi{};
    if (!::GetFileInformationByHandle(hRaw, &bhfi) ||
        !(bhfi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (bhfi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
    {
        throw SpecklePrepareError(400, "invalid_staging_path", "stagingDir is not a real directory");
    }

    wchar_t finalBuf[MAX_PATH * 4]{};
    DWORD finalLen = ::GetFinalPathNameByHandleW(hRaw, finalBuf, MAX_PATH * 4, FILE_NAME_NORMALIZED);
    if (finalLen == 0 || finalLen >= MAX_PATH * 4)
        throw SpecklePrepareError(400, "invalid_staging_path", "Failed to resolve canonical stagingDir");

    canonDirOut = StripExtendedPrefix(std::wstring(finalBuf, finalLen));
    if (!CheckAllPathAncestorsNoReparse(fs::path(canonDirOut)))
        throw SpecklePrepareError(400, "invalid_staging_path", "Resolved stagingDir contains reparse point");

    const std::wstring activeRoot = TrustedSpeckleRoot();
    if (activeRoot.empty() || !CheckAllPathAncestorsNoReparse(fs::path(activeRoot)))
    {
        throw SpecklePrepareError(
            400,
            "invalid_staging_path",
            "Active Rook speckle data root is unavailable or contains a reparse point");
    }

    const std::wstring lowerCanon = AsciiLowerWide(canonDirOut);
    bool underTrustedRoot = false;
    const std::wstring prefix = activeRoot + L"\\principals\\";
    if (lowerCanon.rfind(prefix, 0) == 0)
    {
        const std::wstring rest = lowerCanon.substr(prefix.size());
        const size_t slash = rest.find(L'\\');
        if (slash == 32 && rest.substr(slash) == L"\\tmp" && IsHex32(rest.substr(0, 32)))
            underTrustedRoot = true;
    }
    if (!underTrustedRoot)
    {
        throw SpecklePrepareError(
            400,
            "invalid_staging_path",
            "stagingDir must lie under active <trustedDataRoot>/speckle/principals/<32-hex>/tmp");
    }
}

bool IsObjectTypeSupportedForSpeckle3dm(const CRhinoObject* obj)
{
    if (!obj || obj->IsDeleted())
        return false;
    switch (obj->ObjectType())
    {
    case ON::point_object:
    case ON::pointset_object:
    case ON::curve_object:
    case ON::surface_object:
    case ON::brep_object:
    case ON::extrusion_object:
    case ON::mesh_object:
    case ON::subd_object:
    case ON::annotation_object:
    case ON::hatch_object:
    case ON::instance_reference:
        return true;
    default:
        return false;
    }
}

std::string ObjectTypeLabel(const CRhinoObject* obj)
{
    if (!obj)
        return "Unknown";
    switch (obj->ObjectType())
    {
    case ON::point_object: return "Point";
    case ON::pointset_object: return "PointCloud";
    case ON::curve_object: return "Curve";
    case ON::surface_object: return "Surface";
    case ON::brep_object: return "Brep";
    case ON::extrusion_object: return "Extrusion";
    case ON::mesh_object: return "Mesh";
    case ON::subd_object: return "SubD";
    case ON::annotation_object: return "Annotation";
    case ON::hatch_object: return "Hatch";
    case ON::instance_reference: return "InstanceReference";
    default: return "Unsupported";
    }
}

bool ReadOptionalUserString(const ON_3dmObjectAttributes& attrs, const wchar_t* key, std::string& outUtf8)
{
    ON_wString val;
    if (attrs.GetUserString(key, val) && !val.IsEmpty())
    {
        outUtf8 = Rook::WideToUtf8(val);
        return true;
    }
    return false;
}

struct LayerLookupIndex
{
    std::map<ON_UUID, int, Rook::UuidLess> indexById;

    explicit LayerLookupIndex(CRhinoDoc* pDoc)
    {
        const int count = pDoc->m_layer_table.LayerCount();
        for (int i = 0; i < count; ++i)
        {
            const CRhinoLayer& layer = pDoc->m_layer_table[i];
            if (!layer.IsDeleted() && !ON_UuidIsNil(layer.Id()))
                indexById[layer.Id()] = i;
        }
    }
};

bool IsLayerRefHierarchy(
    CRhinoDoc* pDoc,
    int layerIdx,
    const LayerLookupIndex& lookup)
{
    const int count = pDoc->m_layer_table.LayerCount();
    if (layerIdx < 0 || layerIdx >= count)
        return false;

    std::set<ON_UUID, Rook::UuidLess> visited;
    int curIdx = layerIdx;
    while (curIdx >= 0 && curIdx < count)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[curIdx];
        if (layer.IsDeleted())
            break;
        const ON_UUID id = layer.Id();
        if (!ON_UuidIsNil(id) && !visited.insert(id).second)
            break;

        const std::string nameLower = AsciiLowerCopy(Rook::WideToUtf8(layer.Name()));
        if (nameLower == "_speckleref" || nameLower.rfind("_speckleref::", 0) == 0)
            return true;

        const ON_UUID parentId = layer.ParentLayerId();
        if (ON_UuidIsNil(parentId))
            break;
        auto it = lookup.indexById.find(parentId);
        if (it == lookup.indexById.end())
            break;
        curIdx = it->second;
    }

    ON_wString fullPath;
    if (pDoc->m_layer_table.GetLayerPathName(layerIdx, fullPath) && !fullPath.IsEmpty())
    {
        const std::string lowerPath = AsciiLowerCopy(Rook::WideToUtf8(fullPath));
        if (lowerPath == "_speckleref" || lowerPath.rfind("_speckleref::", 0) == 0)
            return true;
    }
    return false;
}

bool IsSpeckleReferenceObject(
    CRhinoDoc* pDoc,
    const CRhinoObject* obj,
    const LayerLookupIndex& layerLookup)
{
    if (!obj)
        return false;
    const auto& attrs = obj->Attributes();
    ON_ClassArray<ON_UserString> us;
    attrs.GetUserStrings(us);
    for (int i = 0; i < us.Count(); ++i)
    {
        if (AsciiLowerCopy(Rook::WideToUtf8(us[i].m_key)) == "rook.speckle.role")
        {
            std::string val = AsciiLowerCopy(Rook::WideToUtf8(us[i].m_string_value));
            const size_t first = val.find_first_not_of(" \t\r\n");
            const size_t last = val.find_last_not_of(" \t\r\n");
            val = (first == std::string::npos) ? "" : val.substr(first, last - first + 1);
            if (val == "reference")
                return true;
        }
    }
    return IsLayerRefHierarchy(pDoc, attrs.m_layer_index, layerLookup);
}

struct DefInspection
{
    enum Status
    {
        Ok,
        ExcludedRef,
        Unverified
    };

    Status status = Ok;
    std::string reason;
    int subtreeHeight = 0;
    std::vector<const CRhinoObject*> directMembers;
    std::vector<ON_UUID> childDefIds;
};

struct ObjectInspection
{
    enum Status
    {
        Ok,
        ExcludedRef,
        Unverified
    };

    Status status = Ok;
    std::string reason;
    int subtreeHeight = 0;
};

struct DefInspectionSummary
{
    DefInspection::Status status = DefInspection::Ok;
    std::string reason;
    int subtreeHeight = 0;
};

static constexpr int kMaxBlockDepth = 32;

DefInspectionSummary InspectDefinitionIntrinsic(
    CRhinoDoc* pDoc,
    const CRhinoInstanceDefinition* idef,
    const LayerLookupIndex& layerLookup,
    std::map<ON_UUID, DefInspection, Rook::UuidLess>& cache,
    std::set<ON_UUID, Rook::UuidLess>& visiting,
    int currentDepth)
{
    if (currentDepth > kMaxBlockDepth)
        return {DefInspection::Unverified, "block_depth_exceeded", 0};

    if (!idef || idef->IsDeleted())
        return {DefInspection::Unverified, "unverified_linked_or_invalid_block", 0};

    const ON_UUID defId = idef->Id();
    if (ON_UuidIsNil(defId))
        return {DefInspection::Unverified, "unverified_linked_or_invalid_block", 0};

    auto cachedIt = cache.find(defId);
    if (cachedIt != cache.end())
    {
        if (cachedIt->second.status == DefInspection::Ok &&
            (currentDepth - 1 + cachedIt->second.subtreeHeight) > kMaxBlockDepth)
        {
            return {DefInspection::Unverified, "block_depth_exceeded", 0};
        }
        return {cachedIt->second.status, cachedIt->second.reason, cachedIt->second.subtreeHeight};
    }

    if (!visiting.insert(defId).second)
        return {DefInspection::Unverified, "block_cycle_detected", 0};

    DefInspection out;
    const auto updateType = idef->InstanceDefinitionType();
    if (updateType != ON_InstanceDefinition::IDEF_UPDATE_TYPE::Static &&
        updateType != ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked &&
        updateType != ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
    {
        visiting.erase(defId);
        out.status = DefInspection::Unverified;
        out.reason = "unverified_linked_or_invalid_block";
        cache.emplace(defId, std::move(out));
        return {DefInspection::Unverified, "unverified_linked_or_invalid_block", 0};
    }

    const int objCount = idef->ObjectCount();
    if ((updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked ||
         updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded) &&
        objCount <= 0)
    {
        visiting.erase(defId);
        out.status = DefInspection::Unverified;
        out.reason = "unverified_linked_or_invalid_block";
        cache.emplace(defId, std::move(out));
        return {DefInspection::Unverified, "unverified_linked_or_invalid_block", 0};
    }

    int maxChildHeight = 0;
    bool foundExcludedRef = false;
    std::string excludedRefReason;
    for (int i = 0; i < objCount; ++i)
    {
        const CRhinoObject* member = idef->Object(i);
        if (!member || member->IsDeleted() || member->Geometry() == nullptr ||
            !IsObjectTypeSupportedForSpeckle3dm(member))
        {
            visiting.erase(defId);
            out.directMembers.clear();
            out.childDefIds.clear();
            out.status = DefInspection::Unverified;
            out.reason = "unverified_linked_or_invalid_block";
            cache.emplace(defId, std::move(out));
            return {DefInspection::Unverified, "unverified_linked_or_invalid_block", 0};
        }
        if (IsSpeckleReferenceObject(pDoc, member, layerLookup))
        {
            if (!foundExcludedRef)
            {
                foundExcludedRef = true;
                excludedRefReason = "block_contains_reference";
            }
            continue;
        }
        if (!foundExcludedRef)
            out.directMembers.push_back(member);
        if (const auto* nestedInst = CRhinoInstanceObject::Cast(member))
        {
            const CRhinoInstanceDefinition* childDef = nestedInst->InstanceDefinition();
            const DefInspectionSummary childRes = InspectDefinitionIntrinsic(
                pDoc, childDef, layerLookup, cache, visiting, currentDepth + 1);
            if (childRes.status == DefInspection::ExcludedRef)
            {
                if (!foundExcludedRef)
                {
                    foundExcludedRef = true;
                    excludedRefReason = "block_contains_reference";
                }
                continue;
            }
            if (childRes.status == DefInspection::Unverified)
            {
                visiting.erase(defId);
                if (childRes.reason == "block_depth_exceeded" || childRes.reason == "block_cycle_detected")
                    return {DefInspection::Unverified, childRes.reason, 0};
                out.directMembers.clear();
                out.childDefIds.clear();
                out.status = DefInspection::Unverified;
                out.reason = childRes.reason;
                std::string reasonCopy = out.reason;
                cache.emplace(defId, std::move(out));
                return {DefInspection::Unverified, std::move(reasonCopy), 0};
            }
            if (!foundExcludedRef)
            {
                out.childDefIds.push_back(childDef->Id());
                if (childRes.subtreeHeight > maxChildHeight)
                    maxChildHeight = childRes.subtreeHeight;
            }
        }
    }

    visiting.erase(defId);
    if (foundExcludedRef)
    {
        out.directMembers.clear();
        out.childDefIds.clear();
        out.status = DefInspection::ExcludedRef;
        out.reason = excludedRefReason;
        cache.emplace(defId, std::move(out));
        return {DefInspection::ExcludedRef, std::move(excludedRefReason), 0};
    }
    out.status = DefInspection::Ok;
    out.subtreeHeight = 1 + maxChildHeight;
    const int height = out.subtreeHeight;
    cache.emplace(defId, std::move(out));
    return {DefInspection::Ok, "", height};
}

ObjectInspection InspectRootCandidate(
    CRhinoDoc* pDoc,
    const CRhinoObject* obj,
    const LayerLookupIndex& layerLookup,
    std::map<ON_UUID, DefInspection, Rook::UuidLess>& defCache)
{
    if (!obj || obj->IsDeleted() || obj->Geometry() == nullptr)
        return {ObjectInspection::Unverified, "invalid_or_deleted_object", 0};
    if (!IsObjectTypeSupportedForSpeckle3dm(obj))
        return {ObjectInspection::Unverified, "unsupported_export_object_type", 0};
    if (IsSpeckleReferenceObject(pDoc, obj, layerLookup))
        return {ObjectInspection::ExcludedRef, "direct_reference", 0};

    if (const auto* inst = CRhinoInstanceObject::Cast(obj))
    {
        std::set<ON_UUID, Rook::UuidLess> visiting;
        const CRhinoInstanceDefinition* idef = inst->InstanceDefinition();
        const DefInspectionSummary defRes = InspectDefinitionIntrinsic(
            pDoc, idef, layerLookup, defCache, visiting, 1);
        if (defRes.status == DefInspection::ExcludedRef)
            return {ObjectInspection::ExcludedRef, defRes.reason, defRes.subtreeHeight};
        if (defRes.status == DefInspection::Unverified)
            return {ObjectInspection::Unverified, defRes.reason, defRes.subtreeHeight};
        if (defRes.subtreeHeight > kMaxBlockDepth)
            return {ObjectInspection::Unverified, "block_depth_exceeded", defRes.subtreeHeight};
        return {ObjectInspection::Ok, "", defRes.subtreeHeight};
    }

    return {ObjectInspection::Ok, "", 0};
}

void CollectTableDependenciesFromObject(
    CRhinoDoc* pDoc,
    const CRhinoObject* obj,
    const LayerLookupIndex& layerLookup,
    std::set<int>& layerIndices,
    std::set<int>& materialIndices,
    std::set<int>& linetypeIndices,
    std::set<int>& hatchPatternIndices,
    std::set<int>& groupIndices,
    std::set<ON_UUID, Rook::UuidLess>& dimStyleIds,
    std::set<ON_UUID, Rook::UuidLess>& textureMappingIds)
{
    const auto& attrs = obj->Attributes();
    const int layerCount = pDoc->m_layer_table.LayerCount();
    const int matCount = pDoc->m_material_table.MaterialCount();
    const int ltCount = pDoc->m_linetype_table.LinetypeCount();
    const int hpCount = pDoc->m_hatchpattern_table.HatchPatternCount();
    const int grpCount = pDoc->m_group_table.GroupCount();

    std::function<void(int)> collectMaterialWithChannels = [&](int mIdx) {
        if (mIdx < 0 || mIdx >= matCount || pDoc->m_material_table[mIdx].IsDeleted())
            return;
        if (!materialIndices.insert(mIdx).second)
            return;
        const CRhinoMaterial& mat = pDoc->m_material_table[mIdx];
        for (int ci = 0; ci < mat.m_material_channel.Count(); ++ci)
        {
            const ON_UUID chMatId = mat.m_material_channel[ci].m_id;
            if (!ON_UuidIsNil(chMatId))
            {
                const int chMatIdx = pDoc->m_material_table.FindMaterial(chMatId, true);
                if (chMatIdx >= 0)
                    collectMaterialWithChannels(chMatIdx);
            }
        }
    };

    if (attrs.m_material_index >= 0 && attrs.m_material_index < matCount)
        collectMaterialWithChannels(attrs.m_material_index);
    if (attrs.m_linetype_index >= 0 && attrs.m_linetype_index < ltCount &&
        !pDoc->m_linetype_table[attrs.m_linetype_index].IsDeleted())
    {
        linetypeIndices.insert(attrs.m_linetype_index);
    }

    ON_SimpleArray<int> objGroups;
    attrs.GetGroupList(objGroups);
    for (int i = 0; i < objGroups.Count(); ++i)
    {
        const int gIdx = objGroups[i];
        if (gIdx >= 0 && gIdx < grpCount)
        {
            const CRhinoGroup* g = pDoc->m_group_table[gIdx];
            if (g && !g->IsDeleted())
                groupIndices.insert(gIdx);
        }
    }

    if (const auto* hatch = ON_Hatch::Cast(obj->Geometry()))
    {
        const int hpIdx = hatch->PatternIndex();
        if (hpIdx >= 0 && hpIdx < hpCount && !pDoc->m_hatchpattern_table[hpIdx].IsDeleted())
            hatchPatternIndices.insert(hpIdx);
    }
    if (const auto* ann = ON_Annotation::Cast(obj->Geometry()))
    {
        const ON_UUID dsId = ann->DimensionStyleId();
        if (!ON_UuidIsNil(dsId))
            dimStyleIds.insert(dsId);
    }

    const auto& mappings = attrs.m_rendering_attributes.m_mappings;
    for (int ri = 0; ri < mappings.Count(); ++ri)
    {
        const auto& channels = mappings[ri].m_mapping_channels;
        for (int ci = 0; ci < channels.Count(); ++ci)
        {
            const ON_UUID tmId = channels[ci].m_mapping_id;
            if (!ON_UuidIsNil(tmId))
                textureMappingIds.insert(tmId);
        }
    }

    int curLayerIdx = attrs.m_layer_index;
    std::set<ON_UUID, Rook::UuidLess> visitedLayers;
    while (curLayerIdx >= 0 && curLayerIdx < layerCount)
    {
        const CRhinoLayer& layer = pDoc->m_layer_table[curLayerIdx];
        if (layer.IsDeleted())
            break;
        const ON_UUID lId = layer.Id();
        if (!ON_UuidIsNil(lId) && !visitedLayers.insert(lId).second)
            break;
        layerIndices.insert(curLayerIdx);

        const int lMatIdx = layer.RenderMaterialIndex();
        if (lMatIdx >= 0 && lMatIdx < matCount)
            collectMaterialWithChannels(lMatIdx);

        const int lLtIdx = layer.LinetypeIndex();
        if (lLtIdx >= 0 && lLtIdx < ltCount && !pDoc->m_linetype_table[lLtIdx].IsDeleted())
            linetypeIndices.insert(lLtIdx);

        const ON_UUID parentId = layer.ParentLayerId();
        if (ON_UuidIsNil(parentId))
            break;
        auto it = layerLookup.indexById.find(parentId);
        if (it == layerLookup.indexById.end())
            break;
        curLayerIdx = it->second;
    }
}

void AppendProvenanceSummary(
    CRhinoDoc* pDoc,
    const CRhinoObject* obj,
    nlohmann::json& entry,
    const LayerLookupIndex&)
{
    const auto& attrs = obj->Attributes();
    ON_wString layerPathW;
    std::string layerPath;
    if (attrs.m_layer_index >= 0 && attrs.m_layer_index < pDoc->m_layer_table.LayerCount() &&
        !pDoc->m_layer_table[attrs.m_layer_index].IsDeleted())
    {
        pDoc->m_layer_table.GetLayerPathName(attrs.m_layer_index, layerPathW);
        layerPath = Rook::WideToUtf8(layerPathW);
    }
    entry["objectType"] = ObjectTypeLabel(obj);
    entry["layerPath"] = layerPath;

    std::string provRaw;
    entry["provenanceV1Raw"] = ReadOptionalUserString(attrs, L"rook.provenance.v1", provRaw)
        ? nlohmann::json(provRaw)
        : nlohmann::json(nullptr);

    std::string sVal;
    entry["speckleRole"] = ReadOptionalUserString(attrs, L"rook.speckle.role", sVal)
        ? nlohmann::json(sVal) : nlohmann::json(nullptr);
    entry["speckleOrigin"] = ReadOptionalUserString(attrs, L"rook.speckle.origin", sVal)
        ? nlohmann::json(sVal) : nlohmann::json(nullptr);
    entry["speckleProjectId"] = ReadOptionalUserString(attrs, L"rook.speckle.project_id", sVal)
        ? nlohmann::json(sVal) : nlohmann::json(nullptr);
    entry["speckleModelId"] = ReadOptionalUserString(attrs, L"rook.speckle.model_id", sVal)
        ? nlohmann::json(sVal) : nlohmann::json(nullptr);
    entry["speckleVersionId"] = ReadOptionalUserString(attrs, L"rook.speckle.version_id", sVal)
        ? nlohmann::json(sVal) : nlohmann::json(nullptr);
}

void HashObjectComponentToSha(Sha256Hasher& hasher, const ON_Object& obj)
{
    const int target3dmVersion = ON_BinaryArchive::CurrentArchiveVersion();
    ON_Buffer buf;
    ON_BinaryArchiveBuffer arch(ON::archive_mode::write3dm, &buf);
    arch.SetArchive3dmVersion(target3dmVersion);
    if (!obj.Write(arch))
        throw SpecklePrepareError(500, "digest_failed", "ON_Object::Write failed computing selectionStateDigest");
    hasher.UpdateBuffer(buf, buf.CurrentPosition());

    // Hash UserStrings and archive-visible UserData explicitly since ON_Object::Write omits attached user data.
    ON_ClassArray<ON_UserString> userStrings;
    obj.GetUserStrings(userStrings);
    std::vector<std::pair<std::string, std::string>> sortedUs;
    sortedUs.reserve(static_cast<size_t>(userStrings.Count()));
    for (int i = 0; i < userStrings.Count(); ++i)
    {
        sortedUs.emplace_back(
            Rook::WideToUtf8(userStrings[i].m_key),
            Rook::WideToUtf8(userStrings[i].m_string_value));
    }
    std::sort(sortedUs.begin(), sortedUs.end());
    const uint32_t usCount = static_cast<uint32_t>(sortedUs.size());
    hasher.Update(&usCount, sizeof(usCount));
    for (const auto& kv : sortedUs)
    {
        hasher.UpdateStr(kv.first);
        hasher.UpdateStr(kv.second);
    }

    uint32_t udCount = 0;
    for (const ON_UserData* ud = obj.FirstUserData(); ud != nullptr; ud = ud->Next())
    {
        ON_Buffer udBuf;
        ON_BinaryArchiveBuffer udArch(ON::archive_mode::write3dm, &udBuf);
        udArch.SetArchive3dmVersion(target3dmVersion);
        if (!ud->WriteToArchive(udArch, &obj))
            continue;
        ++udCount;
        const ON_UUID classUuid = ud->UserDataClassUuid();
        hasher.Update(&classUuid, sizeof(ON_UUID));
        hasher.Update(&ud->m_userdata_uuid, sizeof(ON_UUID));
        hasher.Update(&ud->m_application_uuid, sizeof(ON_UUID));
        hasher.Update(&ud->m_userdata_copycount, sizeof(ud->m_userdata_copycount));
        hasher.Update(&ud->m_userdata_xform.m_xform[0][0], sizeof(ud->m_userdata_xform.m_xform));
        if (!ud->Write(udArch))
            throw SpecklePrepareError(500, "digest_failed", "ON_UserData::Write failed computing selectionStateDigest");
        hasher.UpdateBuffer(udBuf, udBuf.CurrentPosition());
    }
    hasher.Update(&udCount, sizeof(udCount));
}

} // namespace

void HandleSpecklePreparePublish(const httplib::Request& req, httplib::Response& res)
{
    try
    {
        nlohmann::json body = nlohmann::json::parse(req.body, nullptr, false);
        if (body.is_discarded() || !body.is_object())
            throw SpecklePrepareError(400, "invalid_input", "Request body must be a JSON object");

        const StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
        if (!strictReq.parseErrorCode.empty())
            throw SpecklePrepareError(400, strictReq.parseErrorCode, strictReq.parseErrorMessage);
        if (!strictReq.strictDocumentSerial || strictReq.expectedHostGenerationId.empty() || strictReq.docSn == 0)
        {
            throw SpecklePrepareError(
                400,
                "custody_required",
                "POST /speckle/prepare-publish requires strictDocumentSerial=true, expectedHostGenerationId, and documentSerialNumber");
        }

        const bool dryRunDigestOnly = body.value("dryRunDigestOnly", false);
        const bool hasIds = body.contains("ids") && !body["ids"].is_null();
        const bool hasSelectionFlag = body.contains("selection") && !body["selection"].is_null();
        if (hasSelectionFlag && !body["selection"].is_boolean())
            throw SpecklePrepareError(400, "invalid_input", "'selection' must be a boolean");
        const bool selection = body.value("selection", false);
        if (hasIds == selection)
            throw SpecklePrepareError(400, "invalid_input", "Specify exactly one of 'ids' or 'selection=true'");

        std::vector<ON_UUID> requestedIds;
        if (hasIds)
        {
            try
            {
                requestedIds = ParseUuids(body, "ids");
            }
            catch (const std::invalid_argument& ex)
            {
                throw SpecklePrepareError(400, "invalid_input", ex.what());
            }
            if (requestedIds.empty())
                throw SpecklePrepareError(400, "invalid_input", "'ids' array must be non-empty");
        }

        bool excludeReferences = selection ? true : false;
        if (body.contains("excludeReferences") && !body["excludeReferences"].is_null())
        {
            if (!body["excludeReferences"].is_boolean())
                throw SpecklePrepareError(400, "invalid_input", "'excludeReferences' must be a boolean");
            excludeReferences = body["excludeReferences"].get<bool>();
        }
        if (selection && !excludeReferences)
        {
            throw SpecklePrepareError(
                400,
                "invalid_input",
                "'selection=true' requires 'excludeReferences=true'");
        }

        const bool requireActiveDocument = body.value("requireActiveDocument", selection);
        constexpr int kMaxObjectsCap = 25000;
        constexpr int64_t kMaxFileBytesCap = 64LL * 1024LL * 1024LL;

        int maxObjects = body.value("maxObjects", kMaxObjectsCap);
        if (maxObjects <= 0 || maxObjects > kMaxObjectsCap)
            maxObjects = kMaxObjectsCap;
        int64_t maxFileBytes = body.value("maxFileBytes", kMaxFileBytesCap);
        if (maxFileBytes <= 0 || maxFileBytes > kMaxFileBytesCap)
            maxFileBytes = kMaxFileBytesCap;

        bool hasExpectedUnits = false;
        ON::LengthUnitSystem expectedDocUnits = ON::LengthUnitSystem::None;
        if (body.contains("expectedDocUnits") && !body["expectedDocUnits"].is_null())
        {
            if (!body["expectedDocUnits"].is_string())
                throw SpecklePrepareError(400, "invalid_input", "'expectedDocUnits' must be a string");
            bool isCustom = false;
            expectedDocUnits = ParseLengthUnitSystemName(body["expectedDocUnits"].get<std::string>(), isCustom);
            if (isCustom || !IsConcreteLengthUnitSystem(expectedDocUnits))
            {
                throw SpecklePrepareError(
                    400,
                    "unsupported_units",
                    "Unsupported 'expectedDocUnits' value");
            }
            hasExpectedUnits = true;
        }

        std::string stagingDirUtf8;
        std::string fileNameUtf8;
        std::wstring canonDir;
        ScopedWinHandle hDir;
        if (!dryRunDigestOnly)
        {
            if (!body.contains("stagingDir") || !body["stagingDir"].is_string())
                throw SpecklePrepareError(400, "invalid_staging_path", "'stagingDir' (string) is required");
            if (!body.contains("fileName") || !body["fileName"].is_string())
                throw SpecklePrepareError(400, "invalid_input", "'fileName' (string) is required");
            stagingDirUtf8 = body["stagingDir"].get<std::string>();
            fileNameUtf8 = body["fileName"].get<std::string>();
            if (!IsValidBare3dmFileName(fileNameUtf8))
            {
                throw SpecklePrepareError(
                    400,
                    "invalid_input",
                    "'fileName' must be a bare sanitized .3dm filename");
            }
            ValidateAndOpenStagingDir(stagingDirUtf8, canonDir, hDir);

            const std::wstring targetPathCheck =
                canonDir + L"\\" + static_cast<const wchar_t*>(Rook::Utf8ToWide(fileNameUtf8));
            if (::GetFileAttributesW(targetPathCheck.c_str()) != INVALID_FILE_ATTRIBUTES)
            {
                throw SpecklePrepareError(
                    400,
                    "invalid_input",
                    "Destination .3dm file already exists inside stagingDir");
            }
        }

        auto future = CMainThreadDispatcher::Instance().Dispatch(
            [strictReq,
             selection,
             requestedIds = std::move(requestedIds),
             excludeReferences,
             requireActiveDocument,
             hasExpectedUnits,
             expectedDocUnits,
             maxObjects,
             maxFileBytes,
             dryRunDigestOnly,
             canonDir,
             fileNameUtf8,
             hDirHandle = hDir.h]() -> nlohmann::json
        {
            const std::string liveGenId = CRookServer::Instance().HostGenerationId();
            CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId, true, false);

            if (requireActiveDocument)
            {
                const unsigned int targetSn = CRhinoDoc::TargetDocSerialNumber();
                CRhinoView* pView = RhinoApp().ActiveView();
                const unsigned int viewSn = pView ? pView->DocumentRuntimeSerialNumber() : pDoc->RuntimeSerialNumber();
                if (pDoc->RuntimeSerialNumber() != targetSn || viewSn != pDoc->RuntimeSerialNumber())
                {
                    throw SpecklePrepareError(
                        400,
                        "active_document_changed",
                        "Active Rhino document tab changed before prepare-publish completed");
                }
            }

            const ON_3dmUnitsAndTolerances& unitsAndTols = pDoc->Properties().ModelUnitsAndTolerances();
            const ON::LengthUnitSystem docUnits = unitsAndTols.m_unit_system.UnitSystem();
            if (docUnits == ON::LengthUnitSystem::CustomUnits)
                throw SpecklePrepareError(400, "unsupported_units", "Custom Rhino document units are unsupported");
            if (!IsConcreteLengthUnitSystem(docUnits))
                throw SpecklePrepareError(400, "missing_units", "Active Rhino document has unset units");
            if (hasExpectedUnits && docUnits != expectedDocUnits)
            {
                throw SpecklePrepareError(
                    400,
                    "doc_units_mismatch",
                    "Active Rhino document units do not match expectedDocUnits");
            }

            const LayerLookupIndex layerLookup(pDoc);
            std::set<ON_UUID, Rook::UuidLess> seenRoots;
            std::map<ON_UUID, DefInspection, Rook::UuidLess> defCache;
            std::vector<const CRhinoObject*> exportRoots;
            nlohmann::json excludedObjects = nlohmann::json::array();
            std::vector<std::string> disallowedRefIds;

            std::set<ON_UUID, Rook::UuidLess> acceptedDefIds;
            std::set<ON_UUID, Rook::UuidLess> acceptedMemberIds;
            std::function<void(const ON_UUID&)> countDefBudget = [&](const ON_UUID& defId) {
                if (!acceptedDefIds.insert(defId).second)
                    return;
                auto dIt = defCache.find(defId);
                if (dIt == defCache.end())
                    return;
                for (const CRhinoObject* m : dIt->second.directMembers)
                {
                    if (acceptedMemberIds.insert(m->Attributes().m_uuid).second &&
                        exportRoots.size() + acceptedMemberIds.size() > static_cast<size_t>(maxObjects))
                    {
                        throw SpecklePrepareError(
                            413,
                            "payload_limit_exceeded",
                            "Exported unique objects and definition members exceed maxObjects limit");
                    }
                }
                for (const ON_UUID& childId : dIt->second.childDefIds)
                    countDefBudget(childId);
            };

            auto acceptOrFilterCandidate = [&](const CRhinoObject* obj) {
                const ObjectInspection insp = InspectRootCandidate(pDoc, obj, layerLookup, defCache);
                if (insp.status == ObjectInspection::Ok)
                {
                    exportRoots.push_back(obj);
                    if (exportRoots.size() + acceptedMemberIds.size() > static_cast<size_t>(maxObjects))
                    {
                        throw SpecklePrepareError(
                            413,
                            "payload_limit_exceeded",
                            "Exported unique objects exceed maxObjects limit");
                    }
                    if (const auto* inst = CRhinoInstanceObject::Cast(obj))
                    {
                        if (const CRhinoInstanceDefinition* idef = inst->InstanceDefinition())
                            countDefBudget(idef->Id());
                    }
                    return;
                }
                const std::string idStr = UuidToString(obj->Attributes().m_uuid);
                if (insp.status == ObjectInspection::ExcludedRef)
                {
                    if (excludeReferences)
                        excludedObjects.push_back({{"id", idStr}, {"reason", insp.reason}});
                    else
                        disallowedRefIds.push_back(idStr);
                }
                else
                {
                    throw SpecklePrepareError(
                        400,
                        "invalid_input",
                        "Object '" + idStr + "' failed validation: " + insp.reason);
                }
            };

            if (selection)
            {
                CRhinoObjectIterator it(
                    *pDoc,
                    CRhinoObjectIterator::normal_or_locked_objects,
                    CRhinoObjectIterator::active_objects);
                for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
                {
                    if (!obj->IsSelected() || obj->IsDeleted() || obj->Attributes().IsInstanceDefinitionObject())
                        continue;
                    if (seenRoots.insert(obj->Attributes().m_uuid).second)
                        acceptOrFilterCandidate(obj);
                }
            }
            else
            {
                std::vector<const CRhinoObject*> explicitCandidates;
                explicitCandidates.reserve(requestedIds.size());
                std::vector<std::string> missingIds;
                for (const ON_UUID& uuid : requestedIds)
                {
                    const CRhinoObject* obj = pDoc->LookupObject(uuid);
                    if (!obj || obj->IsDeleted())
                    {
                        missingIds.push_back(UuidToString(uuid));
                        continue;
                    }
                    if (obj->Attributes().IsInstanceDefinitionObject())
                    {
                        throw SpecklePrepareError(
                            400,
                            "invalid_input",
                            "Explicit 'ids' cannot target block definition member object '" + UuidToString(uuid) + "'");
                    }
                    if (!IsObjectTypeSupportedForSpeckle3dm(obj))
                    {
                        throw SpecklePrepareError(
                            400,
                            "unsupported_export_object_type",
                            "Object '" + UuidToString(uuid) + "' is not an exportable Rhino geometry/instance type");
                    }
                    if (seenRoots.insert(obj->Attributes().m_uuid).second)
                        explicitCandidates.push_back(obj);
                }
                if (!missingIds.empty())
                {
                    throw SpecklePrepareError(
                        400,
                        "invalid_input",
                        "One or more requested 'ids' were not found in the active document",
                        {{"missingIds", missingIds}});
                }
                for (const CRhinoObject* obj : explicitCandidates)
                    acceptOrFilterCandidate(obj);
            }
            if (!disallowedRefIds.empty())
            {
                throw SpecklePrepareError(
                    400,
                    "reference_object_not_allowed",
                    "Explicit publish selection includes Speckle reference objects or blocks containing reference objects",
                    {{"referenceIds", disallowedRefIds}});
            }
            if (exportRoots.empty())
            {
                throw SpecklePrepareError(
                    400,
                    "no_exportable_objects",
                    "No exportable Rhino objects remain after filtering references",
                    {{"excludedObjects", excludedObjects}});
            }

            std::sort(exportRoots.begin(), exportRoots.end(), [](const CRhinoObject* a, const CRhinoObject* b) {
                return std::memcmp(&a->Attributes().m_uuid, &b->Attributes().m_uuid, sizeof(ON_UUID)) < 0;
            });

            // Collect bottom-up definition closure + unique members
            std::vector<ON_UUID> bottomUpDefOrder;
            std::set<ON_UUID, Rook::UuidLess> visitedDefClosure;
            std::function<void(const ON_UUID&)> visitDefPostOrder = [&](const ON_UUID& defId) {
                if (!visitedDefClosure.insert(defId).second)
                    return;
                auto it = defCache.find(defId);
                if (it == defCache.end())
                    return;
                for (const ON_UUID& childId : it->second.childDefIds)
                    visitDefPostOrder(childId);
                bottomUpDefOrder.push_back(defId);
            };
            for (const CRhinoObject* obj : exportRoots)
            {
                if (const auto* inst = CRhinoInstanceObject::Cast(obj))
                {
                    if (const CRhinoInstanceDefinition* idef = inst->InstanceDefinition())
                        visitDefPostOrder(idef->Id());
                }
            }

            size_t totalUniqueObjects = exportRoots.size();
            if (totalUniqueObjects > static_cast<size_t>(maxObjects))
            {
                throw SpecklePrepareError(
                    413,
                    "payload_limit_exceeded",
                    "Exported unique objects exceed maxObjects limit");
            }
            constexpr size_t kMaxReferencingRootIdsPerMember = 64;
            std::map<ON_UUID, std::set<std::string>, Rook::UuidLess> memberReferencingRoots;
            std::map<ON_UUID, const CRhinoObject*, Rook::UuidLess> uniqueMembersById;

            // Visit each unique definition once to collect unique members and enforce maxObjects early.
            for (const ON_UUID& defId : bottomUpDefOrder)
            {
                auto it = defCache.find(defId);
                if (it == defCache.end())
                    continue;
                for (const CRhinoObject* m : it->second.directMembers)
                {
                    const ON_UUID mId = m->Attributes().m_uuid;
                    if (uniqueMembersById.emplace(mId, m).second)
                    {
                        if (exportRoots.size() + uniqueMembersById.size() > static_cast<size_t>(maxObjects))
                        {
                            throw SpecklePrepareError(
                                413,
                                "payload_limit_exceeded",
                                "Exported unique objects and definition members exceed maxObjects limit");
                        }
                    }
                }
            }

            if (!dryRunDigestOnly && !bottomUpDefOrder.empty())
            {
                std::map<ON_UUID, std::set<std::string>, Rook::UuidLess> defRootIds;
                for (const CRhinoObject* obj : exportRoots)
                {
                    if (const auto* inst = CRhinoInstanceObject::Cast(obj))
                    {
                        if (const CRhinoInstanceDefinition* idef = inst->InstanceDefinition())
                        {
                            auto& rSet = defRootIds[idef->Id()];
                            if (rSet.size() < kMaxReferencingRootIdsPerMember)
                                rSet.insert(UuidToString(obj->Attributes().m_uuid));
                        }
                    }
                }
                // Propagate capped root sets top-down in O(uniqueDefs * 64)
                for (auto rIt = bottomUpDefOrder.rbegin(); rIt != bottomUpDefOrder.rend(); ++rIt)
                {
                    const auto parentRootsIt = defRootIds.find(*rIt);
                    if (parentRootsIt == defRootIds.end() || parentRootsIt->second.empty())
                        continue;
                    const auto defIt = defCache.find(*rIt);
                    if (defIt == defCache.end())
                        continue;
                    for (const ON_UUID& childId : defIt->second.childDefIds)
                    {
                        auto& childSet = defRootIds[childId];
                        if (childSet.size() >= kMaxReferencingRootIdsPerMember)
                            continue;
                        for (const std::string& rid : parentRootsIt->second)
                        {
                            childSet.insert(rid);
                            if (childSet.size() >= kMaxReferencingRootIdsPerMember)
                                break;
                        }
                    }
                }
                for (const ON_UUID& defId : bottomUpDefOrder)
                {
                    const auto defRootsIt = defRootIds.find(defId);
                    if (defRootsIt == defRootIds.end() || defRootsIt->second.empty())
                        continue;
                    const auto defIt = defCache.find(defId);
                    if (defIt == defCache.end())
                        continue;
                    for (const CRhinoObject* m : defIt->second.directMembers)
                    {
                        auto& mSet = memberReferencingRoots[m->Attributes().m_uuid];
                        if (mSet.size() >= kMaxReferencingRootIdsPerMember)
                            continue;
                        for (const std::string& rid : defRootsIt->second)
                        {
                            mSet.insert(rid);
                            if (mSet.size() >= kMaxReferencingRootIdsPerMember)
                                break;
                        }
                    }
                }
            }
            totalUniqueObjects += uniqueMembersById.size();
            if (totalUniqueObjects > static_cast<size_t>(maxObjects))
            {
                throw SpecklePrepareError(
                    413,
                    "payload_limit_exceeded",
                    "Exported unique objects and definition members exceed maxObjects limit");
            }

            // Collect all referenced doc table components across roots and members
            std::set<int> layerIndices, materialIndices, linetypeIndices, hatchPatternIndices, groupIndices;
            std::set<ON_UUID, Rook::UuidLess> dimStyleIds, textureMappingIds;
            for (const CRhinoObject* obj : exportRoots)
            {
                CollectTableDependenciesFromObject(
                    pDoc, obj, layerLookup, layerIndices, materialIndices,
                    linetypeIndices, hatchPatternIndices, groupIndices, dimStyleIds, textureMappingIds);
            }
            for (const auto& kv : uniqueMembersById)
            {
                CollectTableDependenciesFromObject(
                    pDoc, kv.second, layerLookup, layerIndices, materialIndices,
                    linetypeIndices, hatchPatternIndices, groupIndices, dimStyleIds, textureMappingIds);
            }

            // Order layers roots-first via ParentLayerId()
            std::vector<int> layersRootsFirst;
            std::set<int> layerSetEmitted;
            std::function<void(int)> emitLayerParentFirst = [&](int lIdx) {
                if (layerSetEmitted.count(lIdx) || !layerIndices.count(lIdx))
                    return;
                const CRhinoLayer& layer = pDoc->m_layer_table[lIdx];
                const ON_UUID parentId = layer.ParentLayerId();
                if (!ON_UuidIsNil(parentId))
                {
                    auto pIt = layerLookup.indexById.find(parentId);
                    if (pIt != layerLookup.indexById.end() && pIt->second != lIdx)
                        emitLayerParentFirst(pIt->second);
                }
                if (layerSetEmitted.insert(lIdx).second)
                    layersRootsFirst.push_back(lIdx);
            };
            for (int lIdx : layerIndices)
                emitLayerParentFirst(lIdx);

            // Compute comprehensive selectionStateDigest covering geometry, attributes,
            // referenced table component contents, definition closure, and doc tolerances.
            Sha256Hasher digestHasher;
            const unsigned int docSnVal = pDoc->RuntimeSerialNumber();
            const unsigned int unitInt = static_cast<unsigned int>(docUnits);
            digestHasher.Update(&docSnVal, sizeof(docSnVal));
            digestHasher.Update(&unitInt, sizeof(unitInt));
            digestHasher.Update(&unitsAndTols.m_absolute_tolerance, sizeof(double));
            digestHasher.Update(&unitsAndTols.m_angle_tolerance, sizeof(double));
            digestHasher.Update(&unitsAndTols.m_relative_tolerance, sizeof(double));

            const int grpCount = pDoc->m_group_table.GroupCount();
            for (int gIdx : groupIndices)
            {
                if (gIdx >= 0 && gIdx < grpCount && pDoc->m_group_table[gIdx])
                    HashObjectComponentToSha(digestHasher, *pDoc->m_group_table[gIdx]);
            }
            const int ltCount = pDoc->m_linetype_table.LinetypeCount();
            for (int ltIdx : linetypeIndices)
            {
                if (ltIdx >= 0 && ltIdx < ltCount)
                    HashObjectComponentToSha(digestHasher, pDoc->m_linetype_table[ltIdx]);
            }
            const int dsCount = pDoc->m_dimstyle_table.DimStyleCount();
            std::vector<int> dimStyleIndices;
            for (const ON_UUID& dsId : dimStyleIds)
            {
                const int dsIdx = pDoc->m_dimstyle_table.FindDimStyleFromId(dsId, true, false, -1);
                if (dsIdx >= 0 && dsIdx < dsCount && !pDoc->m_dimstyle_table[dsIdx].IsDeleted())
                {
                    dimStyleIndices.push_back(dsIdx);
                    HashObjectComponentToSha(digestHasher, pDoc->m_dimstyle_table[dsIdx]);
                }
            }
            const int tmCount = pDoc->m_texture_mapping_table.TextureMappingCount();
            std::vector<int> textureMappingIndices;
            for (const ON_UUID& tmId : textureMappingIds)
            {
                const int tmIdx = pDoc->m_texture_mapping_table.FindTextureMapping(tmId, true);
                if (tmIdx >= 0 && tmIdx < tmCount && !pDoc->m_texture_mapping_table[tmIdx].IsDeleted())
                {
                    textureMappingIndices.push_back(tmIdx);
                    HashObjectComponentToSha(digestHasher, pDoc->m_texture_mapping_table[tmIdx]);
                }
            }
            const int hpCount = pDoc->m_hatchpattern_table.HatchPatternCount();
            for (int hpIdx : hatchPatternIndices)
            {
                if (hpIdx >= 0 && hpIdx < hpCount)
                    HashObjectComponentToSha(digestHasher, pDoc->m_hatchpattern_table[hpIdx]);
            }
            const int matCount = pDoc->m_material_table.MaterialCount();
            for (int matIdx : materialIndices)
            {
                if (matIdx >= 0 && matIdx < matCount)
                    HashObjectComponentToSha(digestHasher, pDoc->m_material_table[matIdx]);
            }
            for (int lIdx : layersRootsFirst)
                HashObjectComponentToSha(digestHasher, pDoc->m_layer_table[lIdx]);
            for (const ON_UUID& defId : bottomUpDefOrder)
            {
                const int idefIdx = pDoc->m_instance_definition_table.FindInstanceDefinition(defId, false);
                const CRhinoInstanceDefinition* idef =
                    (idefIdx >= 0 && idefIdx < pDoc->m_instance_definition_table.InstanceDefinitionCount())
                        ? pDoc->m_instance_definition_table[idefIdx]
                        : nullptr;
                if (idef)
                    HashObjectComponentToSha(digestHasher, *idef);
            }
            for (const auto& kv : uniqueMembersById)
            {
                HashObjectComponentToSha(digestHasher, kv.second->Attributes());
                if (kv.second->Geometry())
                    HashObjectComponentToSha(digestHasher, *kv.second->Geometry());
            }
            // Resolve staged Speckle application_id per top-level export root before
            // digest computation (order-independent 2-pass reservedUuids check).
            // Never remap uniqueMembersById (ON::idef_object) so SetInstanceGeometryIdList stays aligned.
            auto tryParseLowercaseRfc4122Uuid = [](const std::string& raw, ON_UUID& outUuid) -> bool {
                if (raw.size() != 36)
                    return false;
                for (size_t i = 0; i < 36; ++i)
                {
                    const unsigned char c = static_cast<unsigned char>(raw[i]);
                    if (i == 8 || i == 13 || i == 18 || i == 23)
                    {
                        if (c != '-')
                            return false;
                    }
                    else
                    {
                        const bool isDigit = (c >= '0' && c <= '9');
                        const bool isLowerHex = (c >= 'a' && c <= 'f');
                        if (!isDigit && !isLowerHex)
                            return false;
                    }
                }
                const ON_UUID parsed = ON_UuidFromString(raw.c_str());
                if (ON_UuidIsNil(parsed))
                    return false;
                outUuid = parsed;
                return true;
            };
            auto uuidToLower = [](const ON_UUID& uuid) -> std::string {
                std::string s = UuidToString(uuid);
                for (char& ch : s)
                {
                    if (ch >= 'A' && ch <= 'Z')
                        ch = static_cast<char>(ch - 'A' + 'a');
                }
                return s;
            };

            struct RootStagedResolution
            {
                ON_UUID stagedUuid = ON_nil_uuid;
                bool remapped = false;
            };
            std::map<ON_UUID, RootStagedResolution, Rook::UuidLess> rootStagedByObjId;
            std::vector<nlohmann::json> canonicalIdCollisions;
            int canonicalIdRemapCount = 0;

            std::set<ON_UUID, Rook::UuidLess> reservedUuids;
            for (const auto& kv : uniqueMembersById)
                reservedUuids.insert(kv.first);

            std::set<ON_UUID, Rook::UuidLess> allLiveRootIds;
            for (const CRhinoObject* obj : exportRoots)
                allLiveRootIds.insert(obj->Attributes().m_uuid);

            struct CrossRemapCandidate
            {
                ON_UUID liveId = ON_nil_uuid;
                ON_UUID claimedCanonicalId = ON_nil_uuid;
            };
            std::vector<CrossRemapCandidate> crossCandidates;

            // Pass 1: reserve all live UUIDs that are unstamped or self-matched (live == canonical_id)
            for (const CRhinoObject* obj : exportRoots)
            {
                const ON_UUID liveId = obj->Attributes().m_uuid;
                ON_wString rawCanonicalW;
                ON_UUID parsedCanonical = ON_nil_uuid;
                bool hasValidCanonical = false;
                if (obj->Attributes().GetUserString(L"rook:canonical_id", rawCanonicalW))
                    hasValidCanonical = tryParseLowercaseRfc4122Uuid(Rook::WideToUtf8(rawCanonicalW), parsedCanonical);

                if (!hasValidCanonical || ON_UuidCompare(parsedCanonical, liveId) == 0)
                {
                    reservedUuids.insert(liveId);
                    rootStagedByObjId[liveId] = RootStagedResolution{liveId, false};
                }
                else
                {
                    crossCandidates.push_back(CrossRemapCandidate{liveId, parsedCanonical});
                }
            }

            // Pass 2: assign cross-UUID remaps deterministically by sorted liveId; never steal
            // reserved UUIDs or another live root's m_uuid.
            std::sort(crossCandidates.begin(), crossCandidates.end(),
                [](const CrossRemapCandidate& a, const CrossRemapCandidate& b) {
                    return ON_UuidCompare(a.liveId, b.liveId) < 0;
                });
            for (const auto& cand : crossCandidates)
            {
                const bool blocked =
                    (reservedUuids.find(cand.claimedCanonicalId) != reservedUuids.end()) ||
                    (allLiveRootIds.find(cand.claimedCanonicalId) != allLiveRootIds.end());
                if (!blocked)
                {
                    reservedUuids.insert(cand.claimedCanonicalId);
                    rootStagedByObjId[cand.liveId] = RootStagedResolution{cand.claimedCanonicalId, true};
                    canonicalIdRemapCount++;
                }
                else
                {
                    if (reservedUuids.find(cand.liveId) != reservedUuids.end())
                    {
                        throw SpecklePrepareError(
                            409,
                            "staged_uuid_collision",
                            "Staged UUID collision could not fall back safely for object " + uuidToLower(cand.liveId));
                    }
                    reservedUuids.insert(cand.liveId);
                    rootStagedByObjId[cand.liveId] = RootStagedResolution{cand.liveId, false};
                    canonicalIdCollisions.push_back({
                        {"rhinoObjectGuid", uuidToLower(cand.liveId)},
                        {"claimedCanonicalId", uuidToLower(cand.claimedCanonicalId)},
                        {"resolvedApplicationId", uuidToLower(cand.liveId)},
                        {"reason", "claimed_canonical_id_conflict"}
                    });
                }
            }

            for (const CRhinoObject* obj : exportRoots)
            {
                HashObjectComponentToSha(digestHasher, obj->Attributes());
                const auto stIt = rootStagedByObjId.find(obj->Attributes().m_uuid);
                if (stIt != rootStagedByObjId.end())
                    digestHasher.Update(&stIt->second.stagedUuid, sizeof(ON_UUID));
                if (obj->Geometry())
                    HashObjectComponentToSha(digestHasher, *obj->Geometry());
            }
            const std::string selectionStateDigest = digestHasher.HexDigest();

            nlohmann::json resultData;
            resultData["hostGenerationId"] = liveGenId;
            resultData["documentSerialNumber"] = pDoc->RuntimeSerialNumber();
            resultData["docUnits"] = LengthUnitSystemToLowerString(docUnits);
            resultData["selectionStateDigest"] = selectionStateDigest;
            resultData["objectCount"] = static_cast<int>(exportRoots.size());
            resultData["definitionMemberCount"] = static_cast<int>(uniqueMembersById.size());
            resultData["excludedObjects"] = excludedObjects;
            resultData["canonicalIdRemapCount"] = canonicalIdRemapCount;
            resultData["canonicalIdCollisions"] = canonicalIdCollisions;

            if (dryRunDigestOnly)
            {
                resultData["dryRunDigestOnly"] = true;
                return resultData;
            }

            // Build objects[] and definitionMembers[] summaries
            nlohmann::json rootEntries = nlohmann::json::array();
            for (const CRhinoObject* obj : exportRoots)
            {
                const ON_UUID liveId = obj->Attributes().m_uuid;
                const auto stIt = rootStagedByObjId.find(liveId);
                const ON_UUID stagedUuid = (stIt != rootStagedByObjId.end()) ? stIt->second.stagedUuid : liveId;
                const bool remapped = (stIt != rootStagedByObjId.end()) ? stIt->second.remapped : false;
                nlohmann::json entry = {
                    {"id", UuidToString(liveId)},
                    {"speckleApplicationId", uuidToLower(stagedUuid)},
                    {"canonicalIdRemapped", remapped}
                };
                AppendProvenanceSummary(pDoc, obj, entry, layerLookup);
                rootEntries.push_back(std::move(entry));
            }
            nlohmann::json memberEntries = nlohmann::json::array();
            for (const auto& kv : uniqueMembersById)
            {
                const std::string mIdStr = UuidToString(kv.first);
                nlohmann::json refIds = nlohmann::json::array();
                auto rIt = memberReferencingRoots.find(kv.first);
                if (rIt != memberReferencingRoots.end())
                {
                    for (const std::string& rid : rIt->second)
                        refIds.push_back(rid);
                }
                nlohmann::json entry = {
                    {"id", mIdStr},
                    {"referencingRootIds", std::move(refIds)},
                };
                AppendProvenanceSummary(pDoc, kv.second, entry, layerLookup);
                memberEntries.push_back(std::move(entry));
            }
            resultData["objects"] = std::move(rootEntries);
            resultData["definitionMembers"] = std::move(memberEntries);

            // Build ONX_Model with explicit dependency-ordered insertion and source-UUID -> destIndex maps
            ONX_Model model;
            model.m_settings.m_ModelUnitsAndTolerances = unitsAndTols;

            std::map<ON_UUID, int, Rook::UuidLess> docGroupIdToModelIdx;
            std::map<ON_UUID, int, Rook::UuidLess> docLtIdToModelIdx;
            std::map<ON_UUID, int, Rook::UuidLess> docHpIdToModelIdx;
            std::map<ON_UUID, int, Rook::UuidLess> docMatIdToModelIdx;
            std::map<ON_UUID, int, Rook::UuidLess> docLayerIdToModelIdx;

            for (int gIdx : groupIndices)
            {
                const CRhinoGroup* g = (gIdx >= 0 && gIdx < grpCount) ? pDoc->m_group_table[gIdx] : nullptr;
                if (!g || g->IsDeleted() || ON_UuidIsNil(g->Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced Rhino group is invalid");
                ON_Group copy(*g);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), g->Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add group component to ONX_Model");
                docGroupIdToModelIdx[g->Id()] = ref.ModelComponentIndex();
            }

            for (int ltIdx : linetypeIndices)
            {
                const CRhinoLinetype& lt = pDoc->m_linetype_table[ltIdx];
                if (lt.IsDeleted() || ON_UuidIsNil(lt.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced linetype is invalid");
                ON_Linetype copy(lt);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), lt.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add linetype component to ONX_Model");
                docLtIdToModelIdx[lt.Id()] = ref.ModelComponentIndex();
            }

            for (int dsIdx : dimStyleIndices)
            {
                const CRhinoDimStyle& ds = pDoc->m_dimstyle_table[dsIdx];
                if (ds.IsDeleted() || ON_UuidIsNil(ds.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced dimstyle is invalid");
                ON_DimStyle copy(ds);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), ds.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add dimstyle component to ONX_Model");
            }

            std::map<ON_UUID, int, Rook::UuidLess> docTmIdToModelIdx;
            for (int tmIdx : textureMappingIndices)
            {
                const CRhinoTextureMapping& tm = pDoc->m_texture_mapping_table[tmIdx];
                if (tm.IsDeleted() || ON_UuidIsNil(tm.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced texture mapping is invalid");
                ON_TextureMapping copy(tm);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), tm.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add texture mapping component to ONX_Model");
                docTmIdToModelIdx[tm.Id()] = ref.ModelComponentIndex();
            }

            for (int hpIdx : hatchPatternIndices)
            {
                const CRhinoHatchPattern& hp = pDoc->m_hatchpattern_table[hpIdx];
                if (hp.IsDeleted() || ON_UuidIsNil(hp.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced hatch pattern is invalid");
                ON_HatchPattern copy(hp);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), hp.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add hatch pattern component to ONX_Model");
                docHpIdToModelIdx[hp.Id()] = ref.ModelComponentIndex();
            }

            for (int matIdx : materialIndices)
            {
                const CRhinoMaterial& mat = pDoc->m_material_table[matIdx];
                if (mat.IsDeleted() || ON_UuidIsNil(mat.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced material is invalid");
                ON_Material copy(mat);
                ON_ModelComponentReference ref = model.AddModelComponent(copy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), mat.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add material component to ONX_Model");
                docMatIdToModelIdx[mat.Id()] = ref.ModelComponentIndex();
            }

            const int layerTableCount = pDoc->m_layer_table.LayerCount();
            for (int lIdx : layersRootsFirst)
            {
                if (lIdx < 0 || lIdx >= layerTableCount)
                    throw SpecklePrepareError(500, "export_failed", "Layer index out of range");
                const CRhinoLayer& srcLayer = pDoc->m_layer_table[lIdx];
                if (srcLayer.IsDeleted() || ON_UuidIsNil(srcLayer.Id()))
                    throw SpecklePrepareError(500, "export_failed", "Referenced layer is invalid");

                ON_Layer layerCopy(srcLayer);
                const int srcMatIdx = srcLayer.RenderMaterialIndex();
                ON_UUID expectedLayerMatId = ON_nil_uuid;
                int expectedMatIdx = -1;
                if (srcMatIdx >= 0 && srcMatIdx < matCount)
                {
                    expectedLayerMatId = pDoc->m_material_table[srcMatIdx].Id();
                    expectedMatIdx = docMatIdToModelIdx.at(expectedLayerMatId);
                }
                layerCopy.SetRenderMaterialIndex(expectedMatIdx);

                const int srcLtIdx = srcLayer.LinetypeIndex();
                ON_UUID expectedLayerLtId = ON_nil_uuid;
                int expectedLtIdx = srcLtIdx < 0 ? srcLtIdx : -1;
                if (srcLtIdx >= 0 && srcLtIdx < ltCount)
                {
                    expectedLayerLtId = pDoc->m_linetype_table[srcLtIdx].Id();
                    expectedLtIdx = docLtIdToModelIdx.at(expectedLayerLtId);
                }
                layerCopy.SetLinetypeIndex(expectedLtIdx);

                ON_ModelComponentReference ref = model.AddModelComponent(layerCopy, false);
                if (ref.IsEmpty() || ON_UuidCompare(ref.ModelComponentId(), srcLayer.Id()) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add layer component to ONX_Model");

                auto verifyLayerRefs = [&](const ON_Layer* checkLayer) -> bool {
                    if (!checkLayer)
                        return false;
                    const int actualMatIdx = checkLayer->RenderMaterialIndex();
                    if (expectedMatIdx < 0)
                    {
                        if (actualMatIdx >= 0)
                            return false;
                    }
                    else if (model.ComponentFromIndex(ON_ModelComponent::Type::RenderMaterial, actualMatIdx).ModelComponentId() != expectedLayerMatId)
                    {
                        return false;
                    }
                    const int actualLtIdx = checkLayer->LinetypeIndex();
                    if (expectedLtIdx < 0)
                    {
                        if (actualLtIdx != expectedLtIdx)
                            return false;
                    }
                    else if (model.ComponentFromIndex(ON_ModelComponent::Type::LinePattern, actualLtIdx).ModelComponentId() != expectedLayerLtId)
                    {
                        return false;
                    }
                    return true;
                };

                const ON_Layer* addedLayer = ON_Layer::Cast(ref.ModelComponent());
                if (!verifyLayerRefs(addedLayer))
                {
                    const ON__UINT64 rsn = ref.ModelComponentRuntimeSerialNumber();
                    ref = ON_ModelComponentReference::Empty;
                    const ON_ModelComponentReference& primaryRef = model.ComponentFromRuntimeSerialNumber(rsn);
                    ON_Layer* mutLayer = ON_Layer::Cast(primaryRef.ExclusiveModelComponent());
                    if (!mutLayer)
                        throw SpecklePrepareError(500, "export_failed", "Layer component index remap mismatch could not be repaired");
                    mutLayer->SetRenderMaterialIndex(expectedMatIdx);
                    mutLayer->SetLinetypeIndex(expectedLtIdx);
                    const ON_ModelComponentReference& postRef = model.ComponentFromRuntimeSerialNumber(rsn);
                    if (!verifyLayerRefs(ON_Layer::Cast(postRef.ModelComponent())))
                        throw SpecklePrepareError(500, "export_failed", "Post-repair layer material/linetype verification failed");
                }
                docLayerIdToModelIdx[srcLayer.Id()] = ref.IsEmpty()
                    ? model.ComponentFromId(ON_ModelComponent::Type::Layer, srcLayer.Id()).ModelComponentIndex()
                    : ref.ModelComponentIndex();
            }

            auto addCheckedObject = [&](const CRhinoObject* srcObj, ON::object_mode targetMode, const ON_UUID* stagedUuidOverride = nullptr) -> ON_UUID {
                const ON_Object* srcGeom = srcObj->Geometry();
                if (!srcGeom)
                    throw SpecklePrepareError(500, "export_failed", "Object geometry pointer is null");
                std::unique_ptr<ON_Object> geomCopy(srcGeom->Duplicate());
                if (!geomCopy)
                    throw SpecklePrepareError(500, "export_failed", "Failed to duplicate object geometry");

                auto attrsCopy = std::make_unique<ON_3dmObjectAttributes>(srcObj->Attributes());
                if (stagedUuidOverride && !ON_UuidIsNil(*stagedUuidOverride))
                    attrsCopy->m_uuid = *stagedUuidOverride;
                if (ON_UuidIsNil(attrsCopy->m_uuid))
                    throw SpecklePrepareError(500, "export_failed", "Exported Rhino object has nil UUID");
                const ON_UUID expectedObjId = attrsCopy->m_uuid;
                attrsCopy->SetMode(targetMode);

                // Remap layer index explicitly by UUID
                const int srcLayerIdx = srcObj->Attributes().m_layer_index;
                if (srcLayerIdx < 0 || srcLayerIdx >= layerTableCount || pDoc->m_layer_table[srcLayerIdx].IsDeleted())
                    throw SpecklePrepareError(500, "export_failed", "Object references invalid doc layer");
                const ON_UUID expectedLayerId = pDoc->m_layer_table[srcLayerIdx].Id();
                const int mappedLayerIdx = docLayerIdToModelIdx.at(expectedLayerId);
                attrsCopy->m_layer_index = mappedLayerIdx;

                // Remap material index explicitly by UUID
                const int srcMatIdx = srcObj->Attributes().m_material_index;
                ON_UUID expectedMatId = ON_nil_uuid;
                int mappedMatIdx = -1;
                if (srcMatIdx >= 0 && srcMatIdx < matCount)
                {
                    expectedMatId = pDoc->m_material_table[srcMatIdx].Id();
                    mappedMatIdx = docMatIdToModelIdx.at(expectedMatId);
                }
                attrsCopy->m_material_index = mappedMatIdx;

                // Remap linetype index preserving negative system linetypes
                const int srcLtIdx = srcObj->Attributes().m_linetype_index;
                ON_UUID expectedLtId = ON_nil_uuid;
                int mappedLtIdx = srcLtIdx < 0 ? srcLtIdx : -1;
                if (srcLtIdx >= 0 && srcLtIdx < ltCount)
                {
                    expectedLtId = pDoc->m_linetype_table[srcLtIdx].Id();
                    mappedLtIdx = docLtIdToModelIdx.at(expectedLtId);
                }
                attrsCopy->m_linetype_index = mappedLtIdx;

                // Remap groups explicitly by UUID
                ON_SimpleArray<int> srcGrps;
                srcObj->Attributes().GetGroupList(srcGrps);
                attrsCopy->RemoveFromAllGroups();
                std::vector<ON_UUID> expectedGroupIds;
                for (int i = 0; i < srcGrps.Count(); ++i)
                {
                    const int gIdx = srcGrps[i];
                    if (gIdx >= 0 && gIdx < grpCount && pDoc->m_group_table[gIdx] &&
                        !pDoc->m_group_table[gIdx]->IsDeleted())
                    {
                        const ON_UUID gId = pDoc->m_group_table[gIdx]->Id();
                        attrsCopy->AddToGroup(docGroupIdToModelIdx.at(gId));
                        expectedGroupIds.push_back(gId);
                    }
                }

                // Reset runtime texture mapping channel indices or remap to destination model index
                for (int ri = 0; ri < attrsCopy->m_rendering_attributes.m_mappings.Count(); ++ri)
                {
                    auto& channels = attrsCopy->m_rendering_attributes.m_mappings[ri].m_mapping_channels;
                    for (int ci = 0; ci < channels.Count(); ++ci)
                    {
                        auto tmIt = docTmIdToModelIdx.find(channels[ci].m_mapping_id);
                        channels[ci].m_mapping_index = (tmIt != docTmIdToModelIdx.end()) ? tmIt->second : -1;
                    }
                }

                // Remap ON_Hatch pattern index (stored on ON_Hatch geometry), preserving valid negative system indices (e.g. -6 Grid)
                int expectedHpIdx = -1;
                bool hasHatch = false;
                if (ON_Hatch* hatchCopy = ON_Hatch::Cast(geomCopy.get()))
                {
                    hasHatch = true;
                    const int srcHpIdx = hatchCopy->PatternIndex();
                    if (srcHpIdx < 0)
                    {
                        expectedHpIdx = srcHpIdx;
                    }
                    else
                    {
                        if (srcHpIdx >= hpCount)
                            throw SpecklePrepareError(500, "export_failed", "Hatch references unresolved pattern index");
                        const ON_UUID hpId = pDoc->m_hatchpattern_table[srcHpIdx].Id();
                        expectedHpIdx = docHpIdToModelIdx.at(hpId);
                        hatchCopy->SetPatternIndex(expectedHpIdx);
                    }
                }

                ON_ModelComponentReference gref = model.AddManagedModelGeometryComponent(
                    geomCopy.release(), attrsCopy.release(), false);
                if (gref.IsEmpty() || ON_UuidCompare(gref.ModelComponentId(), expectedObjId) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add geometry component to ONX_Model");

                auto verifyModelAttrs = [&](const ON_ModelGeometryComponent* checkMgc) -> bool {
                    if (!checkMgc)
                        return false;
                    const ON_3dmObjectAttributes* checkAttrs = checkMgc->Attributes(nullptr);
                    if (!checkAttrs)
                        return false;
                    if (checkAttrs->Mode() != targetMode)
                        return false;
                    if (model.ComponentFromIndex(ON_ModelComponent::Type::Layer, checkAttrs->m_layer_index).ModelComponentId() != expectedLayerId)
                        return false;
                    if (mappedMatIdx < 0)
                    {
                        if (checkAttrs->m_material_index >= 0)
                            return false;
                    }
                    else if (model.ComponentFromIndex(ON_ModelComponent::Type::RenderMaterial, checkAttrs->m_material_index).ModelComponentId() != expectedMatId)
                    {
                        return false;
                    }
                    if (mappedLtIdx < 0)
                    {
                        if (checkAttrs->m_linetype_index != mappedLtIdx)
                            return false;
                    }
                    else if (model.ComponentFromIndex(ON_ModelComponent::Type::LinePattern, checkAttrs->m_linetype_index).ModelComponentId() != expectedLtId)
                    {
                        return false;
                    }
                    ON_SimpleArray<int> checkGrps;
                    checkAttrs->GetGroupList(checkGrps);
                    if (static_cast<size_t>(checkGrps.Count()) != expectedGroupIds.size())
                        return false;
                    for (size_t gi = 0; gi < expectedGroupIds.size(); ++gi)
                    {
                        if (model.ComponentFromIndex(ON_ModelComponent::Type::Group, checkGrps[static_cast<int>(gi)]).ModelComponentId() != expectedGroupIds[gi])
                            return false;
                    }
                    if (hasHatch)
                    {
                        const ON_Hatch* checkHatch = ON_Hatch::Cast(checkMgc->Geometry(nullptr));
                        if (!checkHatch || checkHatch->PatternIndex() != expectedHpIdx)
                            return false;
                    }
                    return true;
                };

                // Readback verify resolved component references; apply ExclusiveAttributes fixup if OpenNURBS remapped
                const ON_ModelGeometryComponent* mgc = ON_ModelGeometryComponent::Cast(gref.ModelComponent());
                if (!verifyModelAttrs(mgc))
                {
                    const ON__UINT64 rsn = gref.ModelComponentRuntimeSerialNumber();
                    gref = ON_ModelComponentReference::Empty;
                    const ON_ModelComponentReference& primaryRef = model.ComponentFromRuntimeSerialNumber(rsn);
                    ON_ModelComponent* excl = primaryRef.ExclusiveModelComponent();
                    ON_ModelGeometryComponent* exclMgc = ON_ModelGeometryComponent::Cast(excl);
                    ON_3dmObjectAttributes* mutAttrs = exclMgc ? exclMgc->ExclusiveAttributes() : nullptr;
                    if (!mutAttrs)
                        throw SpecklePrepareError(500, "export_failed", "Component index remap mismatch could not be repaired");
                    mutAttrs->SetMode(targetMode);
                    mutAttrs->m_layer_index = mappedLayerIdx;
                    mutAttrs->m_material_index = mappedMatIdx;
                    mutAttrs->m_linetype_index = mappedLtIdx;
                    mutAttrs->RemoveFromAllGroups();
                    for (const ON_UUID& gId : expectedGroupIds)
                        mutAttrs->AddToGroup(docGroupIdToModelIdx.at(gId));
                    const ON_ModelGeometryComponent& verifyMgc = model.ModelGeometryComponentFromId(expectedObjId);
                    if (!verifyModelAttrs(&verifyMgc))
                    {
                        throw SpecklePrepareError(500, "export_failed", "Post-repair component reference verification failed");
                    }
                }
                return expectedObjId;
            };

            std::map<ON_UUID, bool, Rook::UuidLess> addedMemberIds;
            for (const ON_UUID& defId : bottomUpDefOrder)
            {
                const int idefIdx = pDoc->m_instance_definition_table.FindInstanceDefinition(defId, false);
                const CRhinoInstanceDefinition* idef =
                    (idefIdx >= 0 && idefIdx < pDoc->m_instance_definition_table.InstanceDefinitionCount())
                        ? pDoc->m_instance_definition_table[idefIdx]
                        : nullptr;
                if (!idef)
                    throw SpecklePrepareError(500, "export_failed", "Instance definition vanished during export");
                const DefInspection& info = defCache.at(defId);
                ON_SimpleArray<ON_UUID> memberUuids;
                for (const CRhinoObject* mObj : info.directMembers)
                {
                    const ON_UUID mUuid = mObj->Attributes().m_uuid;
                    if (addedMemberIds.emplace(mUuid, true).second)
                        addCheckedObject(mObj, ON::idef_object);
                    memberUuids.Append(mUuid);
                }
                ON_InstanceDefinition idefCopy(*idef);
                if (idefCopy.InstanceDefinitionType() == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Linked ||
                    idefCopy.InstanceDefinitionType() == ON_InstanceDefinition::IDEF_UPDATE_TYPE::LinkedAndEmbedded)
                {
                    if (!idefCopy.SetInstanceDefinitionType(ON_InstanceDefinition::IDEF_UPDATE_TYPE::Static))
                    {
                        throw SpecklePrepareError(
                            500,
                            "export_failed",
                            "Failed to convert linked instance definition to Static snapshot");
                    }
                }
                idefCopy.SetInstanceGeometryIdList(memberUuids);
                ON_ModelComponentReference defRef = model.AddModelComponent(idefCopy, false);
                if (defRef.IsEmpty() || ON_UuidCompare(defRef.ModelComponentId(), defId) != 0)
                    throw SpecklePrepareError(500, "export_failed", "Failed to add instance definition to ONX_Model");
            }

            for (const CRhinoObject* rootObj : exportRoots)
            {
                const auto stIt = rootStagedByObjId.find(rootObj->Attributes().m_uuid);
                const ON_UUID* stagedOverride =
                    (stIt != rootStagedByObjId.end() && stIt->second.remapped) ? &stIt->second.stagedUuid : nullptr;
                addCheckedObject(rootObj, rootObj->Attributes().Mode(), stagedOverride);
            }

            // Create temporary file relative to pinned hDir via NtCreateFile (directory-handle-bound!)
            static LONG s_tempCounter = 0;
            const LONG ctr = ::InterlockedIncrement(&s_tempCounter);
            const std::wstring wFinalBareName = Utf8ToWide(fileNameUtf8);
            const std::wstring wTempRelName = wFinalBareName + L".tmp." +
                std::to_wstring(::GetCurrentProcessId()) + L"." + std::to_wstring(ctr) + L".part";

            HMODULE hNtDll = ::GetModuleHandleW(L"ntdll.dll");
            auto pNtCreateFile = hNtDll
                ? reinterpret_cast<NtCreateFileFn>(::GetProcAddress(hNtDll, "NtCreateFile"))
                : nullptr;
            auto pNtSetInformationFile = hNtDll
                ? reinterpret_cast<NtSetInformationFileFn>(::GetProcAddress(hNtDll, "NtSetInformationFile"))
                : nullptr;
            if (!pNtCreateFile || !pNtSetInformationFile)
                throw SpecklePrepareError(500, "export_failed", "NtCreateFile/NtSetInformationFile unavailable in ntdll.dll");

            RookUnicodeString relUc{};
            relUc.Length = static_cast<USHORT>(wTempRelName.size() * sizeof(wchar_t));
            relUc.MaximumLength = static_cast<USHORT>(relUc.Length + sizeof(wchar_t));
            relUc.Buffer = const_cast<wchar_t*>(wTempRelName.c_str());

            RookObjectAttributes objAttr{};
            objAttr.Length = sizeof(RookObjectAttributes);
            objAttr.RootDirectory = hDirHandle;
            objAttr.ObjectName = &relUc;
            objAttr.Attributes = 0x00000040UL; // OBJ_CASE_INSENSITIVE

            RookIoStatusBlock iosb{};
            ScopedWinHandle hOrig;
            const LONG ntStatus = pNtCreateFile(
                &hOrig.h,
                GENERIC_READ | GENERIC_WRITE | DELETE | SYNCHRONIZE,
                &objAttr,
                &iosb,
                nullptr,
                FILE_ATTRIBUTE_NORMAL,
                FILE_SHARE_DELETE,
                2UL, // FILE_CREATE (exclusive create relative to hDir)
                0x00200060UL, // FILE_OPEN_REPARSE_POINT | FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT
                nullptr,
                0);
            if (ntStatus < 0 || hOrig.h == INVALID_HANDLE_VALUE)
                throw SpecklePrepareError(500, "export_failed", "Relative NtCreateFile failed inside stagingDir");

            auto markDeleteOnClose = [&]() {
                if (hOrig.h != INVALID_HANDLE_VALUE)
                {
                    FILE_DISPOSITION_INFO disp{};
                    disp.DeleteFile = TRUE;
                    ::SetFileInformationByHandle(hOrig.h, FileDispositionInfo, &disp, sizeof(disp));
                }
            };

            try
            {
                HANDLE hDup = INVALID_HANDLE_VALUE;
                if (!::DuplicateHandle(
                        ::GetCurrentProcess(), hOrig.h,
                        ::GetCurrentProcess(), &hDup,
                        0, FALSE, DUPLICATE_SAME_ACCESS))
                {
                    throw SpecklePrepareError(500, "export_failed", "DuplicateHandle failed for .3dm stream");
                }
                const int crtFd = ::_open_osfhandle(reinterpret_cast<intptr_t>(hDup), _O_RDWR | _O_BINARY);
                if (crtFd == -1)
                {
                    ::CloseHandle(hDup);
                    throw SpecklePrepareError(500, "export_failed", "_open_osfhandle failed for .3dm stream");
                }
                struct ScopedCrtFile
                {
                    FILE* fp = nullptr;
                    ~ScopedCrtFile()
                    {
                        if (fp)
                            ::fclose(fp);
                    }
                    void CloseChecked(HANDLE hFile)
                    {
                        if (!fp)
                            return;
                        FILE* toClose = fp;
                        fp = nullptr;
                        const bool flushCrtOk = (::fflush(toClose) == 0);
                        const bool flushOsOk = (::FlushFileBuffers(hFile) != FALSE);
                        const bool closeOk = (::fclose(toClose) == 0);
                        if (!flushCrtOk || !flushOsOk || !closeOk)
                            throw SpecklePrepareError(500, "export_failed", "Failed flushing/closing staged .3dm stream");
                    }
                };
                ScopedCrtFile crtFile{::_fdopen(crtFd, "wb")};
                if (!crtFile.fp)
                {
                    ::_close(crtFd);
                    throw SpecklePrepareError(500, "export_failed", "_fdopen failed for .3dm stream");
                }

                bool writeOk = false;
                {
                    ON_BinaryFile archive(ON::archive_mode::write3dm, crtFile.fp);
                    archive.EnableMemoryBuffer();
                    writeOk = model.Write(archive, 0, nullptr);
                }
                crtFile.CloseChecked(hOrig.h);

                if (!writeOk)
                    throw SpecklePrepareError(500, "export_failed", "ONX_Model::Write failed");

                LARGE_INTEGER fileSize{};
                if (!::GetFileSizeEx(hOrig.h, &fileSize) || fileSize.QuadPart <= 0)
                    throw SpecklePrepareError(500, "export_failed", "Written .3dm file is empty or unreadable");
                if (fileSize.QuadPart > maxFileBytes)
                {
                    throw SpecklePrepareError(
                        413,
                        "payload_limit_exceeded",
                        "Prepared .3dm archive exceeds 64 MiB limit");
                }

                // Compute exact SHA-256 directly from hOrig and verify full byte count read
                LARGE_INTEGER zeroPos{};
                if (!::SetFilePointerEx(hOrig.h, zeroPos, nullptr, FILE_BEGIN))
                    throw SpecklePrepareError(500, "export_failed", "SetFilePointerEx failed reading .3dm SHA-256");
                Sha256Hasher fileHasher;
                std::vector<uint8_t> readBuf(65536);
                DWORD bytesRead = 0;
                uint64_t totalHashed = 0;
                while (true)
                {
                    if (!::ReadFile(hOrig.h, readBuf.data(), static_cast<DWORD>(readBuf.size()), &bytesRead, nullptr))
                        throw SpecklePrepareError(500, "export_failed", "ReadFile failed computing .3dm SHA-256");
                    if (bytesRead == 0)
                        break;
                    fileHasher.Update(readBuf.data(), bytesRead);
                    totalHashed += static_cast<uint64_t>(bytesRead);
                }
                if (totalHashed != static_cast<uint64_t>(fileSize.QuadPart))
                    throw SpecklePrepareError(500, "export_failed", "Short read computing .3dm SHA-256");

                const ULONG bareBytes = static_cast<ULONG>(wFinalBareName.size() * sizeof(wchar_t));
                const size_t renameStructSize = offsetof(RookFileRenameInformation, FileName) + bareBytes;
                std::vector<uint8_t> renameBuf(renameStructSize, 0);
                auto* renameInfo = reinterpret_cast<RookFileRenameInformation*>(renameBuf.data());
                renameInfo->ReplaceIfExists = FALSE;
                renameInfo->RootDirectory = hDirHandle;
                renameInfo->FileNameLength = bareBytes;
                std::memcpy(renameInfo->FileName, wFinalBareName.c_str(), bareBytes);

                RookIoStatusBlock renameIosb{};
                const LONG ntRenameStatus = pNtSetInformationFile(
                    hOrig.h,
                    &renameIosb,
                    renameInfo,
                    static_cast<ULONG>(renameStructSize),
                    10UL); // FileRenameInformation
                if (ntRenameStatus < 0)
                {
                    const bool isCollision = (ntRenameStatus == static_cast<LONG>(0xC0000035L));
                    std::ostringstream oss;
                    oss << "Atomic directory-bound rename of prepared .3dm failed (NTSTATUS 0x"
                        << std::hex << static_cast<ULONG>(ntRenameStatus) << ")";
                    throw SpecklePrepareError(
                        isCollision ? 400 : 500,
                        isCollision ? "invalid_input" : "export_failed",
                        oss.str());
                }
                hOrig.Close();

                resultData["dryRunDigestOnly"] = false;
                resultData["filePath"] = Rook::WideToUtf8((canonDir + L"\\" + wFinalBareName).c_str());
                resultData["fileName"] = fileNameUtf8;
                resultData["fileSizeBytes"] = fileSize.QuadPart;
                resultData["fileSha256"] = fileHasher.HexDigest();
                return resultData;
            }
            catch (...)
            {
                markDeleteOnClose();
                hOrig.Close();
                throw;
            }
        });

        nlohmann::json resultData = future.get();
        CRookServer::SendSuccess(res, resultData);
    }
    catch (const StrictDocError& ex)
    {
        SendSpecklePrepareError(res, SpecklePrepareError(400, ex.code, ex.what()));
    }
    catch (const SpecklePrepareError& ex)
    {
        SendSpecklePrepareError(res, ex);
    }
    catch (const std::exception& ex)
    {
        SendSpecklePrepareError(res, SpecklePrepareError(500, "export_failed", ex.what()));
    }
}

} // namespace Handlers
} // namespace Rook
