// ViewportHandler.cpp
//
// POST /viewport — Capture the active viewport to a PNG file.
//
// Approach: Use _-ViewCaptureToFile via RunScript.
// This is simpler and more reliable than CRhinoDib in C++ since
// the command handles all display pipeline setup and file writing.
// The C# version uses view.CaptureToBitmap() (.NET only).
// Always returns a file path (no base64 — the MCP agent reads files directly).

#include "stdafx.h"
#include "Handlers/ViewportHandler.h"
#include "Handlers/GrasshopperProxyHandler.h"
#include "Handlers/ViewportCaptureChecks.h"
#include "Handlers/ViewportLockPolicy.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/RouteDiagnostics.h"
#include "Models/DisplayModes.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

#include <atomic>
#include <filesystem>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <sstream>
#include <iomanip>
#include <unordered_map>

namespace fs = std::filesystem;

namespace Rook {
namespace Handlers {

// ─── Helpers ────────────────────────────────────────────────────────

// Generate a unique filename for the viewport capture.
static std::string GenerateFilename()
{
    static std::atomic<uint64_t> s_captureCounter{ 0 };

    auto now = std::chrono::system_clock::now();
    auto time = std::chrono::system_clock::to_time_t(now);
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(
        now.time_since_epoch()) % 1000;

    std::ostringstream oss;
    struct tm tm_buf = {};
    if (localtime_s(&tm_buf, &time) == 0)
    {
        oss << std::put_time(&tm_buf, "%Y%m%d_%H%M%S");
    }
    else
    {
        oss << time;
    }

    oss << "_" << std::setfill('0') << std::setw(3) << ms.count();
    return CaptureFileName(oss.str(), ::GetCurrentProcessId(), s_captureCounter.fetch_add(1));
}

// Map standard view name to a Rhino _SetView command.
// Returns empty string if not a standard view name.
static std::wstring ViewNameToCommand(const std::string& viewName)
{
    if (IEquals(viewName, "top"))         return L"_-SetView _World _Top";
    if (IEquals(viewName, "bottom"))      return L"_-SetView _World _Bottom";
    if (IEquals(viewName, "front"))       return L"_-SetView _World _Front";
    if (IEquals(viewName, "back"))        return L"_-SetView _World _Back";
    if (IEquals(viewName, "left"))        return L"_-SetView _World _Left";
    if (IEquals(viewName, "right"))       return L"_-SetView _World _Right";
    if (IEquals(viewName, "perspective")) return L"_-SetView _World _Perspective";
    return {};
}

static std::string SizeText(
    const std::string& width, const std::string& height, const std::string& scale)
{
    return "width " + width + ", height " + height + ", scale " + scale;
}

// Zoom out until a picture of this shape shows all that the viewport shows.
// Returns false if Rhino did not take the camera.
static bool ZoomOutToPictureShape(CRhinoView& view, CRhinoViewport& viewport, int width, int height)
{
    ON_Viewport camera = viewport.VP();
    FrustumSides sides;
    double nearDist = 0.0, farDist = 0.0;
    if (!camera.GetFrustum(&sides.left, &sides.right, &sides.bottom, &sides.top, &nearDist, &farDist))
        return false;

    const PictureFit fit = FitFrustumToPicture(sides, width, height);
    if (fit == PictureFit::AlreadyFits)
        return true;

    // Not added to the view stack: UndoView must not bring back this camera.
    if (fit == PictureFit::Unusable ||
        !camera.SetFrustum(sides.left, sides.right, sides.bottom, sides.top, nearDist, farDist) ||
        !viewport.SetVP(camera, true, false))
        return false;

    view.Redraw();
    return true;
}

// ─── POST /viewport ─────────────────────────────────────────────────

void HandleViewport(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    // captureBackend discriminator: absent or "legacy" runs the in-process
    // native _-ViewCaptureToFile path; "tier3" dispatches to the managed
    // companion bridge (SDK-backed view.CaptureToBitmap with display-mode
    // resolution and optional raytraced convergence). Any other string is a
    // hard 400 — silent legacy fallback on a misspelling would be a false
    // success that consumers cannot diagnose.
    const std::string captureBackend = body.value("captureBackend", std::string());
    if (!captureBackend.empty()
        && captureBackend != "legacy"
        && captureBackend != "tier3")
    {
        CRookServer::SendError(res,
            "Unknown captureBackend '" + captureBackend +
            "'. Expected 'legacy' or 'tier3' (or omit the field).");
        res.status = 400;
        return;
    }

    if (captureBackend == "tier3")
    {
        // Forward the full request body to the managed Tier 3 handler. The
        // managed side reads documentSerialNumber from the same body and
        // pins the document via DocumentContext.WithDocument, so only the
        // display mode is rewritten: the managed lookup also takes the start
        // of a name, and captures in the current mode if nothing matches. It
        // gets the id of a mode that exists instead.
        std::string forwardBody = req.body.empty() ? body.dump() : req.body;
        if (body.contains("displayMode") && !body["displayMode"].is_null())
        {
            if (!body["displayMode"].is_string())
            {
                CRookServer::SendError(res,
                    "displayMode must be a string: a display mode name or id. "
                    "Nothing was changed. rhino_display_modes lists them.");
                return;
            }
            const std::string requested = body["displayMode"].get<std::string>();
            // Empty and "current" both mean: the mode the view has.
            if (!requested.empty() && !IEquals(requested, "current"))
            {
                try
                {
                    body["displayMode"] = CMainThreadDispatcher::Instance().Dispatch(
                        [requested]() -> std::string
                    {
                        return UuidToString(ResolveDisplayMode(requested));
                    }).get();
                }
                catch (const std::exception& ex)
                {
                    CRookServer::SendError(res, ex.what());
                    return;
                }
                forwardBody = body.dump();
            }
        }

        std::string responseJson;
        int statusCode = 0;
        std::string invokeError;
        const auto invokeResult = InvokeViewportCaptureTier3WithBody(
            forwardBody,
            responseJson,
            statusCode,
            invokeError);

        switch (invokeResult)
        {
        case ManagedCreateInvokeResult::Ok:
            res.status = statusCode == 0 ? 200 : statusCode;
            res.set_content(responseJson, "application/json");
            res.set_header("X-Rook-Viewport-Backend", "tier3");
            return;
        case ManagedCreateInvokeResult::Unavailable:
        {
            const auto unavailableDiagnostic =
                Rook::Diagnostics::BuildViewportCaptureCallbackUnavailable(
                    "POST /viewport",
                    "viewport_capture");
            CRookServer::SendErrorWithDiagnostic(res,
                "Tier 3 viewport capture requires the Rook companion plugin. "
                "Ensure Rook.rhp is loaded in Rhino, then retry.",
                unavailableDiagnostic);
            res.status = 503;
            res.set_header("X-Rook-Viewport-Backend", "tier3-unavailable");
            return;
        }
        case ManagedCreateInvokeResult::Failed:
        default:
            CRookServer::SendError(res,
                "Tier 3 viewport capture failed: " + invokeError);
            res.status = 500;
            res.set_header("X-Rook-Viewport-Backend", "tier3-failed");
            return;
        }
    }

    // Parse parameters (all optional)
    const LimitedInt askedWidth = ReadLimitedInt(body, "width", 800, 100, 4000);
    const LimitedInt askedHeight = ReadLimitedInt(body, "height", 600, 100, 4000);
    const LimitedInt askedScale = ReadLimitedInt(body, "scale", 1, 1, 10);
    std::string viewName = body.value("view", "");
    std::string displayMode = body.value("displayMode", "");
    bool zoomExtents = body.value("zoomExtents", false);
    bool transparentBackground = body.value("transparentBackground", false);
    bool drawGrid = body.value("drawGrid", false);
    bool drawWorldAxes = body.value("drawWorldAxes", false);
    bool drawCPlaneAxes = body.value("drawCPlaneAxes", false);

    const int width = askedWidth.used;
    const int height = askedHeight.used;
    const int scale = askedScale.used;
    const std::string limitsNote =
        !askedWidth.outside && !askedHeight.outside && !askedScale.outside ? std::string() :
        " The request was " + SizeText(askedWidth.asked, askedHeight.asked, askedScale.asked) +
        ", but the limits are 100-4000 for width and height, and 1-10 for scale.";

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, width, height, viewName, displayMode, zoomExtents,
         transparentBackground, scale, drawGrid, drawWorldAxes, drawCPlaneAxes,
         limitsNote]() -> nlohmann::json
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        unsigned int docRuntimeSn = pDoc->RuntimeSerialNumber();

        CRhinoView* view = pDoc->ActiveView();
        if (!view)
            throw std::runtime_error("No active view available");

        // Refuse an unknown display mode before anything is changed.
        const ON_UUID requestedDisplayModeId = displayMode.empty()
            ? ON_nil_uuid
            : ResolveDisplayMode(displayMode);

        // Zoom Extents does nothing in a view with a locked projection, and Rhino
        // takes no other camera there. Refuse before anything is changed.
        if (zoomExtents && view->ActiveViewport().m_v.m_bLockedProjection)
        {
            throw std::runtime_error(
                "zoomExtents cannot work: the projection of the active view or layout detail is "
                "locked, so its camera cannot change. Nothing was changed. Call rhino_viewport "
                "again without zoomExtents to capture the view as it is, or first unlock it "
                "(RhinoViewport.LockedProjection = False in rhino_execute).");
        }

        // Create the output folder and try to write there. If Rhino cannot use
        // the folder, it saves the picture on the desktop and reports success.
        std::error_code ec;
        const fs::path captureDir = fs::temp_directory_path(ec) / "rook" / "viewports";
        const fs::path filePath = captureDir / GenerateFilename();
        const FolderTrial trial = ec ? FolderTrial::CannotWrite : TryCaptureFolder(filePath);
        if (trial != FolderTrial::Usable)
        {
            const std::string folder = "the folder '" + WideToUtf8(captureDir.c_str()) + "'";
            throw std::runtime_error(
                (trial == FolderTrial::CannotWrite
                    ? "Cannot write the capture to " + folder + ". Nothing was changed."
                    : "Files in " + folder + " cannot be deleted, so an empty trial file, '" +
                      WideToUtf8(filePath.filename().c_str()) + "', stays there. The view was not "
                      "changed and nothing was captured.") +
                " The folder comes from TMP or TEMP in Rhino's environment. "
                "Allow writing and deleting there, or set TMP and TEMP to another folder and "
                "restart Rhino, then call rhino_viewport again.");
        }

        // Save current viewport state for restoration after capture.
        // RunScript commands permanently modify the viewport, so we must
        // restore the full ON_Viewport snapshot after capture.
        CRhinoViewport& vp = view->ActiveViewport();
        ON_Viewport savedVP = vp.VP();  // snapshot entire camera state
        const ON_3dPoint savedTarget = vp.Target();
        bool viewChanged = false;
        const unsigned int viewSn = view->RuntimeSerialNumber();
        const unsigned int viewportSn = vp.RuntimeSerialNumber();

        std::string actualViewName = WideToUtf8(vp.Name());

        // Apply view settings

        // 1. Set display mode if requested. First, so that nothing else has
        //    changed if Rhino does not take it.
        if (!ON_UuidIsNil(requestedDisplayModeId))
            ApplyDisplayMode(*view, requestedDisplayModeId);

        // 2. Set view if requested — standard view names or named views
        if (!viewName.empty())
        {
            std::wstring viewCmd = ViewNameToCommand(viewName);
            if (!viewCmd.empty())
            {
                // Standard view (Top, Front, etc.) via RunScript
                RhinoApp().RunScript(docRuntimeSn, viewCmd.c_str(), 0);
                actualViewName = viewName;
                viewChanged = true;
            }
            else
            {
                // Try as a named view — restore via SDK (Tier 1, no RunScript)
                ON_wString wName = Utf8ToWide(viewName);
                int namedViewCount = pDoc->Properties().NamedViewCount();
                int viewIdx = -1;
                for (int i = 0; i < namedViewCount; ++i)
                {
                    const ON_3dmView* pView = pDoc->Properties().NamedView(i);
                    if (pView && pView->m_name.CompareNoCase(wName) == 0)
                    {
                        viewIdx = i;
                        break;
                    }
                }
                if (viewIdx >= 0)
                {
                    const ON_3dmView* pNamedView = pDoc->Properties().NamedView(viewIdx);
                    if (pNamedView)
                    {
                        vp.SetVP(pNamedView->m_vp, true);
                        view->Redraw();
                        actualViewName = viewName;
                        viewChanged = true;
                    }
                }
                // If not found as named view either, silently use current view
            }
        }

        // 3. Zoom extents if requested
        bool fitted = true;
        if (zoomExtents)
        {
            RhinoApp().RunScript(docRuntimeSn, L"_-Zoom _All _Extents", 0);
            // Look both up again, as after the capture below. If one is gone,
            // the check there refuses the picture.
            CRhinoView* zoomedView = CRhinoView::FromRuntimeSerialNumber(viewSn);
            CRhinoViewport* zoomedViewport = CRhinoViewport::FromRuntimeSerialNumber(viewportSn);
            fitted = zoomedView && zoomedViewport &&
                ZoomOutToPictureShape(*zoomedView, *zoomedViewport, width, height);
            viewChanged = true;
        }

        // 4. Paint the view now. Redraw only asks Rhino to paint later, and the
        //    capture uses the display mode of the last paint. Rhino can still
        //    paint nothing, for example while it is minimized, so check it.
        auto modeOfLastPaintIfOther = [viewSn, viewportSn]() -> std::string {
            const CRhinoView* paintedView = CRhinoView::FromRuntimeSerialNumber(viewSn);
            const CRhinoViewport* paintedViewport = CRhinoViewport::FromRuntimeSerialNumber(viewportSn);
            return paintedView && paintedViewport
                ? ModeOfLastPaintIfOther(*paintedView, *paintedViewport) : std::string();
        };
        if (CRhinoView* viewToPaint = CRhinoView::FromRuntimeSerialNumber(viewSn))
        {
            // Other code may have set the mode without asking for a paint.
            if (!modeOfLastPaintIfOther().empty())
                viewToPaint->Redraw();
            viewToPaint->UpdateWindow();
        }
        const std::string wrongMode = modeOfLastPaintIfOther();

        // 5. Capture viewport to file using ViewCaptureToFile.
        //    The command ends at the file name, so every option comes before it.
        //    Unit and LockAspectRatio come first, because Rhino remembers them
        //    from the last use: with Unit=Inches there is no Scale option, and
        //    "_Scale=1" is taken as the file name; with LockAspectRatio=Yes the
        //    height changes the width.
        if (fitted && wrongMode.empty())
        {
            std::wstring captureCmd = std::wstring(L"_-ViewCaptureToFile") +
                L" _Unit=_Pixels" +
                L" _LockAspectRatio=_No" +
                L" _Width=" + std::to_wstring(width) +
                L" _Height=" + std::to_wstring(height) +
                L" _Scale=" + std::to_wstring(scale) +
                L" _DrawGrid=" + (drawGrid ? L"_Yes" : L"_No") +
                L" _DrawWorldAxes=" + (drawWorldAxes ? L"_Yes" : L"_No") +
                L" _DrawCPlaneAxes=" + (drawCPlaneAxes ? L"_Yes" : L"_No") +
                L" _TransparentBackground=" + (transparentBackground ? L"_Yes" : L"_No") +
                L" \"" + filePath.native() + L"\"" +
                L" _Enter";

            RhinoApp().RunScript(docRuntimeSn, captureCmd.c_str(), 0);
        }

        // A command can run other code, which can close the view or activate
        // another one. Look everything up again before using it.
        view = CRhinoView::FromRuntimeSerialNumber(viewSn);
        CRhinoViewport* viewport = CRhinoViewport::FromRuntimeSerialNumber(viewportSn);
        if (!view || !viewport)
        {
            throw std::runtime_error(
                "The view or layout detail was closed during the capture, so there is no "
                "reliable picture of it. Activate the view to capture, then call "
                "rhino_viewport again.");
        }

        const std::string appliedDisplayMode = AppliedDisplayModeName(*view, *viewport);

        // 6. Restore viewport state if we changed it. SetVP restores the camera
        //    and projection; the target, which the user orbits around, is separate.
        const bool cameraRestored = !viewChanged || viewport->SetVP(savedVP, false);
        if (viewChanged)
        {
            if (cameraRestored)
                viewport->SetTarget(savedTarget, false);
            view->Redraw();
        }

        CRhinoDoc* docNow = CRhinoDoc::FromRuntimeSerialNumber(docRuntimeSn);
        CRhinoView* activeView = docNow ? docNow->ActiveView() : nullptr;
        if (!activeView || activeView->RuntimeSerialNumber() != viewSn ||
            view->ActiveViewport().RuntimeSerialNumber() != viewportSn)
        {
            throw std::runtime_error(
                "Another view or layout detail became active during the capture, so the picture "
                "may show the wrong one, and the camera of the one that is active now may have "
                "changed. Activate the one to capture, then call rhino_viewport again.");
        }

        const std::string usedSize = SizeText(
            std::to_string(width), std::to_string(height), std::to_string(scale));
        const std::string displayModeNote = displayMode.empty() ? std::string() :
            " The viewport keeps the display mode that was set for this capture.";

        // Before the next error: its advice would lead to this one.
        if (!wrongMode.empty())
        {
            throw std::runtime_error(
                "The picture would show the display mode '" + wrongMode + "' instead of '" +
                appliedDisplayMode + "', because Rhino has not painted the view since the mode "
                "changed. Nothing was captured" +
                (!viewChanged ? "." : cameraRestored ? ", and the camera was put back."
                                    : ", and Rhino did not put the camera back.") +
                displayModeNote + " " + WhyNotPainted() + ", then call rhino_viewport again.");
        }

        if (!fitted)
        {
            throw std::runtime_error(
                "Rhino did not take the camera that fits zoomExtents to a picture of " + usedSize +
                ", so the picture could cut off objects. Nothing was captured, and " +
                (cameraRestored ? "the camera was put back."
                                : "Rhino did not put the camera back either.") +
                displayModeNote +
                " Call rhino_viewport again without zoomExtents to capture the view as it is.");
        }

        // Report the size of the picture in the file, not the requested one.
        uint32_t pngWidth = 0;
        uint32_t pngHeight = 0;
        if (!ReadPngSize(filePath, pngWidth, pngHeight))
        {
            const int fullWidth = width * scale;
            const int fullHeight = height * scale;
            // Measured in Rhino 8: 20000 x 20000 works, 24000 x 24000 does not.
            const bool tooLarge = static_cast<int64_t>(fullWidth) * fullHeight > 20000LL * 20000LL;
            throw std::runtime_error(
                "Rhino did not write a complete picture of " + std::to_string(fullWidth) + " x " +
                std::to_string(fullHeight) + " pixels (" + usedSize + ")." + limitsNote +
                (tooLarge
                    ? " Rhino cannot write pictures much larger than 20000 x 20000 pixels. "
                      "Call rhino_viewport again with a smaller width, height or scale."
                    : " Rhino gave no reason. Check that the disk with '" +
                      WideToUtf8(captureDir.c_str()) +
                      "' is not full, then call rhino_viewport again.") +
                displayModeNote);
        }

        std::string message = "Image saved to file. Use the Read tool to view the image." + limitsNote;
        if (pngWidth != static_cast<uint32_t>(width * scale) ||
            pngHeight != static_cast<uint32_t>(height * scale))
        {
            message += " Rhino wrote " + std::to_string(pngWidth) + " x " + std::to_string(pngHeight) +
                " pixels instead of " + std::to_string(width * scale) + " x " +
                std::to_string(height * scale) + ".";
        }

        nlohmann::json data;
        data["format"] = "png";
        data["width"] = pngWidth;
        data["height"] = pngHeight;
        data["viewName"] = actualViewName;
        data["displayMode"] = appliedDisplayMode.empty() ? nlohmann::json(nullptr)
                                                         : nlohmann::json(appliedDisplayMode);
        if (appliedDisplayMode.empty())
        {
            data["displayModeNote"] =
                "Rhino did not say which display mode this viewport has. "
                "To be sure of the mode, request one with displayMode.";
        }
        if (!cameraRestored)
        {
            data["cameraNote"] =
                "Rhino did not put the camera back after the capture. "
                "The viewport still shows the view in the picture.";
        }
        data["savedToFile"] = true;
        data["filePath"] = WideToUtf8(filePath.c_str());
        data["message"] = message;
        return data;
    });

    try
    {
        auto data = future.get();
        CRookServer::SendSuccess(res, data);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

namespace {

bool IsFinite3(const double* v)
{
    return v != nullptr && std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

bool IsAllDigitsAscii(const char* s)
{
    if (!s || !*s) return false;
    for (const unsigned char* p = reinterpret_cast<const unsigned char*>(s); *p; ++p)
    {
        if (*p < '0' || *p > '9') return false;
    }
    return true;
}

CRhinoViewport* ResolveViewportForNoHistoryByUuid(CRhinoDoc* pDoc, const ON_UUID& targetUuid)
{
    if (!pDoc || ON_UuidIsNil(targetUuid))
        return nullptr;

    CRhinoViewport* pById = CRhinoViewport::FromViewportId(targetUuid);
    if (pById && pById->DocumentRuntimeSerialNumber() == pDoc->RuntimeSerialNumber())
        return pById;

    if (const CRhinoDetailViewObject* pDetail = CRhinoDetailViewObject::Cast(pDoc->LookupObject(targetUuid)))
        return &const_cast<CRhinoDetailViewObject*>(pDetail)->Viewport();

    return nullptr;
}

CRhinoViewport* ResolveViewportForNoHistory(CRhinoDoc* pDoc, const char* viewportIdUtf8)
{
    if (!pDoc) return nullptr;
    if (!viewportIdUtf8 || !*viewportIdUtf8)
    {
        CRhinoView* pActive = pDoc->ActiveView();
        return pActive ? &pActive->ActiveViewport() : nullptr;
    }

    if (IsAllDigitsAscii(viewportIdUtf8))
    {
        try
        {
            const unsigned long sn = std::stoul(viewportIdUtf8);
            if (sn > 0 && sn <= UINT_MAX)
            {
                CRhinoView* pBySn = CRhinoView::FromRuntimeSerialNumber(static_cast<unsigned int>(sn));
                if (pBySn && pBySn->DocumentRuntimeSerialNumber() == pDoc->RuntimeSerialNumber())
                    return &pBySn->ActiveViewport();
            }
        }
        catch (...)
        {
        }
    }

    const ON_wString wId = Utf8ToWide(viewportIdUtf8);
    const ON_UUID targetUuid = ON_UuidFromString(static_cast<const wchar_t*>(wId));
    return ResolveViewportForNoHistoryByUuid(pDoc, targetUuid);
}

struct NativeViewportSnapshot
{
    unsigned int docSerial = 0;
    ON_UUID viewportId = ON_nil_uuid;
    ON_3dmView savedView;
    ON_3dPoint savedTarget = ON_3dPoint::UnsetPoint;
    bool pendingRecovery = false;
};

std::mutex g_snapshotMutex;
uint64_t g_nextSnapshotHandle = 1;
std::unordered_map<uint64_t, NativeViewportSnapshot> g_snapshots;

// Return codes: 1 = applied, 0 = invalid state/SetVP failed, -2 = refused because locked and !allowUnlock.
int SetViewportNoHistoryCore(
    CRhinoViewport* pVp,
    int projectionKind,
    const double location[3],
    const double direction[3],
    const double up[3],
    const double frustum[6],
    double axialTargetDistance,
    double lensMm,
    int hasTarget,
    const double target[3],
    bool allowUnlock)
{
    if (!pVp)
        return 0;

    ON_3dVector dirVec(direction[0], direction[1], direction[2]);
    ON_3dVector upVec(up[0], up[1], up[2]);
    if (!dirVec.Unitize() || !upVec.Unitize())
        return 0;
    if (ON_CrossProduct(dirVec, upVec).Length() <= 1e-6)
        return 0;

    ON_Viewport onVp;
    int pl = 0, pr = 100, pb = 100, pt = 0, pn = 0, pf = 1;
    if (pVp->VP().GetScreenPort(&pl, &pr, &pb, &pt, &pn, &pf))
        onVp.SetScreenPort(pl, pr, pb, pt, pn, pf);

    auto setCameraBasis = [](ON_Viewport& targetVp, const ON_3dVector& d, const ON_3dVector& u) -> bool {
        ON_3dVector curDir = targetVp.CameraDirection();
        ON_3dVector curUp = targetVp.CameraUp();
        if (curDir.Unitize() && curUp.Unitize() && std::fabs(ON_DotProduct(d, curUp)) > 0.9)
        {
            ON_3dVector safeUp = ON_CrossProduct(curDir, d);
            if (!safeUp.Unitize())
            {
                safeUp = ON_CrossProduct(curDir, std::fabs(curDir.x) < 0.9 ? ON_3dVector::XAxis : ON_3dVector::YAxis);
                safeUp.Unitize();
            }
            if (!targetVp.SetCameraUp(safeUp))
                return false;
        }
        return targetVp.SetCameraDirection(d) && targetVp.SetCameraUp(u);
    };

    const ON_3dPoint camLoc(location[0], location[1], location[2]);
    if (!onVp.SetCameraLocation(camLoc)
        || !setCameraBasis(onVp, dirVec, upVec)
        || !onVp.SetFrustum(frustum[0], frustum[1], frustum[2], frustum[3], frustum[4], frustum[5]))
    {
        return 0;
    }

    bool projOk = false;
    switch (projectionKind)
    {
    case 0: // perspective
        projOk = onVp.ChangeToPerspectiveProjection(axialTargetDistance, false, lensMm);
        break;
    case 1: // two_point
        projOk = onVp.ChangeToTwoPointPerspectiveProjection(axialTargetDistance, upVec, lensMm);
        break;
    case 2: // parallel
        projOk = onVp.ChangeToParallelProjection(false);
        break;
    default:
        return 0;
    }

    if (!projOk)
        return 0;

    if (!onVp.SetCameraLocation(camLoc)
        || !setCameraBasis(onVp, dirVec, upVec)
        || !onVp.SetFrustum(frustum[0], frustum[1], frustum[2], frustum[3], frustum[4], frustum[5]))
    {
        return 0;
    }

    if (!onVp.IsValidCamera() || !onVp.IsValidFrustum())
        return 0;
    if (projectionKind == 1 && !onVp.IsTwoPointPerspectiveProjection())
        return 0;
    if (projectionKind == 2 && !onVp.IsParallelProjection())
        return 0;

    double checkF[6] = {};
    if (!onVp.GetFrustum(&checkF[0], &checkF[1], &checkF[2], &checkF[3], &checkF[4], &checkF[5]))
        return 0;
    for (int i = 0; i < 6; ++i)
    {
        const double tol = 1e-6 * (1.0 + std::fabs(frustum[i]));
        if (std::fabs(checkF[i] - frustum[i]) > tol)
            return 0;
    }

    CRhinoViewport& vp = *pVp;
    ViewportLockState curLocks;
    curLocks.lockedProjection = vp.m_v.m_bLockedProjection;
    curLocks.locLocked = vp.m_v.m_vp.CameraLocationIsLocked();
    const ON_3dPoint curLocPt = vp.m_v.m_vp.CameraLocation();
    curLocks.curLoc[0] = curLocPt.x;
    curLocks.curLoc[1] = curLocPt.y;
    curLocks.curLoc[2] = curLocPt.z;
    curLocks.dirLocked = vp.m_v.m_vp.CameraDirectionIsLocked();
    const ON_3dVector curDirVec = vp.m_v.m_vp.CameraDirection();
    curLocks.curDir[0] = curDirVec.x;
    curLocks.curDir[1] = curDirVec.y;
    curLocks.curDir[2] = curDirVec.z;
    curLocks.upLocked = vp.m_v.m_vp.CameraUpIsLocked();
    const ON_3dVector curUpVec = vp.m_v.m_vp.CameraUp();
    curLocks.curUp[0] = curUpVec.x;
    curLocks.curUp[1] = curUpVec.y;
    curLocks.curUp[2] = curUpVec.z;
    curLocks.lrSymLocked = vp.m_v.m_vp.FrustumIsLeftRightSymmetric();
    curLocks.tbSymLocked = vp.m_v.m_vp.FrustumIsTopBottomSymmetric();

    const double unitDirArr[3] = { dirVec.x, dirVec.y, dirVec.z };
    const double unitUpArr[3] = { upVec.x, upVec.y, upVec.z };

    if (!allowUnlock)
    {
        if (!IsLiveDriveCompatibleWithLocks(curLocks, projectionKind, location, unitDirArr, unitUpArr, frustum))
            return -2;

        // Preserve exact locked camera vectors before setting lock flags so rounding noise
        // accepted within tolerance never nudges a location-, direction-, or up-locked camera.
        if (curLocks.locLocked)
        {
            onVp.SetCameraLocation(curLocPt);
            onVp.SetCameraLocationLock(true);
        }
        if (curLocks.dirLocked)
        {
            onVp.SetCameraDirection(curDirVec);
            onVp.SetCameraDirectionLock(true);
        }
        if (curLocks.upLocked)
        {
            onVp.SetCameraUp(curUpVec);
            onVp.SetCameraUpLock(true);
        }
        if (curLocks.lrSymLocked) onVp.SetFrustumLeftRightSymmetry(true);
        if (curLocks.tbSymLocked) onVp.SetFrustumTopBottomSymmetry(true);

        if (!onVp.IsValidCamera() || !onVp.IsValidFrustum())
            return -2;
        if (projectionKind == 0 && (!onVp.IsPerspectiveProjection() || onVp.IsTwoPointPerspectiveProjection()))
            return -2;
        if (projectionKind == 1 && !onVp.IsTwoPointPerspectiveProjection())
            return -2;
        if (projectionKind == 2 && !onVp.IsParallelProjection())
            return -2;
    }

    // Save prior projection and lock flags so failed SetVP leaves locks untouched.
    const bool prevLockedProj = vp.m_v.m_bLockedProjection;
    const ON_Viewport prevOnVp = vp.m_v.m_vp;

    if (allowUnlock)
    {
        vp.m_v.m_bLockedProjection = false;
        vp.m_v.m_vp.UnlockCamera();
        vp.m_v.m_vp.UnlockFrustumSymmetry();
    }

    if (!vp.SetVP(onVp, FALSE, FALSE))
    {
        vp.m_v.m_vp = prevOnVp;
        vp.m_v.m_bLockedProjection = prevLockedProj;
        return 0;
    }

    if (hasTarget != 0)
        vp.SetTarget(ON_3dPoint(target[0], target[1], target[2]), FALSE);

    return 1;
}

} // namespace

} // namespace Handlers
} // namespace Rook

// Exported C helper for managed live-viewport apply/restore without pushing UndoView history.
// Refuses to unlock locked viewports/details (returns -2); use WithSnapshot for temporary overrides.
extern "C" __declspec(dllexport) int RookNative_SetViewportNoHistory(
    unsigned int docSerial,
    const char* viewportIdUtf8,
    int projectionKind,
    const double location[3],
    const double direction[3],
    const double up[3],
    const double frustum[6],
    double axialTargetDistance,
    double lensMm,
    int hasTarget,
    const double target[3])
{
    if (!RhinoIsMainThread())
        return 0;

    if (!Rook::Handlers::IsFinite3(location)
        || !Rook::Handlers::IsFinite3(direction)
        || !Rook::Handlers::IsFinite3(up)
        || frustum == nullptr
        || !std::isfinite(axialTargetDistance) || !(axialTargetDistance > 0.0)
        || !std::isfinite(lensMm) || !(lensMm > 0.0))
    {
        return 0;
    }

    for (int i = 0; i < 6; ++i)
    {
        if (!std::isfinite(frustum[i]))
            return 0;
    }

    if (hasTarget != 0 && !Rook::Handlers::IsFinite3(target))
        return 0;

    if (!(frustum[0] < frustum[1])
        || !(frustum[2] < frustum[3])
        || !(frustum[4] > 0.0)
        || !(frustum[4] < frustum[5]))
    {
        return 0;
    }

    CRhinoDoc* pDoc = (docSerial > 0)
        ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
        : RhinoApp().ActiveDoc();
    if (!pDoc)
        return 0;

    CRhinoViewport* pVp = Rook::Handlers::ResolveViewportForNoHistory(pDoc, viewportIdUtf8);
    if (!pVp)
        return 0;

    return Rook::Handlers::SetViewportNoHistoryCore(
        pVp,
        projectionKind,
        location,
        direction,
        up,
        frustum,
        axialTargetDistance,
        lensMm,
        hasTarget,
        target,
        false);
}

// Exported C helper gated by a live RookNative snapshot handle so temporary camera overrides
// may unlock and override a locked detail only after full rollback state has been captured.
extern "C" __declspec(dllexport) int RookNative_SetViewportNoHistoryWithSnapshot(
    uint64_t snapshotHandle,
    unsigned int docSerial,
    const char* viewportIdUtf8,
    int projectionKind,
    const double location[3],
    const double direction[3],
    const double up[3],
    const double frustum[6],
    double axialTargetDistance,
    double lensMm,
    int hasTarget,
    const double target[3])
{
    if (!RhinoIsMainThread() || snapshotHandle == 0)
        return 0;

    if (!Rook::Handlers::IsFinite3(location)
        || !Rook::Handlers::IsFinite3(direction)
        || !Rook::Handlers::IsFinite3(up)
        || frustum == nullptr
        || !std::isfinite(axialTargetDistance) || !(axialTargetDistance > 0.0)
        || !std::isfinite(lensMm) || !(lensMm > 0.0))
    {
        return 0;
    }

    for (int i = 0; i < 6; ++i)
    {
        if (!std::isfinite(frustum[i]))
            return 0;
    }

    if (hasTarget != 0 && !Rook::Handlers::IsFinite3(target))
        return 0;

    if (!(frustum[0] < frustum[1])
        || !(frustum[2] < frustum[3])
        || !(frustum[4] > 0.0)
        || !(frustum[4] < frustum[5]))
    {
        return 0;
    }

    CRhinoDoc* pDoc = (docSerial > 0)
        ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
        : RhinoApp().ActiveDoc();
    if (!pDoc)
        return 0;

    CRhinoViewport* pVp = Rook::Handlers::ResolveViewportForNoHistory(pDoc, viewportIdUtf8);
    if (!pVp)
        return 0;

    {
        std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
        auto it = Rook::Handlers::g_snapshots.find(snapshotHandle);
        if (it == Rook::Handlers::g_snapshots.end()
            || it->second.docSerial != pDoc->RuntimeSerialNumber()
            || it->second.viewportId != pVp->ViewportId())
        {
            return 0;
        }
    }

    return Rook::Handlers::SetViewportNoHistoryCore(
        pVp,
        projectionKind,
        location,
        direction,
        up,
        frustum,
        axialTargetDistance,
        lensMm,
        hasTarget,
        target,
        true);
}

extern "C" __declspec(dllexport) uint64_t RookNative_PushViewportSnapshotNoHistory(
    unsigned int docSerial,
    const char* viewportIdUtf8)
{
    if (!RhinoIsMainThread())
        return 0;

    CRhinoDoc* pDoc = (docSerial > 0)
        ? CRhinoDoc::FromRuntimeSerialNumber(docSerial)
        : RhinoApp().ActiveDoc();
    if (!pDoc)
        return 0;

    CRhinoViewport* pVp = Rook::Handlers::ResolveViewportForNoHistory(pDoc, viewportIdUtf8);
    if (!pVp)
        return 0;

    const unsigned int resolvedDocSerial = pDoc->RuntimeSerialNumber();
    const ON_UUID resolvedVpId = pVp->ViewportId();

    std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
    // Reuse an existing unrecovered original snapshot for this viewport rather than
    // capturing the already-mutated temporary camera as the new rollback baseline.
    for (const auto& kv : Rook::Handlers::g_snapshots)
    {
        if (kv.second.pendingRecovery
            && kv.second.docSerial == resolvedDocSerial
            && kv.second.viewportId == resolvedVpId)
        {
            return kv.first;
        }
    }

    Rook::Handlers::NativeViewportSnapshot snap;
    snap.docSerial = resolvedDocSerial;
    snap.viewportId = resolvedVpId;
    snap.savedView = pVp->View();
    snap.savedTarget = pVp->Target();

    const uint64_t handle = Rook::Handlers::g_nextSnapshotHandle++;
    Rook::Handlers::g_snapshots.emplace(handle, std::move(snap));
    return handle;
}

extern "C" __declspec(dllexport) int RookNative_PopViewportSnapshotNoHistory(uint64_t handle)
{
    if (!RhinoIsMainThread() || handle == 0)
        return 0;

    Rook::Handlers::NativeViewportSnapshot snap;
    {
        std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
        auto it = Rook::Handlers::g_snapshots.find(handle);
        if (it == Rook::Handlers::g_snapshots.end())
            return -1;
        // Copy snapshot without erasing yet so failed SetVP retains it for retry/recovery.
        snap = it->second;
    }

    CRhinoDoc* pDoc = CRhinoDoc::FromRuntimeSerialNumber(snap.docSerial);
    CRhinoViewport* pVp = Rook::Handlers::ResolveViewportForNoHistoryByUuid(pDoc, snap.viewportId);
    if (!pDoc || !pVp)
    {
        std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
        Rook::Handlers::g_snapshots.erase(handle);
        return -1;
    }

    // Restore projection/locks/view-scale cleanly without pushing UndoView history.
    pVp->m_v.m_bLockedProjection = false;
    pVp->m_v.m_vp.UnlockCamera();
    pVp->m_v.m_vp.UnlockFrustumSymmetry();

    const bool ok = pVp->SetVP(snap.savedView.m_vp, FALSE, FALSE);
    if (ok)
    {
        pVp->m_v.m_vp = snap.savedView.m_vp;
        pVp->m_v.m_bLockedProjection = snap.savedView.m_bLockedProjection;
        if (snap.savedTarget.IsValid())
            pVp->SetTarget(snap.savedTarget, FALSE);

        std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
        Rook::Handlers::g_snapshots.erase(handle);
        return 1;
    }

    // Rollback failed: restore original pre-override lock flags (never post-override locks)
    // and mark the snapshot pendingRecovery so a subsequent capture/retry reuses it.
    pVp->m_v.m_bLockedProjection = snap.savedView.m_bLockedProjection;
    pVp->m_v.m_vp.SetCameraLocationLock(snap.savedView.m_vp.CameraLocationIsLocked());
    pVp->m_v.m_vp.SetCameraDirectionLock(snap.savedView.m_vp.CameraDirectionIsLocked());
    pVp->m_v.m_vp.SetCameraUpLock(snap.savedView.m_vp.CameraUpIsLocked());
    pVp->m_v.m_vp.SetFrustumLeftRightSymmetry(snap.savedView.m_vp.FrustumIsLeftRightSymmetric());
    pVp->m_v.m_vp.SetFrustumTopBottomSymmetry(snap.savedView.m_vp.FrustumIsTopBottomSymmetric());
    {
        std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
        auto it = Rook::Handlers::g_snapshots.find(handle);
        if (it != Rook::Handlers::g_snapshots.end())
            it->second.pendingRecovery = true;
    }
    return 0;
}

extern "C" __declspec(dllexport) void RookNative_DiscardViewportSnapshot(uint64_t handle)
{
    if (handle == 0)
        return;
    std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
    auto it = Rook::Handlers::g_snapshots.find(handle);
    if (it != Rook::Handlers::g_snapshots.end() && !it->second.pendingRecovery)
        Rook::Handlers::g_snapshots.erase(it);
}

extern "C" __declspec(dllexport) void RookNative_AcknowledgeViewportRecovery(uint64_t handle)
{
    if (handle == 0)
        return;
    std::lock_guard<std::mutex> lock(Rook::Handlers::g_snapshotMutex);
    Rook::Handlers::g_snapshots.erase(handle);
}
