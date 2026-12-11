#pragma once

#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <string>

namespace Rook {
namespace Handlers {

inline int64_t RoundHalfToEvenInt64(double x)
{
    const double fl = std::floor(x);
    const double frac = x - fl;
    int64_t i = static_cast<int64_t>(fl);
    if (frac > 0.5 || (frac == 0.5 && (i & 1LL) != 0))
        ++i;
    return i;
}

inline std::string FormatCanonicalDouble(double v)
{
    if (!std::isfinite(v) || std::fabs(v) < 1e-12 || v == 0.0)
        return "0.000000e+00";

    const bool neg = v < 0.0;
    const double a = std::fabs(v);
    int exp = static_cast<int>(std::floor(std::log10(a)));
    int64_t mant = RoundHalfToEvenInt64(a * std::pow(10.0, static_cast<double>(6 - exp)));
    if (mant >= 10000000LL)
    {
        ++exp;
        mant = 1000000LL;
    }
    else if (mant < 1000000LL)
    {
        --exp;
        mant = RoundHalfToEvenInt64(a * std::pow(10.0, static_cast<double>(6 - exp)));
        if (mant >= 10000000LL)
        {
            ++exp;
            mant = 1000000LL;
        }
    }

    const int64_t lead = mant / 1000000LL;
    const int64_t frac = mant % 1000000LL;
    const int absExp = std::abs(exp);
    // Build pure ASCII without locale-dependent decimal separators.
    std::string out;
    out.reserve(16);
    if (neg) out.push_back('-');
    out.push_back(static_cast<char>('0' + lead));
    out.push_back('.');
    int64_t div = 100000LL;
    for (int i = 0; i < 6; ++i)
    {
        out.push_back(static_cast<char>('0' + ((frac / div) % 10LL)));
        div /= 10LL;
    }
    out.push_back('e');
    out.push_back(exp >= 0 ? '+' : '-');
    if (absExp < 10)
    {
        out.push_back('0');
        out.push_back(static_cast<char>('0' + absExp));
    }
    else
    {
        out += std::to_string(absExp);
    }
    return out;
}

} // namespace Handlers
} // namespace Rook
