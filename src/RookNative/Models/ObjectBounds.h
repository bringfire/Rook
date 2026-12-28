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

#pragma once

#include <algorithm>
#include <cmath>
#include <utility>
#include <vector>

namespace Rook {

struct ObjectBounds
{
    ON_BoundingBox box;                  // Check IsValid(): some objects have no box
    const char* method = "unavailable";  // Reported to callers as bboxMethod
    bool tight = false;                  // The box fits the visible geometry
    bool empty = false;                  // A block with nothing in it to bound; box is not set
};

enum class BlockBounds
{
    Tight,  // Visit every member of the block, nested blocks included
    Loose   // Take the instance's own box: cheap, but may be too large
};

namespace BoundsDetail {

inline ON_3dPoint FacePoint(const ON_Surface& srf, const ON_Xform* xform, double u, double v)
{
    const ON_3dPoint pt = srf.PointAt(u, v);
    return xform ? (*xform) * pt : pt;
}

// Grow box to the peaks of one face, in both directions along each world axis.
inline void GrowToFacePeaks(const ON_BrepFace& face, const ON_Xform* xform, ON_BoundingBox& box)
{
    const ON_Surface* srf = face.SurfaceOf();
    const ON_BrepLoop* outer = face.OuterLoop();
    if (!srf || !outer)
        return;

    // The surface cannot leave its control hull. A hull that is already inside
    // the box settles the face without evaluating it; most faces end here.
    const double tol = 1.0e-7 * (std::max)(box.Diagonal().Length(), ON_ZERO_TOLERANCE);
    ON_BoundingBox hull = srf->BoundingBox();
    if (xform)
        hull.Transform(*xform);
    ON_BoundingBox settled = box;
    settled.Expand(ON_3dVector(tol, tol, tol));
    if (settled.Includes(hull) || srf->IsPlanar())
        return;

    // Sample only the part of the surface the face uses.
    ON_Interval domain[2] = { srf->Domain(0), srf->Domain(1) };
    int count[2];
    for (int dir = 0; dir < 2; ++dir)
    {
        const double full = domain[dir].Length();
        const ON_Interval used(outer->m_pbox.m_min[dir], outer->m_pbox.m_max[dir]);
        if (outer->m_pbox.IsValid() && used.IsIncreasing() && !domain[dir].Intersection(used))
            return;
        if (!domain[dir].IsIncreasing())
            return;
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
            grid[index(i, j)] = FacePoint(*srf, xform,
                domain[0].ParameterAt(double(i) / nu), domain[1].ParameterAt(double(j) / nv));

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
            // Keep samples no neighbour rises above. `reach` bounds how far the
            // surface may rise above such a sample before the next one: the
            // largest drop to a neighbour. A sample on the border has none on
            // one side, and the one it has can be nearly as high as itself, so
            // there the drop two samples in counts as well.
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
                    const ON_3dPoint pt = FacePoint(*srf, xform, tu, tv);
                    if (sign * pt[axis] > sign * best[axis]) { best = pt; bestU = tu; bestV = tv; }
                }
                if (bestU == u && bestV == v) { su *= 0.5; sv *= 0.5; ++halvings; }
                else { u = bestU; v = bestV; top = best; ++moves; }
            }

            // A peak outside the trims is not visible; its slope is then
            // highest on an edge, which the starting box already covers.
            if (sign * top[axis] > bound() + tol && RhinoIsPointOnFace(face, tol, false, u, v))
                box.Set(top, true);
        }
    }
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

inline bool BrepBox(const ON_Brep& brep, const ON_Xform* xform, ON_BoundingBox& box)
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
        if (brep.m_F[i].m_face_index >= 0)
            GrowToFacePeaks(brep.m_F[i], xform, box);
    }
    return true;
}

// Union the members of a block instance into box. False if any member is
// missing, only had a loose box, or had none at all. `open` holds the
// definitions being visited: Rhino refuses a definition that contains itself,
// but a damaged file can hold one, and following it would never end.
inline bool GrowToBlockMembers(const CRhinoInstanceObject& inst, const ON_Xform& parent, ON_BoundingBox& box,
                               std::vector<const CRhinoInstanceDefinition*>& open)
{
    const CRhinoInstanceDefinition* def = inst.InstanceDefinition();
    if (!def || std::find(open.begin(), open.end(), def) != open.end())
        return false;
    open.push_back(def);

    const ON_Xform xform = parent * inst.InstanceXform();
    bool tight = true;
    for (int i = 0; i < def->ObjectCount(); ++i)
    {
        const CRhinoObject* member = def->Object(i);
        if (!member)
        {
            tight = false;
            continue;
        }
        if (const CRhinoInstanceObject* nested = CRhinoInstanceObject::Cast(member))
        {
            tight = GrowToBlockMembers(*nested, xform, box, open) && tight;
            continue;
        }

        ON_BoundingBox memberBox;
        const ON_Brep* brep = ON_Brep::Cast(member->Geometry());
        const bool ok = brep
            ? BrepBox(*brep, &xform, memberBox)
            : member->GetTightBoundingBox(memberBox, false, &xform) && memberBox.IsValid();
        if (!ok)
        {
            tight = false;
            memberBox = member->BoundingBox();
            if (memberBox.IsValid())
                memberBox.Transform(xform);
        }
        if (memberBox.IsValid())
            box.Union(memberBox);
    }
    open.pop_back();
    return tight;
}

} // namespace BoundsDetail

// The one place a reported object box is read.
inline ObjectBounds ReadObjectBounds(const CRhinoObject* obj, BlockBounds blocks = BlockBounds::Tight)
{
    ObjectBounds bounds;
    if (const CRhinoInstanceObject* inst = CRhinoInstanceObject::Cast(obj))
    {
        std::vector<const CRhinoInstanceDefinition*> open;
        if (blocks == BlockBounds::Tight &&
            BoundsDetail::GrowToBlockMembers(*inst, ON_Xform::IdentityTransformation, bounds.box, open))
        {
            if (!bounds.box.IsValid())
            {
                bounds.empty = true;
                return bounds;
            }
            bounds.tight = true;
            bounds.method = "tight_geometry";
            return bounds;
        }
    }
    else if (const ON_Brep* brep = ON_Brep::Cast(obj->Geometry()))
    {
        if (BoundsDetail::BrepBox(*brep, nullptr, bounds.box))
        {
            bounds.tight = true;
            bounds.method = "tight_geometry";
            return bounds;
        }
    }
    else if (obj->GetTightBoundingBox(bounds.box) && bounds.box.IsValid())
    {
        bounds.tight = true;
        bounds.method = "tight_object";
        return bounds;
    }

    bounds.box = obj->BoundingBox();
    if (bounds.box.IsValid())
        bounds.method = CRhinoInstanceObject::Cast(obj) && blocks == BlockBounds::Loose
            ? "loose_block" : "loose_fallback";
    return bounds;
}

} // namespace Rook
