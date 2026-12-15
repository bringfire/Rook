using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Rhino;
using Rhino.Display;

namespace Rook.Handlers
{
    /// <summary>
    /// Tier 3 viewport capture — SDK-backed (<c>view.CaptureToBitmap</c>) with
    /// display-mode resolution and optional raytraced convergence. Invoked via
    /// the native bridge callback <c>viewport_capture_tier3</c> (ABI v13).
    ///
    /// The legacy Tier 2 path (<c>_-ViewCaptureToFile</c>) stays in native
    /// <c>/viewport</c>; this handler runs only when the caller sends
    /// <c>captureBackend: "tier3"</c>.
    ///
    /// Parity with legacy: full viewport state (camera + projection +
    /// display mode) is snapshotted before mutation and restored in
    /// <c>finally</c> — matches the native
    /// <c>ON_Viewport savedVP = vp.VP()</c> /
    /// <c>vp.SetVP(savedVP, true)</c> contract.
    ///
    /// Document pinning: the bridge trampoline wraps this call in
    /// <see cref="DocumentContext.WithDocument(uint?, Action)"/>, so
    /// <see cref="DocumentContext.GetDocument"/> returns the caller's
    /// target doc (multi-doc safe).
    ///
    /// Timeout contract: <c>raytracedTimeoutMs</c> is clamped to
    /// <see cref="MaxRaytracedTimeoutMs"/> (20 s) to leave headroom under
    /// the bridge callback's 30 s ceiling in
    /// <c>NativeGhBridgeRegistrar.ExecuteApiResponseCallback</c>.
    ///
    /// Scope: Tier 3 intentionally supports a narrower option set than the
    /// legacy <c>_-ViewCaptureToFile</c> path. The following legacy fields
    /// are rejected with HTTP 400 when present (rather than silently
    /// ignored): <c>scale</c>, <c>transparentBackground</c>,
    /// <c>drawGrid</c>, <c>drawWorldAxes</c>, <c>drawCPlaneAxes</c>.
    /// Silent degradation would produce false-success responses where the
    /// caller's flags do not affect the captured image. A future PR can
    /// map these onto <c>Rhino.Display.ViewCaptureSettings</c> after live
    /// verification of property-name semantics.
    /// </summary>
    public class ViewportHandler
    {
        internal const int DefaultRaytracedTimeoutMs = 10000;

        // Public cap stays comfortably under the bridge's 30 s waitHandle in
        // NativeGhBridgeRegistrar.ExecuteApiResponseCallback. Capture + PNG
        // write + JSON serialization needs the remaining ~10 s margin.
        internal const int MaxRaytracedTimeoutMs = 20000;

        internal const int RaytracedCheckIntervalMs = 250;
        internal const int RaytracedMinSamples = 10;
        internal const int RaytracedStableThreshold = 4;

        internal const int DefaultWidth = 800;
        internal const int DefaultHeight = 600;
        internal const int MinDimension = 100;
        internal const int MaxDimension = 4000;
        private static readonly string[] RaytracedModeNames =
            { "raytraced", "Raytraced", "cycles", "Cycles" };

        // Counter incremented while Rook executes DrawToBitmap / CaptureToBitmap so
        // Grasshopper camera rig preview components suppress their overlay wireframes.
        public static volatile int ActiveCaptureCount;

        public ApiResponse CaptureTier3(string? body)
        {
            Tier3Request request;
            try
            {
                request = ParseRequest(body);
            }
            catch (ArgumentException ex)
            {
                return new ApiResponse { Success = false, HttpStatus = 400, Data = ex.Message };
            }

            var doc = DocumentContext.GetDocument();
            if (doc == null)
            {
                return new ApiResponse { Success = false, Data = "No active document." };
            }

            if (!CameraOverrideHelper.TryResolveTargetViewport(
                    doc,
                    request.ViewId,
                    out var view,
                    out var resolvedViewport,
                    out var targetDetail)
                || view == null || resolvedViewport == null)
            {
                if (!string.IsNullOrEmpty(request.ViewId))
                {
                    return new ApiResponse
                    {
                        Success = false,
                        HttpStatus = 400,
                        Data = "Requested viewport or detail is no longer available.",
                    };
                }
                return new ApiResponse { Success = false, Data = "No active view available." };
            }

            var targetPageView = view as RhinoPageView;
            bool savedPageWasActive = targetPageView?.PageIsActive ?? false;
            Guid savedActiveDetailId = targetPageView?.ActiveDetailId ?? Guid.Empty;
            bool activeDetailChanged = false;
            var targetViewport = resolvedViewport;

            Rhino.DocObjects.ViewportInfo? savedProjection = null;
            Rhino.Geometry.Point3d savedTarget = Rhino.Geometry.Point3d.Unset;
            Rhino.DocObjects.ConstructionPlane? savedCPlane = null;
            string savedViewName = string.Empty;
            DisplayModeDescription? savedDisplayMode = null;
            bool savedLockedProjection = false;
            string targetViewportIdStr = resolvedViewport.Id.ToString("D");

            bool liveViewportMutated = false;
            ulong nativeSnapshotHandle = 0;
            bool restoreFailed = false;
            string? restoreError = null;
            ApiResponse response;

            Bitmap? CaptureTargetBitmap(Size size, DisplayModeDescription? explicitMode, bool isRaytraced, out string backend)
            {
                if (targetDetail != null)
                {
                    backend = "draw_to_bitmap_detail";
                    Bitmap? detailBmp;
                    Interlocked.Increment(ref ActiveCaptureCount);
                    try
                    {
                        detailBmp = DisplayPipeline.DrawToBitmap(targetViewport, size.Width, size.Height);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref ActiveCaptureCount);
                    }
                    if (detailBmp == null || detailBmp.Width != size.Width || detailBmp.Height != size.Height)
                    {
                        detailBmp?.Dispose();
                        return null;
                    }
                    return detailBmp;
                }

                backend = "tier3";
                Interlocked.Increment(ref ActiveCaptureCount);
                try
                {
                    if (explicitMode != null && !isRaytraced)
                        return view.CaptureToBitmap(size, explicitMode);
                    return view.CaptureToBitmap(size);
                }
                finally
                {
                    Interlocked.Decrement(ref ActiveCaptureCount);
                }
            }

            ApiResponse ExecuteCaptureCore()
            {
                bool isLayoutPage = targetPageView != null && targetDetail == null;
                string preResolvedDisplayMode =
                    resolvedViewport.DisplayMode?.EnglishName ?? "current";
                DisplayModeDescription? preTargetMode = null;
                bool preRunningRaytraced = IsRaytracedMode(resolvedViewport.DisplayMode);
                if (!string.IsNullOrEmpty(request.DisplayMode)
                    && !string.Equals(request.DisplayMode, "current",
                                      StringComparison.OrdinalIgnoreCase))
                {
                    preTargetMode = FindDisplayMode(request.DisplayMode!);
                    if (preTargetMode != null)
                    {
                        preResolvedDisplayMode = preTargetMode.EnglishName;
                        preRunningRaytraced = IsRaytracedMode(preTargetMode);
                    }
                    else if (request.Camera != null)
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            HttpStatus = 400,
                            Data = $"Unknown display_mode '{request.DisplayMode}' for camera override capture.",
                        };
                    }
                }

                var preViewportSize = resolvedViewport.Size;
                var preCaptureSize = new Size(
                    request.HasExplicitWidth
                        ? request.Width
                        : ClampDimension(preViewportSize.Width, DefaultWidth),
                    request.HasExplicitHeight
                        ? request.Height
                        : ClampDimension(preViewportSize.Height, DefaultHeight));

                if (request.Camera != null && request.PreferDetachedDraw && !preRunningRaytraced && !isLayoutPage)
                {
                    var detachedTempDir = Path.Combine(Path.GetTempPath(), "rook", "viewports");
                    Directory.CreateDirectory(detachedTempDir);
                    var detachedPath = Path.Combine(
                        detachedTempDir,
                        "viewport_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");

                    bool detachedCaptured = false;
                    double detachedNear = 0.0;
                    double detachedFar = 0.0;
                    string? detachedHash = null;

                    Interlocked.Increment(ref ActiveCaptureCount);
                    try
                    {
                        detachedCaptured = CameraOverrideHelper.TryCaptureDetachedRgb(
                            doc.RuntimeSerialNumber,
                            targetViewportIdStr,
                            preTargetMode?.Id ?? resolvedViewport.DisplayMode?.Id,
                            request.Camera,
                            preCaptureSize.Width,
                            preCaptureSize.Height,
                            detachedPath,
                            out detachedNear,
                            out detachedFar,
                            out detachedHash,
                            out _);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref ActiveCaptureCount);
                    }

                    if (detachedCaptured && !string.IsNullOrEmpty(detachedHash) && File.Exists(detachedPath))
                    {
                        var detachedData = new Dictionary<string, object?>
                        {
                            ["format"] = "png",
                            ["width"] = preCaptureSize.Width,
                            ["height"] = preCaptureSize.Height,
                            ["viewId"] = targetViewportIdStr,
                            ["viewName"] = "camera_override",
                            ["displayMode"] = preResolvedDisplayMode,
                            ["resolvedDisplayMode"] = preResolvedDisplayMode,
                            ["savedToFile"] = true,
                            ["filePath"] = detachedPath,
                            ["message"] = "Image saved to file. Use the Read tool to view the image.",
                            ["captureBackend"] = "draw_to_bitmap",
                            ["appliedCameraHash"] = detachedHash,
                            ["clipNear"] = detachedNear,
                            ["clipFar"] = detachedFar,
                        };
                        return new ApiResponse { Success = true, Data = detachedData };
                    }

                    try { if (File.Exists(detachedPath)) File.Delete(detachedPath); } catch { }
                }

                if (!CameraOverrideHelper.TryActivateAndReacquireTargetViewport(
                        view,
                        resolvedViewport,
                        targetDetail,
                        out targetViewport,
                        out activeDetailChanged,
                        out var focusErr))
                {
                    return new ApiResponse
                    {
                        Success = false,
                        HttpStatus = 422,
                        Data = focusErr ?? "Failed activating pinned layout detail viewport.",
                    };
                }

                targetViewportIdStr = targetViewport.Id.ToString("D");
                savedProjection = new Rhino.DocObjects.ViewportInfo(targetViewport);
                savedTarget = targetViewport.CameraTarget;
                savedCPlane = targetViewport.GetConstructionPlane();
                savedViewName = targetViewport.Name;
                savedDisplayMode = targetViewport.DisplayMode;
                savedLockedProjection = targetViewport.LockedProjection;

                string resolvedViewName = targetViewport.Name;
                string resolvedDisplayMode =
                    targetViewport.DisplayMode?.EnglishName ?? "current";
                int? raytracedSamples = null;
                string? appliedCameraHash = null;
                double? clipNear = null;
                double? clipFar = null;
                string captureBackend = "tier3";

                DisplayModeDescription? targetMode = null;
                bool runningRaytraced = IsRaytracedMode(savedDisplayMode);
                if (!string.IsNullOrEmpty(request.DisplayMode)
                    && !string.Equals(request.DisplayMode, "current",
                                      StringComparison.OrdinalIgnoreCase))
                {
                    targetMode = FindDisplayMode(request.DisplayMode!);
                    if (targetMode != null)
                    {
                        resolvedDisplayMode = targetMode.EnglishName;
                        runningRaytraced = IsRaytracedMode(targetMode);
                    }
                    else if (request.Camera != null)
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            HttpStatus = 400,
                            Data = $"Unknown display_mode '{request.DisplayMode}' for camera override capture.",
                        };
                    }
                }

                var viewportSize = targetViewport.Size;
                var captureSize = new Size(
                    request.HasExplicitWidth
                        ? request.Width
                        : ClampDimension(viewportSize.Width, DefaultWidth),
                    request.HasExplicitHeight
                        ? request.Height
                        : ClampDimension(viewportSize.Height, DefaultHeight));

                Bitmap? bitmap = null;

                if (request.Camera != null)
                {
                    var vpInfo = CameraOverrideHelper.BuildClippedViewportInfo(
                        doc,
                        request.Camera,
                        captureSize.Width,
                        captureSize.Height,
                        out var cn,
                        out var cf);
                    clipNear = cn;
                    clipFar = cf;
                    resolvedViewName = "camera_override";

                    if (request.PreferDetachedDraw && !runningRaytraced && !isLayoutPage)
                    {
                        var expectedCameraHash = CameraOverrideHelper.ComputeAppliedCameraHash(vpInfo);
                        using var detachedVp = new RhinoViewport(targetViewport);
                        detachedVp.Size = captureSize;
                        detachedVp.LockedProjection = false;
                        if (targetMode != null)
                            detachedVp.DisplayMode = targetMode;
                        bool setOk = detachedVp.SetViewProjection(vpInfo, false);

                        var actualDetachedMode = detachedVp.DisplayMode?.EnglishName;
                        bool modeMatches = targetMode == null
                            || string.Equals(actualDetachedMode, targetMode.EnglishName, StringComparison.OrdinalIgnoreCase);

                        var actualDetachedInfo = new Rhino.DocObjects.ViewportInfo(detachedVp);
                        var candidateHash = CameraOverrideHelper.ComputeAppliedCameraHash(actualDetachedInfo);

                        if (CameraOverrideHelper.IsDetachedProjectionAccepted(
                                setOk,
                                modeMatches,
                                expectedCameraHash,
                                candidateHash))
                        {
                            Interlocked.Increment(ref ActiveCaptureCount);
                            try
                            {
                                bitmap = DisplayPipeline.DrawToBitmap(detachedVp, captureSize.Width, captureSize.Height);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref ActiveCaptureCount);
                            }

                            if (bitmap != null && bitmap.Width == captureSize.Width && bitmap.Height == captureSize.Height)
                            {
                                captureBackend = "draw_to_bitmap";
                                appliedCameraHash = candidateHash;
                                clipNear = actualDetachedInfo.FrustumNear;
                                clipFar = actualDetachedInfo.FrustumFar;
                                if (!string.IsNullOrEmpty(actualDetachedMode))
                                    resolvedDisplayMode = actualDetachedMode!;
                            }
                            else
                            {
                                bitmap?.Dispose();
                                bitmap = null;
                            }
                        }
                    }

                    if (bitmap == null)
                    {
                        if (!CameraOverrideHelper.TryPushViewportSnapshotNoHistory(
                                doc.RuntimeSerialNumber,
                                targetViewportIdStr,
                                out nativeSnapshotHandle,
                                out var snapErr))
                        {
                            return new ApiResponse
                            {
                                Success = false,
                                HttpStatus = 500,
                                Data = snapErr ?? "Failed snapshotting live viewport without history.",
                            };
                        }

                        if (!CameraOverrideHelper.TrySetViewportNoHistoryWithSnapshot(
                                nativeSnapshotHandle,
                                doc.RuntimeSerialNumber,
                                targetViewportIdStr,
                                vpInfo,
                                null,
                                out var setErr))
                        {
                            return new ApiResponse
                            {
                                Success = false,
                                HttpStatus = 500,
                                Data = setErr ?? "Failed applying live camera override without history.",
                            };
                        }
                        liveViewportMutated = true;

                        if (targetMode != null && targetViewport.DisplayMode?.Id != targetMode.Id)
                            targetViewport.DisplayMode = targetMode;

                        view.Redraw();

                        if (request.RaytracedConverge && runningRaytraced)
                            raytracedSamples = WaitForRaytracedRender(view, request.RaytracedTimeoutMs);

                        var actualLiveInfo = new Rhino.DocObjects.ViewportInfo(targetViewport);
                        appliedCameraHash = CameraOverrideHelper.ComputeAppliedCameraHash(actualLiveInfo);
                        clipNear = actualLiveInfo.FrustumNear;
                        clipFar = actualLiveInfo.FrustumFar;
                        resolvedDisplayMode = targetViewport.DisplayMode?.EnglishName ?? resolvedDisplayMode;

                        bitmap = CaptureTargetBitmap(captureSize, targetMode ?? savedDisplayMode, runningRaytraced, out captureBackend);
                        if (bitmap == null && targetDetail != null)
                        {
                            return new ApiResponse
                            {
                                Success = false,
                                HttpStatus = 422,
                                Data = "Pinned layout detail viewport could not be rendered directly.",
                            };
                        }
                    }
                }
                else
                {
                    bool viewNeedsChange = !string.IsNullOrEmpty(request.ViewName)
                        && !string.Equals(targetViewport.Name, request.ViewName, StringComparison.OrdinalIgnoreCase);

                    bool EnsureSnapshotAndMutation(out string? error)
                    {
                        error = null;
                        if (liveViewportMutated)
                            return true;

                        if (!CameraOverrideHelper.TryPushViewportSnapshotNoHistory(
                                doc.RuntimeSerialNumber,
                                targetViewportIdStr,
                                out nativeSnapshotHandle,
                                out error))
                        {
                            return false;
                        }
                        liveViewportMutated = true;
                        return true;
                    }

                    if (viewNeedsChange || request.ZoomExtents)
                    {
                        if (!EnsureSnapshotAndMutation(out var snapErr))
                        {
                            return new ApiResponse
                            {
                                Success = false,
                                HttpStatus = 500,
                                Data = snapErr ?? "Failed snapshotting live viewport before temporary mutation.",
                            };
                        }

                        var resolvedView = ApplyViewName(doc, view, targetViewport, request.ViewName);
                        if (!string.IsNullOrEmpty(resolvedView))
                            resolvedViewName = resolvedView!;

                        if (request.ZoomExtents)
                        {
                            targetViewport.ZoomExtents();
                            view.Redraw();
                        }
                    }

                    var currentModeAfterView = targetViewport.DisplayMode ?? savedDisplayMode;
                    var capturePlan = ResolveNonCameraCapturePlan(
                        hasExplicitTargetMode: targetMode != null,
                        explicitTargetModeName: targetMode?.EnglishName,
                        explicitTargetModeId: targetMode?.Id,
                        explicitTargetIsRaytraced: targetMode != null && IsRaytracedMode(targetMode),
                        currentViewportModeName: currentModeAfterView?.EnglishName,
                        currentViewportModeId: currentModeAfterView?.Id,
                        currentViewportIsRaytraced: IsRaytracedMode(currentModeAfterView),
                        isLayoutPage: isLayoutPage);
                    var effectiveMode = targetMode ?? currentModeAfterView;
                    resolvedDisplayMode = capturePlan.ResolvedDisplayMode;

                    if (capturePlan.UseDetachedDisplayModeCapture)
                    {
                        var detachedTempDir = Path.Combine(Path.GetTempPath(), "rook", "viewports");
                        Directory.CreateDirectory(detachedTempDir);
                        var detachedPath = Path.Combine(
                            detachedTempDir,
                            "viewport_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");

                        bool detachedCaptured = false;
                        Interlocked.Increment(ref ActiveCaptureCount);
                        try
                        {
                            detachedCaptured = CameraOverrideHelper.TryCaptureViewportWithDisplayMode(
                                doc.RuntimeSerialNumber,
                                targetViewportIdStr,
                                capturePlan.EffectiveModeId,
                                captureSize.Width,
                                captureSize.Height,
                                expandFrustumToAspect: request.ZoomExtents,
                                detachedPath,
                                out _);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref ActiveCaptureCount);
                        }

                        if (detachedCaptured && File.Exists(detachedPath))
                        {
                            var detachedData = new Dictionary<string, object?>
                            {
                                ["format"] = "png",
                                ["width"] = captureSize.Width,
                                ["height"] = captureSize.Height,
                                ["viewId"] = targetViewportIdStr,
                                ["viewName"] = resolvedViewName,
                                ["displayMode"] = resolvedDisplayMode,
                                ["resolvedDisplayMode"] = resolvedDisplayMode,
                                ["savedToFile"] = true,
                                ["filePath"] = detachedPath,
                                ["message"] = "Image saved to file. Use the Read tool to view the image.",
                                ["captureBackend"] = "draw_to_bitmap",
                            };
                            return new ApiResponse { Success = true, Data = detachedData };
                        }

                        try { if (File.Exists(detachedPath)) File.Delete(detachedPath); } catch { }
                    }

                    if (capturePlan.ModeNeedsLiveChange && targetMode != null)
                    {
                        if (!EnsureSnapshotAndMutation(out var snapErr))
                        {
                            return new ApiResponse
                            {
                                Success = false,
                                HttpStatus = 500,
                                Data = snapErr ?? "Failed snapshotting live viewport before temporary mutation.",
                            };
                        }
                        targetViewport.DisplayMode = targetMode;
                        view.Redraw();
                    }

                    if (request.RaytracedConverge && capturePlan.IsRaytraced)
                    {
                        raytracedSamples = WaitForRaytracedRender(
                            view, request.RaytracedTimeoutMs);
                        if (raytracedSamples == null)
                        {
                            RhinoApp.WriteLine(
                                "Rook: Tier 3 raytracedConverge requested but " +
                                "RealtimeDisplayMode was never active during the " +
                                "wait. The capture will still run, but the image " +
                                "may not reflect Raytraced output. Try ensuring " +
                                "the viewport is already running Raytraced before " +
                                "calling /viewport.");
                        }
                    }

                    resolvedDisplayMode = targetViewport.DisplayMode?.EnglishName ?? resolvedDisplayMode;

                    bitmap = CaptureTargetBitmap(captureSize, effectiveMode, capturePlan.IsRaytraced, out captureBackend);
                    if (bitmap == null && targetDetail != null)
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            HttpStatus = 422,
                            Data = "Pinned layout detail viewport could not be rendered directly.",
                        };
                    }
                }

                using var ownedBitmap = bitmap;
                if (ownedBitmap == null)
                {
                    return new ApiResponse
                    {
                        Success = false,
                        Data = "Viewport capture returned null bitmap.",
                    };
                }

                var tempDir = Path.Combine(
                    Path.GetTempPath(), "rook", "viewports");
                Directory.CreateDirectory(tempDir);
                var filename = "viewport_" +
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png";
                var filePath = Path.Combine(tempDir, filename);
                ownedBitmap.Save(filePath, ImageFormat.Png);

                var data = new Dictionary<string, object?>
                {
                    ["format"] = "png",
                    ["width"] = ownedBitmap.Width,
                    ["height"] = ownedBitmap.Height,
                    ["viewId"] = targetViewportIdStr,
                    ["viewName"] = resolvedViewName,
                    ["displayMode"] = resolvedDisplayMode,
                    ["resolvedDisplayMode"] = resolvedDisplayMode,
                    ["savedToFile"] = true,
                    ["filePath"] = filePath,
                    ["message"] =
                        "Image saved to file. Use the Read tool to view the image.",
                    ["captureBackend"] = captureBackend,
                };
                if (!string.IsNullOrEmpty(appliedCameraHash))
                    data["appliedCameraHash"] = appliedCameraHash;
                if (clipNear.HasValue)
                    data["clipNear"] = clipNear.Value;
                if (clipFar.HasValue)
                    data["clipFar"] = clipFar.Value;
                if (raytracedSamples.HasValue)
                    data["raytracedSamples"] = raytracedSamples.Value;

                return new ApiResponse { Success = true, Data = data };
            }

            try
            {
                response = ExecuteCaptureCore();
            }
            catch (Exception ex)
            {
                response = new ApiResponse
                {
                    Success = false,
                    Data = $"Tier 3 capture failed: {ex.Message}",
                };
            }
            finally
            {
                if (liveViewportMutated)
                {
                    try
                    {
                        int popRc = nativeSnapshotHandle != 0
                            ? CameraOverrideHelper.PopViewportSnapshotNoHistory(nativeSnapshotHandle)
                            : 0;
                        if (popRc == 0 && nativeSnapshotHandle != 0)
                            popRc = CameraOverrideHelper.PopViewportSnapshotNoHistory(nativeSnapshotHandle);

                        if (popRc == -1)
                        {
                            restoreFailed = true;
                            restoreError = "Target viewport closed before live viewport state could be restored after capture.";
                        }
                        else if (popRc != 1)
                        {
                            RhinoApp.WriteLine("Rook: Native viewport snapshot pop failed during Tier 3 restore.");
                            if (!savedLockedProjection && savedProjection != null)
                            {
                                if (!targetViewport.SetViewProjection(savedProjection, false))
                                {
                                    restoreFailed = true;
                                    restoreError = "Failed restoring live viewport projection after capture.";
                                }
                                else
                                {
                                    targetViewport.SetCameraTarget(savedTarget, false);
                                    if (nativeSnapshotHandle != 0)
                                        CameraOverrideHelper.TryAcknowledgeViewportRecovery(nativeSnapshotHandle);
                                }
                            }
                            else
                            {
                                restoreFailed = true;
                                restoreError = "Failed restoring locked viewport projection and lock state after capture.";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        RhinoApp.WriteLine(
                            $"Rook: Tier 3 viewport projection restore failed: {ex.Message}");
                        restoreFailed = true;
                        restoreError = $"Failed restoring live viewport projection: {ex.Message}";
                    }
                    try
                    {
                        if (savedDisplayMode != null
                            && targetViewport.DisplayMode?.Id != savedDisplayMode.Id)
                        {
                            targetViewport.DisplayMode = savedDisplayMode;
                        }
                    }
                    catch (Exception ex)
                    {
                        RhinoApp.WriteLine(
                            $"Rook: Tier 3 display mode restore failed: {ex.Message}");
                    }
                    try
                    {
                        if (savedCPlane != null)
                            targetViewport.SetConstructionPlane(savedCPlane);
                    }
                    catch { /* swallow */ }
                    try
                    {
                        if (!string.IsNullOrEmpty(savedViewName)
                            && targetViewport.Name != savedViewName)
                        {
                            targetViewport.Name = savedViewName;
                        }
                    }
                    catch { /* swallow */ }
                }
                else if (nativeSnapshotHandle != 0)
                {
                    int popRc = CameraOverrideHelper.PopViewportSnapshotNoHistory(nativeSnapshotHandle);
                    if (popRc == 0)
                        CameraOverrideHelper.TryDiscardViewportSnapshot(nativeSnapshotHandle);
                }

                if (activeDetailChanged && targetPageView != null)
                {
                    if (!CameraOverrideHelper.TryRestorePageDetailFocus(
                            targetPageView,
                            savedPageWasActive,
                            savedActiveDetailId,
                            out var focusRestoreErr))
                    {
                        restoreFailed = true;
                        restoreError ??= focusRestoreErr;
                    }
                }

                if (liveViewportMutated || activeDetailChanged)
                {
                    try { view.Redraw(); } catch { /* swallow */ }
                }
            }

            if (restoreFailed)
            {
                return new ApiResponse
                {
                    Success = false,
                    HttpStatus = 500,
                    Data = restoreError ?? "Failed restoring live viewport state after capture.",
                };
            }
            return response;
        }

        // ─── Pure helpers (unit-testable without RhinoCommon) ──────────

        internal readonly struct Tier3Request
        {
            public int Width { get; init; }
            public int Height { get; init; }
            public bool HasExplicitWidth { get; init; }
            public bool HasExplicitHeight { get; init; }
            public string? ViewId { get; init; }
            public string? ViewName { get; init; }
            public string? DisplayMode { get; init; }
            public bool ZoomExtents { get; init; }
            public bool RaytracedConverge { get; init; }
            public int RaytracedTimeoutMs { get; init; }
            public CameraOverrideSpec? Camera { get; init; }
            public bool PreferDetachedDraw { get; init; }
        }

        // Legacy /viewport accepts these. Tier 3 does not map them onto
        // view.CaptureToBitmap yet; accepting-and-ignoring would produce
        // false-success responses where the caller's flags do not affect
        // the captured image, so we hard-reject on presence.
        internal static readonly string[] UnsupportedLegacyFields =
        {
            "scale",
            "transparentBackground",
            "drawGrid",
            "drawWorldAxes",
            "drawCPlaneAxes",
        };

        internal static Tier3Request ParseRequest(string? body)
        {
            Dictionary<string, JsonElement>? args = null;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                }
                catch (JsonException ex)
                {
                    throw new ArgumentException($"Invalid JSON body: {ex.Message}");
                }
            }

            var backend = GetStringArg(args, "captureBackend");
            if (!string.IsNullOrEmpty(backend) && backend != "tier3")
            {
                // Legacy-path requests never reach this handler — native
                // branches on captureBackend before invoking the bridge.
                // A non-tier3 value here means caller bypassed /viewport,
                // which is still a protocol error.
                throw new ArgumentException(
                    $"ViewportHandler.CaptureTier3 requires captureBackend='tier3'. Got '{backend}'.");
            }

            if (args != null)
            {
                var rejected = new List<string>();
                foreach (var field in UnsupportedLegacyFields)
                {
                    if (args.ContainsKey(field))
                    {
                        rejected.Add(field);
                    }
                }
                if (rejected.Count > 0)
                {
                    throw new ArgumentException(
                        "Tier 3 capture does not support the following /viewport " +
                        "fields (the legacy backend honors them; future PR will " +
                        "add parity via ViewCaptureSettings): " +
                        string.Join(", ", rejected) +
                        ". Remove these fields or use captureBackend='legacy'.");
                }
            }

            var rawWidth = GetIntArg(args, "width");
            var rawHeight = GetIntArg(args, "height");
            var zoomExtents = GetBoolArg(args, "zoomExtents");

            CameraOverrideSpec? camera = null;
            if (args != null && args.TryGetValue("camera", out var camEl))
            {
                if (!CameraOverrideHelper.TryParseCameraOverride(camEl, out camera, out var camErr))
                    throw new ArgumentException(camErr ?? "Invalid camera specification.");
            }

            if (camera != null && zoomExtents)
                throw new ArgumentException("zoomExtents cannot be combined with camera override.");

            return new Tier3Request
            {
                Width = ClampDimension(rawWidth, DefaultWidth),
                Height = ClampDimension(rawHeight, DefaultHeight),
                HasExplicitWidth = rawWidth.HasValue,
                HasExplicitHeight = rawHeight.HasValue,
                ViewId = GetStringArg(args, "viewId"),
                ViewName = GetStringArg(args, "view"),
                DisplayMode = GetStringArg(args, "displayMode"),
                ZoomExtents = zoomExtents,
                RaytracedConverge = GetBoolArg(args, "raytracedConverge"),
                RaytracedTimeoutMs = ClampRaytracedTimeoutMs(
                    GetIntArg(args, "raytracedTimeoutMs")),
                Camera = camera,
                PreferDetachedDraw = GetBoolArg(args, "preferDetachedDraw"),
            };
        }

        internal sealed record NonCameraCapturePlan(
            string ResolvedDisplayMode,
            Guid? EffectiveModeId,
            bool IsRaytraced,
            bool ModeNeedsLiveChange,
            bool UseDetachedDisplayModeCapture);

        internal static NonCameraCapturePlan ResolveNonCameraCapturePlan(
            bool hasExplicitTargetMode,
            string? explicitTargetModeName,
            Guid? explicitTargetModeId,
            bool explicitTargetIsRaytraced,
            string? currentViewportModeName,
            Guid? currentViewportModeId,
            bool currentViewportIsRaytraced,
            bool isLayoutPage)
        {
            var resolvedDisplayMode = hasExplicitTargetMode
                ? (explicitTargetModeName ?? "current")
                : (currentViewportModeName ?? "current");
            var effectiveModeId = hasExplicitTargetMode ? explicitTargetModeId : currentViewportModeId;
            var isRaytraced = hasExplicitTargetMode ? explicitTargetIsRaytraced : currentViewportIsRaytraced;
            var modeNeedsLiveChange = hasExplicitTargetMode
                && explicitTargetModeId.HasValue
                && explicitTargetModeId.Value != Guid.Empty
                && explicitTargetModeId != currentViewportModeId;
            var useDetached = !isRaytraced && !isLayoutPage;

            return new NonCameraCapturePlan(
                resolvedDisplayMode,
                effectiveModeId,
                isRaytraced,
                modeNeedsLiveChange,
                useDetached);
        }

        internal static int ClampRaytracedTimeoutMs(int? raw)
        {
            if (!raw.HasValue || raw.Value <= 0)
            {
                return DefaultRaytracedTimeoutMs;
            }
            if (raw.Value > MaxRaytracedTimeoutMs)
            {
                return MaxRaytracedTimeoutMs;
            }
            return raw.Value;
        }

        internal static int ClampDimension(int? raw, int defaultValue)
        {
            if (!raw.HasValue) return defaultValue;
            if (raw.Value < MinDimension) return MinDimension;
            if (raw.Value > MaxDimension) return MaxDimension;
            return raw.Value;
        }

        internal static bool IsRaytracedModeName(string? modeName)
        {
            if (string.IsNullOrEmpty(modeName)) return false;
            foreach (var r in RaytracedModeNames)
            {
                if (string.Equals(modeName, r, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ─── Rhino-dependent helpers (live-Rhino only) ──────────────────

        internal static Rhino.Display.RhinoView? ResolveViewById(
            RhinoDoc doc, string? viewId)
        {
            if (string.IsNullOrEmpty(viewId)) return null;
            if (!uint.TryParse(viewId, out var serial)) return null;

            foreach (var view in doc.Views)
            {
                if (view != null && view.RuntimeSerialNumber == serial)
                    return view;
            }

            return null;
        }

        internal static bool IsRaytracedMode(DisplayModeDescription? mode)
        {
            if (mode == null) return false;
            return IsRaytracedModeName(mode.EnglishName)
                || IsRaytracedModeName(mode.LocalName);
        }

        internal static DisplayModeDescription? FindDisplayMode(string modeName)
        {
            if (string.IsNullOrEmpty(modeName)) return null;
            if (string.Equals(modeName, "current", StringComparison.OrdinalIgnoreCase))
                return null;

            // Standard resolver first.
            var mode = DisplayModeDescription.FindByName(modeName);
            if (mode != null) return mode;

            var allModes = DisplayModeDescription.GetDisplayModes();

            mode = allModes.FirstOrDefault(m =>
                m.EnglishName.Equals(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null) return mode;

            mode = allModes.FirstOrDefault(m =>
                m.LocalName.Equals(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null) return mode;

            mode = allModes.FirstOrDefault(m =>
                m.EnglishName.StartsWith(modeName, StringComparison.OrdinalIgnoreCase) ||
                m.LocalName.StartsWith(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null) return mode;

            if (Guid.TryParse(modeName, out var guid))
            {
                mode = allModes.FirstOrDefault(m => m.Id == guid);
                if (mode != null) return mode;
            }

            return null;
        }

        internal static string? ApplyViewName(
            RhinoDoc doc,
            Rhino.Display.RhinoView view,
            string? requestedViewName,
            bool updateConstructionPlane = true)
            => ApplyViewName(doc, view, view.ActiveViewport, requestedViewName, updateConstructionPlane);

        internal static string? ApplyViewName(
            RhinoDoc doc,
            Rhino.Display.RhinoView view,
            Rhino.Display.RhinoViewport targetViewport,
            string? requestedViewName,
            bool updateConstructionPlane = true)
        {
            if (string.IsNullOrWhiteSpace(requestedViewName))
                return targetViewport.Name;

            var viewName = requestedViewName!.Trim();
            var currentName = targetViewport.Name;
            if (!string.IsNullOrEmpty(currentName)
                && string.Equals(currentName, viewName, StringComparison.OrdinalIgnoreCase))
            {
                return currentName;
            }
            if (TrySetStandardView(view, targetViewport, viewName, updateConstructionPlane)
                || TryRestoreNamedView(doc, view, targetViewport, viewName, cameraOnly: !updateConstructionPlane))
            {
                return viewName;
            }
            return targetViewport.Name;
        }

        private static bool TryRestoreNamedView(
            RhinoDoc doc,
            Rhino.Display.RhinoView view,
            Rhino.Display.RhinoViewport targetViewport,
            string viewName,
            bool cameraOnly = false)
        {
            var namedViews = doc.NamedViews;
            for (int i = 0; i < namedViews.Count; i++)
            {
                if (string.Equals(
                    namedViews[i].Name, viewName, StringComparison.OrdinalIgnoreCase))
                {
                    if (cameraOnly && namedViews[i]?.Viewport is { } namedVp)
                    {
                        targetViewport.SetViewProjection(namedVp, true);
                        targetViewport.SetCameraLocations(namedVp.TargetPoint, namedVp.CameraLocation);
                    }
                    else
                    {
                        namedViews.Restore(i, targetViewport);
                    }
                    view.Redraw();
                    return true;
                }
            }
            return false;
        }

        private static bool TrySetStandardView(
            Rhino.Display.RhinoView view,
            Rhino.Display.RhinoViewport targetViewport,
            string viewName,
            bool updateConstructionPlane = true)
        {
            // Map the same set as the native handler's ViewNameToCommand in
            // ViewportHandler.cpp. Use the SDK (not RunScript) to avoid
            // mutating the active view via scripted commands.
            switch (viewName.ToLowerInvariant())
            {
                case "top":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Top, null, updateConstructionPlane);
                    break;
                case "bottom":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Bottom, null, updateConstructionPlane);
                    break;
                case "front":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Front, null, updateConstructionPlane);
                    break;
                case "back":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Back, null, updateConstructionPlane);
                    break;
                case "left":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Left, null, updateConstructionPlane);
                    break;
                case "right":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Right, null, updateConstructionPlane);
                    break;
                case "perspective":
                    targetViewport.SetProjection(
                        DefinedViewportProjection.Perspective, null, updateConstructionPlane);
                    break;
                default:
                    return false;
            }
            view.Redraw();
            return true;
        }

        // Returns the final sample count observed, or null if the realtime
        // pipeline was never active during the wait (RealtimeDisplayMode
        // stayed null the whole time). Port of
        // SA_Banana.Services.ViewportCapture.WaitForRaytracedRender.
        //
        // Known limitation: Rhino 8 does not activate RealtimeDisplayMode
        // purely in response to a DisplayMode = Raytraced assignment; the
        // pipeline is lazy and typically requires the viewport to be the
        // focused/hovered window in the UI. Tier 3 does not try to force
        // activation — if the viewport isn't already running Raytraced
        // when we arrive, this wait returns null and the caller gets no
        // raytracedSamples field in the response.
        private static int? WaitForRaytracedRender(
            Rhino.Display.RhinoView view, int timeoutMs)
        {
            var start = DateTime.Now;
            int lastPass = -1;
            int stableCount = 0;
            bool everSawRealtime = false;

            while ((DateTime.Now - start).TotalMilliseconds < timeoutMs)
            {
                var rtm = view.RealtimeDisplayMode;
                if (rtm != null)
                {
                    everSawRealtime = true;
                    var passFunc = rtm.LastRenderedPass;
                    int pass = passFunc != null ? passFunc() : 0;

                    if (pass >= RaytracedMinSamples)
                    {
                        return pass;
                    }
                    if (pass == lastPass && pass > 0)
                    {
                        stableCount++;
                        if (stableCount >= RaytracedStableThreshold)
                        {
                            return pass;
                        }
                    }
                    else
                    {
                        stableCount = 0;
                    }
                    lastPass = pass;
                }
                Thread.Sleep(RaytracedCheckIntervalMs);
            }

            // Timeout: final redraw + brief settle so buffer is ready.
            view.Redraw();
            Thread.Sleep(100);
            if (!everSawRealtime)
            {
                return null;
            }
            return Math.Max(0, lastPass);
        }

        // ─── Arg helpers (mirror NativeGhBridgeRegistrar conventions) ──

        private static string? GetStringArg(
            Dictionary<string, JsonElement>? args, string name)
        {
            if (args == null) return null;
            if (!args.TryGetValue(name, out var el)) return null;
            if (el.ValueKind == JsonValueKind.String) return el.GetString();
            return null;
        }

        private static int? GetIntArg(
            Dictionary<string, JsonElement>? args, string name)
        {
            if (args == null) return null;
            if (!args.TryGetValue(name, out var el)) return null;
            if (el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var v))
            {
                return v;
            }
            return null;
        }

        private static bool GetBoolArg(
            Dictionary<string, JsonElement>? args, string name)
        {
            if (args == null) return false;
            if (!args.TryGetValue(name, out var el)) return false;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            return false;
        }
    }
}
