// GeometryFeaturesService.h
//
// Lazy, cached Tier-2 exact OpenNURBS mass-property evaluation (POST /scene/graph/geometry/features).
// Header-only to avoid .vcxproj changes, following ExactAdjacencyService's Meyers singleton
// trivial-destructor teardown contract (never calls Dispatch()/EnqueueAction() in dtor).

#pragma once

#include "SceneGraph/SceneGraph.h"
#include "SceneGraph/SceneGeometryCapture.h"
#include "Threading/MainThreadDispatcher.h"
#include "Models/DocumentHelpers.h"

#include <algorithm>
#include <cmath>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace Rook {

struct GeometryFeatureItem {
    std::string objectId;
    std::string geometryType;
    bool isSolid = false;
    bool isClosed = false;
    std::string status = "not_found"; // "ok"|"open_surface"|"unsupported_geometry"|"skipped_face_cap"|"not_found"
    bool hasVolume = false;
    double trueVolume = 0.0;
    bool hasArea = false;
    double trueArea = 0.0;
    double obbVolume = 0.0;
    double aabbVolume = 0.0;
    std::string obbMethod;   // How each box was measured; see BoxQuality
    std::string aabbMethod;
    bool hasFillRatio = false;
    double fillRatio = 0.0;
    bool hasAabbFillRatio = false;
    double aabbFillRatio = 0.0;
};

struct GeometryFeaturesBatchResult {
    unsigned int documentSerialNumber = 0;
    int graphSequence = 0;
    std::string lengthUnit = "unknown";
    std::vector<GeometryFeatureItem> items;
};

class GeometryFeaturesService {
public:
    static constexpr int kMaxBatchObjects = 64;
    static constexpr int kMaxMassPropsFaces = 4000;
    static constexpr unsigned int kMaxSubDFaces = 1000;
    static constexpr size_t kMaxCacheEntries = 2048;

    static GeometryFeaturesService& Instance()
    {
        static GeometryFeaturesService inst;
        return inst;
    }

    GeometryFeaturesBatchResult ComputeBatch(
        const std::vector<std::string>& rawObjectIds,
        int maxObjects,
        const StrictDocRequest& strictReq,
        const std::string& liveGenId)
    {
        const int clampedMax = (std::max)(1, (std::min)(maxObjects, kMaxBatchObjects));
        std::vector<std::string> requestedIds;
        requestedIds.reserve((std::min)(rawObjectIds.size(), static_cast<size_t>(clampedMax)));
        std::unordered_set<std::string> seenIds;
        for (const std::string& rawId : rawObjectIds)
        {
            if (static_cast<int>(requestedIds.size()) >= clampedMax)
                break;
            if (rawId.empty() || !seenIds.insert(rawId).second)
                continue;
            requestedIds.push_back(rawId);
        }

        auto snapshot = CSceneGraph::Instance().ReadFreshSnapshot();
        const int currentGraphSeq = snapshot ? snapshot->sequence : 0;

        auto fut = CMainThreadDispatcher::Instance().Dispatch(
            [this, strictReq, liveGenId, requestedIds, snapshot, currentGraphSeq]() -> GeometryFeaturesBatchResult
        {
            CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId);
            const unsigned int docSn = pDoc->RuntimeSerialNumber();
            const std::string unitName = LengthUnitName(
                pDoc->Properties().ModelUnitsAndTolerances().m_unit_system.UnitSystem());

            std::vector<GeometryFeatureItem> items;
            items.reserve(requestedIds.size());
            std::vector<std::pair<std::string, GeometryFeatureItem>> newCacheEntries;

            {
                std::lock_guard<std::mutex> lk(m_cacheMutex);
                if (docSn != m_lastDocSerial || currentGraphSeq != m_lastGraphSeq)
                {
                    m_cache.clear();
                    m_lastDocSerial = docSn;
                    m_lastGraphSeq = currentGraphSeq;
                }
            }

            for (const std::string& idStr : requestedIds)
            {
                bool hit = false;
                GeometryFeatureItem item;
                {
                    std::lock_guard<std::mutex> lk(m_cacheMutex);
                    if (docSn == m_lastDocSerial && currentGraphSeq == m_lastGraphSeq)
                    {
                        auto cit = m_cache.find(idStr);
                        if (cit != m_cache.end())
                        {
                            item = cit->second;
                            hit = true;
                        }
                    }
                }
                if (hit)
                {
                    items.push_back(std::move(item));
                    continue;
                }

                item = EvaluateSingleObject(*pDoc, idStr, snapshot.get());
                if (item.status != "not_found")
                    newCacheEntries.emplace_back(idStr, item);
                items.push_back(std::move(item));
            }

            if (!newCacheEntries.empty())
            {
                std::lock_guard<std::mutex> lk(m_cacheMutex);
                if (docSn != m_lastDocSerial || currentGraphSeq != m_lastGraphSeq)
                {
                    m_cache.clear();
                    m_lastDocSerial = docSn;
                    m_lastGraphSeq = currentGraphSeq;
                }
                if (m_cache.size() + newCacheEntries.size() > kMaxCacheEntries)
                    m_cache.clear();
                for (auto& kv : newCacheEntries)
                    m_cache[kv.first] = kv.second;
            }

            GeometryFeaturesBatchResult res;
            res.documentSerialNumber = docSn;
            res.graphSequence = currentGraphSeq;
            res.lengthUnit = unitName;
            res.items = std::move(items);
            return res;
        });

        try
        {
            return fut.get();
        }
        catch (const StrictDocError&)
        {
            throw;
        }
        catch (const std::exception& e)
        {
            const std::string what = e.what();
            const bool transient = (what.find("busy") != std::string::npos) ||
                                   (what.find("not running") != std::string::npos);
            if (transient)
                throw std::runtime_error(std::string("dispatcher_busy_retry: ") + what);
            throw;
        }
    }

private:
    GeometryFeaturesService() = default;
    ~GeometryFeaturesService() = default;

    std::mutex m_cacheMutex;
    std::unordered_map<std::string, GeometryFeatureItem> m_cache;
    unsigned int m_lastDocSerial = 0;
    int m_lastGraphSeq = -1;

    static std::string LengthUnitName(ON::LengthUnitSystem u)
    {
        switch (u)
        {
            case ON::LengthUnitSystem::Millimeters:  return "millimeters";
            case ON::LengthUnitSystem::Centimeters:  return "centimeters";
            case ON::LengthUnitSystem::Meters:       return "meters";
            case ON::LengthUnitSystem::Kilometers:   return "kilometers";
            case ON::LengthUnitSystem::Inches:       return "inches";
            case ON::LengthUnitSystem::Feet:         return "feet";
            case ON::LengthUnitSystem::Yards:        return "yards";
            case ON::LengthUnitSystem::Miles:        return "miles";
            case ON::LengthUnitSystem::Microinches:  return "microinches";
            case ON::LengthUnitSystem::Mils:         return "mils";
            case ON::LengthUnitSystem::Microns:      return "microns";
            case ON::LengthUnitSystem::Nanometers:   return "nanometers";
            case ON::LengthUnitSystem::Angstroms:    return "angstroms";
            case ON::LengthUnitSystem::Decimeters:   return "decimeters";
            default:                                 return "unknown";
        }
    }

    static double ClampFillRatio(double raw)
    {
        if (!std::isfinite(raw) || raw < 0.0) return 0.0;
        return (std::min)(raw, 1.05);
    }

    static GeometryFeatureItem EvaluateSingleObject(
        CRhinoDoc& doc,
        const std::string& idStr,
        const SceneGraphSnapshot* snapshot)
    {
        GeometryFeatureItem item;
        item.objectId = idStr;

        ON_UUID uuid = ON_UuidFromString(idStr.c_str());
        if (ON_UuidIsNil(uuid))
        {
            item.status = "not_found";
            return item;
        }
        const CRhinoObject* obj = doc.LookupObject(uuid);
        if (!obj || obj->IsDeleted())
        {
            item.status = "not_found";
            return item;
        }

        item.geometryType = ObjectTypeToString(obj->ObjectType());

        // Resolve aabbVolume & obbVolume from SceneGraph node if published, else live tight capture
        double obbVol = 0.0;
        double aabbVol = 0.0;
        if (snapshot)
        {
            auto nit = snapshot->nodes.find(idStr);
            if (nit != snapshot->nodes.end())
            {
                aabbVol = nit->second.metrics.volume;
                item.aabbMethod = nit->second.bboxQuality.method;
                if (nit->second.obb.valid)
                {
                    obbVol = nit->second.obb.volume;
                    item.obbMethod = nit->second.obb.quality.method;
                }
            }
        }
        if (obbVol <= 0.0 || aabbVol <= 0.0)
        {
            ObjectEvent ev;
            CaptureObjectSceneFeatures(doc, *obj, ev);
            if (ev.bboxValid && aabbVol <= 0.0)
            {
                const double dx = ev.bboxMax[0] - ev.bboxMin[0];
                const double dy = ev.bboxMax[1] - ev.bboxMin[1];
                const double dz = ev.bboxMax[2] - ev.bboxMin[2];
                aabbVol = dx * dy * dz;
                item.aabbMethod = ev.bboxQuality.method;
            }
            if (ev.obb.valid && obbVol <= 0.0)
            {
                obbVol = ev.obb.volume;
                item.obbMethod = ev.obb.quality.method;
            }
        }
        item.obbVolume = obbVol;
        item.aabbVolume = aabbVol;

        if (CRhinoInstanceObject::Cast(obj) != nullptr)
        {
            TopologyMetrics tm;
            SceneCaptureDetail::ExtractTopologyMetrics(doc, *obj, tm);
            item.isSolid = tm.isSolid;
            item.isClosed = tm.isClosed;
            item.status = "unsupported_geometry";
            return item;
        }

        const ON_Geometry* geom = obj->Geometry();
        if (!geom || ON_Curve::Cast(geom) || ON_Point::Cast(geom) || ON_PointCloud::Cast(geom))
        {
            item.status = "unsupported_geometry";
            return item;
        }

        if (const ON_Extrusion* ext = ON_Extrusion::Cast(geom))
        {
            item.isSolid = ext->IsSolid();
            item.isClosed = item.isSolid;
            std::unique_ptr<ON_Brep> brep(ext->BrepForm());
            if (!brep)
            {
                item.status = "unsupported_geometry";
                return item;
            }
            if (brep->m_F.Count() > kMaxMassPropsFaces)
            {
                item.status = "skipped_face_cap";
                return item;
            }
            EvaluateBrepMassProps(*brep, item);
            return item;
        }

        if (const ON_Brep* brep = ON_Brep::Cast(geom))
        {
            item.isSolid = brep->IsSolid();
            bool bOri = false, bBoundary = false;
            item.isClosed = item.isSolid || (brep->IsManifold(&bOri, &bBoundary) && !bBoundary);
            if (brep->m_F.Count() > kMaxMassPropsFaces)
            {
                item.status = "skipped_face_cap";
                return item;
            }
            EvaluateBrepMassProps(*brep, item);
            return item;
        }

        if (const ON_SubD* subd = ON_SubD::Cast(geom))
        {
            item.isSolid = subd->IsSolid();
            bool bOri = false, bBoundary = false;
            item.isClosed = item.isSolid || (subd->IsManifold(bOri, bBoundary) && !bBoundary);
            if (subd->FaceCount() > kMaxSubDFaces)
            {
                item.status = "skipped_face_cap";
                return item;
            }
            std::unique_ptr<ON_Brep> brep(subd->GetSurfaceBrep(ON_SubDToBrepParameters::Default, nullptr));
            if (!brep)
            {
                item.status = "unsupported_geometry";
                return item;
            }
            EvaluateBrepMassProps(*brep, item);
            return item;
        }

        if (const ON_Mesh* mesh = ON_Mesh::Cast(geom))
        {
            item.isSolid = mesh->IsSolid();
            item.isClosed = mesh->IsClosed();
            if (mesh->m_F.Count() > kMaxMassPropsFaces * 4)
            {
                item.status = "skipped_face_cap";
                return item;
            }
            if (item.isSolid || item.isClosed)
            {
                ON_MassProperties mp;
                if (mesh->VolumeMassProperties(mp, true, false, false, false))
                {
                    item.hasVolume = true;
                    item.trueVolume = std::abs(mp.Volume());
                }
            }
            ON_MassProperties amp;
            if (mesh->AreaMassProperties(amp, true, false, false, false))
            {
                item.hasArea = true;
                item.trueArea = std::abs(amp.Area());
            }
            FinalizeMassPropsStatus(item);
            return item;
        }

        if (const ON_Surface* srf = ON_Surface::Cast(geom))
        {
            item.isSolid = false;
            item.isClosed = srf->IsClosed(0) && srf->IsClosed(1);
            ON_MassProperties amp;
            if (srf->AreaMassProperties(amp, true, false, false, false))
            {
                item.hasArea = true;
                item.trueArea = std::abs(amp.Area());
            }
            FinalizeMassPropsStatus(item);
            return item;
        }

        item.status = "unsupported_geometry";
        return item;
    }

    static void EvaluateBrepMassProps(const ON_Brep& brep, GeometryFeatureItem& item)
    {
        if (item.isSolid)
        {
            ON_MassProperties mp;
            if (brep.VolumeMassProperties(mp, true, false, false, false))
            {
                item.hasVolume = true;
                item.trueVolume = std::abs(mp.Volume());
            }
        }
        ON_MassProperties amp;
        if (brep.AreaMassProperties(amp, true, false, false, false))
        {
            item.hasArea = true;
            item.trueArea = std::abs(amp.Area());
        }
        FinalizeMassPropsStatus(item);
    }

    static void FinalizeMassPropsStatus(GeometryFeatureItem& item)
    {
        if (item.hasVolume && item.trueVolume > 0.0)
        {
            if (item.obbVolume > 1e-12)
            {
                item.hasFillRatio = true;
                item.fillRatio = ClampFillRatio(item.trueVolume / item.obbVolume);
            }
            if (item.aabbVolume > 1e-12)
            {
                item.hasAabbFillRatio = true;
                item.aabbFillRatio = ClampFillRatio(item.trueVolume / item.aabbVolume);
            }
        }
        if (item.isSolid || item.isClosed)
            item.status = (item.hasVolume || item.hasArea) ? "ok" : "non_volumetric";
        else
            item.status = item.hasArea ? "open_surface" : "non_volumetric";
    }
};

} // namespace Rook
