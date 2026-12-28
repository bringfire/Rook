// SceneGeometryCapture.h
//
// Header-only deterministic Tier-1 OBB (Jacobi PCA + GetTightBoundingBox) and
// OpenNURBS topology extraction shared by CSceneGraph::CaptureReconcileData and
// CSceneGraphWatcher::CaptureEvent. Must be called ONLY on Rhino's UI thread
// except InvalidateIdefPcaCache (which is mutex-guarded).

#pragma once

#include "SceneGraph/SceneGraphModels.h"
#include "Models/DocumentHelpers.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace Rook {

namespace SceneCaptureDetail {

static constexpr int kMaxPcaVertices = 512;
static constexpr int kMaxTopoFaces = 512;
static constexpr int kMaxTightMeshVerts = 50000;
static constexpr int kMaxIdefDepth = 8;
static constexpr int kMaxIdefObjects = 256;
static constexpr double kPi = 3.14159265358979323846;

struct CachedIdefPoints {
    uint32_t dataCrc = 0;
    int objectCount = 0;
    bool truncated = false;
    std::vector<ON_3dPoint> points;
};

struct IdefPcaCacheStore {
    std::mutex mutex;
    // Key: (uint64_t(docRuntimeSerial) << 32) | uint32_t(idefIndex)
    std::unordered_map<uint64_t, CachedIdefPoints> entries;
};

inline IdefPcaCacheStore& GetIdefPcaCache()
{
    static IdefPcaCacheStore store;
    return store;
}

inline ON_3dVector CanonicalizeUnitAxis(ON_3dVector v)
{
    if (!v.Unitize())
        return ON_3dVector::ZAxis;
    if (v.z < -1e-9 ||
        (std::abs(v.z) <= 1e-9 && v.x < -1e-9) ||
        (std::abs(v.z) <= 1e-9 && std::abs(v.x) <= 1e-9 && v.y < 0.0))
    {
        v = -v;
    }
    return v;
}

inline std::array<double, 3> ToArr(const ON_3dVector& v)
{
    return { v.x, v.y, v.z };
}

// Pure double 3x3 cyclic Jacobi eigensolver returning eigenvalues ascending (0 <= 1 <= 2)
// and right-handed orthonormal columns in `axes[0], axes[1], axes[2]`.
inline void JacobiPca3x3(
    const std::vector<ON_3dPoint>& pts,
    std::array<ON_3dVector, 3>& axesOut,
    ON_3dPoint& centroidOut)
{
    axesOut[0] = ON_3dVector::XAxis;
    axesOut[1] = ON_3dVector::YAxis;
    axesOut[2] = ON_3dVector::ZAxis;
    centroidOut = ON_3dPoint::Origin;
    if (pts.empty())
        return;

    ON_3dPoint mean(0.0, 0.0, 0.0);
    for (const auto& p : pts)
        mean += p;
    mean /= static_cast<double>(pts.size());
    centroidOut = mean;

    double a[3][3] = { {0,0,0}, {0,0,0}, {0,0,0} };
    for (const auto& p : pts)
    {
        const double x = p.x - mean.x;
        const double y = p.y - mean.y;
        const double z = p.z - mean.z;
        a[0][0] += x * x;
        a[0][1] += x * y;
        a[0][2] += x * z;
        a[1][1] += y * y;
        a[1][2] += y * z;
        a[2][2] += z * z;
    }
    a[1][0] = a[0][1];
    a[2][0] = a[0][2];
    a[2][1] = a[1][2];

    double v[3][3] = { {1,0,0}, {0,1,0}, {0,0,1} };
    for (int sweep = 0; sweep < 30; ++sweep)
    {
        double off = std::abs(a[0][1]) + std::abs(a[0][2]) + std::abs(a[1][2]);
        if (off <= 1e-18)
            break;

        const int pairs[3][2] = { {0, 1}, {0, 2}, {1, 2} };
        for (int k = 0; k < 3; ++k)
        {
            const int p = pairs[k][0];
            const int q = pairs[k][1];
            const double apq = a[p][q];
            if (std::abs(apq) <= 1e-20)
                continue;
            const double tau = (a[q][q] - a[p][p]) / (2.0 * apq);
            const double t = (tau >= 0.0)
                ? (1.0 / (tau + std::sqrt(1.0 + tau * tau)))
                : (-1.0 / (-tau + std::sqrt(1.0 + tau * tau)));
            const double c = 1.0 / std::sqrt(1.0 + t * t);
            const double s = t * c;

            const double app = a[p][p];
            const double aqq = a[q][q];
            a[p][p] = app - t * apq;
            a[q][q] = aqq + t * apq;
            a[p][q] = 0.0;
            a[q][p] = 0.0;

            for (int r = 0; r < 3; ++r)
            {
                if (r == p || r == q) continue;
                const double arp = a[r][p];
                const double arq = a[r][q];
                a[r][p] = a[p][r] = c * arp - s * arq;
                a[r][q] = a[q][r] = s * arp + c * arq;
            }
            for (int r = 0; r < 3; ++r)
            {
                const double vrp = v[r][p];
                const double vrq = v[r][q];
                v[r][p] = c * vrp - s * vrq;
                v[r][q] = s * vrp + c * vrq;
            }
        }
    }

    int order[3] = { 0, 1, 2 };
    std::sort(order, order + 3, [&](int i, int j) { return a[i][i] < a[j][j]; });

    ON_3dVector e0(v[0][order[0]], v[1][order[0]], v[2][order[0]]);
    ON_3dVector e1(v[0][order[1]], v[1][order[1]], v[2][order[1]]);
    if (!e0.Unitize()) e0 = ON_3dVector::XAxis;
    if (!e1.Unitize()) e1 = ON_3dVector::YAxis;
    ON_3dVector e2 = ON_CrossProduct(e0, e1);
    if (!e2.Unitize())
    {
        e2 = ON_3dVector::ZAxis;
    }
    e1 = ON_CrossProduct(e2, e0);
    e1.Unitize();

    axesOut[0] = e0;
    axesOut[1] = e1;
    axesOut[2] = e2;
}

inline void AppendPointBounded(std::vector<ON_3dPoint>& dst, const ON_3dPoint& pt, size_t maxPts)
{
    if (dst.size() < maxPts && pt.IsValid())
        dst.push_back(pt);
}

inline void SampleCurvePoints(const ON_Curve* crv, std::vector<ON_3dPoint>& out, int maxSamples)
{
    if (!crv || maxSamples <= 0) return;
    ON_Interval dom = crv->Domain();
    if (!dom.IsIncreasing())
    {
        AppendPointBounded(out, crv->PointAtStart(), static_cast<size_t>(kMaxPcaVertices));
        AppendPointBounded(out, crv->PointAtEnd(), static_cast<size_t>(kMaxPcaVertices));
        return;
    }
    for (int i = 0; i < maxSamples; ++i)
    {
        double t = (maxSamples == 1) ? 0.5 : static_cast<double>(i) / static_cast<double>(maxSamples - 1);
        AppendPointBounded(out, crv->PointAt(dom.ParameterAt(t)), static_cast<size_t>(kMaxPcaVertices));
    }
}

inline void SampleSurfacePoints(const ON_Surface* srf, std::vector<ON_3dPoint>& out, int gridN)
{
    if (!srf || gridN <= 0) return;
    ON_Interval du = srf->Domain(0);
    ON_Interval dv = srf->Domain(1);
    if (!du.IsIncreasing() || !dv.IsIncreasing()) return;
    for (int iu = 0; iu < gridN; ++iu)
    {
        double u = (gridN == 1) ? 0.5 : static_cast<double>(iu) / static_cast<double>(gridN - 1);
        for (int iv = 0; iv < gridN; ++iv)
        {
            double v = (gridN == 1) ? 0.5 : static_cast<double>(iv) / static_cast<double>(gridN - 1);
            AppendPointBounded(out, srf->PointAt(du.ParameterAt(u), dv.ParameterAt(v)), static_cast<size_t>(kMaxPcaVertices));
        }
    }
}

inline void CollectGeometrySamplePoints(
    const ON_Geometry* geom,
    const ON_Xform* worldXform,
    std::vector<ON_3dPoint>& outPts,
    size_t maxPts = static_cast<size_t>(kMaxPcaVertices))
{
    if (!geom || outPts.size() >= maxPts) return;

    auto pushPt = [&](ON_3dPoint p) {
        if (!p.IsValid() || outPts.size() >= maxPts) return;
        if (worldXform) p = (*worldXform) * p;
        outPts.push_back(p);
    };

    if (const ON_Extrusion* ext = ON_Extrusion::Cast(geom))
    {
        const int pCount = ext->ProfileCount();
        ON_Xform xf0 = ON_Xform::IdentityTransformation;
        ON_Xform xf1 = ON_Xform::IdentityTransformation;
        if (pCount > 0 && ext->GetProfileTransformation(0.0, xf0) && ext->GetProfileTransformation(1.0, xf1))
        {
            for (int pi = 0; pi < pCount && outPts.size() < maxPts; ++pi)
            {
                const ON_Curve* prof = ext->Profile(pi);
                if (!prof) continue;
                ON_Interval dom = prof->Domain();
                const int nSamples = prof->IsLinear() ? 8 : 24;
                for (int k = 0; k < nSamples && outPts.size() + 2 <= maxPts; ++k)
                {
                    double u = static_cast<double>(k) / static_cast<double>((std::max)(1, nSamples - 1));
                    ON_3dPoint p2 = prof->PointAt(dom.IsIncreasing() ? dom.ParameterAt(u) : 0.0);
                    ON_3dPoint pLocal(p2.x, p2.y, 0.0);
                    pushPt(xf0 * pLocal);
                    pushPt(xf1 * pLocal);
                }
            }
        }
        return;
    }

    if (const ON_Brep* brep = ON_Brep::Cast(geom))
    {
        const int vCount = brep->m_V.Count();
        if (vCount > 0)
        {
            const int step = (std::max)(1, (vCount + 127) / 128);
            for (int i = 0; i < vCount && outPts.size() < maxPts; i += step)
                pushPt(brep->m_V[i].Point());
        }
        const int eCount = brep->m_E.Count();
        if (eCount > 0 && outPts.size() < maxPts)
        {
            const int eStep = (std::max)(1, (eCount + 63) / 64);
            for (int i = 0; i < eCount && outPts.size() < maxPts; i += eStep)
            {
                const ON_BrepEdge& edge = brep->m_E[i];
                if (!edge.IsLinear())
                {
                    ON_Interval dom = edge.Domain();
                    if (dom.IsIncreasing())
                    {
                        pushPt(edge.PointAt(dom.ParameterAt(0.25)));
                        pushPt(edge.PointAt(dom.ParameterAt(0.50)));
                        pushPt(edge.PointAt(dom.ParameterAt(0.75)));
                    }
                }
            }
        }
        const int fCount = brep->m_F.Count();
        if (fCount > 0 && outPts.size() < maxPts)
        {
            const int fStep = (std::max)(1, (fCount + 31) / 32);
            for (int i = 0; i < fCount && outPts.size() < maxPts; i += fStep)
            {
                const ON_Surface* srf = brep->m_F[i].SurfaceOf();
                if (srf && !srf->IsPlanar())
                {
                    ON_Interval du = srf->Domain(0);
                    ON_Interval dv = srf->Domain(1);
                    if (du.IsIncreasing() && dv.IsIncreasing())
                    {
                        for (double u : {0.2, 0.5, 0.8})
                        {
                            for (double v : {0.2, 0.5, 0.8})
                                pushPt(srf->PointAt(du.ParameterAt(u), dv.ParameterAt(v)));
                        }
                    }
                }
            }
        }
        return;
    }

    if (const ON_Mesh* mesh = ON_Mesh::Cast(geom))
    {
        const int vCount = mesh->m_V.Count();
        if (vCount > 0)
        {
            const int step = (std::max)(1, (vCount + static_cast<int>(maxPts) - 1) / static_cast<int>(maxPts));
            for (int i = 0; i < vCount && outPts.size() < maxPts; i += step)
                pushPt(ON_3dPoint(mesh->m_V[i]));
        }
        return;
    }

    if (const ON_SubD* subd = ON_SubD::Cast(geom))
    {
        const int vCount = static_cast<int>(subd->VertexCount());
        const int step = (std::max)(1, (vCount + static_cast<int>(maxPts) - 1) / static_cast<int>(maxPts));
        ON_SubDVertexIterator vit(*subd);
        int idx = 0;
        for (const ON_SubDVertex* v = vit.FirstVertex(); v && outPts.size() < maxPts; v = vit.NextVertex(), ++idx)
        {
            if (idx % step == 0)
                pushPt(v->ControlNetPoint());
        }
        return;
    }

    if (const ON_Surface* srf = ON_Surface::Cast(geom))
    {
        std::vector<ON_3dPoint> tmp;
        SampleSurfacePoints(srf, tmp, 5);
        for (const auto& p : tmp) pushPt(p);
        return;
    }

    if (const ON_Curve* crv = ON_Curve::Cast(geom))
    {
        std::vector<ON_3dPoint> tmp;
        SampleCurvePoints(crv, tmp, 32);
        for (const auto& p : tmp) pushPt(p);
        return;
    }

    if (const ON_Point* pt = ON_Point::Cast(geom))
    {
        pushPt(pt->point);
        return;
    }

    if (const ON_PointCloud* pc = ON_PointCloud::Cast(geom))
    {
        const int n = pc->m_P.Count();
        const int step = (std::max)(1, (n + static_cast<int>(maxPts) - 1) / static_cast<int>(maxPts));
        for (int i = 0; i < n && outPts.size() < maxPts; i += step)
            pushPt(pc->m_P[i]);
        return;
    }
}

inline void GatherInstanceDefinitionPointsRecursive(
    const CRhinoInstanceDefinition* instDef,
    const ON_Xform& localToRootDef,
    int depth,
    int& objVisited,
    bool& outTruncated,
    std::vector<ON_3dPoint>& outPts)
{
    if (!instDef)
    {
        outTruncated = true;
        return;
    }
    if (depth > kMaxIdefDepth || objVisited >= kMaxIdefObjects)
    {
        if (instDef->ObjectCount() > 0)
            outTruncated = true;
        return;
    }
    if (outPts.size() >= static_cast<size_t>(kMaxPcaVertices))
        return;

    const int nObjs = instDef->ObjectCount();
    int i = 0;
    for (; i < nObjs && objVisited < kMaxIdefObjects && outPts.size() < static_cast<size_t>(kMaxPcaVertices); ++i)
    {
        const CRhinoObject* defObj = instDef->Object(i);
        if (!defObj || !defObj->Geometry())
        {
            outTruncated = true;
            continue;
        }
        ++objVisited;
        if (const CRhinoInstanceObject* childInst = CRhinoInstanceObject::Cast(defObj))
        {
            const ON_Xform childXform = localToRootDef * childInst->InstanceXform();
            GatherInstanceDefinitionPointsRecursive(
                childInst->InstanceDefinition(), childXform, depth + 1, objVisited, outTruncated, outPts);
        }
        else
        {
            CollectGeometrySamplePoints(defObj->Geometry(), &localToRootDef, outPts, static_cast<size_t>(kMaxPcaVertices));
        }
    }
    // Flag members that were not seen — NOT kMaxPcaVertices point-sampling saturation.
    if (i < nObjs && objVisited >= kMaxIdefObjects)
        outTruncated = true;
}

inline std::vector<ON_3dPoint> GetCachedIdefSamplePoints(
    const CRhinoDoc& doc,
    const CRhinoInstanceDefinition* instDef,
    bool& outTruncated)
{
    outTruncated = false;
    if (!instDef) return {};
    const uint64_t key = (static_cast<uint64_t>(doc.RuntimeSerialNumber()) << 32) |
                         static_cast<uint32_t>(instDef->Index());
    const uint32_t crc = instDef->DataCRC(0);
    const int objCount = instDef->ObjectCount();

    {
        auto& cache = GetIdefPcaCache();
        std::lock_guard<std::mutex> lk(cache.mutex);
        auto it = cache.entries.find(key);
        if (it != cache.entries.end() && it->second.dataCrc == crc && it->second.objectCount == objCount)
        {
            outTruncated = it->second.truncated;
            return it->second.points;
        }
    }

    std::vector<ON_3dPoint> localPts;
    int visited = 0;
    bool truncated = false;
    GatherInstanceDefinitionPointsRecursive(
        instDef, ON_Xform::IdentityTransformation, 0, visited, truncated, localPts);

    {
        auto& cache = GetIdefPcaCache();
        std::lock_guard<std::mutex> lk(cache.mutex);
        if (cache.entries.size() > 2048)
            cache.entries.clear();
        cache.entries[key] = CachedIdefPoints{ crc, objCount, truncated, localPts };
    }
    outTruncated = truncated;
    return localPts;
}

inline bool CanUseTightBboxFast(const CRhinoObject& obj)
{
    const ON_Geometry* geom = obj.Geometry();
    if (!geom)
        return true; // CRhinoInstanceObject
    if (const ON_Brep* brep = ON_Brep::Cast(geom))
        return brep->m_F.Count() <= kMaxTopoFaces;
    if (const ON_Mesh* mesh = ON_Mesh::Cast(geom))
        return mesh->m_V.Count() <= kMaxTightMeshVerts;
    if (const ON_SubD* subd = ON_SubD::Cast(geom))
        return subd->FaceCount() <= static_cast<unsigned int>(kMaxTopoFaces);
    return true;
}

inline bool CheckExtrusionPlanarity(const ON_Extrusion* ext, int& outFaceCount, int& outPlanarFaces)
{
    outFaceCount = 0;
    outPlanarFaces = 0;
    if (!ext) return false;

    const int profCount = ext->ProfileCount();
    int segCount = 0;
    bool allSegmentsLinear = (profCount > 0);
    for (int i = 0; i < profCount; ++i)
    {
        const int s = ext->ProfileSmoothSegmentCount(i);
        segCount += (s > 0) ? s : 1;
        const ON_Curve* prof = ext->Profile(i);
        if (!prof) { allSegmentsLinear = false; continue; }
        if (const ON_PolylineCurve* pl = ON_PolylineCurve::Cast(prof))
        {
            // All polyline segments are flat planar walls
        }
        else if (const ON_PolyCurve* pc = ON_PolyCurve::Cast(prof))
        {
            for (int si = 0; si < pc->Count(); ++si)
            {
                const ON_Curve* seg = pc->SegmentCurve(si);
                if (!seg || !seg->IsLinear())
                {
                    allSegmentsLinear = false;
                    break;
                }
            }
        }
        else if (!prof->IsLinear())
        {
            allSegmentsLinear = false;
        }
    }
    const int caps = ext->CapCount();
    outFaceCount = segCount + caps;
    outPlanarFaces = (allSegmentsLinear ? segCount : 0) + caps;
    return true;
}

inline void GatherInstanceTopologyRecursive(
    const CRhinoInstanceDefinition* instDef,
    int depth,
    int& objVisited,
    bool& anySolid,
    bool& anyOpenSurface,
    bool& isLocked,
    bool& outTruncated,
    bool& outMissing)
{
    if (!instDef)
    {
        outMissing = true;
        return;
    }
    if (depth > kMaxIdefDepth || objVisited >= kMaxIdefObjects)
    {
        if (instDef->ObjectCount() > 0)
            outTruncated = true;
        return;
    }

    const int nObjs = instDef->ObjectCount();
    int i = 0;
    for (; i < nObjs && objVisited < kMaxIdefObjects; ++i)
    {
        const CRhinoObject* defObj = instDef->Object(i);
        if (!defObj || !defObj->Geometry())
        {
            outMissing = true;
            continue;
        }
        ++objVisited;
        if (const CRhinoInstanceObject* childInst = CRhinoInstanceObject::Cast(defObj))
        {
            GatherInstanceTopologyRecursive(
                childInst->InstanceDefinition(), depth + 1, objVisited, anySolid, anyOpenSurface, isLocked, outTruncated, outMissing);
            continue;
        }
        const ON_Geometry* g = defObj->Geometry();
        if (const ON_Brep* b = ON_Brep::Cast(g))
        {
            if (b->IsSolid()) anySolid = true;
            else anyOpenSurface = true;
        }
        else if (const ON_Extrusion* ex = ON_Extrusion::Cast(g))
        {
            if (ex->IsSolid()) anySolid = true;
            else anyOpenSurface = true;
        }
        else if (const ON_SubD* sd = ON_SubD::Cast(g))
        {
            if (sd->IsSolid()) anySolid = true;
            else anyOpenSurface = true;
        }
        else if (const ON_Mesh* ms = ON_Mesh::Cast(g))
        {
            if (ms->IsSolid()) anySolid = true;
            else anyOpenSurface = true;
        }
        else if (ON_Surface::Cast(g))
        {
            anyOpenSurface = true;
        }
    }
    if (i < nObjs && objVisited >= kMaxIdefObjects)
        outTruncated = true;
}

// Returns false if a member of a block is missing or has no geometry.
inline bool ExtractTopologyMetrics(
    CRhinoDoc& doc,
    const CRhinoObject& obj,
    TopologyMetrics& outTopo)
{
    outTopo = TopologyMetrics{};
    outTopo.valid = true;

    bool layerLocked = false;
    const int layerIdx = obj.Attributes().m_layer_index;
    if (layerIdx >= 0 && layerIdx < doc.m_layer_table.LayerCount())
        layerLocked = doc.m_layer_table[layerIdx].IsLocked();
    outTopo.isLocked = obj.IsLocked() || layerLocked;

    if (const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(&obj))
    {
        bool anySolid = false;
        bool anyOpenSurface = false;
        bool dummyLocked = false;
        bool idefTruncated = false;
        bool idefMissing = false;
        int visited = 0;
        GatherInstanceTopologyRecursive(instObj->InstanceDefinition(), 0, visited, anySolid, anyOpenSurface, dummyLocked, idefTruncated, idefMissing);
        outTopo.isSolid = anySolid && !anyOpenSurface;
        outTopo.isClosed = outTopo.isSolid;
        outTopo.facePlanarityKnown = false;
        outTopo.idefTruncated = idefTruncated || idefMissing;
        return !idefMissing;
    }

    const ON_Geometry* geom = obj.Geometry();
    if (!geom) return true;

    if (const ON_Extrusion* ext = ON_Extrusion::Cast(geom))
    {
        outTopo.isExtrusion = true;
        outTopo.isSolid = ext->IsSolid();
        outTopo.isClosed = outTopo.isSolid;
        int fc = 0, pfc = 0;
        CheckExtrusionPlanarity(ext, fc, pfc);
        outTopo.faceCount = fc;
        outTopo.facePlanarityKnown = (fc > 0);
        if (fc > 0)
        {
            outTopo.planarFaceCount = pfc;
            outTopo.curvedFaceCount = (std::max)(0, fc - pfc);
            outTopo.planarFaceRatio = static_cast<double>(pfc) / static_cast<double>(fc);
            outTopo.curvedFaceRatio = static_cast<double>(outTopo.curvedFaceCount) / static_cast<double>(fc);
        }
        return true;
    }

    if (const ON_Brep* brep = ON_Brep::Cast(geom))
    {
        outTopo.isSolid = brep->IsSolid();
        bool bOri = false, bBoundary = false;
        outTopo.isClosed = outTopo.isSolid || (brep->IsManifold(&bOri, &bBoundary) && !bBoundary);
        outTopo.faceCount = brep->m_F.Count();
        const int walk = (std::min)(outTopo.faceCount, kMaxTopoFaces);
        outTopo.sampled = (outTopo.faceCount > kMaxTopoFaces);
        int planar = 0;
        for (int i = 0; i < walk; ++i)
        {
            const ON_Surface* srf = brep->m_F[i].SurfaceOf();
            if (srf && srf->IsPlanar())
                ++planar;
        }
        outTopo.facePlanarityKnown = (walk > 0);
        if (walk > 0)
        {
            outTopo.planarFaceCount = planar;
            outTopo.curvedFaceCount = walk - planar;
            outTopo.planarFaceRatio = static_cast<double>(planar) / static_cast<double>(walk);
            outTopo.curvedFaceRatio = static_cast<double>(walk - planar) / static_cast<double>(walk);
        }
        return true;
    }

    if (const ON_SubD* subd = ON_SubD::Cast(geom))
    {
        outTopo.isSubD = true;
        outTopo.isSolid = subd->IsSolid();
        bool bOri = false, bBoundary = false;
        outTopo.isClosed = outTopo.isSolid || (subd->IsManifold(bOri, bBoundary) && !bBoundary);
        outTopo.faceCount = static_cast<int>(subd->FaceCount());
        outTopo.facePlanarityKnown = false;
        return true;
    }

    if (const ON_Mesh* mesh = ON_Mesh::Cast(geom))
    {
        outTopo.isSolid = mesh->IsSolid();
        outTopo.isClosed = mesh->IsClosed();
        outTopo.faceCount = mesh->m_F.Count();
        outTopo.facePlanarityKnown = false;
        return true;
    }

    if (const ON_Surface* srf = ON_Surface::Cast(geom))
    {
        outTopo.isSolid = false;
        outTopo.isClosed = srf->IsClosed(0) && srf->IsClosed(1);
        outTopo.faceCount = 1;
        outTopo.facePlanarityKnown = true;
        outTopo.planarFaceCount = srf->IsPlanar() ? 1 : 0;
        outTopo.curvedFaceCount = 1 - outTopo.planarFaceCount;
        outTopo.planarFaceRatio = static_cast<double>(outTopo.planarFaceCount);
        outTopo.curvedFaceRatio = static_cast<double>(outTopo.curvedFaceCount);
        return true;
    }

    if (const ON_Curve* crv = ON_Curve::Cast(geom))
    {
        outTopo.isSolid = false;
        outTopo.isClosed = crv->IsClosed();
        outTopo.faceCount = 0;
        outTopo.facePlanarityKnown = false;
        return true;
    }
    return true;
}

inline void FinalizeObbFromFrameAndSpans(
    const std::array<ON_3dVector, 3>& axesIn,
    const std::array<double, 3>& spansIn,
    ObbMetrics& outObb)
{
    int ord[3] = { 0, 1, 2 };
    std::sort(ord, ord + 3, [&](int i, int j) { return spansIn[i] < spansIn[j]; });

    outObb.valid = true;
    outObb.extents = {
        (std::max)(spansIn[ord[0]], 0.0),
        (std::max)(spansIn[ord[1]], 0.0),
        (std::max)(spansIn[ord[2]], 0.0)
    };
    const ON_3dVector normalV = CanonicalizeUnitAxis(axesIn[ord[0]]);
    const ON_3dVector primaryV = CanonicalizeUnitAxis(axesIn[ord[2]]);
    outObb.normalAxis = ToArr(normalV);
    outObb.primaryAxis = ToArr(primaryV);

    const double cosZ = (std::min)(1.0, (std::max)(0.0, std::abs(primaryV.z)));
    outObb.pitchDeg = std::acos(cosZ) * (180.0 / kPi);
    const double cosNZ = (std::min)(1.0, (std::max)(0.0, std::abs(normalV.z)));
    outObb.normalPitchDeg = std::acos(cosNZ) * (180.0 / kPi);

    if (outObb.pitchDeg < 1.0)
    {
        outObb.yawDeg = 0.0;
    }
    else
    {
        double yaw = std::atan2(primaryV.y, primaryV.x) * (180.0 / kPi);
        while (yaw < 0.0) yaw += 180.0;
        while (yaw >= 180.0) yaw -= 180.0;
        outObb.yawDeg = yaw;
    }
    outObb.volume = outObb.extents[0] * outObb.extents[1] * outObb.extents[2];
}

inline void FallbackObbFromWorldBBox(const ObjectBounds& world, ObbMetrics& outObb)
{
    const ON_BoundingBox& bb = world.box;
    if (!bb.IsValid()) return;
    outObb.quality = { "world_box", world.sampled, "" };
    std::array<ON_3dVector, 3> worldAxes = {
        ON_3dVector::XAxis, ON_3dVector::YAxis, ON_3dVector::ZAxis
    };
    std::array<double, 3> spans = {
        bb.m_max.x - bb.m_min.x,
        bb.m_max.y - bb.m_min.y,
        bb.m_max.z - bb.m_min.z
    };
    FinalizeObbFromFrameAndSpans(worldAxes, spans, outObb);
}

inline void RefinePlaneAxesMinArea2D(
    const std::vector<ON_3dPoint>& pts,
    const ON_3dPoint& centroid,
    ON_3dVector& axA,
    ON_3dVector& axB,
    const ON_3dVector& axNormal)
{
    if (pts.size() < 3)
        return;

    struct P2 { double u; double v; };
    std::vector<P2> proj;
    proj.reserve(pts.size());
    for (const auto& p : pts)
    {
        const ON_3dVector d = p - centroid;
        proj.push_back({ d * axA, d * axB });
    }

    std::sort(proj.begin(), proj.end(), [](const P2& a, const P2& b) {
        if (std::abs(a.u - b.u) > 1e-9) return a.u < b.u;
        return a.v < b.v;
    });

    std::vector<P2> uniq;
    uniq.reserve(proj.size());
    for (const auto& q : proj)
    {
        if (uniq.empty() || std::abs(q.u - uniq.back().u) > 1e-9 || std::abs(q.v - uniq.back().v) > 1e-9)
            uniq.push_back(q);
    }
    if (uniq.size() < 3)
        return;

    auto cross2 = [](const P2& o, const P2& a, const P2& b) -> double {
        return (a.u - o.u) * (b.v - o.v) - (a.v - o.v) * (b.u - o.u);
    };

    std::vector<P2> hull;
    hull.reserve(uniq.size() * 2);
    for (const auto& p : uniq)
    {
        while (hull.size() >= 2 && cross2(hull[hull.size() - 2], hull.back(), p) <= 1e-12)
            hull.pop_back();
        hull.push_back(p);
    }
    const size_t lowerSz = hull.size();
    for (int i = static_cast<int>(uniq.size()) - 2; i >= 0; --i)
    {
        const P2& p = uniq[static_cast<size_t>(i)];
        while (hull.size() > lowerSz && cross2(hull[hull.size() - 2], hull.back(), p) <= 1e-12)
            hull.pop_back();
        hull.push_back(p);
    }
    if (!hull.empty())
        hull.pop_back();
    if (hull.size() < 3)
        return;

    double bestArea = 1e300;
    double bestC = 1.0;
    double bestS = 0.0;
    const size_t m = hull.size();
    for (size_t i = 0; i < m; ++i)
    {
        const P2& p0 = hull[i];
        const P2& p1 = hull[(i + 1) % m];
        const double du = p1.u - p0.u;
        const double dv = p1.v - p0.v;
        const double len = std::sqrt(du * du + dv * dv);
        if (len <= 1e-12)
            continue;
        const double c = du / len;
        const double s = dv / len;
        double uMin = 1e300, uMax = -1e300;
        double vMin = 1e300, vMax = -1e300;
        for (const auto& h : hull)
        {
            const double ru = h.u * c + h.v * s;
            const double rv = -h.u * s + h.v * c;
            if (ru < uMin) uMin = ru;
            if (ru > uMax) uMax = ru;
            if (rv < vMin) vMin = rv;
            if (rv > vMax) vMax = rv;
        }
        const double area = (uMax - uMin) * (vMax - vMin);
        if (area < bestArea * (1.0 - 1e-9))
        {
            bestArea = area;
            bestC = c;
            bestS = s;
        }
    }

    ON_3dVector newA = bestC * axA + bestS * axB;
    if (newA.Unitize())
    {
        ON_3dVector newB = ON_CrossProduct(axNormal, newA);
        if (newB.Unitize())
        {
            axA = newA;
            axB = newB;
        }
    }
}

inline void ExtractObbMetrics(
    const CRhinoDoc& doc,
    const CRhinoObject& obj,
    const ObjectBounds& world,
    const bool allowTightGeomBox,
    ObbMetrics& outObb)
{
    outObb = ObbMetrics{};
    bool idefTruncated = false;
    std::vector<ON_3dPoint> pts;

    if (const CRhinoInstanceObject* instObj = CRhinoInstanceObject::Cast(&obj))
    {
        std::vector<ON_3dPoint> localPts = GetCachedIdefSamplePoints(doc, instObj->InstanceDefinition(), idefTruncated);
        const ON_Xform& xf = instObj->InstanceXform();
        pts.reserve(localPts.size());
        for (const auto& p : localPts)
        {
            ON_3dPoint wp = xf * p;
            if (wp.IsValid()) pts.push_back(wp);
        }
    }
    else if (const ON_Extrusion* ext = ON_Extrusion::Cast(obj.Geometry()))
    {
        const double pathLen = ext->PathStart().DistanceTo(ext->PathEnd());
        CollectGeometrySamplePoints(ext, nullptr, pts, static_cast<size_t>(kMaxPcaVertices));
        if (pathLen <= 1e-6 || pts.size() < 3)
        {
            FallbackObbFromWorldBBox(world, outObb);
            outObb.idefTruncated = idefTruncated;
            return;
        }
    }
    else
    {
        CollectGeometrySamplePoints(obj.Geometry(), nullptr, pts, static_cast<size_t>(kMaxPcaVertices));
    }

    if (pts.size() < 3)
    {
        FallbackObbFromWorldBBox(world, outObb);
        outObb.idefTruncated = idefTruncated;
        return;
    }

    std::array<ON_3dVector, 3> axes;
    ON_3dPoint centroid;
    JacobiPca3x3(pts, axes, centroid);

    std::array<double, 3> initSpans{ 0.0, 0.0, 0.0 };
    {
        double minP[3] = { 1e300, 1e300, 1e300 };
        double maxP[3] = { -1e300, -1e300, -1e300 };
        for (const auto& p : pts)
        {
            const ON_3dVector d = p - centroid;
            for (int k = 0; k < 3; ++k)
            {
                const double proj = d * axes[k];
                if (proj < minP[k]) minP[k] = proj;
                if (proj > maxP[k]) maxP[k] = proj;
            }
        }
        for (int k = 0; k < 3; ++k)
            initSpans[k] = (std::max)(0.0, maxP[k] - minP[k]);
    }

    // Refine symmetric square/rectangular cross-sections (axes[0], axes[1]) via 2D rotating calipers
    RefinePlaneAxesMinArea2D(pts, centroid, axes[0], axes[1], axes[2]);
    if (initSpans[1] > 1e-6 && initSpans[0] <= 0.4 * initSpans[1])
        RefinePlaneAxesMinArea2D(pts, centroid, axes[1], axes[2], axes[0]);

    // Measure the geometry itself along the PCA axes when safe
    std::array<double, 3> spans{ 0.0, 0.0, 0.0 };
    bool gotExactSpans = false;
    if (allowTightGeomBox && obj.Geometry() && !CRhinoInstanceObject::Cast(&obj))
    {
        ON_Plane pcaPlane;
        pcaPlane.origin = centroid;
        pcaPlane.xaxis = axes[0];
        pcaPlane.yaxis = axes[1];
        pcaPlane.zaxis = axes[2];
        pcaPlane.UpdateEquation();
        ON_Xform worldToLocal;
        worldToLocal.ChangeBasis(ON_Plane::World_xy, pcaPlane);
        const ObjectBounds local = ReadObjectBounds(&obj, BlockBounds::Tight, nullptr, &worldToLocal);
        if (local.tight)
        {
            const ON_BoundingBox& localBox = local.box;
            outObb.quality = { local.method, local.sampled, "" };
            spans[0] = localBox.m_max.x - localBox.m_min.x;
            spans[1] = localBox.m_max.y - localBox.m_min.y;
            spans[2] = localBox.m_max.z - localBox.m_min.z;
            gotExactSpans = true;
        }
    }

    if (!gotExactSpans)
    {
        double minP[3] = { 1e300, 1e300, 1e300 };
        double maxP[3] = { -1e300, -1e300, -1e300 };
        for (const auto& p : pts)
        {
            const ON_3dVector d = p - centroid;
            for (int k = 0; k < 3; ++k)
            {
                const double proj = d * axes[k];
                if (proj < minP[k]) minP[k] = proj;
                if (proj > maxP[k]) maxP[k] = proj;
            }
        }
        for (int k = 0; k < 3; ++k)
            spans[k] = (std::max)(0.0, maxP[k] - minP[k]);
        outObb.quality = { "sample_points", false, "" };
    }

    const double maxSpan = (std::max)(spans[0], (std::max)(spans[1], spans[2]));
    if (maxSpan <= 1e-9)
    {
        FallbackObbFromWorldBBox(world, outObb);
        outObb.idefTruncated = idefTruncated;
        return;
    }

    FinalizeObbFromFrameAndSpans(axes, spans, outObb);
    outObb.idefTruncated = idefTruncated;
}

} // namespace SceneCaptureDetail

inline void InvalidateIdefPcaCache(unsigned int docRuntimeSerial, int idefIndex = -1)
{
    auto& cache = SceneCaptureDetail::GetIdefPcaCache();
    std::lock_guard<std::mutex> lk(cache.mutex);
    if (idefIndex < 0)
    {
        for (auto it = cache.entries.begin(); it != cache.entries.end(); )
        {
            if (static_cast<unsigned int>(it->first >> 32) == docRuntimeSerial)
                it = cache.entries.erase(it);
            else
                ++it;
        }
    }
    else
    {
        const uint64_t key = (static_cast<uint64_t>(docRuntimeSerial) << 32) |
                             static_cast<uint32_t>(idefIndex);
        cache.entries.erase(key);
    }
}

inline void CaptureObjectSceneFeatures(CRhinoDoc& doc, const CRhinoObject& obj, ObjectEvent& ev)
{
    const bool allowTight = SceneCaptureDetail::CanUseTightBboxFast(obj);
    const bool isInstance = CRhinoInstanceObject::Cast(&obj) != nullptr;
    ObjectBounds bounds;
    if (allowTight && isInstance)
    {
        // Block instances keep the SDK's box. It is not the wireframe box that
        // unshaded Breps get, and it was within 0.3% of the shared reader's,
        // which visits every member and took 2 to 10 times as long. This runs
        // for every instance in the document on Rhino's UI thread.
        if (obj.GetTightBoundingBox(bounds.box) && bounds.box.IsValid())
            bounds.method = "sdk_block";
    }
    else if (allowTight)
    {
        // New objects are captured before they are shaded, when the SDK's box
        // bounds only a Brep's wireframe.
        bounds = ReadObjectBounds(&obj);
    }
    if (!bounds.box.IsValid())
    {
        bounds = ObjectBounds();
        bounds.box = obj.BoundingBox();
        if (bounds.box.IsValid())
            bounds.method = isInstance ? "loose_block" : "loose_fallback";
    }

    ev.bboxValid = bounds.box.IsValid();
    if (ev.bboxValid)
    {
        const ON_BoundingBox& bb = bounds.box;
        ev.bboxMin = { bb.m_min.x, bb.m_min.y, bb.m_min.z };
        ev.bboxMax = { bb.m_max.x, bb.m_max.y, bb.m_max.z };
    }
    ev.bboxQuality = { bounds.method, bounds.sampled, bounds.incomplete };

    ev.unitScale = ON::UnitScale(
        doc.Properties().ModelUnitsAndTolerances().m_unit_system,
        ON::LengthUnitSystem::Meters);

    if (ev.bboxValid)
        SceneCaptureDetail::ExtractObbMetrics(doc, obj, bounds, allowTight, ev.obb);
    else
        ev.obb = ObbMetrics{};

    if (!SceneCaptureDetail::ExtractTopologyMetrics(doc, obj, ev.topology))
    {
        // Both boxes were made from the members that are there.
        const std::string issue = "a member of the block is missing or has no geometry";
        ev.bboxQuality = { "incomplete", bounds.sampled, issue };
        ev.obb.quality = { "incomplete", false, issue };
        ev.obb.idefTruncated = true;
    }
}

} // namespace Rook
