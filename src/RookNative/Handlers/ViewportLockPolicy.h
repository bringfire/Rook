#pragma once

#include <cmath>

namespace Rook {
namespace Handlers {

struct ViewportLockState
{
    bool lockedProjection = false;
    bool locLocked = false;
    double curLoc[3] = {};
    bool dirLocked = false;
    double curDir[3] = {};
    bool upLocked = false;
    double curUp[3] = {};
    bool lrSymLocked = false;
    bool tbSymLocked = false;
};

inline bool TryUnitize3(const double v[3], double out[3])
{
    const double len = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
    if (!std::isfinite(len) || len <= 1e-12)
        return false;
    out[0] = v[0] / len;
    out[1] = v[1] / len;
    out[2] = v[2] / len;
    return true;
}

inline bool IsLiveDriveCompatibleWithLocks(
    const ViewportLockState& cur,
    int projectionKind,
    const double reqLoc[3],
    const double reqUnitDir[3],
    const double reqUnitUp[3],
    const double reqFrustum[6])
{
    if (cur.lockedProjection)
        return false;

    if (cur.locLocked)
    {
        for (int i = 0; i < 3; ++i)
        {
            const double tol = 1e-6 + 5.1e-7 * std::fabs(cur.curLoc[i]);
            if (std::fabs(reqLoc[i] - cur.curLoc[i]) > tol)
                return false;
        }
    }

    if (cur.dirLocked)
    {
        double curUnitDir[3] = {};
        if (!TryUnitize3(cur.curDir, curUnitDir))
            return false;
        const double dot = reqUnitDir[0] * curUnitDir[0] + reqUnitDir[1] * curUnitDir[1] + reqUnitDir[2] * curUnitDir[2];
        if (dot < 1.0 - 1e-6)
            return false;
    }

    if (cur.upLocked)
    {
        double curUnitUp[3] = {};
        if (!TryUnitize3(cur.curUp, curUnitUp))
            return false;
        const double dot = reqUnitUp[0] * curUnitUp[0] + reqUnitUp[1] * curUnitUp[1] + reqUnitUp[2] * curUnitUp[2];
        if (dot < 1.0 - 1e-6)
            return false;
    }

    if (cur.lrSymLocked)
    {
        const double lrWidth = std::fabs(reqFrustum[1] - reqFrustum[0]);
        if (std::fabs(reqFrustum[0] + reqFrustum[1]) > 1e-6 * (1.0 + lrWidth))
            return false;
    }

    if (cur.tbSymLocked)
    {
        // Rhino defines IsTwoPointPerspectiveProjection() as requiring !FrustumIsTopBottomSymmetric().
        if (projectionKind == 1)
            return false;

        const double tbHeight = std::fabs(reqFrustum[3] - reqFrustum[2]);
        if (std::fabs(reqFrustum[2] + reqFrustum[3]) > 1e-6 * (1.0 + tbHeight))
            return false;
    }

    // Driving a TwoPoint viewport (up + LR symmetry locked, TB symmetry unlocked) with regular Perspective (0)
    // reapplies the exact locks that define IsTwoPointPerspectiveProjection(), silently flipping projection kind.
    if (projectionKind == 0 && cur.upLocked && cur.lrSymLocked && !cur.tbSymLocked)
        return false;

    return true;
}

} // namespace Handlers
} // namespace Rook
