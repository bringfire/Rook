using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Display;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class CameraComponent : GH_Component
    {
        private readonly List<(Point3d A, Point3d B)> _previewSegments = new();
        private BoundingBox _clippingBox = BoundingBox.Empty;
        private CameraToken? _pilotCamera;
        private string? _pilotTargetView;
        private bool _liveDriveRequested;

        public CameraComponent()
            : base(
                "Rook Camera",
                "RookCamera",
                "Constructs a canonical Rook camera with 3D frustum preview and optional LiveDrive.",
                "Rook",
                "Camera")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000013");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.Camera();
        public override bool IsPreviewCapable => true;
        public override BoundingBox ClippingBox => _clippingBox;

        public override void CreateAttributes()
        {
            m_attributes = new RookNodeAttributes(this);
            OnAttributesChanged();
            OnPingDocument()?.DestroyAttributeCache();
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            RookComponentPickerMenu.AppendSimpleStringChoiceMenus(
                menu,
                this,
                (Params.Input[6], "Projection", new[] { "Perspective", "TwoPoint", "Parallel" }));
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddGenericParameter("Location", "Loc", "Camera eye position (Point3d, Curve sampled at t, or Geometry bbox center).", GH_ParamAccess.item);
            pManager.AddGenericParameter("LookAt", "Aim", "Optional target point, look Vector3d, Curve at t, or Geometry bbox center (curve Locations default to tangent).", GH_ParamAccess.item);
            pManager[1].Optional = true;
            pManager.AddNumberParameter("Parameter", "Param", "Normalized parameter [0..1] along curve Location/LookAt.", GH_ParamAccess.item, 0.0);
            pManager.AddNumberParameter("LensMm", "Lens", "35mm equivalent focal length in [1..500] mm.", GH_ParamAccess.item, 50.0);
            pManager.AddVectorParameter("Up", "Up", "Optional camera up vector override.", GH_ParamAccess.item);
            pManager[4].Optional = true;
            pManager.AddNumberParameter("Roll", "Roll", "Clockwise roll angle in degrees looking along view direction.", GH_ParamAccess.item, 0.0);
            pManager.AddTextParameter("Projection", "Proj", "Projection type: Perspective, TwoPoint, or Parallel.", GH_ParamAccess.item, "Perspective");
            pManager.AddNumberParameter("ParallelWidth", "ParW", "Optional orthographic view width in world units for Parallel projection.", GH_ParamAccess.item, 0.0);
            pManager[7].Optional = true;
            pManager.AddBooleanParameter("LiveDrive", "Live", "Optional live viewport piloting (zero UndoView history).", GH_ParamAccess.item, false);
            pManager.AddTextParameter("TargetView", "View", "Optional viewport name or ID for LiveDrive (defaults to active viewport).", GH_ParamAccess.item);
            pManager[9].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new CameraTokenParam(), "Camera", "Cam", "Canonical detached Rook CameraToken.", GH_ParamAccess.item);
            pManager.AddPlaneParameter("Frame", "Frame", "Right-handed camera plane (origin=Eye, X=Right, Y=Up, Z=-Forward).", GH_ParamAccess.item);
            pManager.AddPointParameter("Eye", "Eye", "Resolved camera eye location.", GH_ParamAccess.item);
            pManager.AddPointParameter("Target", "Target", "Resolved aim target point.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _previewSegments.Clear();
            _clippingBox = BoundingBox.Empty;
            _pilotCamera = null;
            _pilotTargetView = null;
            _liveDriveRequested = false;
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            IGH_Goo? locGoo = null;
            IGH_Goo? lookAtGoo = null;
            double t = 0.0;
            double lensMm = 50.0;
            Vector3d upOverride = Vector3d.Unset;
            double rollDeg = 0.0;
            string projectionRaw = "Perspective";
            double parallelWidth = 0.0;
            bool liveDrive = false;
            string? targetView = null;

            if (!DA.GetData(0, ref locGoo) || locGoo == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Location input is required.");
                return;
            }
            DA.GetData(1, ref lookAtGoo);
            DA.GetData(2, ref t);
            DA.GetData(3, ref lensMm);
            DA.GetData(4, ref upOverride);
            DA.GetData(5, ref rollDeg);
            DA.GetData(6, ref projectionRaw);
            DA.GetData(7, ref parallelWidth);
            DA.GetData(8, ref liveDrive);
            DA.GetData(9, ref targetView);

            if (!double.IsFinite(t)) t = 0.0;
            t = Math.Clamp(t, 0.0, 1.0);

            Point3d eye;
            Curve? locCurve;
            try
            {
                (eye, locCurve) = ResolveLocation(locGoo, t);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }

            Point3d aimPoint;
            try
            {
                aimPoint = ResolveLookAt(lookAtGoo, eye, locCurve, t);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }

            CameraProjection projection;
            try
            {
                projection = ParseProjectionInput(projectionRaw);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }

            Vec3? explicitUp = upOverride.IsValid && !upOverride.IsZero
                ? new Vec3(upOverride.X, upOverride.Y, upOverride.Z)
                : null;
            double? parWidthOpt = projection == CameraProjection.Parallel && double.IsFinite(parallelWidth) && parallelWidth > 0.0
                ? parallelWidth
                : null;

            CameraToken token;
            try
            {
                token = CameraMath.AuthorCamera(
                    new Vec3(eye.X, eye.Y, eye.Z),
                    new Vec3(aimPoint.X, aimPoint.Y, aimPoint.Z),
                    projection,
                    lensMm: lensMm,
                    explicitUp: explicitUp,
                    rollDegrees: rollDeg,
                    parallelWidth: parWidthOpt,
                    name: NickName);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }

            var frameDir = new Vec3(token.DirectionX, token.DirectionY, token.DirectionZ);
            var frameUp = new Vec3(token.UpX, token.UpY, token.UpZ);
            frameDir.Cross(frameUp).TryUnitize(out var frameRight);
            var ghPlane = new Plane(
                new Point3d(token.LocationX, token.LocationY, token.LocationZ),
                new Vector3d(frameRight.X, frameRight.Y, frameRight.Z),
                new Vector3d(frameUp.X, frameUp.Y, frameUp.Z));

            var previewDepth = Math.Max(0.5, token.AxialTargetDistance * 0.35);
            var segs = CameraMath.BuildFrustumWireframeSegments(token, previewDepth);
            foreach (var seg in segs)
            {
                var pA = new Point3d(seg.A.X, seg.A.Y, seg.A.Z);
                var pB = new Point3d(seg.B.X, seg.B.Y, seg.B.Z);
                _previewSegments.Add((pA, pB));
                _clippingBox.Union(pA);
                _clippingBox.Union(pB);
            }

            if (liveDrive && _pilotCamera == null)
            {
                _liveDriveRequested = true;
                _pilotCamera = token;
                _pilotTargetView = string.IsNullOrWhiteSpace(targetView) ? null : targetView!.Trim();
            }

            DA.SetData(0, new CameraTokenGoo(token));
            DA.SetData(1, ghPlane);
            DA.SetData(2, new Point3d(token.LocationX, token.LocationY, token.LocationZ));
            DA.SetData(3, aimPoint);
        }

        protected override void AfterSolveInstance()
        {
            if (!_liveDriveRequested || _pilotCamera == null)
                return;

            var doc = RhinoDoc.ActiveDoc;
            if (doc == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "LiveDrive skipped: no active Rhino document.");
                return;
            }

            var view = ResolveTargetRhinoView(doc, _pilotTargetView);
            if (view == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"LiveDrive target view '{_pilotTargetView ?? "<active>"}' not found.");
                return;
            }

            var targetVp = view.ActiveViewport;
            if (targetVp == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"LiveDrive target viewport '{_pilotTargetView ?? "<active>"}' not found.");
                return;
            }

            if (view is Rhino.Display.RhinoPageView pageView
                && pageView.ActiveDetail is { } activeDetail
                && (activeDetail.IsLocked || activeDetail.Viewport.LockedProjection))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "LiveDrive skipped: target layout detail is locked.");
                return;
            }

            using (var targetInfo = new Rhino.DocObjects.ViewportInfo(targetVp))
            {
                var curLoc = new Vec3(targetInfo.CameraLocation.X, targetInfo.CameraLocation.Y, targetInfo.CameraLocation.Z);
                var curDir = new Vec3(targetInfo.CameraDirection.X, targetInfo.CameraDirection.Y, targetInfo.CameraDirection.Z);
                var curUp = new Vec3(targetInfo.CameraUp.X, targetInfo.CameraUp.Y, targetInfo.CameraUp.Z);

                if (!CameraMath.IsLiveDriveCompatibleWithLocks(
                        _pilotCamera,
                        targetVp.LockedProjection,
                        targetInfo.IsCameraLocationLocked,
                        curLoc,
                        targetInfo.IsCameraDirectionLocked,
                        curDir,
                        targetInfo.IsCameraUpLocked,
                        curUp,
                        targetInfo.IsFrustumLeftRightSymmetric,
                        targetInfo.IsFrustumTopBottomSymmetric,
                        out var lockReason))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"LiveDrive skipped: {lockReason ?? "viewport camera is locked"}.");
                    return;
                }
            }

            var viewId = targetVp.Id.ToString("D");
            using (NativeViewportBridge.EnterLiveDriveWrite())
            {
                if (!NativeViewportBridge.TryApplyCameraNoHistory(doc.RuntimeSerialNumber, viewId, _pilotCamera, out var err))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, err ?? "LiveDrive failed.");
                    return;
                }
                view.Redraw();
            }
            NativeViewportBridge.NotifyLiveDriveSettled(doc.RuntimeSerialNumber, targetVp.Id);
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            if (CameraPreviewSuppressor.IsSuppressed || Hidden || Locked || _previewSegments.Count == 0)
                return;

            var color = Attributes.Selected ? Color.FromArgb(255, 224, 102) : Color.FromArgb(88, 196, 255);
            int thickness = Attributes.Selected ? 2 : 1;
            var lines = _previewSegments.Select(s => new Line(s.A, s.B));
            args.Display.DrawLines(lines, color, thickness);
        }

        private static (Point3d Eye, Curve? Curve) ResolveLocation(IGH_Goo goo, double t)
        {
            if (goo is GH_Curve ghCurve && ghCurve.Value != null)
            {
                var pt = ghCurve.Value.PointAtNormalizedLength(t);
                if (!pt.IsValid)
                    throw new ArgumentException("Failed sampling Location curve at normalized parameter t.");
                return (pt, ghCurve.Value);
            }

            if (goo is GH_Point ghPt)
            {
                if (!ghPt.Value.IsValid)
                    throw new ArgumentException("Location point is unset or invalid.");
                return (ghPt.Value, null);
            }

            if (goo.CastTo(out Curve directCurve) && directCurve != null)
            {
                var pt = directCurve.PointAtNormalizedLength(t);
                if (!pt.IsValid)
                    throw new ArgumentException("Failed sampling Location curve at normalized parameter t.");
                return (pt, directCurve);
            }

            if (goo.CastTo(out Point3d directPt) && directPt.IsValid)
                return (directPt, null);

            if (goo is GH_String)
            {
                Point3d parsedPt = Point3d.Unset;
                if (GH_Convert.ToPoint3d(goo, ref parsedPt, GH_Conversion.Both) && parsedPt.IsValid)
                    return (parsedPt, null);
            }

            if (goo.CastTo(out GeometryBase geo) && geo != null)
            {
                var bbox = geo.GetBoundingBox(true);
                if (!bbox.IsValid)
                    throw new ArgumentException("Location geometry has an invalid bounding box.");
                return (bbox.Center, null);
            }

            throw new ArgumentException($"Unsupported Location input '{goo.TypeName}'. Expected Point, Curve, or Geometry.");
        }

        private static Point3d ResolveLookAt(IGH_Goo? goo, Point3d eye, Curve? locCurve, double t)
        {
            if (goo == null)
            {
                if (locCurve == null)
                    throw new ArgumentException("LookAt is required when Location is not a Curve.");

                if (!locCurve.NormalizedLengthParameter(t, out var curveParam))
                    throw new ArgumentException("Unable to evaluate Location curve parameter t for tangent aim.");
                var tangent = locCurve.TangentAt(curveParam);
                if (!tangent.IsValid || !tangent.Unitize())
                    throw new ArgumentException("Location curve tangent is degenerate; provide an explicit LookAt target.");

                var offsetDist = Math.Max(1.0, locCurve.GetLength() * 0.1);
                return eye + tangent * offsetDist;
            }

            if (goo is GH_Point ghPt)
            {
                if (!ghPt.Value.IsValid)
                    throw new ArgumentException("LookAt point is unset or invalid.");
                return ghPt.Value;
            }

            if (goo is GH_Vector ghVec)
            {
                var v = ghVec.Value;
                if (!v.IsValid || v.IsZero || v.Length <= 1e-6)
                    throw new ArgumentException("LookAt vector must be valid and non-zero.");
                return eye + v;
            }

            if (goo is GH_Curve ghCurve && ghCurve.Value != null)
            {
                var pt = ghCurve.Value.PointAtNormalizedLength(t);
                if (!pt.IsValid)
                    throw new ArgumentException("Failed sampling LookAt curve at normalized parameter t.");
                return pt;
            }

            if (goo.CastTo(out Point3d directPt) && directPt.IsValid)
                return directPt;

            if (goo is GH_String)
            {
                Point3d parsedPt = Point3d.Unset;
                if (GH_Convert.ToPoint3d(goo, ref parsedPt, GH_Conversion.Both) && parsedPt.IsValid)
                    return parsedPt;
            }

            if (goo.CastTo(out Vector3d directVec))
            {
                if (!directVec.IsValid || directVec.IsZero || directVec.Length <= 1e-6)
                    throw new ArgumentException("LookAt vector must be valid and non-zero.");
                return eye + directVec;
            }

            if (goo.CastTo(out GeometryBase geo) && geo != null)
            {
                if (geo is Curve c)
                {
                    var pt = c.PointAtNormalizedLength(t);
                    if (!pt.IsValid)
                        throw new ArgumentException("Failed sampling LookAt curve.");
                    return pt;
                }

                var bbox = geo.GetBoundingBox(true);
                if (!bbox.IsValid)
                    throw new ArgumentException("LookAt geometry has an invalid bounding box.");
                return bbox.Center;
            }

            throw new ArgumentException($"Unsupported LookAt input '{goo.TypeName}'. Expected Point, Vector, Curve, or Geometry.");
        }

        private static CameraProjection ParseProjectionInput(string? raw)
        {
            var normalized = (raw ?? "perspective").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            return normalized switch
            {
                "perspective" or "persp" => CameraProjection.Perspective,
                "twopoint" or "two_point" or "2point" or "2pt" => CameraProjection.TwoPoint,
                "parallel" or "ortho" or "orthographic" => CameraProjection.Parallel,
                _ => throw new ArgumentException($"Unsupported Projection '{raw}'. Use Perspective, TwoPoint, or Parallel."),
            };
        }

        private static RhinoView? ResolveTargetRhinoView(RhinoDoc doc, string? targetView)
        {
            if (string.IsNullOrWhiteSpace(targetView))
                return doc.Views.ActiveView;

            var trimmed = targetView.Trim();
            if (uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sn))
            {
                foreach (var v in doc.Views)
                {
                    if (v != null && v.RuntimeSerialNumber == sn)
                        return v;
                }
            }

            foreach (var v in doc.Views)
            {
                if (v != null && string.Equals(v.ActiveViewport.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    return v;
            }
            return null;
        }
    }
}
