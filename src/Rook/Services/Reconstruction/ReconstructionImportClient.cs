using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.Services.Reconstruction
{
    public sealed record ReconstructionImportRequest(
        Guid PackageId,
        string? TargetLayer = null,
        string? AssetRole = null,
        string? ImportMode = null,
        double? TargetSize = null,
        string? SizeAxis = null,
        string? UpAxisFix = null,
        string? Grounding = null,
        Guid? ImportId = null,
        IReadOnlyList<string>? RepairImportedIds = null,
        string? ImportModeApplied = null,
        string? JobId = null,
        string? Path = null,
        string? SourcePath = null,
        JsonNode? AppliedTransform = null,
        JsonNode? Warnings = null);

    /// <summary>
    /// Managed adapter over the native reconstruction import route. The native
    /// importer stays authoritative; this only loops a request back to it so the
    /// in-process WebView tab (Pattern A, no network) can trigger an import.
    /// </summary>
    public interface IReconstructionImportClient
    {
        Task<NativeImportOutcome> ImportAsync(Guid packageId, CancellationToken cancellationToken);
        Task<NativeImportOutcome> ImportAsync(ReconstructionImportRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Either the unwrapped native <c>data</c> object (success) or a structured failure.
    /// The native route returns its own <c>{success,data}</c> envelope; the client unwraps
    /// it once so callers see <c>asset_role</c>/<c>imported_ids</c> at the top level.
    /// </summary>
    public sealed record NativeImportOutcome(JsonObject? Data, ReconstructionFailure? Failure)
    {
        public bool Success => Failure is null;

        public static NativeImportOutcome Ok(JsonObject data) => new(data, null);
        public static NativeImportOutcome Fail(ReconstructionFailure failure) => new(null, failure);
    }

    /// <summary>
    /// Loopback adapter to the native <c>/reconstruction/2d-to-3d/import</c> route. Discovers
    /// this Rhino's native endpoint (loopback-only, see <see cref="NativeEndpointResolver"/>),
    /// POSTs typed <see cref="ReconstructionImportRequest"/> fields (including a pre-allocated
    /// <c>import_id</c>) to the fixed route with redirects disabled, and unwraps the native
    /// <c>{success,data}</c> envelope ONCE.
    /// </summary>
    public sealed class NativeReconstructionImportClient : IReconstructionImportClient
    {
        private const string ImportPath = "/reconstruction/2d-to-3d/import";

        /// <summary>
        /// The native server accepts only local Rook clients: every request must carry
        /// this header (a browser cannot add it without a CORS grant the native server
        /// never gives). Keep in sync with kRookClientHeader in RookServer.cpp and
        /// NATIVE_CLIENT_HEADER in the Python bridge.
        /// </summary>
        internal const string NativeClientHeader = "X-Rook-Client";
        internal const string NativeClientHeaderValue = "rook-companion";

        private readonly HttpClient _http;
        private readonly INativeEndpointResolver _resolver;

        public NativeReconstructionImportClient(HttpClient http, INativeEndpointResolver resolver)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        }

        public static HttpClient CreateDefaultHttpClient()
            => new(new HttpClientHandler { AllowAutoRedirect = false });

        public Task<NativeImportOutcome> ImportAsync(Guid packageId, CancellationToken cancellationToken)
            => ImportAsync(new ReconstructionImportRequest(packageId), cancellationToken);

        public async Task<NativeImportOutcome> ImportAsync(
            ReconstructionImportRequest requestArgs,
            CancellationToken cancellationToken)
        {
            if (requestArgs is null) throw new ArgumentNullException(nameof(requestArgs));

            var port = _resolver.ResolveNativePort();
            if (port is not > 0)
                return NativeImportOutcome.Fail(Failure("native_unavailable",
                    "The Rook native plugin endpoint could not be found for this Rhino instance."));

            var effectiveImportId = requestArgs.ImportId is { } id && id != Guid.Empty
                ? id
                : Guid.NewGuid();

            // Always the fixed loopback route; the resolver guarantees a local endpoint, so the
            // host is hardcoded 127.0.0.1 and only the discovered port varies. No arbitrary URL.
            var url = $"http://127.0.0.1:{port}{ImportPath}";
            var bodyObj = new JsonObject
            {
                ["package_id"] = requestArgs.PackageId.ToString("D"),
                ["import_id"] = effectiveImportId.ToString("D"),
            };
            if (!string.IsNullOrWhiteSpace(requestArgs.TargetLayer))
                bodyObj["targetLayer"] = requestArgs.TargetLayer;
            if (!string.IsNullOrWhiteSpace(requestArgs.AssetRole))
                bodyObj["assetRole"] = requestArgs.AssetRole;
            if (!string.IsNullOrWhiteSpace(requestArgs.ImportMode))
                bodyObj["import_mode"] = requestArgs.ImportMode;
            if (requestArgs.TargetSize.HasValue)
                bodyObj["target_size"] = requestArgs.TargetSize.Value;
            if (!string.IsNullOrWhiteSpace(requestArgs.SizeAxis))
                bodyObj["size_axis"] = requestArgs.SizeAxis;
            if (!string.IsNullOrWhiteSpace(requestArgs.UpAxisFix))
                bodyObj["up_axis_fix"] = requestArgs.UpAxisFix;
            if (!string.IsNullOrWhiteSpace(requestArgs.Grounding))
                bodyObj["grounding"] = requestArgs.Grounding;
            if (requestArgs.RepairImportedIds is { Count: > 0 } repairIds)
            {
                var arr = new JsonArray();
                foreach (var rid in repairIds)
                    arr.Add(rid);
                bodyObj["repair_imported_ids"] = arr;
                if (!string.IsNullOrWhiteSpace(requestArgs.ImportModeApplied))
                    bodyObj["import_mode_applied"] = requestArgs.ImportModeApplied;
                if (!string.IsNullOrWhiteSpace(requestArgs.JobId))
                    bodyObj["job_id"] = requestArgs.JobId;
                if (!string.IsNullOrWhiteSpace(requestArgs.Path))
                    bodyObj["path"] = requestArgs.Path;
                if (!string.IsNullOrWhiteSpace(requestArgs.SourcePath))
                    bodyObj["source_path"] = requestArgs.SourcePath;
                if (requestArgs.AppliedTransform is not null)
                    bodyObj["applied_transform"] = requestArgs.AppliedTransform.DeepClone();
                if (requestArgs.Warnings is not null)
                    bodyObj["warnings"] = requestArgs.Warnings.DeepClone();
            }

            var requestBody = bodyObj.ToJsonString();

            HttpResponseMessage response;
            try
            {
                using var content = new StringContent(requestBody, System.Text.Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                request.Headers.TryAddWithoutValidation(NativeClientHeader, NativeClientHeaderValue);
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
            {
                // POST was already dispatched to the loopback server; never blindly replay _-Import.
                return NativeImportOutcome.Fail(new ReconstructionFailure(
                    "import_indeterminate",
                    "The native import request lost connection after dispatch. Inspect the Rhino document before retrying.",
                    Retryable: false,
                    Field: null,
                    Details: new Dictionary<string, object?>
                    {
                        ["import_id"] = effectiveImportId.ToString("D"),
                        ["package_id"] = requestArgs.PackageId.ToString("D"),
                    }));
            }

            string payload;
            var statusCode = (int)response.StatusCode;
            using (response)
                payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (statusCode >= 300 && statusCode <= 399)
            {
                return NativeImportOutcome.Fail(new ReconstructionFailure(
                    "import_failed",
                    $"Native reconstruction import refused unexpected HTTP redirect ({statusCode}).",
                    Retryable: false,
                    Field: null,
                    Details: new Dictionary<string, object?>
                    {
                        ["import_id"] = effectiveImportId.ToString("D"),
                    }));
            }

            JsonObject? envelope;
            try { envelope = JsonNode.Parse(payload) as JsonObject; }
            catch (JsonException) { envelope = null; }
            if (envelope is null)
                return NativeImportOutcome.Fail(Failure("import_failed", "Native import returned an unreadable response."));

            var success = envelope.TryGetPropertyValue("success", out var s)
                && s is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            var data = envelope.TryGetPropertyValue("data", out var d) ? d as JsonObject : null;

            // One unwrap: return the inner data so callers see asset_role/imported_ids at the top.
            if (success && data is not null)
                return NativeImportOutcome.Ok((JsonObject)data.DeepClone());

            // Native failure envelope carries the full structured shape
            // ({code,message,retryable,field,details}). Preserve all of it — for
            // association_failed the details hold imported_ids/asset_role/association_error.
            return NativeImportOutcome.Fail(FailureFromNativeData(data));
        }

        private static ReconstructionFailure FailureFromNativeData(JsonObject? data)
        {
            var code = ReadString(data, "code") ?? "import_failed";
            var message = ReadString(data, "message") ?? "Native reconstruction import failed.";
            var retryable = ReadBool(data, "retryable") ?? (code == "native_unavailable");
            var field = ReadString(data, "field");
            var details = ToDetails(
                data is not null && data.TryGetPropertyValue("details", out var dn) ? dn as JsonObject : null);
            return new ReconstructionFailure(code, message, retryable, field, details);
        }

        private static IReadOnlyDictionary<string, object?> ToDetails(JsonObject? details)
        {
            var dict = new Dictionary<string, object?>();
            if (details is null) return dict;
            foreach (var kvp in details)
                dict[kvp.Key] = kvp.Value?.DeepClone();
            return dict;
        }

        private static string? ReadString(JsonObject? obj, string key)
            => obj is not null && obj.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var str)
                ? str
                : null;

        private static bool? ReadBool(JsonObject? obj, string key)
            => obj is not null && obj.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b)
                ? b
                : (bool?)null;

        private static ReconstructionFailure Failure(string code, string message)
            => new(code, message, Retryable: code == "native_unavailable", Field: null,
                   new Dictionary<string, object?>());
    }
}
