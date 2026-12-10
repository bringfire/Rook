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
        /// Computes the legacy origin/main recipe hash format so parentless cached prompt
        /// generations produced prior to Wave 2A still hit cache and migrate seamlessly.
        /// </summary>
        public static string ComputeLegacyV1(
            string nodeOp,
            IReadOnlyDictionary<string, object?> parameters,
            IEnumerable<MediaToken?>? upstreamTokens = null)
        {
            if (string.IsNullOrWhiteSpace(nodeOp))
                throw new ArgumentException("Node op must be non-empty.", nameof(nodeOp));

            var sb = new StringBuilder();
            sb.Append("op=").Append(nodeOp.Trim()).Append('\n');

            if (parameters != null)
            {
                foreach (var key in parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    sb.Append(key).Append('=').Append(FormatLegacyV1Value(parameters[key])).Append('\n');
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
                        sb.Append("<null>");
                    }
                    else
                    {
                        sb.Append(token.Kind)
                          .Append('|')
                          .Append(token.RecipeHash)
                          .Append('|')
                          .Append(token.Role);
                    }
                    sb.Append('\n');
                }
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string FormatLegacyV1Value(object? value)
        {
            return value switch
            {
                null => "<null>",
                string s => s,
                bool b => b ? "true" : "false",
                int i => i.ToString(CultureInfo.InvariantCulture),
                long l => l.ToString(CultureInfo.InvariantCulture),
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                float f => f.ToString("R", CultureInfo.InvariantCulture),
                decimal m => m.ToString(CultureInfo.InvariantCulture),
                Guid g => g.ToString("D"),
                IEnumerable<string> seq => "[" + string.Join(",", seq) + "]",
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
            };
        }

        public static string ComputeParentSignature(IEnumerable<(Guid? ArtifactId, string? Role)> resolvedInputs)
        {
            if (resolvedInputs == null)
                return string.Empty;

            return string.Join("|", resolvedInputs.Select(x =>
            {
                var idPart = x.ArtifactId is { } g && g != Guid.Empty ? g.ToString("D") : "planned";
                var rolePart = string.IsNullOrWhiteSpace(x.Role) ? "image" : x.Role!.Trim();
                return $"{idPart}:{rolePart}";
            }));
        }

        public static string ComputeMaterializedCacheKey(string plannedRecipeHash, string parentSignature)
        {
            if (string.IsNullOrWhiteSpace(plannedRecipeHash))
                throw new ArgumentException("Planned recipe hash must be non-empty.", nameof(plannedRecipeHash));

            var bytes = Encoding.UTF8.GetBytes($"mat_v1|{plannedRecipeHash}|{parentSignature ?? string.Empty}");
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }

        private static long RoundHalfToEvenInt64(double x)
        {
            double fl = Math.Floor(x);
            double frac = x - fl;
            long i = (long)fl;
            if (frac > 0.5 || (frac == 0.5 && (i & 1L) != 0))
                i++;
            return i;
        }

        /// <summary>
        /// Formats a finite floating-point scalar into the canonical 7-significant-digit
        /// scientific representation using locale-independent round-half-to-even shared
        /// identically across GH, C#, and C++.
        /// Normalizes sub-threshold noise (&lt; 1e-12) and -0.0 to positive 0.0.
        /// </summary>
        public static string FormatCanonicalDouble(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentException("Camera numeric value must be finite.", nameof(value));

            if (Math.Abs(value) < 1e-12 || value == 0.0)
                return "0.000000e+00";

            bool neg = value < 0.0;
            double a = Math.Abs(value);
            int exp = (int)Math.Floor(Math.Log10(a));
            long mant = RoundHalfToEvenInt64(a * Math.Pow(10.0, 6 - exp));
            if (mant >= 10000000L)
            {
                exp++;
                mant = 1000000L;
            }
            else if (mant < 1000000L)
            {
                exp--;
                mant = RoundHalfToEvenInt64(a * Math.Pow(10.0, 6 - exp));
                if (mant >= 10000000L)
                {
                    exp++;
                    mant = 1000000L;
                }
            }

            long lead = mant / 1000000L;
            long frac = mant % 1000000L;
            int absExp = Math.Abs(exp);
            var sb = new StringBuilder(16);
            if (neg) sb.Append('-');
            sb.Append((char)('0' + lead)).Append('.');
            long div = 100000L;
            for (int i = 0; i < 6; i++)
            {
                sb.Append((char)('0' + ((frac / div) % 10L)));
                div /= 10L;
            }
            sb.Append('e').Append(exp >= 0 ? '+' : '-');
            if (absExp < 10)
                sb.Append('0').Append((char)('0' + absExp));
            else
                sb.Append(absExp.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>
        /// Quantizes a scalar through <see cref="FormatCanonicalDouble"/> so the rendered
        /// spec matches the canonical camera fingerprint bit-for-bit.
        /// </summary>
        public static double QuantizeCanonicalDouble(double value)
            => double.Parse(FormatCanonicalDouble(value), NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>
        /// Computes the cross-language SHA-256 optical fingerprint over a camera's projection,
        /// orthonormalized direction/up axes, location, and clip-plane-invariant frustum tangents
        /// (or orthographic world extents for parallel projection).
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

            var normProj = projection.Trim().ToLowerInvariant();
            double fl, fr, fb, ft;
            if (normProj == "parallel")
            {
                fl = left;
                fr = right;
                fb = bottom;
                ft = top;
            }
            else
            {
                if (!double.IsFinite(near) || !(near > 0.0))
                    throw new ArgumentOutOfRangeException(nameof(near), near, "Perspective frustum near plane must be finite and positive.");
                fl = left / near;
                fr = right / near;
                fb = bottom / near;
                ft = top / near;
            }

            _ = far;

            var canonical = string.Create(CultureInfo.InvariantCulture,
                $"cam_v2|{normProj}|" +
                $"{FormatCanonicalDouble(lx)},{FormatCanonicalDouble(ly)},{FormatCanonicalDouble(lz)}|" +
                $"{FormatCanonicalDouble(udx)},{FormatCanonicalDouble(udy)},{FormatCanonicalDouble(udz)}|" +
                $"{FormatCanonicalDouble(uux)},{FormatCanonicalDouble(uuy)},{FormatCanonicalDouble(uuz)}|" +
                $"{FormatCanonicalDouble(fl)},{FormatCanonicalDouble(fr)},{FormatCanonicalDouble(fb)},{FormatCanonicalDouble(ft)}");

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
