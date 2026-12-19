// OcctAdjacencyEngine.cpp
//
// Task 6 (Phase 1, ADDITIVE): the production OCCT exact-adjacency engine.
//
// OCCT-ONLY translation unit, same build shape as OnBrepToOcct.cpp / OcctProbe.cpp:
//   - NO stdafx.h (NotUsing PCH in the vcxproj).
//   - Per-file OCCT include path (C:\...\OCCT\build-rook\inc) + /bigobj.
//   - The public header (OcctAdjacencyEngine.h) stays OCCT-header-free; only this
//     TU pulls OCCT. The converter accessor (OnBrepToOcct_internal.h) and the
//     primitive declaration (OcctAdjacencyEngine_internal.h) are OCCT-aware and
//     included ONLY here (and by the OCCT-only test).
//
// CONCURRENCY (v1, Task 6b): the whole Evaluate body runs on the single dedicated
// OCCT worker thread via OcctExecutor::Instance().Run([&]{ ... }). One worker
// thread == serial execution, so this IS the v1 serialization — the old per-call
// `static std::mutex s_engineMutex` (and its stale-lock/EDEADLK failure class) is
// gone. More importantly, the worker thread installs OCCT's per-thread
// SEH->Standard_Failure translation (OSD::SetSignal) ONCE at startup, so OCCT
// faults here are catchable Standard_Failure (the inner try/catch below degrades
// them to diagnostics) rather than a raw access violation that kills Rhino.
// Run() blocks the caller and rethrows any escaping exception on the caller
// thread; `source`/`candidates` are const refs captured by reference that outlive
// the blocking call, so the capture is safe.
//
// CRASH/UNWIND CONTRACT: an OCCT fault inside this TU surfaces as a
// Standard_Failure synthesized by OCCT's OSD::SetSignal SEH translator (installed
// on the OCCT worker thread). Under the default /EHsc model that SEH-translated
// throw does NOT reliably run C++ destructors during unwind. This TU is therefore
// compiled with /EHa (Async exceptions; set per-file in RookNative.vcxproj) so
// SEH-translated throws unwind the stack and run RAII destructors on every fault
// path. Do NOT drop the /EHa flag.
//
// METHOD:
//   - Convert source + each candidate ON_Brep to OCCT faces ONCE (proven converter).
//   - Capability per object derives from the converter's failed-face set.
//   - v1: NO broad-phase prefilter. The earlier OCCT bbox prefilter
//     (BRepBndLib::Add) was the recurring fault origin (access violation; it can
//     also trigger OCCT triangulation/parallelism). At Spike-B scale the narrow
//     phase alone is fast enough, and it is the ONLY phase with its own crash
//     guard. Every (source-face, candidate-face) pair goes straight to the
//     narrow phase. Reinstate an openNURBS-side bbox prefilter later if
//     Spike-B-scale perf demands it.
//   - Narrow phase: SharedFaceArea = area of BRepAlgoAPI_Common(face_a, face_b)
//     under a fuzzy value. Coincident (mated) faces -> the shared planar/curved
//     region survives Common with nonzero surface area; non-touching faces -> 0.
//   - An edge is emitted only if the summed shared area exceeds the numeric noise
//     floor kAreaTol. Face-pair contributions above kAreaTol are recorded
//     individually (mapped slot -> ON_Brep face index).

#include "SceneGraph/OcctAdjacencyEngine.h"
#include "SceneGraph/OcctAdjacencyEngine_internal.h"
#include "SceneGraph/OnBrepToOcct.h"
#include "SceneGraph/OnBrepToOcct_internal.h"
#include "SceneGraph/OcctExecutor.h"   // Task 6b: dedicated serialized OCCT thread
#include <chrono>

// ── openNURBS (only ON_Brep is touched, through the converter). Declared import
//    for the same LNK2005 reason documented in OnBrepToOcct.cpp. ──
#ifndef NOMINMAX
#define NOMINMAX 1
#endif
#ifndef OPENNURBS_IMPORTS
#define OPENNURBS_IMPORTS
#endif
#include "opennurbs.h"

// ── OCCT ──
// CapabilityToString + SharedFaceArea live in the OCCT-PURE TU
// (OcctSharedFaceArea.cpp) so the offline test can link them without openNURBS.
// v1: no BRepBndLib/Bnd_Box — the broad-phase prefilter was removed (it was the
// fault origin). The narrow phase (SharedFaceArea) is self-guarding.
#include <TopoDS_Face.hxx>
#include <Standard_Failure.hxx>

#include <exception>
#include <string>
#include <vector>

namespace Rook {
namespace occt {   // OCCT exact-adjacency contract namespace (ODR-isolation; see OcctAdjacencyTypes.h)

namespace {

// "worse of" two capabilities (the combined candidate capability). Ordered from
// best to worst: ExactBrep < PartialExactBrep < UnsupportedGeometry <
// FailedWithDiagnostics. Returns the MAX (least capable) by that ordering.
int CapRank(Capability c) {
    switch (c) {
        case Capability::ExactBrep:             return 0;
        case Capability::PartialExactBrep:      return 1;
        case Capability::UnsupportedGeometry:   return 2;
        case Capability::FailedWithDiagnostics: return 3;
    }
    return 3;
}
Capability CombineCapability(Capability a, Capability b) {
    return CapRank(a) >= CapRank(b) ? a : b;
}

// Capability of a converted ON_Brep from the converter result.
Capability CapabilityFromConversion(const OcctFaceSet& fs) {
    if (fs.failedFaceIndices().empty()) return Capability::ExactBrep;
    return fs.faceCount() > 0 ? Capability::PartialExactBrep
                              : Capability::UnsupportedGeometry;
}

} // namespace

ExactAdjacencyCore OcctAdjacencyEngine::Evaluate(
    const ObjectBrepPayload& source,
    const std::vector<ObjectBrepPayload>& candidates,
    double toleranceModelUnits,
    int budgetMs) const
{
    // Task 6b: run the entire evaluate body on the dedicated OCCT worker thread.
    // One worker == serial (the v1 serialization) AND it is the only thread with
    // OCCT SE translation installed, so OCCT faults are catchable here instead of
    // killing the process. Run() blocks until the lambda returns and rethrows any
    // escaping exception on this caller thread. `source`/`candidates` are const
    // refs that outlive the blocking call — safe to capture by reference.
    return OcctExecutor::Instance().Run([&]() -> ExactAdjacencyCore {

    ExactAdjacencyCore core;
    core.objectId = source.objectId;

    const double tol = toleranceModelUnits > 0.0 ? toleranceModelUnits : 0.0;
    const auto tStart = std::chrono::steady_clock::now();
    auto isBudgetExceeded = [&]() -> bool {
        if (budgetMs <= 0)
            return false;
        const auto elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now() - tStart).count();
        return elapsedMs >= budgetMs;
    };

    // ── Source unsupported / failed at extraction: nothing to evaluate. ──
    if (!source.brep) {
        core.sourceCapability = source.capability;
        for (const std::string& d : source.diagnostics)
            core.diagnostics.push_back("source:" + d);
        return core;
    }

    // ── Source face-count ceiling (before any OCCT conversion). ──
    const int sourceFaces = source.brep->m_F.Count();
    if (sourceFaces > kMaxBrepFaces) {
        core.sourceCapability = Capability::FailedWithDiagnostics;
        core.diagnostics.push_back("source:face_limit_exceeded:" + std::to_string(sourceFaces));
        return core;
    }

    bool hadPartialSkip = false;
    bool budgetExceeded = false;

    // ── OUTER CRASH BOUNDARY ──────────────────────────────────────────────
    // Every OCCT call below is individually guarded (ConvertBrepFaces guards
    // per face, SharedFaceArea guards each pair). This outer guard is the
    // backstop: if any OCCT fault still escapes an inner guard (or an OCCT
    // global-state fault fires between calls), it must NOT propagate out of
    // Evaluate as an access violation. It degrades to a diagnostic on the
    // partially-built core. The whole point is honest degradation, never a crash.
    // NOTE: the outer try only HELPS if the SEH-translated throw actually unwinds
    // — which it does because this TU is compiled /EHa (see the header comment).
    try {

    // ── Convert source once; derive its capability from the conversion. ──
    OcctFaceSet srcFs = ConvertBrepFaces(*source.brep);
    core.sourceCapability = CapabilityFromConversion(srcFs);
    for (int fi : srcFs.failedFaceIndices())
        core.diagnostics.push_back("source:convert_failed_face:" + std::to_string(fi));

    const int srcCount = srcFs.faceCount();
    std::vector<ON_BoundingBox> srcFaceBoxes(static_cast<size_t>(srcCount));
    for (int si = 0; si < srcCount; ++si) {
        const int fi = srcFs.sourceFaceIndex(si);
        if (fi >= 0 && fi < source.brep->m_F.Count())
            srcFaceBoxes[static_cast<size_t>(si)] = source.brep->m_F[fi].BoundingBox();
    }

    // ── Per-candidate evaluation. ──
    for (const ObjectBrepPayload& cand : candidates) {
        if (isBudgetExceeded()) {
            budgetExceeded = true;
            hadPartialSkip = true;
            core.capped = true;
            core.diagnostics.push_back("engine:budget_exceeded_ms:" + std::to_string(budgetMs));
            break;
        }

        // Candidate unsupported / failed at extraction: record reason, no edge.
        if (!cand.brep) {
            const Capability combined = CombineCapability(core.sourceCapability, cand.capability);
            core.candidates.push_back(ExactCandidate{cand.objectId, combined});
            if (cand.diagnostics.empty()) {
                core.diagnostics.push_back(
                    "cand:" + cand.objectId + ":" + CapabilityToString(cand.capability));
            } else {
                for (const std::string& d : cand.diagnostics)
                    core.diagnostics.push_back("cand:" + cand.objectId + ":" + d);
            }
            continue;
        }

        // Candidate face-count ceiling (before ConvertBrepFaces and before pushing ExactCandidate).
        const int candFaces = cand.brep->m_F.Count();
        if (candFaces > kMaxBrepFaces) {
            core.candidates.push_back(ExactCandidate{cand.objectId, Capability::FailedWithDiagnostics});
            core.diagnostics.push_back(
                "cand:" + cand.objectId + ":face_limit_exceeded:" + std::to_string(candFaces));
            hadPartialSkip = true;
            continue;
        }

        const Capability combined = CombineCapability(core.sourceCapability, cand.capability);
        core.candidates.push_back(ExactCandidate{cand.objectId, combined});
        const size_t candIdx = core.candidates.size() - 1;

        OcctFaceSet candFs = ConvertBrepFaces(*cand.brep);
        for (int fi : candFs.failedFaceIndices())
            core.diagnostics.push_back(
                "cand:" + cand.objectId + ":convert_failed_face:" + std::to_string(fi));
        const int candCount = candFs.faceCount();

        std::vector<ON_BoundingBox> candFaceBoxes(static_cast<size_t>(candCount));
        for (int ci = 0; ci < candCount; ++ci) {
            const int fi = candFs.sourceFaceIndex(ci);
            if (fi >= 0 && fi < cand.brep->m_F.Count())
                candFaceBoxes[static_cast<size_t>(ci)] = cand.brep->m_F[fi].BoundingBox();
        }

        double edgeArea = 0.0;
        std::vector<FacePair> facePairs;

        const double pad = tol + 1e-5;
        for (int si = 0; si < srcCount && !budgetExceeded; ++si) {
            if (isBudgetExceeded()) {
                budgetExceeded = true;
                break;
            }
            const ON_BoundingBox& sb = srcFaceBoxes[static_cast<size_t>(si)];
            for (int ci = 0; ci < candCount; ++ci) {
                if (isBudgetExceeded()) {
                    budgetExceeded = true;
                    break;
                }
                // Pure openNURBS per-face AABB overlap prefilter (zero OCCT BRepBndLib calls).
                const ON_BoundingBox& cb = candFaceBoxes[static_cast<size_t>(ci)];
                if (sb.IsValid() && cb.IsValid()) {
                    if (sb.m_max.x + pad < cb.m_min.x || cb.m_max.x + pad < sb.m_min.x ||
                        sb.m_max.y + pad < cb.m_min.y || cb.m_max.y + pad < sb.m_min.y ||
                        sb.m_max.z + pad < cb.m_min.z || cb.m_max.z + pad < sb.m_min.z) {
                        continue;
                    }
                }
                bool crashed = false;
                double pairArea = SharedFaceArea(
                    OcctFaceAt(srcFs, si), OcctFaceAt(candFs, ci), tol, crashed);
                if (crashed) {
                    core.diagnostics.push_back(
                        "engine:common_failed:" + std::to_string(srcFs.sourceFaceIndex(si)) +
                        "x" + std::to_string(candFs.sourceFaceIndex(ci)));
                    continue;
                }
                if (pairArea > kAreaTol) {
                    facePairs.push_back(FacePair{
                        srcFs.sourceFaceIndex(si),
                        candFs.sourceFaceIndex(ci),
                        pairArea});
                    edgeArea += pairArea;
                }
            }
        }

        if (budgetExceeded) {
            hadPartialSkip = true;
            core.capped = true;
            if (candCount > 0 && CapRank(core.candidates[candIdx].capability) < CapRank(Capability::PartialExactBrep))
                core.candidates[candIdx].capability = Capability::PartialExactBrep;
            core.diagnostics.push_back("engine:budget_exceeded_ms:" + std::to_string(budgetMs));
        }

        if (edgeArea > kAreaTol) {
            ExactEdge edge;
            edge.sourceId = source.objectId;
            edge.targetId = cand.objectId;
            edge.relationship = "adjacent_exact";
            edge.sharedArea = edgeArea;
            edge.facePairs = std::move(facePairs);
            core.edges.push_back(std::move(edge));
        }
        if (budgetExceeded)
            break;
        // No-edge on an ExactBrep source with a non-touching candidate is NOT an
        // error — emit no diagnostic.
    }

    } catch (const Standard_Failure& e) {
        const char* msg = e.what();
        core.diagnostics.push_back(
            std::string("engine:evaluate_caught:") + (msg ? msg : "Standard_Failure"));
    } catch (const std::exception& e) {
        core.diagnostics.push_back(
            std::string("engine:evaluate_caught:") + (e.what() ? e.what() : "std::exception"));
    } catch (...) {
        core.diagnostics.push_back("engine:evaluate_caught:unknown");
    }

    if (hadPartialSkip && core.sourceCapability == Capability::ExactBrep)
        core.sourceCapability = Capability::PartialExactBrep;

    return core;

    });  // OcctExecutor::Instance().Run
}

} // namespace occt
} // namespace Rook
