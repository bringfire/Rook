using System;
using Autodesk.Revit.DB;

namespace RookBim.Revit
{
    /// <summary>
    /// Serializes read-only coordinate frame, units, bounds, location, and
    /// IFC_GUID metadata from live Revit elements and documents in meters.
    /// </summary>
    internal static class RevitDocumentSpatialSerializer
    {
        private const double FeetToMeters = 0.3048;

        public static object? SerializeCoordinates(Document document)
        {
            if (document == null)
            {
                return null;
            }

            object? projectLocation = null;
            try
            {
                var activeLocation = document.ActiveProjectLocation;
                if (activeLocation != null)
                {
                    var totalTransform = activeLocation.GetTotalTransform();
                    var position = activeLocation.GetProjectPosition(XYZ.Zero);
                    projectLocation = new
                    {
                        originMeters = PointMeters(totalTransform.Origin),
                        basisX = VectorArray(totalTransform.BasisX),
                        basisY = VectorArray(totalTransform.BasisY),
                        basisZ = VectorArray(totalTransform.BasisZ),
                        eastWestMeters = RoundMeters(position.EastWest * FeetToMeters),
                        northSouthMeters = RoundMeters(position.NorthSouth * FeetToMeters),
                        elevationMeters = RoundMeters(position.Elevation * FeetToMeters),
                        angleRadians = RoundFinite(position.Angle),
                    };
                }
            }
            catch
            {
                projectLocation = null;
            }

            return new
            {
                projectLocation,
                projectBasePoint = TrySerializeBasePoint(() => BasePoint.GetProjectBasePoint(document)),
                surveyPoint = TrySerializeBasePoint(() => BasePoint.GetSurveyPoint(document)),
            };
        }

        public static object SerializeUnits(Document document)
        {
            string? displayLengthUnit = null;
            string? displayLengthTypeId = null;

            if (document != null)
            {
                try
                {
                    var unitTypeId = document.GetUnits()?.GetFormatOptions(SpecTypeId.Length)?.GetUnitTypeId();
                    if (unitTypeId != null)
                    {
                        displayLengthTypeId = string.IsNullOrWhiteSpace(unitTypeId.TypeId) ? null : unitTypeId.TypeId;
                        displayLengthUnit = SafeLabelForUnit(unitTypeId) ?? displayLengthTypeId;
                    }
                }
                catch
                {
                    displayLengthUnit = null;
                    displayLengthTypeId = null;
                }
            }

            return new
            {
                internalLengthUnit = "feet",
                displayLengthUnit,
                displayLengthTypeId,
            };
        }

        public static object? SerializeBoundingBoxMeters(Element element)
        {
            if (element == null)
            {
                return null;
            }

            try
            {
                var bbox = element.get_BoundingBox(null);
                if (bbox == null)
                {
                    return null;
                }

                var minX = RoundMeters(bbox.Min.X * FeetToMeters);
                var minY = RoundMeters(bbox.Min.Y * FeetToMeters);
                var minZ = RoundMeters(bbox.Min.Z * FeetToMeters);
                var maxX = RoundMeters(bbox.Max.X * FeetToMeters);
                var maxY = RoundMeters(bbox.Max.Y * FeetToMeters);
                var maxZ = RoundMeters(bbox.Max.Z * FeetToMeters);
                if (minX == null || minY == null || minZ == null ||
                    maxX == null || maxY == null || maxZ == null)
                {
                    return null;
                }

                return new
                {
                    minX = minX.Value,
                    minY = minY.Value,
                    minZ = minZ.Value,
                    maxX = maxX.Value,
                    maxY = maxY.Value,
                    maxZ = maxZ.Value,
                };
            }
            catch
            {
                return null;
            }
        }

        public static double[]? SerializeLocationPointMeters(Element element)
        {
            try
            {
                if (element?.Location is not LocationPoint locationPoint || locationPoint.Point == null)
                {
                    return null;
                }

                return PointMeters(locationPoint.Point);
            }
            catch
            {
                return null;
            }
        }

        public static object? SerializeLocationCurveMeters(Element element)
        {
            if (element?.Location is not LocationCurve locationCurve)
            {
                return null;
            }

            try
            {
                var curve = locationCurve.Curve;
                if (curve == null || !curve.IsBound)
                {
                    return null;
                }

                var start = PointMeters(curve.GetEndPoint(0));
                var end = PointMeters(curve.GetEndPoint(1));
                if (start == null || end == null)
                {
                    return null;
                }

                return new { start, end };
            }
            catch
            {
                return null;
            }
        }

        public static string? ExtractIfcGuid(Element element)
        {
            if (element == null)
            {
                return null;
            }

            try
            {
                var value = element.get_Parameter(BuiltInParameter.IFC_GUID)?.AsString();
                return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
            }
            catch
            {
                return null;
            }
        }

        private static object? TrySerializeBasePoint(Func<BasePoint?> getter)
        {
            try
            {
                var basePoint = getter();
                if (basePoint == null)
                {
                    return null;
                }

                return new
                {
                    positionMeters = PointMeters(basePoint.Position),
                    sharedPositionMeters = PointMeters(basePoint.SharedPosition),
                };
            }
            catch
            {
                return null;
            }
        }

        private static string? SafeLabelForUnit(ForgeTypeId unitTypeId)
        {
            try
            {
                var label = LabelUtils.GetLabelForUnit(unitTypeId);
                return string.IsNullOrWhiteSpace(label) ? null : label;
            }
            catch
            {
                return null;
            }
        }

        private static double[]? PointMeters(XYZ? point)
        {
            if (point == null)
            {
                return null;
            }

            var x = RoundMeters(point.X * FeetToMeters);
            var y = RoundMeters(point.Y * FeetToMeters);
            var z = RoundMeters(point.Z * FeetToMeters);
            return x == null || y == null || z == null ? null : new[] { x.Value, y.Value, z.Value };
        }

        private static double[]? VectorArray(XYZ? vector)
        {
            if (vector == null)
            {
                return null;
            }

            var x = RoundFinite(vector.X);
            var y = RoundFinite(vector.Y);
            var z = RoundFinite(vector.Z);
            return x == null || y == null || z == null ? null : new[] { x.Value, y.Value, z.Value };
        }

        private static double? RoundMeters(double value) => RoundFinite(value);

        private static double? RoundFinite(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return null;
            }

            return Math.Round(value, 6);
        }
    }
}
