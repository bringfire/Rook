using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using Grasshopper.Kernel;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class GetCameraComponent : GH_Component
    {
        private sealed record TrackedViewEntry(
            string? RequestedView,
            bool LiveTrackRequested,
            Guid ViewportId,
            bool IsNamedView,
            bool IsResolved,
            string? LastHash,
            Vec3? LastAim);

        private readonly object _trackLock = new();
        private readonly List<TrackedViewEntry> _solveEntries = new();
        private List<TrackedViewEntry> _trackedEntries = new();
        private HashSet<Guid> _trackedViewportIds = new();
        private Timer? _coalesceTimer;
        private bool _isSubscribed;
        private bool _docLoaded = true;
        private bool _disposed;
        private bool _liveTrackRequested;
        private bool _trackingActiveView;
        private uint _trackedDocSerial;
        private long _generationId;

        public GetCameraComponent()
            : base(
                "Rook Get Camera",
                "RookGetCamera",
                "Reads the exact optical camera state from a Rhino viewport or Named View, with optional throttled LiveTrack.",
                "Rook",
                "Camera")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000014");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.GetCamera();

        public override void CreateAttributes()
        {
            m_attributes = new RookNodeAttributes(this);
            OnAttributesChanged();
            OnPingDocument()?.DestroyAttributeCache();
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("View", "View", "Optional Rhino viewport or Named View name (defaults to active viewport).", GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddBooleanParameter("LiveTrack", "Live", "Optional live tracking (~100ms coalesced refresh) for live Rhino viewports.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new CameraTokenParam(), "Camera", "Cam", "Canonical Rook CameraToken captured from the Rhino view.", GH_ParamAccess.item);
            pManager.AddPointParameter("Location", "Loc", "Camera eye location.", GH_ParamAccess.item);
            pManager.AddPointParameter("LookAt", "Aim", "Camera target / look-at point.", GH_ParamAccess.item);
            pManager.AddNumberParameter("LensMm", "Lens", "35mm equivalent focal length.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Aspect", "Aspect", "Viewport reference aspect ratio.", GH_ParamAccess.item);
            pManager.AddTextParameter("Projection", "Proj", "Resolved projection ('perspective', 'two_point', 'parallel').", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Capture / tracking status.", GH_ParamAccess.item);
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

        protected override void BeforeSolveInstance()
        {
            _solveEntries.Clear();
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
                _solveEntries.Add(new TrackedViewEntry(requestedView, liveTrack, Guid.Empty, false, false, null, null));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No active Rhino document.");
                DA.SetData(6, "No document");
                return;
            }

            if (!TryResolveTargetViewport(doc, requestedView, out var vpInfo, out var resolvedName, out var viewportId, out var isNamedView, out var resolveError))
            {
                _solveEntries.Add(new TrackedViewEntry(requestedView, liveTrack, Guid.Empty, false, false, null, null));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, resolveError ?? "Unable to resolve viewport.");
                DA.SetData(6, "Error");
                return;
            }

            if (!TryBuildCameraTokenFromViewport(vpInfo!, resolvedName, out var token, out var lookAtPt, out var readErr))
            {
                _solveEntries.Add(new TrackedViewEntry(requestedView, liveTrack, viewportId, isNamedView, false, null, null));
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

            _solveEntries.Add(new TrackedViewEntry(requestedView, liveTrack && !isNamedView, viewportId, isNamedView, true, token?.Hash, token?.AimTarget));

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

        protected override void AfterSolveInstance()
        {
            ApplyTrackedEntries(_solveEntries, RhinoDoc.ActiveDoc?.RuntimeSerialNumber ?? 0u);
        }

        private void ApplyTrackedEntries(IReadOnlyList<TrackedViewEntry> entries, uint docSerial)
        {
            lock (_trackLock)
            {
                if (_disposed) return;
                _trackedEntries = new List<TrackedViewEntry>(entries);
                _trackedDocSerial = docSerial;
                _liveTrackRequested = entries.Any(e => e.LiveTrackRequested && !e.IsNamedView);
                _trackingActiveView = entries.Any(e => e.LiveTrackRequested && string.IsNullOrWhiteSpace(e.RequestedView));
                _trackedViewportIds = new HashSet<Guid>(
                    entries.Where(e => e.LiveTrackRequested && !e.IsNamedView && e.ViewportId != Guid.Empty)
                           .Select(e => e.ViewportId));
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
            bool shouldSubscribe = _liveTrackRequested && _docLoaded && !_disposed;
            if (shouldSubscribe && !_isSubscribed)
            {
                RhinoView.Modified += OnRhinoViewModified;
                RhinoView.SetActive += OnRhinoViewSetActive;
                RhinoView.Destroy += OnRhinoViewDestroy;
                RhinoView.Rename += OnRhinoViewRename;
                RhinoDoc.ActiveDocumentChanged += OnActiveDocumentChanged;
                NativeViewportBridge.LiveDriveSettled += OnLiveDriveSettled;
                CameraPreviewSuppressor.SuppressionReleased += OnSuppressionReleased;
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
            CameraPreviewSuppressor.SuppressionReleased -= OnSuppressionReleased;
            _isSubscribed = false;
        }

        private void OnSuppressionReleased()
            => ScheduleCoalescedCheck();

        private void OnRhinoViewModified(object? sender, ViewEventArgs e)
        {
            if (CameraPreviewSuppressor.IsSuppressed || NativeViewportBridge.IsWritingLiveDrive)
                return;
            if (e?.View == null || e.View.Document?.RuntimeSerialNumber != _trackedDocSerial)
                return;

            var vpId = e.View.ActiveViewport.Id;
            lock (_trackLock)
            {
                if (!_trackingActiveView && !_trackedViewportIds.Contains(vpId))
                    return;
            }
            ScheduleCoalescedCheck();
        }

        private void OnRhinoViewSetActive(object? sender, ViewEventArgs e)
        {
            if (!_trackingActiveView || e?.View == null || e.View.Document?.RuntimeSerialNumber != _trackedDocSerial)
                return;

            var vpId = e.View.ActiveViewport.Id;
            lock (_trackLock)
            {
                if (_disposed) return;
                if (vpId != Guid.Empty)
                    _trackedViewportIds.Add(vpId);
            }
            ScheduleCoalescedCheck();
        }

        private void OnRhinoViewDestroy(object? sender, ViewEventArgs e)
        {
            if (e?.View == null) return;
            var vpId = e.View.ActiveViewport.Id;
            bool relevant;
            lock (_trackLock)
            {
                relevant = _trackingActiveView || _trackedViewportIds.Remove(vpId);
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
            List<TrackedViewEntry> entriesCopy;
            bool trackActive;
            var newDoc = e?.Document;
            lock (_trackLock)
            {
                if (_disposed) return;
                entriesCopy = new List<TrackedViewEntry>(_trackedEntries);
                trackActive = _trackingActiveView;
                _trackedDocSerial = newDoc?.RuntimeSerialNumber ?? 0u;
                var newIds = new HashSet<Guid>();
                if (trackActive && newDoc?.Views?.ActiveView?.ActiveViewport?.Id is { } activeId && activeId != Guid.Empty)
                    newIds.Add(activeId);
                _trackedViewportIds = newIds;
            }

            if (newDoc != null && entriesCopy.Any(entry => entry.LiveTrackRequested && !string.IsNullOrWhiteSpace(entry.RequestedView)))
            {
                RhinoApp.InvokeOnUiThread(() =>
                {
                    var resolvedIds = new HashSet<Guid>();
                    foreach (var entry in entriesCopy)
                    {
                        if (!entry.LiveTrackRequested) continue;
                        if (TryResolveTargetViewport(newDoc, entry.RequestedView, out _, out _, out var vpId, out var isNamedView, out _)
                            && !isNamedView && vpId != Guid.Empty)
                        {
                            resolvedIds.Add(vpId);
                        }
                    }
                    lock (_trackLock)
                    {
                        if (!_disposed && _trackedDocSerial == newDoc.RuntimeSerialNumber)
                            _trackedViewportIds = resolvedIds;
                    }
                });
            }

            ScheduleCoalescedCheck();
        }

        private void OnLiveDriveSettled(uint docSerial, Guid viewportId)
        {
            lock (_trackLock)
            {
                if (docSerial != _trackedDocSerial) return;
                if (!_trackingActiveView && !_trackedViewportIds.Contains(viewportId)) return;
            }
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
                List<TrackedViewEntry> entries;
                lock (_trackLock)
                {
                    if (_disposed || !_docLoaded || !_liveTrackRequested || expectedGeneration != _generationId)
                        return;

                    ghDoc = OnPingDocument();
                    if (ghDoc == null)
                        return;

                    entries = new List<TrackedViewEntry>(_trackedEntries);
                }

                var doc = RhinoDoc.ActiveDoc;
                if (doc == null)
                {
                    if (entries.Any(e => e.IsResolved))
                    {
                        ghDoc.ScheduleSolution(10, _ =>
                        {
                            if (!_disposed && _docLoaded)
                                ExpireSolution(false);
                        });
                    }
                    return;
                }

                var updatedIds = new HashSet<Guid>();
                bool needsExpire = false;

                foreach (var entry in entries)
                {
                    if (!entry.LiveTrackRequested)
                        continue;

                    CameraToken? latestToken = null;
                    bool resolved = TryResolveTargetViewport(
                            doc, entry.RequestedView, out var vpInfo, out var resolvedName, out var vpId, out var isNamedView, out _)
                        && !isNamedView
                        && TryBuildCameraTokenFromViewport(vpInfo!, resolvedName, out latestToken, out _, out _);

                    if (!resolved)
                    {
                        if (entry.IsResolved)
                            needsExpire = true;
                        continue;
                    }

                    if (vpId != Guid.Empty)
                        updatedIds.Add(vpId);

                    if (!entry.IsResolved)
                    {
                        needsExpire = true;
                    }
                    else
                    {
                        bool aimChanged = !NullableVecEquals(entry.LastAim, latestToken!.AimTarget);
                        if (!string.Equals(entry.LastHash, latestToken.Hash, StringComparison.Ordinal) || aimChanged)
                            needsExpire = true;
                    }
                }

                lock (_trackLock)
                {
                    if (!_disposed && expectedGeneration == _generationId)
                    {
                        _trackedDocSerial = doc.RuntimeSerialNumber;
                        _trackedViewportIds = updatedIds;
                    }
                }

                if (needsExpire)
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
