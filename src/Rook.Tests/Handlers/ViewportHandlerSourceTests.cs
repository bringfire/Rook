using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class ViewportHandlerSourceTests
    {
        [Fact]
        public void ViewportTier3Unavailable_AddsDiagnosticAndPreservesTransportContract()
        {
            var source = ReadSourceFile("src", "RookNative", "Handlers", "ViewportHandler.cpp");
            var handleViewport = ExtractFunction(source, "HandleViewport");
            var unavailableBranch = ExtractBetween(
                handleViewport,
                "case ManagedCreateInvokeResult::Unavailable:",
                "case ManagedCreateInvokeResult::Failed:");

            Assert.Contains("BuildViewportCaptureCallbackUnavailable", unavailableBranch);
            Assert.Contains("\"viewport_capture\"", unavailableBranch);
            Assert.DoesNotContain("viewport_capture_tier3", unavailableBranch);
            Assert.Contains("CRookServer::SendErrorWithDiagnostic", unavailableBranch);
            Assert.Contains("res.status = 503;", unavailableBranch);
            Assert.Contains("res.set_header(\"X-Rook-Viewport-Backend\", \"tier3-unavailable\");", unavailableBranch);
        }

        [Fact]
        public void ViewportDiagnostics_DoNotMapUnknownBackendOrManagedFailedBranches()
        {
            var source = ReadSourceFile("src", "RookNative", "Handlers", "ViewportHandler.cpp");
            var handleViewport = ExtractFunction(source, "HandleViewport");

            var unknownBackendBranch = ExtractBetween(
                handleViewport,
                "if (!captureBackend.empty()",
                "if (captureBackend == \"tier3\")");
            Assert.Contains("Unknown captureBackend '", unknownBackendBranch);
            Assert.Contains("Expected 'legacy' or 'tier3' (or omit the field).", unknownBackendBranch);
            Assert.Contains("CRookServer::SendError(res,", unknownBackendBranch);
            Assert.Contains("res.status = 400;", unknownBackendBranch);
            Assert.DoesNotContain("SendErrorWithDiagnostic", unknownBackendBranch);

            var failedBranch = ExtractBetween(
                handleViewport,
                "case ManagedCreateInvokeResult::Failed:",
                "}");
            Assert.Contains("CRookServer::SendError(res,", failedBranch);
            Assert.Contains("Tier 3 viewport capture failed:", failedBranch);
            Assert.Contains("+ invokeError", failedBranch);
            Assert.Contains("res.status = 500;", failedBranch);
            Assert.Contains("res.set_header(\"X-Rook-Viewport-Backend\", \"tier3-failed\");", failedBranch);
            Assert.DoesNotContain("SendErrorWithDiagnostic", failedBranch);
        }

        [Fact]
        public void DetachedAndTier3DisplayModeCapture_UsesExplicitModePipeline()
        {
            var visionSource = ReadSourceFile("src", "RookNative", "Handlers", "VisionHandler.cpp");

            var resolveMode = ExtractFunction(visionSource, "ResolveDetachedDisplayModeAndAttrs");
            Assert.Contains("if (ON_UuidIsNil(outModeUuid))", resolveMode);
            Assert.Contains("return outAttrs != nullptr;", resolveMode);
            Assert.Contains("const CRhinoViewport* pEffectiveSource = pSourceVp ? pSourceVp : pHostVp;", resolveMode);
            Assert.Contains("pEffectiveSource->m_v.m_display_mode_id", resolveMode);

            var createPipeline = ExtractFunction(visionSource, "CreatePipelineForAttrs");
            Assert.Contains("pAttrs->NewDisplayPipeline()", createPipeline);
            var explicitClassBlock = ExtractFunction(createPipeline, "if (const ON_ClassId* pClass = pAttrs->Pipeline())");
            Assert.Matches(
                @"raw\s*=\s*CreateDisplayPipeline\(pClass\);\s*return\s+std::unique_ptr<CRhinoDisplayPipeline>\(raw\);",
                explicitClassBlock);
            Assert.DoesNotContain("if (raw)", explicitClassBlock);
            Assert.DoesNotContain("CreateDefaultPipeline", explicitClassBlock);
            Assert.True(
                createPipeline.IndexOf("CreateDisplayPipeline(pClass)", StringComparison.Ordinal)
                < createPipeline.IndexOf("CreateDefaultPipeline()", StringComparison.Ordinal));

            var expandAspect = ExtractFunction(visionSource, "ExpandFrustumToAspect");
            Assert.Contains("vp.GetFrustum(&left, &right, &bottom, &top, &znear, &zfar)", expandAspect);
            var wideExpandBlock = ExtractFunction(expandAspect, "if (targetAspect > currentAspect)");
            Assert.Contains("0.5 * height * targetAspect", wideExpandBlock);
            Assert.DoesNotContain("height / targetAspect", wideExpandBlock);
            Assert.Contains("left = centerX - halfNewW;", wideExpandBlock);
            Assert.Contains("right = centerX + halfNewW;", wideExpandBlock);
            var tallExpandBlock = ExtractFunction(expandAspect, "else if (targetAspect < currentAspect)");
            Assert.Contains("0.5 * width / targetAspect", tallExpandBlock);
            Assert.DoesNotContain("width * targetAspect", tallExpandBlock);
            Assert.Contains("bottom = centerY - halfNewH;", tallExpandBlock);
            Assert.Contains("top = centerY + halfNewH;", tallExpandBlock);
            Assert.Contains("vp.SetFrustum(left, right, bottom, top, znear, zfar)", expandAspect);

            foreach (var exportName in new[] { "RookNative_CaptureDetachedRgb", "RookNative_CaptureViewportWithDisplayMode" })
            {
                var fn = ExtractFunction(visionSource, exportName);
                var tryIdx = fn.IndexOf("try", StringComparison.Ordinal);
                var hostIdx = fn.IndexOf("ResolveDetachedHostContext(", StringComparison.Ordinal);
                Assert.True(tryIdx >= 0 && hostIdx > tryIdx, exportName + " must wrap host lookup and pipeline allocation inside try");
                Assert.Contains("ScopedDetachedViewportId visibilityIdGuard{ captureViewport };", fn);
                Assert.Contains("ResolveDetachedDisplayModeAndAttrs(", fn);
                Assert.Contains("if (!captureViewport.SetDisplayMode(modeUuid))", fn);
                Assert.Contains("CreatePipelineForAttrs(pAttrs)", fn);
                Assert.DoesNotContain("CRhinoDisplayPipeline::CreateDefaultPipeline()", fn);
            }

            var captureWithMode = ExtractFunction(visionSource, "RookNative_CaptureViewportWithDisplayMode");
            Assert.Contains("ON_Viewport vp = pEffectiveSource->VP();", captureWithMode);
            Assert.Contains("if (!vp.SetScreenPort(0, width, height, 0, 0, 1))", captureWithMode);
            Assert.Contains("if (expandFrustumToAspect != 0)", captureWithMode);
            Assert.Contains("ExpandFrustumToAspect(vp, targetAspect)", captureWithMode);
            Assert.Contains("vp.SetFrustumAspect(targetAspect)", captureWithMode);
            Assert.Contains("DrawToDib(dib, width, height, *pAttrs)", captureWithMode);

            var viewportHandlerSource = ReadSourceFile("src", "Rook", "Handlers", "ViewportHandler.cs");
            var executeCore = ExtractFunction(viewportHandlerSource, "ExecuteCaptureCore");
            var layoutDeclIdx = executeCore.IndexOf("bool isLayoutPage = targetPageView != null && targetDetail == null;", StringComparison.Ordinal);
            Assert.True(layoutDeclIdx >= 0, "isLayoutPage must be declared in ExecuteCaptureCore.");
            var preDetachedCamIdx = executeCore.IndexOf("if (request.Camera != null && request.PreferDetachedDraw && !preRunningRaytraced && !isLayoutPage)", StringComparison.Ordinal);
            var inViewDetachedCamIdx = executeCore.IndexOf("if (request.PreferDetachedDraw && !runningRaytraced && !isLayoutPage)", StringComparison.Ordinal);
            Assert.True(preDetachedCamIdx > layoutDeclIdx, "Pre-activation detached camera path must guard against isLayoutPage.");
            Assert.True(inViewDetachedCamIdx > layoutDeclIdx, "Live-camera detached path must guard against isLayoutPage.");

            var applyViewIdx = executeCore.IndexOf("ApplyViewName(", StringComparison.Ordinal);
            var postModeIdx = executeCore.IndexOf("var currentModeAfterView = targetViewport.DisplayMode ?? savedDisplayMode;", StringComparison.Ordinal);
            var resolvePlanIdx = executeCore.IndexOf("var capturePlan = ResolveNonCameraCapturePlan(", StringComparison.Ordinal);
            Assert.True(applyViewIdx >= 0 && postModeIdx > applyViewIdx && resolvePlanIdx > postModeIdx,
                "currentModeAfterView must be read strictly after ApplyViewName and before ResolveNonCameraCapturePlan.");

            var resolvePlanCall = ExtractBetween(executeCore, "var capturePlan = ResolveNonCameraCapturePlan(", ");");
            Assert.Contains("currentViewportModeName: currentModeAfterView?.EnglishName", resolvePlanCall);
            Assert.Contains("currentViewportModeId: currentModeAfterView?.Id", resolvePlanCall);
            Assert.Contains("currentViewportIsRaytraced: IsRaytracedMode(currentModeAfterView)", resolvePlanCall);
            Assert.Contains("isLayoutPage: isLayoutPage", resolvePlanCall);

            Assert.Contains("capturePlan.EffectiveModeId", executeCore);
            Assert.Contains("expandFrustumToAspect: request.ZoomExtents", executeCore);
            Assert.Contains("if (capturePlan.ModeNeedsLiveChange && targetMode != null)", executeCore);
            Assert.Contains("view.CaptureToBitmap(size, explicitMode)", viewportHandlerSource);

            var depthGenSource = ReadSourceFile("src", "Rook", "Services", "Vision", "DepthMapGenerator.cs").Replace("\r\n", "\n");
            Assert.DoesNotContain("string resolvedMode = \"fallback\";", depthGenSource);

            var beforeArcticCapture = ExtractBetween(depthGenSource, "if (arcticMode != null)", "using var capture = CaptureTarget(arcticMode);");
            var detailMutationBlock = ExtractFunction(beforeArcticCapture, "if (isDetailViewport)");
            Assert.Contains("vp.DisplayMode = arcticMode;", detailMutationBlock);
            Assert.DoesNotContain("vp.DisplayMode =", beforeArcticCapture.Replace(detailMutationBlock, string.Empty));

            var betweenArcticAndFallback = ExtractBetween(depthGenSource, "using var capture = CaptureTarget(arcticMode);", "using var fallbackCapture = CaptureTarget(null);");
            Assert.Contains("if (isDetailViewport && savedDisplayMode != null && vp.DisplayMode?.Id != savedDisplayMode.Id)", betweenArcticAndFallback);
            Assert.Contains("vp.DisplayMode = savedDisplayMode;", betweenArcticAndFallback);

            Assert.Contains("new DepthMapResult(\n                            gray, \"Arctic\", gray.Width, gray.Height)", depthGenSource);
            var fallbackSection = ExtractBetween(depthGenSource, "using var fallbackCapture = CaptureTarget(null);", "finally");
            Assert.Contains("new DepthMapResult(\n                        gray, \"fallback\", gray.Width, gray.Height)", fallbackSection);
            Assert.Contains("return new DepthMapResult(null, \"none\", 0, 0);", fallbackSection);
        }

        private static string ExtractFunction(string source, string functionName)
        {
            var signatureStart = source.IndexOf(functionName, StringComparison.Ordinal);
            if (signatureStart < 0)
                throw new InvalidOperationException("Function not found: " + functionName);

            var bodyStart = source.IndexOf('{', signatureStart);
            if (bodyStart < 0)
                throw new InvalidOperationException("Function body not found: " + functionName);

            var depth = 0;
            for (var i = bodyStart; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                        return source.Substring(signatureStart, i - signatureStart + 1);
                }
            }

            throw new InvalidOperationException("Function body did not close: " + functionName);
        }

        private static string ExtractBetween(string source, string start, string end)
        {
            var startIndex = source.IndexOf(start, StringComparison.Ordinal);
            Assert.True(startIndex >= 0, "Could not find start marker: " + start);

            var endIndex = source.IndexOf(end, startIndex + start.Length, StringComparison.Ordinal);
            Assert.True(endIndex >= 0, "Could not find end marker: " + end);

            return source.Substring(startIndex, endIndex - startIndex);
        }

        private static string ReadSourceFile(params string[] pathParts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, Path.Combine(pathParts));
                if (File.Exists(candidate))
                    return File.ReadAllText(candidate);
                dir = dir.Parent;
            }

            throw new FileNotFoundException(
                "Could not locate source file " + string.Join("/", pathParts));
        }
    }
}
