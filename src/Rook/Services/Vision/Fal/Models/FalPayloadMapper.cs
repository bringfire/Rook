using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;

namespace Rook.Services.Vision.Fal.Models
{
    /// <summary>Finite JSON mapping only. No transport, media resolution, or downloads.</summary>
    public sealed class FalPayloadMapper
    {
        public JsonObject BuildPayload(FalNormalizedRequest request, IReadOnlyList<FalPreparedMedia> media)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (media == null) throw new ArgumentNullException(nameof(media));
            if (media.Any(m => m == null) || media.Count != request.Media.Count
                || request.Media.Any(i => media.Count(m => m.Role == i.Role && m.Ordinal == i.Ordinal) != 1))
                throw new ArgumentException("Prepared media must match every normalized role and ordinal exactly once.", nameof(media));
            var payload = new JsonObject();
            var fields = request.EffectiveRequestFields; var options = request.EffectiveOptions;
            foreach (var field in request.Binding.Fields)
            {
                var source = field.Scope == "request" ? fields : options;
                if (!source.TryGetPropertyValue(field.Key, out var value)) continue;
                JsonNode? mapped = value?.DeepClone();
                if (field.Payload.Conversion == "integer_to_string")
                    mapped = JsonValue.Create(decimal.Parse(value!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture).ToString("0", CultureInfo.InvariantCulture));
                else if (field.Payload.Conversion == "enum_lookup") mapped = field.Payload.Lookup![value!.GetValue<string>()]!.DeepClone();
                Write(payload, field.Payload.Pointer, mapped);
            }
            foreach (var group in request.Binding.Media.GroupBy(d => d.Payload.Pointer, StringComparer.Ordinal))
            {
                var definitions = group.ToArray();
                if (definitions.Length == 1)
                {
                    var definition = definitions[0];
                    var items = media.Where(m => m.Role == definition.Role).OrderBy(m => m.Ordinal).ToArray();
                    if (items.Length == 0) continue;
                    JsonNode value = definition.Payload.Conversion == "ordered_array"
                        ? new JsonArray(items.Select(m => (JsonNode?)JsonValue.Create(m.TransportValue)).ToArray())
                        : JsonValue.Create(items.Single().TransportValue)!;
                    Write(payload, group.Key, value);
                }
                else
                {
                    // Compiler ensures shared media pointers only combine primary_image and reference_image ordered_array roles.
                    var combined = definitions
                        .OrderBy(d => d.Role == "primary_image" ? 0 : 1)
                        .SelectMany(d => media.Where(m => m.Role == d.Role).OrderBy(m => m.Ordinal))
                        .ToArray();
                    if (combined.Length == 0) continue;
                    Write(payload, group.Key, new JsonArray(combined.Select(m => (JsonNode?)JsonValue.Create(m.TransportValue)).ToArray()));
                }
            }
            foreach (var constant in request.Binding.Constants) Write(payload, constant.Pointer, constant.Value);
            return payload;
        }

        public ProviderResultOutcome MapResult(FalOperationBinding binding, JsonObject response)
        {
            if (binding == null) throw new ArgumentNullException(nameof(binding));
            if (response == null) throw new ArgumentNullException(nameof(response));
            var result = binding.Result;
            if (result.CollectionPointer == null)
            {
                if (!TryExtractUrl(Read(response, result.UrlPointer), out var url, out var urlError))
                    return Failed(urlError!);
                if (!TryReadMime(result.MimeFamily, result.MimePointer != null ? Read(response, result.MimePointer) : null, out var mime, out var mimeError))
                    return Failed(mimeError!);
                var role = result.MimeFamily == "image" ? ImageMediaRoles.Image : result.MimeFamily;
                var artifact = new ResultArtifact(role, new RemoteArtifactBody(url!), mime, new Dictionary<string, JsonNode>());
                return new SuccessResultOutcome(new ProviderResultEnvelope(new[] { artifact }, new Dictionary<string, JsonNode>()));
            }

            if (!(Read(response, result.CollectionPointer) is JsonArray array)
                || array.Count < result.MinCardinality
                || array.Count > result.MaxCardinality)
            {
                string expected = result.MinCardinality == result.MaxCardinality
                    ? result.MinCardinality.ToString()
                    : $"{result.MinCardinality} to {result.MaxCardinality}";
                return Failed($"The declared result collection must contain {expected} output(s).");
            }

            string itemPrefix = result.CollectionPointer + "/0";
            string urlSubpath = result.UrlPointer.Length > itemPrefix.Length
                ? result.UrlPointer.Substring(itemPrefix.Length)
                : string.Empty;
            bool itemRelativeMime = result.MimePointer != null
                && (string.Equals(result.MimePointer, itemPrefix, StringComparison.Ordinal)
                    || result.MimePointer.StartsWith(itemPrefix + "/", StringComparison.Ordinal));
            string? mimeSubpath = itemRelativeMime
                ? (result.MimePointer!.Length > itemPrefix.Length ? result.MimePointer.Substring(itemPrefix.Length) : string.Empty)
                : null;
            JsonNode? rootMimeNode = !itemRelativeMime && result.MimePointer != null ? Read(response, result.MimePointer) : null;

            var artifacts = new List<ResultArtifact>(array.Count);
            for (int i = 0; i < array.Count; i++)
            {
                JsonNode? item = array[i];
                if (item == null) return Failed("Result collection element cannot be null.");
                JsonNode? urlNode = urlSubpath.Length == 0 ? item : Read(item, urlSubpath);
                if (!TryExtractUrl(urlNode, out var itemUrl, out var urlError))
                    return Failed(urlError!);

                JsonNode? mimeNode = itemRelativeMime
                    ? (mimeSubpath!.Length == 0 ? item : Read(item, mimeSubpath))
                    : rootMimeNode;
                if (!TryReadMime(result.MimeFamily, mimeNode, out var itemMime, out var mimeError))
                    return Failed(mimeError!);

                string role = i == 0
                    ? (result.MimeFamily == "image" ? ImageMediaRoles.Image : result.MimeFamily)
                    : $"layer_{i}";
                artifacts.Add(new ResultArtifact(role, new RemoteArtifactBody(itemUrl!), itemMime, new Dictionary<string, JsonNode>()));
            }

            return new SuccessResultOutcome(new ProviderResultEnvelope(artifacts, new Dictionary<string, JsonNode>()));
        }

        private static bool TryExtractUrl(JsonNode? node, out Uri? url, out string? error)
        {
            url = null;
            if (!(node is JsonValue value) || value.GetValueKind() != JsonValueKind.String
                || !Uri.TryCreate(value.GetValue<string>(), UriKind.Absolute, out var parsed)
                || !IsAllowedFalResultUrl(parsed))
            {
                error = "The result must contain an allowed HTTPS fal artifact URL without credentials.";
                return false;
            }
            url = parsed;
            error = null;
            return true;
        }

        internal static bool IsAllowedFalResultUrl(Uri url)
        {
            if (url == null || !url.IsAbsoluteUri) return false;
            if (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (!url.IsDefaultPort || url.UserInfo.Length != 0 || url.IsLoopback) return false;
            if (System.Net.IPAddress.TryParse(url.Host, out _)) return false;
            if (string.Equals(url.Host, "fal.media", StringComparison.OrdinalIgnoreCase)
                || url.Host.EndsWith(".fal.media", StringComparison.OrdinalIgnoreCase))
                return true;
            return string.Equals(url.Host, "storage.googleapis.com", StringComparison.OrdinalIgnoreCase)
                && url.AbsolutePath.StartsWith("/falserverless/", StringComparison.Ordinal);
        }

        private static bool TryReadMime(string family, JsonNode? mimeNode, out string? mime, out string? error)
        {
            mime = null;
            error = null;
            if (mimeNode == null) return true;
            if (!(mimeNode is JsonValue mimeValue) || mimeValue.GetValueKind() != JsonValueKind.String)
            {
                error = "Result MIME must be a string when present.";
                return false;
            }
            var raw = mimeValue.GetValue<string>();
            var normalized = raw.Split(';')[0].Trim().ToLowerInvariant();
            if (normalized.Length == 0) return true;
            if (!AllowedMime(family, normalized))
            {
                error = "Result MIME does not match the declared artifact family.";
                return false;
            }
            mime = normalized;
            return true;
        }

        private static bool AllowedMime(string family, string mime)
        {
            string normalized = mime.Split(';')[0].Trim().ToLowerInvariant();
            return family == "image" ? new[] { "image/png", "image/jpeg", "image/webp", "image/gif" }.Contains(normalized)
                : new[] { "video/mp4", "video/webm", "video/quicktime" }.Contains(normalized);
        }
        private static ProviderResultOutcome Failed(string message)
            => new FailedResultOutcome(new GenerationError(GenerationErrorCode.ExecutionFailed, message, false));

        private static string[] Segments(string pointer) => pointer.Substring(1).Split('/').Select(s => s.Replace("~1", "/").Replace("~0", "~")).ToArray();
        private static void Write(JsonObject root, string pointer, JsonNode? value)
        {
            var segments = Segments(pointer); JsonObject current = root;
            foreach (string segment in segments.Take(segments.Length - 1))
            {
                if (current[segment] == null) current.Add(segment, new JsonObject());
                current = current[segment]!.AsObject();
            }
            current.Add(segments.Last(), value);
        }
        private static JsonNode? Read(JsonNode root, string pointer)
        {
            JsonNode? current = root;
            foreach (string segment in Segments(pointer))
            {
                if (current is JsonObject obj) current = obj[segment];
                else if (current is JsonArray array && segment == "0" && array.Count == 1) current = array[0];
                else return null;
            }
            return current;
        }
    }
}
