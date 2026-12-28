// ObjectBounds.h
//
// The world-axis box of an object's visible geometry, for every route that
// reports one. Header-only. MUST only be used on the main thread.
//
// "Visible" means the trimmed geometry. As in Rhino's own box, a block's members
// on a turned-off layer are included, although Rhino does not draw them.
//
// No single SDK call gives this box:
//   - CRhinoObject::BoundingBox() covers the untrimmed surfaces behind a Brep,
//     so it can be far larger than what is visible.
//   - CRhinoObject::GetTightBoundingBox() bounds only a Brep's wireframe until
//     the object has render meshes, so it cuts into curved faces (a drilled
//     sphere loses a third of its width) and changes once the view is shaded.
//   - ON_Brep::GetTightBoundingBox() can miss several percent where a curved
//     face bulges between its edges. It also reads any render meshes on the
//     faces, and once a shaded object has been moved those can make the box too
//     large, so here it is always given a Brep without meshes.
//
// The highest point of a trimmed face in a direction is either on its edges or
// at a peak of the surface inside the trims. So the box here starts from
// ON_Brep::GetTightBoundingBox and grows to those peaks. It only ever grows to
// points that are on a face, so it cannot become too large.
//
// A surface never leaves its control hull, so a face whose hull ends up inside
// the box is settled exactly. For any other curved face the peaks were looked
// for on a grid of samples. No miss is known, but nothing proves there is none,
// so the result says `sampled`.

#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <map>
#include <string>
#include <utility>
#include <vector>

namespace Rook {

struct ObjectBounds
{
    ON_BoundingBox box;                  // Check IsValid(): some objects have no box
    const char* method = "unavailable";  // Reported to callers as bboxMethod
    bool tight = false;                  // The box fits the visible geometry
    bool sampled = false;                // The highest point of a curved face was found by sampling
    bool empty = false;                  // A block with nothing in it to bound; box is not set
    std::string incomplete;              // Why part of a block could not be read. The box then
                                         // covers the rest, and geometry may lie outside it
};

enum class BlockBounds
{
    Tight,  // Visit every member of the block, nested blocks included
    Loose   // Take the instance's own box: cheap, but may be too large
};

namespace BoundsDetail {

enum class FaceBox
{
    Exact,    // The face lies inside the box
    Sampled,  // As far as the samples show
    Failed    // The face could not be measured
};

inline bool FacePoint(const ON_Surface& srf, const ON_Xform* xform, double u, double v, ON_3dPoint& pt)
{
    if (!srf.EvPoint(u, v, pt))
        return false;
    if (xform)
        pt = (*xform) * pt;
    return pt.IsValid();
}

// Grow box to the peaks of one face, in both directions along each world axis.
inline FaceBox GrowToFacePeaks(const ON_BrepFace& face, const ON_Xform* xform, ON_BoundingBox& box)
{
    const ON_Surface* srf = face.SurfaceOf();
    const ON_BrepLoop* outer = face.OuterLoop();
    if (!srf || !outer)
        return FaceBox::Failed;

    // The surface cannot leave its control hull. A hull that is already inside
    // the box settles the face without evaluating it; most faces end here.
    const double tol = 1.0e-7 * (std::max)(box.Diagonal().Length(), ON_ZERO_TOLERANCE);
    ON_BoundingBox hull = srf->BoundingBox();
    if (xform)
        hull.Transform(*xform);
    auto settled = [&]()
    {
        ON_BoundingBox reach = box;
        reach.Expand(ON_3dVector(tol, tol, tol));
        return reach.Includes(hull);
    };
    if (settled() || srf->IsPlanar())
        return FaceBox::Exact;

    // The same tolerance in the face's own space, which xform can scale.
    double stretch = 0.0;
    for (int i = 0; xform && i < 9; ++i)
        stretch += (*xform)[i / 3][i % 3] * (*xform)[i / 3][i % 3];
    const double faceTol = stretch > 0.0 ? tol / std::sqrt(stretch) : tol;

    // Sample only the part of the surface the face uses.
    ON_Interval domain[2] = { srf->Domain(0), srf->Domain(1) };
    int count[2];
    for (int dir = 0; dir < 2; ++dir)
    {
        const double full = domain[dir].Length();
        const ON_Interval used(outer->m_pbox.m_min[dir], outer->m_pbox.m_max[dir]);
        if (outer->m_pbox.IsValid() && used.IsIncreasing() && !domain[dir].Intersection(used))
            return FaceBox::Failed;
        if (!domain[dir].IsIncreasing())
            return FaceBox::Failed;
        // A straight direction has its peaks at span ends; a curved one can
        // have them anywhere, so it is sampled more finely.
        const double spans = srf->SpanCount(dir) * domain[dir].Length() / full;
        const bool straight = srf->Degree(dir) == 1;
        const int wanted = static_cast<int>(std::ceil((straight ? 1.0 : 4.0) * spans));
        count[dir] = (std::max)(straight ? 2 : 12, (std::min)(96, wanted));
    }
    const int nu = count[0], nv = count[1];

    std::vector<ON_3dPoint> grid(static_cast<size_t>(nu + 1) * (nv + 1));
    auto index = [nv](int i, int j) { return static_cast<size_t>(i) * (nv + 1) + j; };
    for (int i = 0; i <= nu; ++i)
        for (int j = 0; j <= nv; ++j)
            if (!FacePoint(*srf, xform, domain[0].ParameterAt(double(i) / nu),
                           domain[1].ParameterAt(double(j) / nv), grid[index(i, j)]))
                return FaceBox::Failed;

    struct Peak { double value; double reach; int i; int j; };
    constexpr size_t kMaxPeaks = 64;
    std::vector<Peak> peaks;

    for (int axis = 0; axis < 3; ++axis)
    for (int sign = -1; sign <= 1; sign += 2)
    {
        auto bound = [&]() { return sign > 0 ? box.m_max[axis] : -box.m_min[axis]; };
        if ((sign > 0 ? hull.m_max[axis] : -hull.m_min[axis]) <= bound() + tol)
            continue;

        auto height = [&](int i, int j) { return sign * grid[index(i, j)][axis]; };
        peaks.clear();
        for (int i = 0; i <= nu; ++i)
        for (int j = 0; j <= nv; ++j)
        {
            // Keep samples no neighbour rises above. `reach` estimates how far
            // the surface may rise above such a sample before the next one, by
            // the largest drop to a neighbour. That holds for a smooth surface
            // and saves climbing peaks that cannot matter; it is not a bound. A
            // sample on the border has no neighbour on one side, and the one it
            // has can be nearly as high as itself, so there the drop two
            // samples in counts as well.
            const double h = height(i, j);
            bool isPeak = true;
            double reach = 0.0;
            for (int di = -1; di <= 1 && isPeak; ++di)
            for (int dj = -1; dj <= 1; ++dj)
            {
                const int ni = i + di, nj = j + dj;
                if ((di == 0 && dj == 0) || ni < 0 || nj < 0 || ni > nu || nj > nv)
                    continue;
                const double drop = h - height(ni, nj);
                if (drop < 0.0) { isPeak = false; break; }
                reach = (std::max)(reach, drop);
            }
            if (!isPeak)
                continue;
            if (i == 0 || i == nu)
                reach = (std::max)(reach, h - height(i == 0 ? 2 : nu - 2, j));
            if (j == 0 || j == nv)
                reach = (std::max)(reach, h - height(i, j == 0 ? 2 : nv - 2));
            if (h + reach > bound() + tol)
                peaks.push_back({ h, reach, i, j });
        }
        std::sort(peaks.begin(), peaks.end(),
            [](const Peak& a, const Peak& b) { return a.value > b.value; });
        if (peaks.size() > kMaxPeaks)
            peaks.resize(kMaxPeaks);

        for (const Peak& peak : peaks)
        {
            if (peak.value + peak.reach <= bound() + tol)
                continue;

            // Climb from the sample, halving the step when no neighbour is higher.
            double u = domain[0].ParameterAt(double(peak.i) / nu);
            double v = domain[1].ParameterAt(double(peak.j) / nv);
            double su = 0.5 * domain[0].Length() / nu, sv = 0.5 * domain[1].Length() / nv;
            ON_3dPoint top = grid[index(peak.i, peak.j)];
            for (int halvings = 0, moves = 0; halvings < 14 && moves < 200;)
            {
                double bestU = u, bestV = v;
                ON_3dPoint best = top;
                for (int di = -1; di <= 1; ++di)
                for (int dj = -1; dj <= 1; ++dj)
                {
                    if (di == 0 && dj == 0)
                        continue;
                    const double tu = (std::min)(domain[0].Max(), (std::max)(domain[0].Min(), u + di * su));
                    const double tv = (std::min)(domain[1].Max(), (std::max)(domain[1].Min(), v + dj * sv));
                    ON_3dPoint pt;
                    if (!FacePoint(*srf, xform, tu, tv, pt))
                        return FaceBox::Failed;
                    if (sign * pt[axis] > sign * best[axis]) { best = pt; bestU = tu; bestV = tv; }
                }
                if (bestU == u && bestV == v) { su *= 0.5; sv *= 0.5; ++halvings; }
                else { u = bestU; v = bestV; top = best; ++moves; }
            }

            // A peak outside the trims is not visible; its slope is then
            // highest on an edge, which the starting box already covers.
            if (sign * top[axis] > bound() + tol && RhinoIsPointOnFace(face, faceTol, false, u, v))
                box.Set(top, true);
        }
    }
    return settled() ? FaceBox::Exact : FaceBox::Sampled;
}

inline bool HasFaceMeshes(const ON_Brep& brep)
{
    for (int i = 0; i < brep.m_F.Count(); ++i)
    {
        const ON_BrepFace& face = brep.m_F[i];
        if (face.Mesh(ON::render_mesh) || face.Mesh(ON::analysis_mesh) || face.Mesh(ON::preview_mesh))
            return true;
    }
    return false;
}

// False if the Brep could not be measured. Sets sampled if any face was only
// settled by samples; never clears it.
inline bool BrepBox(const ON_Brep& brep, const ON_Xform* xform, ON_BoundingBox& box, bool& sampled)
{
    // The box must not depend on whether the object has been displayed.
    ON_Brep unmeshed;
    const bool meshed = HasFaceMeshes(brep);
    if (meshed)
    {
        unmeshed = brep;
        unmeshed.DestroyMesh(ON::any_mesh);
    }
    if (!(meshed ? unmeshed : brep).GetTightBoundingBox(box, false, xform) || !box.IsValid())
        return false;
    for (int i = 0; i < brep.m_F.Count(); ++i)
    {
        if (brep.m_F[i].m_face_index < 0)
            continue;
        const FaceBox face = GrowToFacePeaks(brep.m_F[i], xform, box);
        if (face == FaceBox::Failed)
            return false;
        sampled = sampled || face == FaceBox::Sampled;
    }
    return true;
}

// What was found out about the box of one block.
struct BlockBox
{
    ON_BoundingBox box;
    bool sampled = false;    // See ObjectBounds
    bool loose = false;      // A member only had a box that may be too large
    std::string incomplete;  // See ObjectBounds

    // Set if a limit of BoundsWork stopped the measurement, and how much of the
    // limits was used up when it began.
    bool cutShort = false;
    size_t depth = 0;
    int spent = 0;
};

} // namespace BoundsDetail

// The nested blocks one request has measured so far, and the limits for one
// object. A route that reads many boxes in one go shares one of these between
// them. It must not outlive a change to the document.
struct BoundsWork
{
    static constexpr size_t kMaxDepth = 256;     // Nested deeper, the recursion could exhaust the stack
    static constexpr int kMaxMembers = 1000000;  // Stops runaway nesting: 5 s of box solids, longer for curved ones

    // A definition and the rotation, scale and shear it is used with.
    using Key = std::pair<const CRhinoInstanceDefinition*, std::array<double, 9>>;
    std::map<Key, BoundsDetail::BlockBox> known;
    std::vector<const CRhinoInstanceDefinition*> open;  // The definitions being visited
    int members = 0;                                    // Measured for the current object
};

namespace BoundsDetail {

inline std::string BlockLabel(const CRhinoInstanceDefinition& def)
{
    const ON_String name(def.Name());
    return "block '" + std::string(name.IsEmpty() ? "" : name.Array()) + "' ";
}

// The box of a block's members under xform. Rhino refuses a definition that
// contains itself, but a damaged file can hold one, and following it would
// never end.
inline BlockBox ReadBlockBox(const CRhinoInstanceDefinition* def, const ON_Xform& xform, BoundsWork& work)
{
    BlockBox result;
    if (!def)
    {
        result.incomplete = "a nested block has no definition";
        return result;
    }
    if (std::find(work.open.begin(), work.open.end(), def) != work.open.end())
    {
        result.incomplete = BlockLabel(*def) + "contains itself";
        return result;
    }
    if (work.open.size() >= BoundsWork::kMaxDepth)
    {
        result.incomplete = BlockLabel(*def) + "is more than " + std::to_string(BoundsWork::kMaxDepth) + " levels deep";
        result.cutShort = true;
        return result;
    }

    // Two uses that differ only in position have the same box, moved. So each
    // is measured without its translation, once per rotation and scale.
    ON_Xform turned = xform;
    ON_3dVector offset(0.0, 0.0, 0.0);
    if (xform.IsAffine())
    {
        offset.Set(xform[0][3], xform[1][3], xform[2][3]);
        turned[0][3] = turned[1][3] = turned[2][3] = 0.0;
    }
    const bool reusable = xform.IsAffine() && xform.IsValid();
    BoundsWork::Key key{ def, {} };
    for (int i = 0; i < 9; ++i)
        key.second[i] = turned[i / 3][i % 3];
    auto placed = [&offset](BlockBox measured)
    {
        if (measured.box.IsValid())
        {
            measured.box.m_min += offset;
            measured.box.m_max += offset;
        }
        return measured;
    };
    // A result that was cut short is only good for a use that a limit would cut
    // at least as much. Measuring it again in every other case stays within the
    // limits, which hold for each object.
    const size_t depth = work.open.size();
    const int spent = work.members;
    if (reusable)
    {
        const auto found = work.known.find(key);
        if (found != work.known.end() && (!found->second.cutShort ||
            (depth >= found->second.depth && spent >= found->second.spent)))
            return placed(found->second);
    }
    result.depth = depth;
    result.spent = spent;

    work.open.push_back(def);
    auto fail = [&result](const std::string& why)
    {
        if (result.incomplete.empty())
            result.incomplete = why;
    };
    auto failMember = [&](int index, const char* why)
    {
        fail(BlockLabel(*def) + "member " + std::to_string(index) + why);
    };
    for (int i = 0; i < def->ObjectCount(); ++i)
    {
        if (work.members >= BoundsWork::kMaxMembers)
        {
            fail("it is too large: measuring stopped after " + std::to_string(work.members) + " objects");
            result.cutShort = true;
            break;
        }
        ++work.members;

        const CRhinoObject* member = def->Object(i);
        if (!member || !member->Geometry())
        {
            failMember(i, member ? " has no geometry" : " holds no object");
            continue;
        }
        if (const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(member))
        {
            const BlockBox inner = ReadBlockBox(nested->InstanceDefinition(),
                turned * nested->InstanceXform(), work);
            result.sampled = result.sampled || inner.sampled;
            result.loose = result.loose || inner.loose;
            result.cutShort = result.cutShort || inner.cutShort;
            if (!inner.incomplete.empty())
                fail(inner.incomplete);
            if (inner.box.IsValid())
                result.box.Union(inner.box);
            continue;
        }

        ON_BoundingBox memberBox;
        const ON_Brep* brep = ON_Brep::Cast(member->Geometry());
        const bool tight = brep
            ? BrepBox(*brep, &turned, memberBox, result.sampled)
            : member->GetTightBoundingBox(memberBox, false, &turned) && memberBox.IsValid();
        if (!tight)
        {
            memberBox = member->BoundingBox();
            if (memberBox.IsValid())
                memberBox.Transform(turned);
            if (memberBox.IsValid())
                result.loose = true;
            else
                failMember(i, " has no bounding box");
        }
        if (memberBox.IsValid())
            result.box.Union(memberBox);
    }
    work.open.pop_back();

    if (reusable)
        work.known.insert_or_assign(key, result);
    return placed(result);
}

} // namespace BoundsDetail

// The one place a reported object box is read. Pass `work` to share limits and
// measured blocks between the reads of one request. Pass `frame`, a change of
// basis from world coordinates, for the box along other axes than the world's.
inline ObjectBounds ReadObjectBounds(const CRhinoObject* obj, BlockBounds blocks = BlockBounds::Tight,
                                     BoundsWork* work = nullptr, const ON_Xform* frame = nullptr)
{
    ObjectBounds bounds;
    const CRhinoInstanceObject* inst = CRhinoInstanceObject::Cast(obj);
    if (inst && blocks == BlockBounds::Tight)
    {
        BoundsWork own;
        BoundsWork& shared = work ? *work : own;
        shared.members = 0;
        const BoundsDetail::BlockBox block = BoundsDetail::ReadBlockBox(
            inst->InstanceDefinition(),
            frame ? *frame * inst->InstanceXform() : inst->InstanceXform(), shared);
        bounds.box = block.box;
        bounds.sampled = block.sampled;
        bounds.incomplete = block.incomplete;
        bounds.empty = !bounds.box.IsValid() && bounds.incomplete.empty();
        bounds.tight = bounds.box.IsValid() && bounds.incomplete.empty() && !block.loose;
        bounds.method = !bounds.incomplete.empty() ? "incomplete"
            : bounds.empty ? "unavailable"
            : bounds.tight ? "tight_geometry" : "loose_fallback";
        return bounds;
    }
    if (const ON_Brep* brep = inst ? nullptr : ON_Brep::Cast(obj->Geometry()))
    {
        if (BoundsDetail::BrepBox(*brep, frame, bounds.box, bounds.sampled))
        {
            bounds.tight = true;
            bounds.method = "tight_geometry";
            return bounds;
        }
    }
    else if (!inst && obj->GetTightBoundingBox(bounds.box, false, frame) && bounds.box.IsValid())
    {
        bounds.tight = true;
        bounds.method = "tight_object";
        return bounds;
    }

    bounds.box = obj->BoundingBox();
    if (frame && bounds.box.IsValid())
        bounds.box.Transform(*frame);
    if (bounds.box.IsValid())
        bounds.method = inst ? "loose_block" : "loose_fallback";
    return bounds;
}

} // namespace Rook
