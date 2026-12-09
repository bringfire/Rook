using System;
using System.Collections.Generic;
using System.Diagnostics;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadUiSyncService
    {
        private static readonly TimeSpan UiSyncTimeout = TimeSpan.FromMilliseconds(10000);
        private static readonly TimeSpan UiSyncExecutionBudget = TimeSpan.FromMilliseconds(8500);
        private readonly AutoCadApiDispatcher dispatcher;

        public AutoCadUiSyncService(AutoCadApiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public CadApiResponse SelectEntities(CadSelectEntitiesRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteSelectEntities(request, stopwatch, UiSyncExecutionBudget),
                    UiSyncTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out updating AutoCAD selection: {ex.Message}",
                    503);
            }
        }

        public CadApiResponse ClearSelection(CadClearSelectionRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteClearSelection(request, stopwatch, UiSyncExecutionBudget),
                    UiSyncTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out clearing AutoCAD selection: {ex.Message}",
                    503);
            }
        }

        public CadApiResponse Zoom(CadZoomRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteZoom(request, stopwatch, UiSyncExecutionBudget),
                    UiSyncTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out zooming AutoCAD view: {ex.Message}",
                    503);
            }
        }

        private static CadApiResponse ExecuteSelectEntities(
            CadSelectEntitiesRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error,
                requireActive: true))
            {
                return error!;
            }

            if (!AutoCadDocumentResolver.EnsureAutoCadIdle(out var busyError))
            {
                return busyError!;
            }

            CheckExecutionBudget(stopwatch, budget);

            var db = doc!.Database;
            var ed = doc.Editor;
            var seenIds = new HashSet<ObjectId>();
            var resolvedIds = new List<ObjectId>(request.Handles.Count);
            var resolvedHandles = new List<string>(request.Handles.Count);
            var unresolvedHandles = new List<string>();

            using (doc.LockDocument())
            {
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var handleIndex = 0;
                    foreach (var handle in request.Handles)
                    {
                        if ((handleIndex++ & 31) == 0)
                        {
                            CheckExecutionBudget(stopwatch, budget);
                        }

                        if (AutoCadDocumentResolver.TryResolveHostEntityId(db, handle, out var id) &&
                            tr.GetObject(id, OpenMode.ForRead) is Entity entity &&
                            !entity.IsErased &&
                            entity.OwnerId == db.CurrentSpaceId)
                        {
                            if (seenIds.Add(id))
                            {
                                resolvedIds.Add(id);
                                resolvedHandles.Add(handle);
                            }
                        }
                        else
                        {
                            unresolvedHandles.Add(handle);
                        }
                    }

                    tr.Commit();
                }

                if (resolvedIds.Count == 0)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.EntityNotFound,
                        "None of the supplied handles resolved to active current-space host entities.",
                        404);
                }

                CadBoundingBox? zoomBounds = null;
                if (request.Zoom)
                {
                    zoomBounds = ComputeEntitiesBounds(db, resolvedIds, stopwatch, budget);
                }

                CheckExecutionBudget(stopwatch, budget);
                ed.SetImpliedSelection(resolvedIds.ToArray());

                if (request.Zoom && zoomBounds != null)
                {
                    ApplyZoomToBounds(doc, zoomBounds, request.PaddingFactor);
                }

                ed.UpdateScreen();

                return CadApiResponse.Ok(new CadSelectEntitiesResponse
                {
                    Document = docSummary!,
                    SelectedCount = resolvedIds.Count,
                    ResolvedHandles = resolvedHandles,
                    UnresolvedHandles = unresolvedHandles,
                    Zoomed = request.Zoom && zoomBounds != null,
                    ZoomBounds = zoomBounds,
                    ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
            }
        }

        private static CadApiResponse ExecuteClearSelection(
            CadClearSelectionRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error,
                requireActive: true))
            {
                return error!;
            }

            if (!AutoCadDocumentResolver.EnsureAutoCadIdle(out var busyError))
            {
                return busyError!;
            }

            CheckExecutionBudget(stopwatch, budget);

            using (doc!.LockDocument())
            {
                CheckExecutionBudget(stopwatch, budget);
                doc.Editor.SetImpliedSelection(Array.Empty<ObjectId>());
                doc.Editor.UpdateScreen();
            }

            return CadApiResponse.Ok(new CadClearSelectionResponse
            {
                Document = docSummary!,
                Cleared = true,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        private static CadApiResponse ExecuteZoom(
            CadZoomRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error,
                requireActive: true))
            {
                return error!;
            }

            if (!AutoCadDocumentResolver.EnsureAutoCadIdle(out var busyError))
            {
                return busyError!;
            }

            CheckExecutionBudget(stopwatch, budget);

            var db = doc!.Database;
            var activeLayout = LayoutManager.Current.CurrentLayout ?? "Model";

            using (doc.LockDocument())
            {
                CadBoundingBox? bounds;
                switch (request.Mode)
                {
                    case "bounds":
                        bounds = new CadBoundingBox { Min = request.Min!, Max = request.Max! };
                        break;
                    case "entities":
                    {
                        var seenIds = new HashSet<ObjectId>();
                        var ids = new List<ObjectId>(request.Handles!.Count);
                        using (var tr = db.TransactionManager.StartTransaction())
                        {
                            var handleIndex = 0;
                            foreach (var handle in request.Handles!)
                            {
                                if ((handleIndex++ & 31) == 0)
                                {
                                    CheckExecutionBudget(stopwatch, budget);
                                }

                                if (AutoCadDocumentResolver.TryResolveHostEntityId(db, handle, out var id) &&
                                    tr.GetObject(id, OpenMode.ForRead) is Entity entity &&
                                    !entity.IsErased &&
                                    entity.OwnerId == db.CurrentSpaceId &&
                                    seenIds.Add(id))
                                {
                                    ids.Add(id);
                                }
                            }

                            tr.Commit();
                        }

                        if (ids.Count == 0)
                        {
                            return CadApiResponse.Fail(
                                CadErrorCode.EntityNotFound,
                                "None of the supplied handles resolved to active current-space host entities for zoom.",
                                404);
                        }

                        bounds = ComputeEntitiesBounds(db, ids, stopwatch, budget);
                        if (bounds == null)
                        {
                            return CadApiResponse.Fail(
                                CadErrorCode.EntityNotFound,
                                "Resolved entities have no finite geometric extents.",
                                404);
                        }

                        break;
                    }
                    case "extents":
                    default:
                        bounds = ComputeActiveSpaceExtents(db, stopwatch, budget);
                        if (bounds == null)
                        {
                            return CadApiResponse.Fail(
                                CadErrorCode.NoActiveDocument,
                                "No finite extents found in the active space.",
                                404);
                        }

                        break;
                }

                CheckExecutionBudget(stopwatch, budget);
                ApplyZoomToBounds(doc, bounds, request.PaddingFactor);
                doc.Editor.UpdateScreen();

                return CadApiResponse.Ok(new CadZoomResponse
                {
                    Document = docSummary!,
                    Mode = request.Mode,
                    Bounds = bounds,
                    ActiveLayout = activeLayout,
                    ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
            }
        }

        private static CadBoundingBox? ComputeEntitiesBounds(
            Database db,
            IReadOnlyList<ObjectId> ids,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            var hasBounds = false;
            var min = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var max = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };

            using var tr = db.TransactionManager.StartTransaction();
            var itemIndex = 0;
            foreach (var id in ids)
            {
                if ((itemIndex++ & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (id.IsNull || id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Entity entity)
                {
                    continue;
                }

                try
                {
                    var ext = entity.Bounds;
                    if (!ext.HasValue)
                    {
                        continue;
                    }

                    hasBounds = true;
                    AccumulatePoint(min, max, ext.Value.MinPoint);
                    AccumulatePoint(min, max, ext.Value.MaxPoint);
                }
                catch
                {
                    // Skip entities without finite extents.
                }
            }

            tr.Commit();
            return hasBounds ? new CadBoundingBox { Min = min, Max = max } : null;
        }

        private static CadBoundingBox? ComputeActiveSpaceExtents(
            Database db,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            var hasBounds = false;
            var min = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var max = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };

            using var tr = db.TransactionManager.StartTransaction();
            var spaceId = db.CurrentSpaceId;
            if (!spaceId.IsNull && tr.GetObject(spaceId, OpenMode.ForRead) is BlockTableRecord btr)
            {
                var itemIndex = 0;
                foreach (ObjectId id in btr)
                {
                    if ((itemIndex++ & 31) == 0)
                    {
                        CheckExecutionBudget(stopwatch, budget);
                    }

                    if (id.IsNull || id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Entity entity)
                    {
                        continue;
                    }

                    try
                    {
                        var ext = entity.Bounds;
                        if (!ext.HasValue)
                        {
                            continue;
                        }

                        hasBounds = true;
                        AccumulatePoint(min, max, ext.Value.MinPoint);
                        AccumulatePoint(min, max, ext.Value.MaxPoint);
                    }
                    catch
                    {
                        // Ignore entities without bounds.
                    }
                }
            }

            tr.Commit();
            if (hasBounds)
            {
                return new CadBoundingBox { Min = min, Max = max };
            }

            // Fallback to cached extents for the matching space only (never use model Extmin/Extmax for paper space).
            var isModelSpace = db.CurrentSpaceId == SymbolUtilityServices.GetBlockModelSpaceId(db);
            var extMin = isModelSpace ? db.Extmin : db.Pextmin;
            var extMax = isModelSpace ? db.Extmax : db.Pextmax;
            if (extMin.X <= extMax.X && extMin.Y <= extMax.Y && extMin.Z <= extMax.Z &&
                extMin.X > -1e19 && extMax.X < 1e19)
            {
                return new CadBoundingBox
                {
                    Min = new[] { extMin.X, extMin.Y, extMin.Z },
                    Max = new[] { extMax.X, extMax.Y, extMax.Z },
                };
            }

            return null;
        }

        private static void AccumulatePoint(double[] min, double[] max, Point3d pt)
        {
            if (pt.X < min[0]) min[0] = pt.X;
            if (pt.Y < min[1]) min[1] = pt.Y;
            if (pt.Z < min[2]) min[2] = pt.Z;
            if (pt.X > max[0]) max[0] = pt.X;
            if (pt.Y > max[1]) max[1] = pt.Y;
            if (pt.Z > max[2]) max[2] = pt.Z;
        }

        private static void ApplyZoomToBounds(
            Autodesk.AutoCAD.ApplicationServices.Document doc,
            CadBoundingBox bounds,
            double paddingFactor)
        {
            using var view = doc.Editor.GetCurrentView();
            var target = new[] { view.Target.X, view.Target.Y, view.Target.Z };
            var dir = new[] { view.ViewDirection.X, view.ViewDirection.Y, view.ViewDirection.Z };

            if (view.PerspectiveEnabled)
            {
                var (newTarget, newDir, width, height) = ComputePerspectiveZoom(
                    bounds.Min,
                    bounds.Max,
                    dir,
                    view.ViewTwist,
                    view.LensLength,
                    view.Width,
                    view.Height,
                    paddingFactor);

                view.Target = new Point3d(newTarget[0], newTarget[1], newTarget[2]);
                view.ViewDirection = new Vector3d(newDir[0], newDir[1], newDir[2]);
                view.CenterPoint = Point2d.Origin;
                view.Width = width;
                view.Height = height;
                doc.Editor.SetCurrentView(view);
                return;
            }

            var (centerX, centerY, orthoWidth, orthoHeight) = ComputeDcsZoomBox(
                bounds.Min,
                bounds.Max,
                target,
                dir,
                view.ViewTwist,
                view.Width,
                view.Height,
                paddingFactor);

            view.CenterPoint = new Point2d(centerX, centerY);
            view.Width = orthoWidth;
            view.Height = orthoHeight;
            doc.Editor.SetCurrentView(view);
        }

        internal static (double CenterX, double CenterY, double Width, double Height) ComputeDcsZoomBox(
            double[] min,
            double[] max,
            double[] target,
            double[] viewDirection,
            double viewTwistRadians,
            double currentViewWidth,
            double currentViewHeight,
            double paddingFactor)
        {
            BuildViewBasis(viewDirection, viewTwistRadians, out var dx, out var dy, out _);

            var minU = double.PositiveInfinity;
            var maxU = double.NegativeInfinity;
            var minV = double.PositiveInfinity;
            var maxV = double.NegativeInfinity;

            for (var xi = 0; xi < 2; xi++)
            {
                var wx = (xi == 0 ? min[0] : max[0]) - target[0];
                for (var yi = 0; yi < 2; yi++)
                {
                    var wy = (yi == 0 ? min[1] : max[1]) - target[1];
                    for (var zi = 0; zi < 2; zi++)
                    {
                        var wz = (zi == 0 ? min[2] : max[2]) - target[2];
                        var u = wx * dx[0] + wy * dx[1] + wz * dx[2];
                        var v = wx * dy[0] + wy * dy[1] + wz * dy[2];
                        if (u < minU) minU = u;
                        if (u > maxU) maxU = u;
                        if (v < minV) minV = v;
                        if (v > maxV) maxV = v;
                    }
                }
            }

            var (spanU, spanV) = AdjustSpansToAspect(
                maxU - minU,
                maxV - minV,
                currentViewWidth,
                currentViewHeight,
                paddingFactor);

            return ((minU + maxU) * 0.5, (minV + maxV) * 0.5, spanU, spanV);
        }

        internal static (double[] Target, double[] ViewDirection, double Width, double Height) ComputePerspectiveZoom(
            double[] min,
            double[] max,
            double[] viewDirection,
            double viewTwistRadians,
            double lensLengthMm,
            double currentViewWidth,
            double currentViewHeight,
            double paddingFactor)
        {
            var center = new[]
            {
                (min[0] + max[0]) * 0.5,
                (min[1] + max[1]) * 0.5,
                (min[2] + max[2]) * 0.5,
            };

            BuildViewBasis(viewDirection, viewTwistRadians, out var dx, out var dy, out var dz);

            var maxAbsU = 0.0;
            var maxAbsV = 0.0;
            var maxW = 0.0;

            for (var xi = 0; xi < 2; xi++)
            {
                var wx = (xi == 0 ? min[0] : max[0]) - center[0];
                for (var yi = 0; yi < 2; yi++)
                {
                    var wy = (yi == 0 ? min[1] : max[1]) - center[1];
                    for (var zi = 0; zi < 2; zi++)
                    {
                        var wz = (zi == 0 ? min[2] : max[2]) - center[2];
                        var u = Math.Abs(wx * dx[0] + wy * dx[1] + wz * dx[2]);
                        var v = Math.Abs(wx * dy[0] + wy * dy[1] + wz * dy[2]);
                        var w = Math.Abs(wx * dz[0] + wy * dz[1] + wz * dz[2]);
                        if (u > maxAbsU) maxAbsU = u;
                        if (v > maxAbsV) maxAbsV = v;
                        if (w > maxW) maxW = w;
                    }
                }
            }

            var (spanU, spanV) = AdjustSpansToAspect(
                maxAbsU * 2.0,
                maxAbsV * 2.0,
                currentViewWidth,
                currentViewHeight,
                paddingFactor);

            // AutoCAD 35mm-equivalent vertical FOV: half-sensor height 12 mm / lens length.
            var safeLens = Math.Max(lensLengthMm, 1.0);
            var halfFovTanV = 12.0 / safeLens;
            var dist = Math.Max(maxW + (spanV * 0.5) / halfFovTanV, maxW + 1e-3);

            return (
                center,
                new[] { dz[0] * dist, dz[1] * dist, dz[2] * dist },
                spanU,
                spanV);
        }

        private static void BuildViewBasis(
            double[] viewDirection,
            double viewTwistRadians,
            out double[] dx,
            out double[] dy,
            out double[] dz)
        {
            const double ArbAxisBound = 1.0 / 64.0;
            dz = Normalize3(viewDirection, 0.0, 0.0, 1.0);
            var upGuess = (Math.Abs(dz[0]) < ArbAxisBound && Math.Abs(dz[1]) < ArbAxisBound)
                ? new[] { 0.0, 1.0, 0.0 }
                : new[] { 0.0, 0.0, 1.0 };
            dx = Normalize3(Cross(upGuess, dz), 1.0, 0.0, 0.0);
            dy = Normalize3(Cross(dz, dx), 0.0, 1.0, 0.0);

            if (Math.Abs(viewTwistRadians) > 1e-12)
            {
                var cos = Math.Cos(-viewTwistRadians);
                var sin = Math.Sin(-viewTwistRadians);
                var rx = new[] { dx[0] * cos + dy[0] * sin, dx[1] * cos + dy[1] * sin, dx[2] * cos + dy[2] * sin };
                var ry = new[] { -dx[0] * sin + dy[0] * cos, -dx[1] * sin + dy[1] * cos, -dx[2] * sin + dy[2] * cos };
                dx = rx;
                dy = ry;
            }
        }

        private static (double SpanU, double SpanV) AdjustSpansToAspect(
            double rawSpanU,
            double rawSpanV,
            double currentViewWidth,
            double currentViewHeight,
            double paddingFactor)
        {
            var pad = paddingFactor >= 1.0 ? paddingFactor : 1.0;
            var spanU = Math.Max(rawSpanU * pad, 1e-3);
            var spanV = Math.Max(rawSpanV * pad, 1e-3);
            var aspect = currentViewHeight > 1e-9 && currentViewWidth > 1e-9
                ? currentViewWidth / currentViewHeight
                : 1.0;

            if (spanU / spanV < aspect)
            {
                spanU = spanV * aspect;
            }
            else
            {
                spanV = spanU / aspect;
            }

            return (spanU, spanV);
        }

        private static double[] Cross(double[] a, double[] b)
        {
            return new[]
            {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0],
            };
        }

        private static double[] Normalize3(double[] v, double fx, double fy, double fz)
        {
            var len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            if (len < 1e-12)
            {
                return new[] { fx, fy, fz };
            }

            return new[] { v[0] / len, v[1] / len, v[2] / len };
        }
        private static void CheckExecutionBudget(Stopwatch stopwatch, TimeSpan budget)
        {
            if (stopwatch.Elapsed >= budget)
            {
                throw new TimeoutException("AutoCAD UI sync operation exceeded execution budget.");
            }
        }
    }
}
