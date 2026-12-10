using System;
using System.Globalization;
using System.Threading;
using Grasshopper.Kernel;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Components
{
    public sealed class GetCameraComponent : GH_Component
    {
        private readonly object _trackLock = new();
        private Timer? _coalesceTimer;
        private bool _isSubscribed;
        private bool _docLoaded = true;
        private bool _disposed;
        private bool _liveTrackRequested;
        private bool _trackingActiveView;
        private string? _requestedViewName;
        private uint _trackedDocSerial;
        private Guid _trackedViewportId;
        private bool _isStaticNamedView;
        private long _generationId;
        private string? _lastEmittedHash;
        private Vec3? _lastEmittedAim;

        public GetCameraComponent()
            : base(
                "Rook Get Camera",
                "RookGetCamera",
                "Reads the exact optical camera state from a Rhino viewport or Named View, with optional throttled LiveTrack.",
                "Rook",
                "Media")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000014");
        public override GH_Exposure Exposure => GH_Exposure.primary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("View", "V", "Optional Rhino viewport or Named View name (defaults to active viewport).", GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddBooleanParameter("LiveTrack", "Live", "Optional live tracking (~100ms coalesced refresh) for live Rhino viewports.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new CameraTokenParam(), "Camera", "Cam", "Canonical Rook CameraToken captured from the Rhino view.", GH_ParamAccess.item);
            pManager.AddPointParameter("Location", "Loc", "Camera eye location.", GH_ParamAccess.item);
            pManager.AddPointParameter("LookAt", "Aim", "Camera target / look-at point.", GH_ParamAccess.item);
            pManager.AddNumberParameter("LensMm", "Lens", "35mm equivalent focal length.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Aspect", "Asp", "Viewport reference aspect ratio.", GH_ParamAccess.item);
            pManager.AddTextParameter("Projection", "Proj", "Resolved projection ('perspective', 'two_point', 'parallel').", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "S", "Capture / tracking status.", GH_ParamAccess.item);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            ShutdownTracking(permanentDispose: true);
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
            {
                ShutdownTracking(permanentDispose: true);
            }
            else if (context == GH_DocumentContext.Unloaded)
            {
                SuspendTracking();
            }
            else if (context is GH_DocumentContext.Open or GH_DocumentContext.Loaded)
            {
                ResumeTracking();
            }
            base.DocumentContextChanged(document, context);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string? requestedView = null;
            bool liveTrack = false;
            DA.GetData(0, ref requestedView);
            DA.GetData(1, ref liveTrack);

            requestedView = string.IsNullOrWhiteSpace(requestedView) ? null : requestedView!.Trim();

            var doc = RhinoDoc.ActiveDoc;
            if (doc == null)
            {
                UpdateTrackingConfig(false, requestedView, 0, Guid.Empty, false, null);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No active Rhino document.");
                DA.SetData(6, "No document");
                return;
            }

            if (!TryResolveTargetViewport(doc, requestedView, out var vpInfo, out var resolvedName, out var viewportId, out var isNamedView, out var resolveError))
            {
                UpdateTrackingConfig(false, requestedView, doc.RuntimeSerialNumber, Guid.Empty, false, null);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, resolveError ?? "Unable to resolve viewport.");
                DA.SetData(6, "Error");
                return;
            }

            if (!TryBuildCameraTokenFromViewport(vpInfo!, resolvedName, out var token, out var lookAtPt, out var readErr))
            {
                UpdateTrackingConfig(false, requestedView, doc.RuntimeSerialNumber, viewportId, isNamedView, null);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, readErr ?? "Invalid camera optics.");
                DA.SetData(6, "Invalid camera");
                return;
            }

            if (isNamedView && liveTrack)
            {
                AddRuntimeMessage(
                    GH_RuntimeMessageLevel.Remark,
                    $"'{resolvedName}' is a static Named View snapshot; LiveTrack is inactive for Named Views.");
            }

            UpdateTrackingConfig(liveTrack && !isNamedView, requestedView, doc.RuntimeSerialNumber, viewportId, isNamedView, token);

            var status = isNamedView
                ? $"NamedView ({resolvedName})"
                : (liveTrack ? $"LiveTrack ({resolvedName})" : $"Snapshot ({resolvedName})");

            DA.SetData(0, new CameraTokenGoo(token!));
            DA.SetData(1, new Point3d(token!.LocationX, token.LocationY, token.LocationZ));
            DA.SetData(2, lookAtPt);
            DA.SetData(3, token.LensMm);
            DA.SetData(4, token.ReferenceAspect);
            DA.SetData(5, token.Projection);
            DA.SetData(6, status);
        }

        private void UpdateTrackingConfig(
            bool enableLiveTrack,
            string? requestedView,
            uint docSerial,
            Guid viewportId,
            bool isNamedView,
            CameraToken? emittedToken)
        {
            lock (_trackLock)
            {
                if (_disposed) return;
                _liveTrackRequested = enableLiveTrack;
                _requestedViewName = requestedView;
                _trackingActiveView = string.IsNullOrWhiteSpace(requestedView);
                _trackedDocSerial = docSerial;
                _trackedViewportId = viewportId;
                _isStaticNamedView = isNamedView;
                _lastEmittedHash = emittedToken?.Hash;
                _lastEmittedAim = emittedToken?.AimTarget;
                _generationId++;
                ReconcileSubscriptionLocked();
            }
        }

        private void SuspendTracking()
        {
            lock (_trackLock)
            {
                _docLoaded = false;
                _generationId++;
                StopTimerLocked();
                UnsubscribeEventsLocked();
            }
        }

        private void ResumeTracking()
        {
            lock (_trackLock)
            {
                if (_disposed) return;
                _docLoaded = true;
                _generationId++;
                ReconcileSubscriptionLocked();
            }
        }

        private void ShutdownTracking(bool permanentDispose)
        {
            lock (_trackLock)
            {
                if (permanentDispose)
                    _disposed = true;
                _generationId++;
                StopTimerLocked();
                UnsubscribeEventsLocked();
            }
        }

        private void ReconcileSubscriptionLocked()
        {
            bool shouldSubscribe = _liveTrackRequested && _docLoaded && !_disposed && !_isStaticNamedView;
            if (shouldSubscribe && !_isSubscribed)
            {
                RhinoView.Modified += OnRhinoViewModified;
                RhinoView.SetActive += OnRhinoViewSetActive;
                RhinoView.Destroy += OnRhinoViewDestroy;
                RhinoView.Rename += OnRhinoViewRename;
                RhinoDoc.ActiveDocumentChanged += OnActiveDocumentChanged;
                NativeViewportBridge.LiveDriveSettled += OnLiveDriveSettled;
                _isSubscribed = true;
            }
            else if (!shouldSubscribe && _isSubscribed)
            {
                StopTimerLocked();
                UnsubscribeEventsLocked();
            }
        }

        private void StopTimerLocked()
        {
            _coalesceTimer?.Dispose();
            _coalesceTimer = null;
        }

        private void UnsubscribeEventsLocked()
        {
            if (!_isSubscribed) return;
            RhinoView.Modified -= OnRhinoViewModified;
            RhinoView.SetActive -= OnRhinoViewSetActive;
            RhinoView.Destroy -= OnRhinoViewDestroy;
            RhinoView.Rename -= OnRhinoViewRename;
            RhinoDoc.ActiveDocumentChanged -= OnActiveDocumentChanged;
            NativeViewportBridge.LiveDriveSettled -= OnLiveDriveSettled;
            _isSubscribed = false;
        }

        private void OnRhinoViewModified(object? sender, ViewEventArgs e)
        {
            if (CameraPreviewSuppressor.IsSuppressed || NativeViewportBridge.IsWritingLiveDrive)
                return;
            if (e?.View == null || e.View.Document?.RuntimeSerialNumber != _trackedDocSerial)
                return;
            if (!_trackingActiveView && e.View.ActiveViewport.Id != _trackedViewportId)
                return;
            ScheduleCoalescedCheck();
        }

        private void OnRhinoViewSetActive(object? sender, ViewEventArgs e)
        {
            if (!_trackingActiveView || e?.View == null || e.View.Document?.RuntimeSerialNumber != _trackedDocSerial)
                return;

            lock (_trackLock)
            {
                if (_disposed) return;
                _trackedViewportId = e.View.ActiveViewport.Id;
            }
            ScheduleCoalescedCheck();
        }

        private void OnRhinoViewDestroy(object? sender, ViewEventArgs e)
        {
            if (e?.View == null) return;
            bool relevant;
            lock (_trackLock)
            {
                relevant = _trackingActiveView || e.View.ActiveViewport.Id == _trackedViewportId;
                if (e.View.ActiveViewport.Id == _trackedViewportId)
                    _trackedViewportId = Guid.Empty;
            }
            if (relevant)
                ScheduleCoalescedCheck();
        }

        private void OnRhinoViewRename(object? sender, ViewEventArgs e)
        {
            if (e?.View != null && e.View.Document?.RuntimeSerialNumber == _trackedDocSerial)
                ScheduleCoalescedCheck();
        }

        private void OnActiveDocumentChanged(object? sender, DocumentEventArgs e)
        {
            string? reqView;
            bool trackActive;
            var newDoc = e?.Document;
            lock (_trackLock)
            {
                if (_disposed) return;
                reqView = _requestedViewName;
                trackActive = _trackingActiveView;
                _trackedDocSerial = newDoc?.RuntimeSerialNumber ?? 0u;
                _trackedViewportId = trackActive
                    ? (newDoc?.Views?.ActiveView?.ActiveViewport?.Id ?? Guid.Empty)
                    : Guid.Empty;
            }

            if (!trackActive && newDoc != null)
            {
                RhinoApp.InvokeOnUiThread(() =>
                {
                    Guid resolvedId = Guid.Empty;
                    if (TryResolveTargetViewport(newDoc, reqView, out _, out _, out var vpId, out var isNamedView, out _)
                        && !isNamedView)
                    {
                        resolvedId = vpId;
                    }
                    lock (_trackLock)
                    {
                        if (!_disposed && !_trackingActiveView && _trackedDocSerial == newDoc.RuntimeSerialNumber)
                            _trackedViewportId = resolvedId;
                    }
                });
            }

            ScheduleCoalescedCheck();
        }

        private void OnLiveDriveSettled(uint docSerial, Guid viewportId)
        {
            if (docSerial != _trackedDocSerial) return;
            if (!_trackingActiveView && viewportId != _trackedViewportId) return;
            ScheduleCoalescedCheck();
        }

        private void ScheduleCoalescedCheck()
        {
            long gen;
            lock (_trackLock)
            {
                if (_disposed || !_docLoaded || !_liveTrackRequested)
                    return;

                gen = _generationId;
                _coalesceTimer?.Dispose();
                _coalesceTimer = new Timer(_ => OnCoalesceTimerElapsed(gen), null, 100, Timeout.Infinite);
            }
        }

        private void OnCoalesceTimerElapsed(long expectedGeneration)
        {
            RhinoApp.InvokeOnUiThread(() =>
            {
                GH_Document? ghDoc;
                string? requestedView;
                string? prevHash;
                Vec3? prevAim;
                lock (_trackLock)
                {
                    if (_disposed || !_docLoaded || !_liveTrackRequested || expectedGeneration != _generationId)
                        return;

                    ghDoc = OnPingDocument();
                    if (ghDoc == null)
                        return;

                    requestedView = _requestedViewName;
                    prevHash = _lastEmittedHash;
                    prevAim = _lastEmittedAim;
                }

                var doc = RhinoDoc.ActiveDoc;
                if (doc == null
                    || !TryResolveTargetViewport(doc, requestedView, out var vpInfo, out var resolvedName, out var resolvedVpId, out var isNamedView, out _)
                    || isNamedView
                    || !TryBuildCameraTokenFromViewport(vpInfo!, resolvedName, out var latestToken, out _, out _))
                {
                    ghDoc.ScheduleSolution(10, _ =>
                    {
                        if (!_disposed && _docLoaded)
                            ExpireSolution(false);
                    });
                    return;
                }

                lock (_trackLock)
                {
                    if (!_disposed && expectedGeneration == _generationId)
                    {
                        _trackedDocSerial = doc.RuntimeSerialNumber;
                        _trackedViewportId = resolvedVpId;
                    }
                }

                bool aimChanged = !NullableVecEquals(prevAim, latestToken!.AimTarget);
                if (!string.Equals(prevHash, latestToken.Hash, StringComparison.Ordinal) || aimChanged)
                {
                    ghDoc.ScheduleSolution(10, _ =>
                    {
                        if (!_disposed && _docLoaded)
                            ExpireSolution(false);
                    });
                }
            });
        }

        private static bool NullableVecEquals(Vec3? a, Vec3? b)
        {
            if (!a.HasValue && !b.HasValue) return true;
            if (!a.HasValue || !b.HasValue) return false;
            return Math.Abs(a.Value.X - b.Value.X) <= 1e-6
                && Math.Abs(a.Value.Y - b.Value.Y) <= 1e-6
                && Math.Abs(a.Value.Z - b.Value.Z) <= 1e-6;
        }

        internal static bool TryResolveTargetViewport(
            RhinoDoc doc,
            string? requestedView,
            out ViewportInfo? vpInfo,
            out string resolvedName,
            out Guid viewportId,
            out bool isNamedView,
            out string? error)
        {
            vpInfo = null;
            resolvedName = string.Empty;
            viewportId = Guid.Empty;
            isNamedView = false;
            error = null;

            if (!string.IsNullOrWhiteSpace(requestedView))
            {
                var target = requestedView.Trim();
                foreach (var v in doc.Views)
                {
                    if (v != null && (string.Equals(v.ActiveViewport.Name, target, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.RuntimeSerialNumber.ToString(CultureInfo.InvariantCulture), target, StringComparison.Ordinal)))
                    {
                        vpInfo = new ViewportInfo(v.ActiveViewport);
                        resolvedName = string.IsNullOrWhiteSpace(v.ActiveViewport.Name) ? target : v.ActiveViewport.Name;
                        viewportId = v.ActiveViewport.Id;
                        return true;
                    }
                }

                int namedIdx = doc.NamedViews.FindByName(target);
                if (namedIdx >= 0)
                {
                    var named = doc.NamedViews[namedIdx];
                    if (named?.Viewport != null)
                    {
                        vpInfo = new ViewportInfo(named.Viewport);
                        resolvedName = named.Name ?? target;
                        isNamedView = true;
                        return true;
                    }
                }

                error = $"Viewport or Named View '{target}' was not found.";
                return false;
            }

            var active = doc.Views.ActiveView;
            if (active == null)
            {
                error = "No active Rhino viewport.";
                return false;
            }

            vpInfo = new ViewportInfo(active.ActiveViewport);
            resolvedName = string.IsNullOrWhiteSpace(active.ActiveViewport.Name) ? "Active" : active.ActiveViewport.Name;
            viewportId = active.ActiveViewport.Id;
            return true;
        }

        internal static bool TryBuildCameraTokenFromViewport(
            ViewportInfo vpInfo,
            string resolvedName,
            out CameraToken? token,
            out Point3d lookAtPoint,
            out string? error)
        {
            token = null;
            lookAtPoint = Point3d.Unset;
            error = null;

            if (!vpInfo.IsValidCamera || !vpInfo.IsValidFrustum)
            {
                error = $"View '{resolvedName}' does not have a valid camera/frustum.";
                return false;
            }

            var scale = vpInfo.GetViewScale();
            if (scale == null || scale.Length != 3
                || Math.Abs(scale[0] - 1.0) > 1e-5
                || Math.Abs(scale[1] - 1.0) > 1e-5
                || Math.Abs(scale[2] - 1.0) > 1e-5)
            {
                error = $"View '{resolvedName}' uses non-unit or reflected view scaling, which is not supported.";
                return false;
            }

            var worldToCam = vpInfo.GetXform(CoordinateSystem.World, CoordinateSystem.Camera);
            if (!worldToCam.IsValid || worldToCam.Determinant <= 0.0)
            {
                error = $"View '{resolvedName}' uses a reflected or singular camera transform, which is not supported.";
                return false;
            }

            var proj = vpInfo.IsTwoPointPerspectiveProjection
                ? CameraProjection.TwoPoint
                : (vpInfo.IsParallelProjection ? CameraProjection.Parallel : CameraProjection.Perspective);

            var loc = vpInfo.CameraLocation;
            var dir = vpInfo.CameraDirection;
            var up = vpInfo.CameraUp;
            if (!dir.Unitize() || !up.Unitize())
            {
                error = $"View '{resolvedName}' has degenerate direction or up vectors.";
                return false;
            }

            var locV = new Vec3(loc.X, loc.Y, loc.Z);
            var dirV = new Vec3(dir.X, dir.Y, dir.Z);
            var upV = new Vec3(up.X, up.Y, up.Z);

            Vec3? aimOpt = vpInfo.TargetPoint.IsValid
                ? new Vec3(vpInfo.TargetPoint.X, vpInfo.TargetPoint.Y, vpInfo.TargetPoint.Z)
                : null;

            double axialTargetDist = CameraMath.ComputeTargetDistance(
                locV,
                dirV,
                aimOpt,
                vpInfo.FrustumNear,
                vpInfo.FrustumFar);

            double lensMm = double.IsFinite(vpInfo.Camera35mmLensLength) && vpInfo.Camera35mmLensLength > 0.0
                ? vpInfo.Camera35mmLensLength
                : 50.0;

            lookAtPoint = aimOpt is { } aimVal
                ? new Point3d(aimVal.X, aimVal.Y, aimVal.Z)
                : loc + dir * axialTargetDist;

            try
            {
                token = CameraToken.Create(
                    proj,
                    locV,
                    dirV,
                    upV,
                    vpInfo.FrustumLeft,
                    vpInfo.FrustumRight,
                    vpInfo.FrustumBottom,
                    vpInfo.FrustumTop,
                    vpInfo.FrustumNear,
                    vpInfo.FrustumFar,
                    axialTargetDist,
                    lensMm,
                    aimOpt,
                    resolvedName);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
