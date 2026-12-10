using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Rook.GhMedia.Tokens
{
    /// <summary>
    /// Computes deterministic, key-order-invariant SHA-256 recipe hashes
    /// for Grasshopper media nodes so identical upstream parameters hit cache
    /// instead of re-spending quota.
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
            sb.Append("op=").Append(nodeOp.Trim()).Append('\n');

            if (parameters != null)
            {
                foreach (var key in parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    sb.Append(key).Append('=').Append(FormatValue(parameters[key])).Append('\n');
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
                        // Deliberately omit ArtifactId so materializing an upstream token
                        // does not invalidate downstream recipe hashes. External GUID-only
                        // tokens already embed their artifact_id in RecipeHash.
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

        private static string FormatValue(object? value)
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
    }
}
