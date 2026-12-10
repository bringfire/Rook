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

namespace Rook.GhMedia.Masking
{
    public sealed record ProjectedMaskGeometry(
        IReadOnlyList<Triangle2F> Triangles,
        IReadOnlyList<IReadOnlyList<Point2F>> Polygons,
        string GeometryFingerprint,
        string ViewName);

    /// <summary>
    /// Projects unbaked Grasshopper geometry and/or Rhino document objects
    /// through the resolved Rhino viewport (with near-plane clipping and
    /// frustum-aspect reconciliation) into 2D pixel space.
    /// </summary>
    public static class RhinoCameraProjector
    {
        public static ProjectedMaskGeometry Project(
            IReadOnlyList<GeometryBase> ghGeometries,
            IReadOnlyList<string> layerNames,
            IReadOnlyList<string> objectIds,
            string? viewName,
            int targetWidth,
            int targetHeight)
        {
            var doc = RhinoDoc.ActiveDoc
                ?? throw new InvalidOperationException("No active Rhino document.");

            targetWidth = Math.Clamp(targetWidth, 100, 4000);
            targetHeight = Math.Clamp(targetHeight, 100, 4000);

            var (vp, resolvedViewName) = ResolveViewportInfo(doc, viewName);
            ReconcileFrustumAspect(vp, targetWidth, targetHeight);
            vp.ScreenPort = new Rectangle(0, 0, targetWidth, targetHeight);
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

            var fp = ComputeProjectionFingerprint(vp, resolvedViewName, targetWidth, targetHeight, triangles, polygons);
            return new ProjectedMaskGeometry(triangles, polygons, fp, resolvedViewName);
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
                viewport.SetViewProjection(saved, true);
                viewport.SetCameraLocations(saved.TargetPoint, saved.CameraLocation);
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
            IReadOnlyList<IReadOnlyList<Point2F>> polygons)
        {
            var sb = new StringBuilder();
            sb.Append(viewName)
              .Append('|').Append(width).Append('x').Append(height)
              .Append('|').Append(vp.IsPerspectiveProjection)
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
            double nearDist = vp.IsPerspectiveProjection ? Math.Max(1e-3, vp.FrustumNear) : -1e9;

            for (int i = 0; i < mesh.Faces.Count; i++)
            {
                var f = mesh.Faces[i];
                var a = (Point3d)mesh.Vertices[f.A];
                var b = (Point3d)mesh.Vertices[f.B];
                var c = (Point3d)mesh.Vertices[f.C];

                ProjectClippedTriangle(a, b, c, camLoc, camDir, nearDist, worldToScreen, outTris);

                if (f.IsQuad)
                {
                    var d = (Point3d)mesh.Vertices[f.D];
                    ProjectClippedTriangle(a, c, d, camLoc, camDir, nearDist, worldToScreen, outTris);
                }
            }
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
        {
            var clipped = ClipPolygonAgainstNearPlane(new[] { a, b, c }, camLoc, camDir, nearDist);
            if (clipped.Count < 3)
                return;

            var screenPts = new List<Point2F>(clipped.Count);
            foreach (var p in clipped)
            {
                var sp = worldToScreen * p;
                if (!sp.IsValid) return;
                screenPts.Add(new Point2F((float)sp.X, (float)sp.Y));
            }

            // Fan-triangulate the clipped convex polygon (3 or 4 vertices -> 1 or 2 triangles).
            for (int i = 1; i + 1 < screenPts.Count; i++)
                outTris.Add(new Triangle2F(screenPts[0], screenPts[i], screenPts[i + 1]));
        }

        internal static List<Point3d> ClipPolygonAgainstNearPlane(
            IReadOnlyList<Point3d> vertices,
            Point3d camLoc,
            Vector3d unitCamDir,
            double nearDist)
        {
            var output = new List<Point3d>(vertices.Count + 1);
            if (vertices.Count == 0) return output;

            double Dist(Point3d p) => (p - camLoc) * unitCamDir - nearDist;

            var prev = vertices[vertices.Count - 1];
            double prevDist = Dist(prev);

            for (int i = 0; i < vertices.Count; i++)
            {
                var curr = vertices[i];
                double currDist = Dist(curr);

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
            double nearDist = vp.IsPerspectiveProjection ? Math.Max(1e-3, vp.FrustumNear) : -1e9;

            var worldPts = new List<Point3d>(pl.Count);
            for (int i = 0; i < pl.Count; i++)
                worldPts.Add(pl[i]);

            var clipped = ClipPolygonAgainstNearPlane(worldPts, camLoc, camDir, nearDist);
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
