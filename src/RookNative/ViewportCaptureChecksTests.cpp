#include "Handlers/ViewportCaptureChecks.h"

#include <cmath>
#include <iostream>
#include <stdexcept>
#include <vector>

#include <windows.h>
#include <aclapi.h>
#include <sddl.h>

using namespace Rook::Handlers;
namespace fs = std::filesystem;

static int g_failures = 0;

static void Check(bool ok, const std::string& what)
{
    if (!ok)
    {
        std::cerr << "FAILED: " << what << "\n";
        ++g_failures;
    }
}

static bool Near(double a, double b) { return std::fabs(a - b) < 1e-9; }

// --- Requested numbers ---

static void TestLimits()
{
    auto read = [](const char* json) {
        return ReadLimitedInt(nlohmann::json::parse(json), "width", 800, 100, 4000);
    };
    auto expect = [&read](const char* json, int used, const char* asked, bool outside) {
        const LimitedInt got = read(json);
        Check(got.used == used && got.asked == asked && got.outside == outside,
            std::string("limits of ") + json + ": used " + std::to_string(got.used) +
            ", asked " + got.asked + (got.outside ? ", outside" : ", inside"));
    };
    expect("{}", 800, "800", false);
    expect("{\"width\": 200}", 200, "200", false);
    expect("{\"width\": 100}", 100, "100", false);
    expect("{\"width\": 4000}", 4000, "4000", false);
    expect("{\"width\": 200.0}", 200, "200.0", false);
    expect("{\"width\": 50}", 100, "50", true);
    expect("{\"width\": -5}", 100, "-5", true);
    // As an int this is 200.
    expect("{\"width\": 4294967496}", 4000, "4294967496", true);
    expect("{\"width\": -4294967096}", 100, "-4294967096", true);
    expect("{\"width\": 18446744073709551615}", 4000, "18446744073709551615", true);
    expect("{\"width\": 1e300}", 4000, "1e+300", true);

    bool refused = false;
    try { read("{\"width\": \"200\"}"); }
    catch (const std::exception&) { refused = true; }
    Check(refused, "text instead of a number is refused");
}

// --- File name and folder ---

static void TestFileName()
{
    const std::string name = CaptureFileName("20261229_101500_123", 4711, 0);
    Check(name.rfind("viewport_20261229_101500_123", 0) == 0 && name.size() > 4 &&
        name.substr(name.size() - 4) == ".png", "file name keeps its form: " + name);
    Check(name != CaptureFileName("20261229_101500_123", 4712, 0),
        "two processes in the same millisecond get different file names");
    Check(name != CaptureFileName("20261229_101500_123", 4711, 1),
        "two captures in the same millisecond get different file names");
}

// Everything is allowed except deleting. Returns false if Windows refused.
static bool SetAccess(const fs::path& path, const wchar_t* sddl)
{
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &descriptor, nullptr))
        return false;
    PACL dacl = nullptr;
    BOOL present = FALSE, defaulted = FALSE;
    bool ok = GetSecurityDescriptorDacl(descriptor, &present, &dacl, &defaulted) != FALSE;
    std::wstring name = path.native();
    ok = ok && SetNamedSecurityInfoW(name.data(), SE_FILE_OBJECT,
        DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
        nullptr, nullptr, dacl, nullptr) == ERROR_SUCCESS;
    LocalFree(descriptor);
    return ok;
}

static void TestFolder(const fs::path& root)
{
    const fs::path good = root / "good" / "new" / "a.png";
    Check(TryCaptureFolder(good) == FolderTrial::Usable && !fs::exists(good),
        "a usable folder is created and left empty");

    std::ofstream(root / "blocked") << "a file where the folder should be";
    Check(TryCaptureFolder(root / "blocked" / "a.png") == FolderTrial::CannotWrite,
        "a folder that cannot exist is not usable");

    // DT: delete a child of the folder. SD: delete the file itself, inherited.
    const fs::path kept = root / "kept";
    fs::create_directories(kept);
    Check(SetAccess(kept, L"D:P(D;;DT;;;WD)(D;OIIO;SD;;;WD)(A;OICI;FA;;;WD)"),
        "the test can forbid deleting");
    Check(TryCaptureFolder(kept / "a.png") == FolderTrial::CannotDelete && fs::exists(kept / "a.png"),
        "a folder where the trial file stays is not usable");
    SetAccess(kept, L"D:P(A;OICI;FA;;;WD)");
    SetAccess(kept / "a.png", L"D:P(A;;FA;;;WD)");
}

// --- PNG ---

static std::vector<unsigned char> Png(uint32_t width, uint32_t height)
{
    std::vector<unsigned char> bytes = { 0x89, 'P', 'N', 'G', '\r', '\n', 0x1A, '\n' };
    auto number = [&bytes](uint32_t value) {
        for (int shift = 24; shift >= 0; shift -= 8)
            bytes.push_back(static_cast<unsigned char>(value >> shift));
    };
    auto text = [&bytes](const char* chars) { bytes.insert(bytes.end(), chars, chars + 4); };
    number(13); text("IHDR"); number(width); number(height);
    bytes.insert(bytes.end(), { 8, 2, 0, 0, 0 });
    number(0x11111111);                                   // checksum, not looked at
    number(4); text("IDAT"); number(0x22222222); number(0x33333333);
    number(0); text("IEND"); number(0xAE426082);
    return bytes;
}

static bool ReadBytes(const fs::path& path, const std::vector<unsigned char>& bytes,
    uint32_t& width, uint32_t& height)
{
    std::ofstream(path, std::ios::binary | std::ios::trunc)
        .write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    return ReadPngSize(path, width, height);
}

static void TestPng(const fs::path& root)
{
    const fs::path path = root / "picture.png";
    uint32_t width = 0, height = 0;
    Check(!ReadPngSize(root / "missing.png", width, height), "a missing file is no picture");

    // The size comes from the file, whatever was asked for.
    const std::vector<unsigned char> whole = Png(300, 70000);
    Check(ReadBytes(path, whole, width, height) && width == 300 && height == 70000,
        "the size of a whole picture is read");

    size_t accepted = 0;
    for (size_t length = 0; length < whole.size(); ++length)
        accepted += ReadBytes(path, { whole.begin(), whole.begin() + static_cast<std::ptrdiff_t>(length) },
            width, height) ? 1 : 0;
    Check(accepted == 0, "a cut-off picture is refused at every length; accepted " + std::to_string(accepted));

    Check(!ReadBytes(path, Png(0, 100), width, height), "a width of zero is refused");
    Check(!ReadBytes(path, Png(100, 0), width, height), "a height of zero is refused");
    std::vector<unsigned char> other = whole;
    other[12] = 'X';
    Check(!ReadBytes(path, other, width, height), "a file without IHDR is refused");
    other = whole;
    other[11] = 12;
    Check(!ReadBytes(path, other, width, height), "an IHDR of the wrong length is refused");
}

// --- Zoom correction ---

static void TestFit()
{
    // What the picture shows: ViewCaptureToFile keeps the centre and the shorter side.
    auto shown = [](const FrustumSides& s, int width, int height) {
        const double shorter = (std::min)(s.right - s.left, s.top - s.bottom);
        const double aspect = static_cast<double>(width) / height;
        const double halfWidth = shorter * (std::max)(aspect, 1.0) / 2;
        const double halfHeight = shorter * (std::max)(1 / aspect, 1.0) / 2;
        const double x = (s.left + s.right) / 2, y = (s.bottom + s.top) / 2;
        return FrustumSides{ x - halfWidth, x + halfWidth, y - halfHeight, y + halfHeight };
    };
    const FrustumSides views[] = {
        { -55, 55, -18, 18 }, { -27, 27, -55, 55 }, { -2, 2, 1, 3 }, { 5, 6, -9, -2 },
    };
    const int sizes[][2] = { { 300, 300 }, { 200, 600 }, { 600, 200 }, { 4000, 100 } };
    for (const FrustumSides& view : views)
    {
        for (const auto& size : sizes)
        {
            FrustumSides fitted = view;
            const PictureFit fit = FitFrustumToPicture(fitted, size[0], size[1]);
            const std::string name = "view " + std::to_string(view.left) + ".." +
                std::to_string(view.right) + " x " + std::to_string(view.bottom) + ".." +
                std::to_string(view.top) + " in " + std::to_string(size[0]) + " x " + std::to_string(size[1]);
            const FrustumSides seen = shown(fitted, size[0], size[1]);
            Check(fit != PictureFit::Unusable &&
                seen.left <= view.left + 1e-9 && seen.right >= view.right - 1e-9 &&
                seen.bottom <= view.bottom + 1e-9 && seen.top >= view.top - 1e-9, name + " is cut off");
            Check(Near(fitted.left + fitted.right, view.left + view.right) &&
                Near(fitted.bottom + fitted.top, view.bottom + view.top), name + " moved its centre");
        }
    }

    FrustumSides same = { -2, 2, -1, 1 };
    Check(FitFrustumToPicture(same, 200, 100) == PictureFit::AlreadyFits && same.left == -2 && same.top == 1,
        "a picture in the shape of the view changes nothing");
    FrustumSides empty = { 0, 0, 0, 0 };
    Check(FitFrustumToPicture(empty, 200, 100) == PictureFit::Unusable, "an empty view cannot be fitted");
}

int main()
{
    const fs::path root = fs::temp_directory_path() /
        ("rook_viewport_capture_checks_" + std::to_string(::GetCurrentProcessId()));
    std::error_code ec;
    fs::create_directories(root);
    TestLimits();
    TestFileName();
    TestFolder(root);
    TestPng(root);
    TestFit();
    fs::remove_all(root, ec);

    if (g_failures != 0)
        return 1;
    std::cout << "Viewport capture checks tests passed.\n";
    return 0;
}
