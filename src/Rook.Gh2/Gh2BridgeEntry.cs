using System;
using System.Text.Json;

namespace Rook.Gh2
{
    /// <summary>
    /// Isolated .NET 8 entry point reflected by Rook.InternalBridge.NativeGh2BridgeLoader.
    /// Zero references to Rook.csproj; registered directly against RookNative's optional GH2 ABI v1.
    /// </summary>
    public static class Gh2BridgeEntry
    {
        private static readonly object InitSync = new();
        private static Gh2PolicyGuard? _policy;
        private static Gh2OperationRegistry? _ops;
        private static Gh2RuntimeService? _runtime;
        private static Gh2Handlers? _handlers;

        private static Gh2Handlers EnsureHandlers()
        {
            lock (InitSync)
            {
                if (_handlers != null)
                {
                    return _handlers;
                }

                _policy = new Gh2PolicyGuard();
                _ops = new Gh2OperationRegistry();
                _runtime = new Gh2RuntimeService(_policy);
                _handlers = new Gh2Handlers(_policy, _runtime, _ops);
                return _handlers;
            }
        }

        public static string Dispatch(string requestJson, int maxResponseBytes, out int statusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(requestJson) ? "{}" : requestJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    var bad = Gh2Responses.Error(400, "invalid_request_json", "Request body must be a JSON object.", "Pass a JSON object.");
                    statusCode = bad.StatusCode;
                    return bad.ResponseJson;
                }

                var handlers = EnsureHandlers();
                var result = handlers.Handle(doc.RootElement, maxResponseBytes);
                statusCode = result.StatusCode;
                return result.ResponseJson;
            }
            catch (JsonException jex)
            {
                var err = Gh2Responses.Error(400, "invalid_request_json", $"Malformed request JSON: {jex.Message}", "Pass valid JSON.");
                statusCode = err.StatusCode;
                return err.ResponseJson;
            }
            catch (Exception ex)
            {
                var err = Gh2Responses.Error(500, "internal_error", $"Unhandled GH2 bridge exception: {ex.Message}", "Call gh2_status to inspect state.");
                statusCode = err.StatusCode;
                return err.ResponseJson;
            }
        }

        public static void Shutdown()
        {
            Gh2OperationRegistry? ops;
            lock (InitSync)
            {
                ops = _ops;
                _handlers = null;
                _runtime = null;
                _ops = null;
                _policy = null;
            }

            ops?.Shutdown();
        }
    }
}
