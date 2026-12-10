using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Rook.GhMedia.Tokens
{
    /// <summary>
    /// Computes deterministic, key-order-invariant SHA-256 recipe hashes
    /// and canonical cross-language camera hashes for Grasshopper media nodes.
    /// </summary>
    public static class RecipeHasher
    {
        public static string Compute(
            string nodeOp,
            IReadOnlyDictionary<string, object?> parameters,
            IEnumerable<MediaToken?>? upstreamTokens = null)
        {
            if (string.IsNullOrWhiteSpace(nodeOp))
                throw new ArgumentException("Node op must be non-empty.", nameof(nodeOp));

            var sb = new StringBuilder();
            sb.Append("op=").Append(FormatValue(nodeOp.Trim())).Append('\n');

            if (parameters != null)
            {
                foreach (var key in parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    sb.Append(FormatValue(key)).Append('=').Append(FormatValue(parameters[key])).Append('\n');
                }
            }

            if (upstreamTokens != null)
            {
                int idx = 0;
                foreach (var token in upstreamTokens)
                {
                    sb.Append("upstream[").Append(idx++).Append("]=");
                    if (token == null)
                    {
                        sb.Append("null");
                    }
                    else
                    {
                        // Deliberately omit ArtifactId so materializing an upstream token
                        // does not invalidate downstream recipe hashes. External GUID-only
                        // tokens already embed their artifact_id in RecipeHash.
                        sb.Append("tok:")
                          .Append(FormatValue(token.Kind.ToString()))
                          .Append('|')
                          .Append(FormatValue(token.RecipeHash))
                          .Append('|')
                          .Append(FormatValue(token.Role));
                    }
                    sb.Append('\n');
                }
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Formats a finite floating-point scalar into the canonical 7-significant-digit
        /// scientific representation shared identically across GH, C#, and C++.
        /// Normalizes sub-threshold noise (&lt; 1e-12) and -0.0 to positive 0.0.
        /// </summary>
        public static string FormatCanonicalDouble(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentException("Camera numeric value must be finite.", nameof(value));

            if (Math.Abs(value) < 1e-12)
                return "0.000000e+00";

            if (value == 0.0)
                value = 0.0;

            return value.ToString("0.000000e+00", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Quantizes a scalar through <see cref="FormatCanonicalDouble"/> so the rendered
        /// spec matches the canonical camera fingerprint bit-for-bit.
        /// </summary>
        public static double QuantizeCanonicalDouble(double value)
            => double.Parse(FormatCanonicalDouble(value), NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>
        /// Computes the cross-language SHA-256 fingerprint over a camera's projection,
        /// orthonormalized direction/up axes, location, and 6 frustum extents.
        /// </summary>
        public static string ComputeAppliedCameraHash(
            string projection,
            double lx, double ly, double lz,
            double dx, double dy, double dz,
            double ux, double uy, double uz,
            double left, double right, double bottom, double top, double near, double far)
        {
            if (string.IsNullOrWhiteSpace(projection))
                throw new ArgumentException("Projection must be non-empty.", nameof(projection));

            var (udx, udy, udz) = NormalizeRequiredVector(dx, dy, dz, "direction");
            var (uux, uuy, uuz) = NormalizeRequiredVector(ux, uy, uz, "up");

            var canonical = string.Create(CultureInfo.InvariantCulture,
                $"cam_v1|{projection.Trim().ToLowerInvariant()}|" +
                $"{FormatCanonicalDouble(lx)},{FormatCanonicalDouble(ly)},{FormatCanonicalDouble(lz)}|" +
                $"{FormatCanonicalDouble(udx)},{FormatCanonicalDouble(udy)},{FormatCanonicalDouble(udz)}|" +
                $"{FormatCanonicalDouble(uux)},{FormatCanonicalDouble(uuy)},{FormatCanonicalDouble(uuz)}|" +
                $"{FormatCanonicalDouble(left)},{FormatCanonicalDouble(right)},{FormatCanonicalDouble(bottom)}," +
                $"{FormatCanonicalDouble(top)},{FormatCanonicalDouble(near)},{FormatCanonicalDouble(far)}");

            var bytes = Encoding.UTF8.GetBytes(canonical);
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static (double X, double Y, double Z) NormalizeRequiredVector(double x, double y, double z, string name)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                throw new ArgumentException($"Camera {name} must contain finite coordinates.", name);

            var len = Math.Sqrt(x * x + y * y + z * z);
            if (len <= 1e-12)
                throw new ArgumentException($"Camera {name} must be non-zero.", name);

            return (x / len, y / len, z / len);
        }

        private static string FormatValue(object? value)
        {
            switch (value)
            {
                case null:
                    return "null";
                case string s:
                    return $"str:{Encoding.UTF8.GetByteCount(s)}:{s}";
                case bool b:
                    return b ? "bool:1" : "bool:0";
                case int i:
                    return $"num:{i.ToString(CultureInfo.InvariantCulture)}";
                case long l:
                    return $"num:{l.ToString(CultureInfo.InvariantCulture)}";
                case decimal m:
                    return $"num:{m.ToString(CultureInfo.InvariantCulture)}";
                case double d:
                    if (!double.IsFinite(d))
                        throw new ArgumentException("RecipeHasher parameters cannot contain NaN or Infinity.");
                    if (d == 0.0) d = 0.0;
                    return $"num:{d.ToString("G17", CultureInfo.InvariantCulture)}";
                case float f:
                    if (!float.IsFinite(f))
                        throw new ArgumentException("RecipeHasher parameters cannot contain NaN or Infinity.");
                    if (f == 0.0f) f = 0.0f;
                    return $"num:{f.ToString("G9", CultureInfo.InvariantCulture)}";
                case Guid g:
                    return $"guid:{g:D}";
                case CameraToken cam:
                    return $"cam:{cam.Hash}";
                case IEnumerable seq:
                {
                    var items = new List<string>();
                    foreach (var item in seq)
                        items.Add(FormatValue(item));
                    return $"arr:{items.Count}:[{string.Join("|", items)}]";
                }
                default:
                {
                    var str = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                    return $"str:{Encoding.UTF8.GetByteCount(str)}:{str}";
                }
            }
        }
    }
}
