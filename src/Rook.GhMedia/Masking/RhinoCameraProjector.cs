using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Masking
{
    public sealed record ProjectedMaskGeometry(
        IReadOnlyList<Triangle2F> Triangles,
        IReadOnlyList<IReadOnlyList<Point2F>> Polygons,
        string GeometryFingerprint,
        string ViewName,
        string? AppliedCameraHash = null);

    /// <summary>
    /// Projects unbaked Grasshopper geometry and/or Rhino document objects
    /// through the resolved Rhino viewport or canonical <see cref="CameraToken"/>
    /// (with shared B_doc near/far plane clipping and aspect reconciliation)
    /// into 2D pixel space.
    /// </summary>
    public static class RhinoCameraProjector
    {
        public static ProjectedMaskGeometry Project(
            IReadOnlyList<GeometryBase> ghGeometries,
            IReadOnlyList<string> layerNames,
            IReadOnlyList<string> objectIds,
            string? viewName,
            int targetWidth,
            int targetHeight,
            CameraToken? camera = null)
        {
            var doc = RhinoDoc.ActiveDoc
                ?? throw new InvalidOperationException("No active Rhino document.");

            targetWidth = Math.Clamp(targetWidth, 100, 4000);
            targetHeight = Math.Clamp(targetHeight, 100, 4000);

            ViewportInfo vp;
            string resolvedViewName;
            string? appliedCameraHash = null;

            if (camera != null)
            {
                vp = BuildClippedViewportInfo(
                    doc,
                    camera,
                    targetWidth,
                    targetHeight,
                    out _,
                    out _,
                    out appliedCameraHash);
                resolvedViewName = string.IsNullOrWhiteSpace(camera.Name) ? "camera_override" : camera.Name!;
            }
            else
            {
                (vp, resolvedViewName) = ResolveViewportInfo(doc, viewName);
                ReconcileFrustumAspect(vp, targetWidth, targetHeight);
                vp.ScreenPort = new Rectangle(0, 0, targetWidth, targetHeight);
            }

            var worldToScreen = vp.GetXform(CoordinateSystem.World, CoordinateSystem.Screen);

            var allGeo = new List<GeometryBase>();
            if (ghGeometries != null)
            {
                foreach (var g in ghGeometries)
                {
                    if (g != null) allGeo.Add(g);
                }
            }

            if (layerNames is { Count: > 0 })
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ln in layerNames)
                {
                    if (!string.IsNullOrWhiteSpace(ln))
                        set.Add(ln.Trim());
                }
                foreach (var layer in doc.Layers)
                {
                    if (layer.IsDeleted) continue;
                    if (!set.Contains(layer.Name) && !set.Contains(layer.FullPath)) continue;
                    var objs = doc.Objects.FindByLayer(layer);
                    if (objs == null) continue;
                    foreach (var obj in objs)
                    {
                        if (obj?.Geometry != null) allGeo.Add(obj.Geometry);
                    }
                }
            }

            if (objectIds is { Count: > 0 })
            {
                foreach (var rawId in objectIds)
                {
                    if (!string.IsNullOrWhiteSpace(rawId) && Guid.TryParse(rawId.Trim(), out var id))
                    {
                        var obj = doc.Objects.FindId(id);
                        if (obj?.Geometry != null) allGeo.Add(obj.Geometry);
                    }
                }
            }

            var triangles = new List<Triangle2F>();
            var polygons = new List<IReadOnlyList<Point2F>>();

            foreach (var geo in allGeo)
            {
                switch (geo)
                {
                    case Mesh mesh:
                        AppendMeshTriangles(mesh, worldToScreen, vp, triangles);
                        break;
                    case Extrusion ext:
                        var extBrep = ext.ToBrep();
                        var extMeshes = extBrep != null ? Mesh.CreateFromBrep(extBrep, MeshingParameters.FastRenderMesh) : null;
                        if (extMeshes != null)
                        {
                            foreach (var m in extMeshes)
                                AppendMeshTriangles(m, worldToScreen, vp, triangles);
                        }
                        break;
                    case SubD subd:
                        var subdMesh = Mesh.CreateFromSubD(subd, 2);
                        if (subdMesh != null)
                            AppendMeshTriangles(subdMesh, worldToScreen, vp, triangles);
                        break;
                    case Brep brep:
                        var meshes = Mesh.CreateFromBrep(brep, MeshingParameters.FastRenderMesh);
                        if (meshes != null)
                        {
                            foreach (var m in meshes)
                                AppendMeshTriangles(m, worldToScreen, vp, triangles);
                        }
                        break;
                    case Surface srf:
                        var srfBrep = srf.ToBrep();
                        var srfMeshes = srfBrep != null ? Mesh.CreateFromBrep(srfBrep, MeshingParameters.FastRenderMesh) : null;
                        if (srfMeshes != null)
                        {
                            foreach (var m in srfMeshes)
                                AppendMeshTriangles(m, worldToScreen, vp, triangles);
                        }
                        break;
                    case Curve curve when curve.IsClosed:
                        AppendClosedCurvePolygon(curve, worldToScreen, vp, polygons);
                        break;
                }
            }

            var fp = ComputeProjectionFingerprint(vp, resolvedViewName, targetWidth, targetHeight, triangles, polygons, appliedCameraHash);
            return new ProjectedMaskGeometry(triangles, polygons, fp, resolvedViewName, appliedCameraHash);
        }

        /// <summary>
        /// Builds a detached <see cref="ViewportInfo"/> matching <c>VisionHandler.cpp</c> and
        /// <c>CameraOverrideHelper.cs</c> bit-for-bit: primes projection, adapts frustum aspect,
        /// and fits near/far clip planes exclusively against <c>doc.Objects.BoundingBoxVisible</c>
        /// (never unioning unbaked GH geometry so RGB, Depth, and Mask resolve identically).
        /// </summary>
        public static ViewportInfo BuildClippedViewportInfo(
            RhinoDoc? doc,
            CameraToken camera,
            int width,
            int height,
            out double clipNear,
            out double clipFar,
            out string appliedCameraHash)
        {
            if (camera == null) throw new ArgumentNullException(nameof(camera));
            width = Math.Clamp(width, 100, 4000);
            height = Math.Clamp(height, 100, 4000);

            var adapted = CameraMath.AdaptFrustumToAspect(
                camera.FrustumLeft,
                camera.FrustumRight,
                camera.FrustumBottom,
                camera.FrustumTop,
                width,
                height);

            var loc = new Point3d(camera.LocationX, camera.LocationY, camera.LocationZ);
            var dir = new Vector3d(camera.DirectionX, camera.DirectionY, camera.DirectionZ);
            var up = new Vector3d(camera.UpX, camera.UpY, camera.UpZ);
            dir.Unitize();
            up.Unitize();

            var vp = new ViewportInfo
            {
                ScreenPort = new Rectangle(0, 0, width, height),
            };

            static bool TrySetBasis(ViewportInfo info, Vector3d d, Vector3d u)
            {
                var curDir = info.CameraDirection;
                var curUp = info.CameraUp;
                if (curDir.Unitize() && curUp.Unitize() && Math.Abs(Vector3d.Multiply(d, curUp)) > 0.9)
                {
                    var safeUp = Vector3d.CrossProduct(curDir, d);
                    if (!safeUp.Unitize())
                    {
                        safeUp = Vector3d.CrossProduct(curDir, Math.Abs(curDir.X) < 0.9 ? Vector3d.XAxis : Vector3d.YAxis);
                        safeUp.Unitize();
                    }
                    if (!info.SetCameraUp(safeUp))
                        return false;
                }
                return info.SetCameraDirection(d) && info.SetCameraUp(u);
            }

            if (!vp.SetCameraLocation(loc)
                || !TrySetBasis(vp, dir, up)
                || !vp.SetFrustum(adapted.Left, adapted.Right, adapted.Bottom, adapted.Top, camera.FrustumNear, camera.FrustumFar))
            {
                throw new InvalidOperationException("Failed priming camera specification on ViewportInfo.");
            }

            bool projOk = camera.ProjectionKind switch
            {
                CameraProjection.TwoPoint => vp.ChangeToTwoPointPerspectiveProjection(camera.AxialTargetDistance, up, camera.LensMm),
                CameraProjection.Parallel => vp.ChangeToParallelProjection(false),
                _ => vp.ChangeToPerspectiveProjection(camera.AxialTargetDistance, false, camera.LensMm),
            };

            if (!projOk
                || !vp.SetCameraLocation(loc)
                || !TrySetBasis(vp, dir, up)
                || !vp.SetFrustum(adapted.Left, adapted.Right, adapted.Bottom, adapted.Top, camera.FrustumNear, camera.FrustumFar))
            {
                throw new InvalidOperationException("Failed applying camera specification on ViewportInfo.");
            }

            double minNear = Math.Max(1e-3, 1e-4 * camera.AxialTargetDistance);
            double resolvedNear = camera.FrustumNear;
            double resolvedFar = camera.FrustumFar;

            if (doc != null)
            {
                resolvedNear = minNear;
                resolvedFar = Math.Max(minNear * 1000.0, camera.AxialTargetDistance * 10.0);
                if (!Rook.GhMedia.Camera.NativeViewportBridge.TryGetVisibleDocumentBoundingBox(doc.RuntimeSerialNumber, out var bDoc))
                    bDoc = doc.Objects.BoundingBoxVisible;
                if (bDoc.IsValid
                    && vp.GetBoundingBoxDepth(bDoc, out var bbNear, out var bbFar)
                    && bbFar > 0.0)
                {
                    resolvedNear = bbNear > minNear ? Math.Max(minNear, bbNear * 0.99) : minNear;
                    resolvedFar = Math.Max(bbFar * 1.01, resolvedNear * 1.05);
                    if (!(resolvedNear < resolvedFar))
                        resolvedFar = resolvedNear * 1.05;
                }

                if (!vp.SetFrustumNearFar(resolvedNear, resolvedFar) || !vp.IsValidCamera || !vp.IsValidFrustum)
                    throw new InvalidOperationException("Failed fitting frustum clipping planes to document bounds.");
            }

            vp.ScreenPort = new Rectangle(0, 0, width, height);
            clipNear = vp.FrustumNear;
            clipFar = vp.FrustumFar;

            string projWire = vp.IsTwoPointPerspectiveProjection
                ? "two_point"
                : (vp.IsParallelProjection ? "parallel" : "perspective");
            var actualLoc = vp.CameraLocation;
            var actualDir = vp.CameraDirection;
            var actualUp = vp.CameraUp;
            appliedCameraHash = RecipeHasher.ComputeAppliedCameraHash(
                projWire,
                actualLoc.X, actualLoc.Y, actualLoc.Z,
                actualDir.X, actualDir.Y, actualDir.Z,
                actualUp.X, actualUp.Y, actualUp.Z,
                vp.FrustumLeft, vp.FrustumRight, vp.FrustumBottom, vp.FrustumTop,
                vp.FrustumNear, vp.FrustumFar);

            return vp;
        }

        public static string ComputeExpectedAppliedCameraHash(RhinoDoc doc, CameraToken camera, int width, int height)
        {
            BuildClippedViewportInfo(doc, camera, width, height, out _, out _, out var hash);
            return hash;
        }

        private static (ViewportInfo Viewport, string ViewName) ResolveViewportInfo(RhinoDoc doc, string? requestedViewName)
        {
            var active = doc.Views.ActiveView;
            if (!string.IsNullOrWhiteSpace(requestedViewName))
            {
                var name = requestedViewName!.Trim();
                // Match ViewportHandler.ApplyViewName precedence:
                // 1) Active viewport name match, 2) Standard projection, 3) NamedView, 4) Active fallback.
                if (active != null && string.Equals(active.ActiveViewport.Name, name, StringComparison.OrdinalIgnoreCase))
                    return (new ViewportInfo(active.ActiveViewport), active.ActiveViewport.Name);

                if (TryBuildStandardViewport(active, name, out var stdVp))
                    return (stdVp!, name);

                var namedIdx = doc.NamedViews.FindByName(name);
                if (namedIdx >= 0)
                {
                    var named = doc.NamedViews[namedIdx];
                    if (named?.Viewport != null)
                        return (new ViewportInfo(named.Viewport), name);
                }
            }

            if (active == null)
                throw new InvalidOperationException("No active Rhino viewport.");

            return (new ViewportInfo(active.ActiveViewport), active.ActiveViewport.Name);
        }

        private static bool TryBuildStandardViewport(RhinoView? activeView, string viewName, out ViewportInfo? vp)
        {
            vp = null;
            DefinedViewportProjection? proj = viewName.ToLowerInvariant() switch
            {
                "top" => DefinedViewportProjection.Top,
                "bottom" => DefinedViewportProjection.Bottom,
                "front" => DefinedViewportProjection.Front,
                "back" => DefinedViewportProjection.Back,
                "left" => DefinedViewportProjection.Left,
                "right" => DefinedViewportProjection.Right,
                "perspective" => DefinedViewportProjection.Perspective,
                _ => null,
            };
            if (proj == null || activeView == null) return false;

            var viewport = activeView.ActiveViewport;
            var saved = new ViewportInfo(viewport);
            var savedTarget = viewport.CameraTarget;
            try
            {
                // Apply Rhino's SetProjection with updateConstructionPlane=false so standard views
                // resolve camera projection without clobbering the active viewport's CPlane.
                viewport.SetProjection(proj.Value, null, false);
                vp = new ViewportInfo(viewport);
                return true;
            }
            finally
            {
                var viewId = activeView.RuntimeSerialNumber.ToString(CultureInfo.InvariantCulture);
                var docSn = activeView.Document?.RuntimeSerialNumber ?? 0u;
                if (!NativeViewportBridge.TryApplyViewportInfoNoHistory(docSn, viewId, saved, savedTarget, out _))
                {
                    viewport.SetViewProjection(saved, false);
                    viewport.SetCameraTarget(savedTarget, false);
                }
            }
        }

        private static void ReconcileFrustumAspect(ViewportInfo vp, int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            double targetAspect = width / (double)height;
            vp.FrustumAspect = targetAspect;
        }

        private static string ComputeProjectionFingerprint(
            ViewportInfo vp,
            string viewName,
            int width,
            int height,
            IReadOnlyList<Triangle2F> triangles,
            IReadOnlyList<IReadOnlyList<Point2F>> polygons,
            string? appliedCameraHash)
        {
            var sb = new StringBuilder();
            sb.Append(viewName)
              .Append('|').Append(appliedCameraHash ?? string.Empty)
              .Append('|').Append(width).Append('x').Append(height)
              .Append('|').Append(vp.IsTwoPointPerspectiveProjection ? "two_point" : (vp.IsParallelProjection ? "parallel" : "perspective"))
              .Append('|').Append(vp.CameraLocation.ToString())
              .Append('|').Append(vp.CameraDirection.ToString())
              .Append('|').Append(vp.CameraUp.ToString())
              .Append('|').Append(vp.FrustumLeft.ToString("R", CultureInfo.InvariantCulture))
              .Append(',').Append(vp.FrustumRight.ToString("R", CultureInfo.InvariantCulture))
              .Append(',').Append(vp.FrustumBottom.ToString("R", CultureInfo.InvariantCulture))
              .Append(',').Append(vp.FrustumTop.ToString("R", CultureInfo.InvariantCulture))
              .Append(',').Append(vp.FrustumNear.ToString("R", CultureInfo.InvariantCulture))
              .Append(',').Append(vp.FrustumFar.ToString("R", CultureInfo.InvariantCulture))
              .Append('\n');

            foreach (var t in triangles)
            {
                sb.Append("T:")
                  .Append(t.A.X.ToString("F2", CultureInfo.InvariantCulture)).Append(',').Append(t.A.Y.ToString("F2", CultureInfo.InvariantCulture)).Append(';')
                  .Append(t.B.X.ToString("F2", CultureInfo.InvariantCulture)).Append(',').Append(t.B.Y.ToString("F2", CultureInfo.InvariantCulture)).Append(';')
                  .Append(t.C.X.ToString("F2", CultureInfo.InvariantCulture)).Append(',').Append(t.C.Y.ToString("F2", CultureInfo.InvariantCulture)).Append('\n');
            }
            foreach (var p in polygons)
            {
                sb.Append("P:");
                foreach (var pt in p)
                    sb.Append(pt.X.ToString("F2", CultureInfo.InvariantCulture)).Append(',').Append(pt.Y.ToString("F2", CultureInfo.InvariantCulture)).Append(';');
                sb.Append('\n');
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static void AppendMeshTriangles(
            Mesh mesh,
            Transform worldToScreen,
            ViewportInfo vp,
            List<Triangle2F> outTris)
        {
            if (mesh.Faces.Count == 0 || mesh.Vertices.Count == 0)
                return;

            var camLoc = vp.CameraLocation;
            var camDir = vp.CameraDirection;
            if (!camDir.Unitize()) return;
            var (nearDist, farDist) = ResolveClipRange(vp);

            for (int i = 0; i < mesh.Faces.Count; i++)
            {
                var f = mesh.Faces[i];
                var a = (Point3d)mesh.Vertices[f.A];
                var b = (Point3d)mesh.Vertices[f.B];
                var c = (Point3d)mesh.Vertices[f.C];

                ProjectClippedTriangle(a, b, c, camLoc, camDir, nearDist, farDist, worldToScreen, outTris);

                if (f.IsQuad)
                {
                    var d = (Point3d)mesh.Vertices[f.D];
                    ProjectClippedTriangle(a, c, d, camLoc, camDir, nearDist, farDist, worldToScreen, outTris);
                }
            }
        }

        private static (double NearDist, double FarDist) ResolveClipRange(ViewportInfo vp)
        {
            double near = vp.FrustumNear;
            double far = vp.FrustumFar;
            if (!(far > near))
                return (vp.IsPerspectiveProjection ? 1e-3 : -1e9, 1e9);

            if (vp.IsPerspectiveProjection && near < 1e-3)
                near = 1e-3;
            return (near, far);
        }

        internal static void ProjectClippedTriangle(
            Point3d a,
            Point3d b,
            Point3d c,
            Point3d camLoc,
            Vector3d camDir,
            double nearDist,
            Transform worldToScreen,
            List<Triangle2F> outTris)
            => ProjectClippedTriangle(a, b, c, camLoc, camDir, nearDist, double.PositiveInfinity, worldToScreen, outTris);

        internal static void ProjectClippedTriangle(
            Point3d a,
            Point3d b,
            Point3d c,
            Point3d camLoc,
            Vector3d camDir,
            double nearDist,
            double farDist,
            Transform worldToScreen,
            List<Triangle2F> outTris)
        {
            var clipped = ClipPolygonAgainstNearFarPlanes(new[] { a, b, c }, camLoc, camDir, nearDist, farDist);
            if (clipped.Count < 3)
                return;

            var screenPts = new List<Point2F>(clipped.Count);
            foreach (var p in clipped)
            {
                var sp = worldToScreen * p;
                if (!sp.IsValid) return;
                screenPts.Add(new Point2F((float)sp.X, (float)sp.Y));
            }

            // Fan-triangulate the clipped convex polygon.
            for (int i = 1; i + 1 < screenPts.Count; i++)
                outTris.Add(new Triangle2F(screenPts[0], screenPts[i], screenPts[i + 1]));
        }

        internal static List<Point3d> ClipPolygonAgainstNearPlane(
            IReadOnlyList<Point3d> vertices,
            Point3d camLoc,
            Vector3d unitCamDir,
            double nearDist)
            => ClipPolygonAgainstHalfSpace(vertices, p => (p - camLoc) * unitCamDir - nearDist);

        internal static List<Point3d> ClipPolygonAgainstNearFarPlanes(
            IReadOnlyList<Point3d> vertices,
            Point3d camLoc,
            Vector3d unitCamDir,
            double nearDist,
            double farDist)
        {
            var nearClipped = ClipPolygonAgainstHalfSpace(vertices, p => (p - camLoc) * unitCamDir - nearDist);
            if (nearClipped.Count < 3 || !double.IsFinite(farDist))
                return nearClipped;

            return ClipPolygonAgainstHalfSpace(nearClipped, p => farDist - ((p - camLoc) * unitCamDir));
        }

        private static List<Point3d> ClipPolygonAgainstHalfSpace(
            IReadOnlyList<Point3d> vertices,
            Func<Point3d, double> signedDistance)
        {
            var output = new List<Point3d>(vertices.Count + 1);
            if (vertices.Count == 0) return output;

            var prev = vertices[vertices.Count - 1];
            double prevDist = signedDistance(prev);

            for (int i = 0; i < vertices.Count; i++)
            {
                var curr = vertices[i];
                double currDist = signedDistance(curr);

                bool currIn = currDist >= 0.0;
                bool prevIn = prevDist >= 0.0;

                if (currIn != prevIn)
                {
                    double t = prevDist / (prevDist - currDist);
                    output.Add(prev + t * (curr - prev));
                }

                if (currIn)
                    output.Add(curr);

                prev = curr;
                prevDist = currDist;
            }

            return output;
        }

        private static void AppendClosedCurvePolygon(
            Curve curve,
            Transform worldToScreen,
            ViewportInfo vp,
            List<IReadOnlyList<Point2F>> outPolys)
        {
            if (!curve.IsClosed)
                return;

            var poly = curve.ToPolyline(0, 0, 0.1, 0.0, 0.0, 0.0, 0.0, 0.0, true);
            if (poly == null || !poly.TryGetPolyline(out var pl) || pl.Count < 3)
                return;

            var camLoc = vp.CameraLocation;
            var camDir = vp.CameraDirection;
            if (!camDir.Unitize()) return;
            var (nearDist, farDist) = ResolveClipRange(vp);

            var worldPts = new List<Point3d>(pl.Count);
            for (int i = 0; i < pl.Count; i++)
                worldPts.Add(pl[i]);

            var clipped = ClipPolygonAgainstNearFarPlanes(worldPts, camLoc, camDir, nearDist, farDist);
            if (clipped.Count < 3)
                return;

            var pts = new List<Point2F>(clipped.Count);
            foreach (var pt in clipped)
            {
                var s = worldToScreen * pt;
                if (s.IsValid)
                    pts.Add(new Point2F((float)s.X, (float)s.Y));
            }

            if (pts.Count >= 3)
                outPolys.Add(pts);
        }
    }
}
