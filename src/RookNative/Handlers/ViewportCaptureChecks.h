#pragma once

// The parts of POST /viewport that need no Rhino, so that a build-time test can
// run them: ViewportCaptureChecksTests.cpp.

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>

#include "vendor/nlohmann/json.hpp"

namespace Rook {
namespace Handlers {

struct LimitedInt
{
    int used = 0;        // within the limits
    std::string asked;   // the number as it was sent
    bool outside = false;
};

inline LimitedInt ReadLimitedInt(
    const nlohmann::json& body, const char* name, int fallback, int low, int high)
{
    if (!body.contains(name))
        return { fallback, std::to_string(fallback), false };

    // Limit it before it becomes an int: as an int, 4294967496 is 200.
    const double asked = body[name].get<double>();
    return {
        static_cast<int>((std::max)(static_cast<double>(low), (std::min)(asked, static_cast<double>(high)))),
        body[name].dump(),
        asked < low || asked > high };
}

// Two Rhinos can share the folder and capture in the same millisecond.
inline std::string CaptureFileName(
    const std::string& timestamp, unsigned long processId, uint64_t sequence)
{
    return "viewport_" + timestamp + "_" + std::to_string(processId) + "_" +
        std::to_string(sequence) + ".png";
}

enum class FolderTrial { Usable, CannotWrite, CannotDelete };

// Create the folder, and create and delete the file there.
inline FolderTrial TryCaptureFolder(const std::filesystem::path& filePath)
{
    std::error_code ec;
    std::filesystem::create_directories(filePath.parent_path(), ec);
    if (ec || !std::ofstream(filePath, std::ios::binary))
        return FolderTrial::CannotWrite;
    std::filesystem::remove(filePath, ec);
    return ec ? FolderTrial::CannotDelete : FolderTrial::Usable;
}

// Read the picture size from a PNG file. Returns false if the file is missing, is
// no PNG, or was cut off, for example by a full disk.
inline bool ReadPngSize(const std::filesystem::path& path, uint32_t& width, uint32_t& height)
{
    // The signature, then the start of the IHDR chunk: its length, 13, and its name.
    static const unsigned char kStart[16] = {
        0x89, 'P', 'N', 'G', '\r', '\n', 0x1A, '\n', 0, 0, 0, 13, 'I', 'H', 'D', 'R' };
    // The whole IEND chunk, which ends every PNG.
    static const unsigned char kEnd[12] = {
        0, 0, 0, 0, 'I', 'E', 'N', 'D', 0xAE, 0x42, 0x60, 0x82 };

    unsigned char header[24] = {};
    unsigned char end[sizeof(kEnd)] = {};
    std::ifstream file(path, std::ios::binary);
    if (!file.read(reinterpret_cast<char*>(header), sizeof(header)) ||
        std::memcmp(header, kStart, sizeof(kStart)) != 0 ||
        !file.seekg(-static_cast<std::streamoff>(sizeof(end)), std::ios::end) ||
        !file.read(reinterpret_cast<char*>(end), sizeof(end)) ||
        std::memcmp(end, kEnd, sizeof(kEnd)) != 0)
        return false;

    auto bigEndian = [&header](int at) {
        return (static_cast<uint32_t>(header[at]) << 24) |
            (static_cast<uint32_t>(header[at + 1]) << 16) |
            (static_cast<uint32_t>(header[at + 2]) << 8) |
            static_cast<uint32_t>(header[at + 3]);
    };
    width = bigEndian(16);
    height = bigEndian(20);
    return width > 0 && height > 0;
}

struct FrustumSides
{
    double left = 0.0;
    double right = 0.0;
    double bottom = 0.0;
    double top = 0.0;
};

enum class PictureFit { AlreadyFits, Enlarged, Unusable };

// Enlarge the frustum until a picture of this shape shows all that the viewport shows.
// ViewCaptureToFile keeps the shorter side of the viewport as the shorter side
// of the picture. A picture of another shape would cut off the longer side.
inline PictureFit FitFrustumToPicture(FrustumSides& sides, int width, int height)
{
    const double viewWidth = sides.right - sides.left;
    const double viewHeight = sides.top - sides.bottom;
    const double shorter = (std::min)(viewWidth, viewHeight);
    if (!(shorter > 0.0))
        return PictureFit::Unusable;

    const double aspect = static_cast<double>(width) / height;
    const double pictureWidth = shorter * (std::max)(aspect, 1.0);
    const double pictureHeight = shorter * (std::max)(1.0 / aspect, 1.0);
    const double factor = (std::max)(viewWidth / pictureWidth, viewHeight / pictureHeight);
    if (!(factor > 1.0))
        return PictureFit::AlreadyFits;

    // Around the middle of the frustum. After Zoom Extents that was always zero in
    // Rhino 8, but a frustum can be off centre, and then zero is the wrong middle.
    const double middleX = (sides.left + sides.right) / 2.0;
    const double middleY = (sides.bottom + sides.top) / 2.0;
    const double halfWidth = viewWidth * factor / 2.0;
    const double halfHeight = viewHeight * factor / 2.0;
    sides = { middleX - halfWidth, middleX + halfWidth, middleY - halfHeight, middleY + halfHeight };
    return PictureFit::Enlarged;
}

} // namespace Handlers
} // namespace Rook
