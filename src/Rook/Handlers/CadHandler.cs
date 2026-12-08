using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Rook.Cad;

namespace Rook.Handlers
{
    public sealed class CadHandler
    {
        private readonly Func<bool> rhinoInsideProvider;
        private readonly Func<bool> hostWriteAllowedProvider;
        private readonly Func<IRookCadRuntime> runtimeProvider;
        private readonly Action<CadDiagnosticContext> moduleActivator;

        public CadHandler()
            : this(
                () => Rhino.Runtime.HostUtils.RunningAsRhinoInside,
                () => CadWritePolicy.IsHostWriteAllowed(),
                () => RookCadRuntimeRegistry.Current,
                ctx => RookCadModuleLoader.TryActivate(ctx))
        {
        }

        internal CadHandler(
            Func<bool> rhinoInsideProvider,
            Func<bool>? hostWriteAllowedProvider = null,
            Func<IRookCadRuntime>? runtimeProvider = null,
            Action<CadDiagnosticContext>? moduleActivator = null)
        {
            this.rhinoInsideProvider = rhinoInsideProvider
                ?? throw new ArgumentNullException(nameof(rhinoInsideProvider));
            this.hostWriteAllowedProvider = hostWriteAllowedProvider
                ?? (() => CadWritePolicy.IsHostWriteAllowed());
            this.runtimeProvider = runtimeProvider
                ?? (() => RookCadRuntimeRegistry.Current);
            this.moduleActivator = moduleActivator
                ?? (ctx => RookCadModuleLoader.TryActivate(ctx));
        }

        internal static readonly IReadOnlyList<string> ExpectedCadOps = new[]
        {
            "status",
            "active_document",
            "xrefs",
            "query_entities",
            "entity_info",
            "capture",
            "select_entities",
            "clear_selection",
            "zoom",
        };

        internal static readonly IReadOnlyDictionary<string, CadOpClass> OpClassifications =
            new Dictionary<string, CadOpClass>(StringComparer.Ordinal)
            {
                ["status"] = CadOpClass.ReadOnly,
                ["active_document"] = CadOpClass.ReadOnly,
                ["xrefs"] = CadOpClass.ReadOnly,
                ["query_entities"] = CadOpClass.ReadOnly,
                ["entity_info"] = CadOpClass.ReadOnly,
                ["capture"] = CadOpClass.ReadOnly,
                ["select_entities"] = CadOpClass.UiSync,
                ["clear_selection"] = CadOpClass.UiSync,
                ["zoom"] = CadOpClass.UiSync,
            };

        private static readonly HashSet<string> ExpectedCadOpSet =
            new HashSet<string>(ExpectedCadOps, StringComparer.Ordinal);

        private static readonly HashSet<string> AllowedZoomModes =
            new HashSet<string>(StringComparer.Ordinal) { "extents", "entities", "bounds" };

        private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

        public ApiResponse Dispatch(string? body)
        {
            Dictionary<string, JsonElement> args;
            try
            {
                args = ParseObjectBody(body);
            }
            catch (ArgumentException ex)
            {
                return Fail(CadErrorCode.InvalidRequest, ex.Message, 400);
            }
            catch (JsonException ex)
            {
                return Fail(CadErrorCode.InvalidRequest, $"Invalid CAD request JSON: {ex.Message}", 400);
            }

            var op = GetRequiredOp(args);
            if (string.IsNullOrWhiteSpace(op))
            {
                return Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD request missing required 'op' discriminator.",
                    400);
            }

            if (!ExpectedCadOpSet.Contains(op!))
            {
                return Fail(
                    CadErrorCode.InvalidRequest,
                    $"Unknown CAD op '{op}'.",
                    400);
            }

            var opClass = OpClassifications[op!];
            return DispatchAccepted(op!, opClass, args);
        }

        internal ApiResponse DispatchWithMutationGateForTests(string op, bool isMutating)
        {
            var opClass = isMutating
                ? CadOpClass.HostMutation
                : (OpClassifications.TryGetValue(op, out var known) ? known : CadOpClass.ReadOnly);
            return DispatchAccepted(op, opClass, new Dictionary<string, JsonElement>(StringComparer.Ordinal));
        }

        private ApiResponse DispatchAccepted(
            string op,
            CadOpClass opClass,
            Dictionary<string, JsonElement> args)
        {
            if (opClass == CadOpClass.HostMutation && !hostWriteAllowedProvider())
            {
                return Fail(
                    CadErrorCode.HostReadOnly,
                    $"CAD operation '{op}' is blocked because host write policy is read_only. " +
                    $"Set {CadWritePolicy.AllowHostWritesEnvVar}=1 to allow host mutations.",
                    403);
            }

            var isRhinoInside = IsRunningAsRhinoInside();
            var diagnostics = new CadDiagnosticContext
            {
                Operation = op,
                ObservedRhinoInside = isRhinoInside,
            };

            if (string.Equals(op, "status", StringComparison.Ordinal) && !isRhinoInside)
            {
                if (TryValidateAndStripDocumentSerialNumber(args, out var snError))
                {
                    return snError!;
                }
                return DispatchStandaloneStatus();
            }

            try
            {
                if (TryValidateAndStripDocumentSerialNumber(args, out var snError))
                {
                    return snError!;
                }

                switch (op)
                {
                    case "status":
                        EnsureAllowedKeys(args, "op");
                        moduleActivator(diagnostics);
                        return DispatchStatus(runtimeProvider(), diagnostics);
                    case "active_document":
                        EnsureAllowedKeys(args, "op");
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().ActiveDocument(diagnostics));
                    case "xrefs":
                    {
                        var request = ParseXrefsRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().Xrefs(diagnostics, request));
                    }
                    case "query_entities":
                    {
                        var request = ParseQueryEntitiesRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().QueryEntities(diagnostics, request));
                    }
                    case "entity_info":
                    {
                        var request = ParseEntityInfoRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().EntityInfo(diagnostics, request));
                    }
                    case "capture":
                    {
                        var request = ParseCaptureRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().Capture(diagnostics, request));
                    }
                    case "select_entities":
                    {
                        var request = ParseSelectEntitiesRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().SelectEntities(diagnostics, request));
                    }
                    case "clear_selection":
                    {
                        var request = ParseClearSelectionRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().ClearSelection(diagnostics, request));
                    }
                    case "zoom":
                    {
                        var request = ParseZoomRequest(args);
                        moduleActivator(diagnostics);
                        return FromCadResponse(op, runtimeProvider().Zoom(diagnostics, request));
                    }
                    default:
                        return Fail(CadErrorCode.InvalidRequest, $"Unknown CAD op '{op}'.", 400);
                }
            }
            catch (ArgumentException ex)
            {
                return Fail(CadErrorCode.InvalidRequest, ex.Message, 400);
            }
            catch (Exception ex)
            {
                return Fail(
                    CadErrorCode.InternalError,
                    $"CAD dispatch failed: {ex.Message}",
                    500);
            }
        }

        private ApiResponse DispatchStatus(IRookCadRuntime runtime, CadDiagnosticContext diagnostics)
        {
            var status = runtime.Status(diagnostics);
            if (string.IsNullOrWhiteSpace(status.WritePolicy))
            {
                status.WritePolicy = CadWritePolicy.EffectiveMode(hostWriteAllowedProvider());
            }

            var diagnostic = BuildDiagnosticForReason(status.ReasonCode, "status");
            return new ApiResponse
            {
                Success = true,
                Data = JsonSerializer.SerializeToNode(status, JsonOptions),
                HttpStatus = 200,
                Diagnostic = diagnostic,
            };
        }

        private ApiResponse DispatchStandaloneStatus()
        {
            string processName;
            try
            {
                processName = Process.GetCurrentProcess().ProcessName;
            }
            catch
            {
                processName = "unknown";
            }

            var status = new CadStatusResponse
            {
                Available = false,
                ModuleState = "wrong_host",
                ModuleSource = "core",
                HostProcess = processName,
                ClrVersion = RuntimeInformation.FrameworkDescription,
                RhinoInside = false,
                WritePolicy = CadWritePolicy.EffectiveMode(hostWriteAllowedProvider()),
                Degraded = false,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                ReasonCode = "not_rhino_inside_autocad",
                Message = "RookCAD requires Rhino.Inside.AutoCAD host state.",
            };

            return new ApiResponse
            {
                Success = true,
                Data = JsonSerializer.SerializeToNode(status, JsonOptions),
                HttpStatus = 200,
                Diagnostic = BuildDiagnosticForReason("not_rhino_inside_autocad", "status"),
            };
        }

        private ApiResponse FromCadResponse(string op, CadApiResponse response)
        {
            if (response.Success)
            {
                return new ApiResponse
                {
                    Success = true,
                    Data = JsonSerializer.SerializeToNode(response.Data, JsonOptions),
                    HttpStatus = response.HttpStatus,
                };
            }

            var reasonCode = MapErrorCode(response.ErrorCode);
            return Fail(
                response.ErrorCode,
                response.Message ?? "CAD operation failed.",
                response.HttpStatus,
                response.Data,
                BuildDiagnosticForReason(reasonCode, op));
        }

        private ApiResponse Fail(
            CadErrorCode code,
            string message,
            int httpStatus,
            object? details = null,
            JsonObject? diagnostic = null)
        {
            var data = new JsonObject
            {
                ["errorCode"] = MapErrorCode(code),
                ["message"] = message,
            };

            if (details != null)
            {
                data["details"] = JsonSerializer.SerializeToNode(details, JsonOptions);
            }

            return new ApiResponse
            {
                Success = false,
                Data = data,
                HttpStatus = httpStatus,
                Diagnostic = diagnostic,
            };
        }

        private bool IsRunningAsRhinoInside()
        {
            try
            {
                return rhinoInsideProvider();
            }
            catch
            {
                return false;
            }
        }

        private static CadXrefsRequest ParseXrefsRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "documentKey", "includeGhosts", "includeInsertions", "limit", "offset", "maxInsertionsPerXref");

            var limit = GetOptionalInt(args, "limit", defaultValue: 200);
            if (limit < 1 || limit > 2000)
            {
                throw new ArgumentException("CAD xrefs 'limit' must be between 1 and 2000.");
            }

            var offset = GetOptionalInt(args, "offset", defaultValue: 0);
            if (offset < 0)
            {
                throw new ArgumentException("CAD xrefs 'offset' must be >= 0.");
            }

            var maxInsertions = GetOptionalInt(args, "maxInsertionsPerXref", defaultValue: 200);
            if (maxInsertions < 1 || maxInsertions > 2000)
            {
                throw new ArgumentException("CAD xrefs 'maxInsertionsPerXref' must be between 1 and 2000.");
            }

            return new CadXrefsRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                IncludeGhosts = GetOptionalBool(args, "includeGhosts", defaultValue: false),
                IncludeInsertions = GetOptionalBool(args, "includeInsertions", defaultValue: true),
                Limit = limit,
                Offset = offset,
                MaxInsertionsPerXref = maxInsertions,
            };
        }

        private static CadQueryEntitiesRequest ParseQueryEntitiesRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "documentKey",
                "types",
                "layers",
                "spaces",
                "includeXrefs",
                "xrefNames",
                "xdataApp",
                "xdataKey",
                "includeXdata",
                "includeGeometrySummary",
                "limit",
                "offset");

            var limit = GetOptionalInt(args, "limit", defaultValue: 200);
            if (limit < 1 || limit > 2000)
            {
                throw new ArgumentException("CAD query_entities 'limit' must be between 1 and 2000.");
            }

            var offset = GetOptionalInt(args, "offset", defaultValue: 0);
            if (offset < 0)
            {
                throw new ArgumentException("CAD query_entities 'offset' must be >= 0.");
            }

            var xdataApp = GetOptionalNonEmptyString(args, "xdataApp");
            var xdataKey = GetOptionalNonEmptyString(args, "xdataKey");
            var includeXdata = GetOptionalBool(args, "includeXdata", defaultValue: false);

            return new CadQueryEntitiesRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                Types = GetOptionalStringArray(args, "types"),
                Layers = GetOptionalStringArray(args, "layers"),
                Spaces = GetOptionalStringArray(args, "spaces"),
                IncludeXrefs = GetOptionalBool(args, "includeXrefs", defaultValue: true),
                XrefNames = GetOptionalStringArray(args, "xrefNames"),
                XdataApp = xdataApp,
                XdataKey = xdataKey,
                IncludeXdata = includeXdata || !string.IsNullOrEmpty(xdataApp) || !string.IsNullOrEmpty(xdataKey),
                IncludeGeometrySummary = GetOptionalBool(args, "includeGeometrySummary", defaultValue: true),
                Limit = limit,
                Offset = offset,
            };
        }

        private static CadEntityInfoRequest ParseEntityInfoRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "handle", "documentKey", "hostXrefName", "hostXrefHandle", "space");
            var handle = GetRequiredHexHandle(args, "handle");
            var hostXrefHandle = GetOptionalNonEmptyString(args, "hostXrefHandle");
            if (hostXrefHandle != null)
            {
                if (!IsValidHexHandleChain(hostXrefHandle))
                {
                    throw new ArgumentException(
                        "CAD 'hostXrefHandle' must be a valid hexadecimal handle or '>' chain (e.g. '1A' or '10>20').");
                }

                hostXrefHandle = NormalizeHexHandleChain(hostXrefHandle);
            }

            return new CadEntityInfoRequest
            {
                Handle = handle,
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                HostXrefName = GetOptionalNonEmptyString(args, "hostXrefName"),
                HostXrefHandle = hostXrefHandle,
                Space = GetOptionalNonEmptyString(args, "space"),
            };
        }

        private static CadCaptureRequest ParseCaptureRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "documentKey", "width", "height", "layout");
            var width = GetOptionalInt(args, "width", defaultValue: 1280);
            if (width < 64 || width > 3840)
            {
                throw new ArgumentException("CAD capture 'width' must be between 64 and 3840.");
            }

            var height = GetOptionalInt(args, "height", defaultValue: 720);
            if (height < 64 || height > 2160)
            {
                throw new ArgumentException("CAD capture 'height' must be between 64 and 2160.");
            }

            return new CadCaptureRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                Width = width,
                Height = height,
                Layout = GetOptionalNonEmptyString(args, "layout"),
            };
        }

        private static CadSelectEntitiesRequest ParseSelectEntitiesRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "documentKey", "handles", "zoom", "paddingFactor");
            var handles = GetRequiredHexHandleArray(args, "handles");
            if (handles.Count > 5000)
            {
                throw new ArgumentException("CAD select_entities accepts at most 5000 handles per call.");
            }

            var padding = GetOptionalDouble(args, "paddingFactor", defaultValue: 1.15);
            if (padding < 1.0 || padding > 3.0)
            {
                throw new ArgumentException("CAD 'paddingFactor' must be between 1.0 and 3.0.");
            }

            return new CadSelectEntitiesRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                Handles = handles,
                Zoom = GetOptionalBool(args, "zoom", defaultValue: false),
                PaddingFactor = padding,
            };
        }

        private static CadClearSelectionRequest ParseClearSelectionRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "documentKey");
            return new CadClearSelectionRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
            };
        }

        private static CadZoomRequest ParseZoomRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "documentKey", "mode", "handles", "min", "max", "paddingFactor");
            var rawMode = GetOptionalNonEmptyString(args, "mode") ?? "extents";
            var mode = rawMode.ToLowerInvariant();
            if (!AllowedZoomModes.Contains(mode))
            {
                throw new ArgumentException("CAD zoom 'mode' must be one of: extents, entities, bounds.");
            }

            var padding = GetOptionalDouble(args, "paddingFactor", defaultValue: 1.15);
            if (padding < 1.0 || padding > 3.0)
            {
                throw new ArgumentException("CAD 'paddingFactor' must be between 1.0 and 3.0.");
            }

            IReadOnlyList<string>? handles = null;
            double[]? min = null;
            double[]? max = null;

            if (string.Equals(mode, "entities", StringComparison.Ordinal))
            {
                handles = GetRequiredHexHandleArray(args, "handles");
                if (handles.Count > 5000)
                {
                    throw new ArgumentException("CAD zoom 'handles' accepts at most 5000 handles.");
                }
            }
            else if (args.ContainsKey("handles") && args["handles"].ValueKind != JsonValueKind.Null)
            {
                handles = GetOptionalHexHandleArray(args, "handles");
            }

            if (string.Equals(mode, "bounds", StringComparison.Ordinal))
            {
                min = GetRequiredVector3(args, "min");
                max = GetRequiredVector3(args, "max");
                var hasSpan = false;
                for (var i = 0; i < 3; i++)
                {
                    if (min[i] > max[i])
                    {
                        throw new ArgumentException($"CAD zoom 'min[{i}]' must be <= 'max[{i}]'.");
                    }

                    if (max[i] > min[i])
                    {
                        hasSpan = true;
                    }
                }

                if (!hasSpan)
                {
                    throw new ArgumentException("CAD zoom 'bounds' requires a non-degenerate box (at least one axis max > min).");
                }
            }

            return new CadZoomRequest
            {
                DocumentKey = GetOptionalNonEmptyString(args, "documentKey"),
                Mode = mode,
                Handles = handles,
                Min = min,
                Max = max,
                PaddingFactor = padding,
            };
        }

        private static Dictionary<string, JsonElement> ParseObjectBody(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            }

            using var document = JsonDocument.Parse(body!);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("CAD request body must be a JSON object.");
            }

            var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                args[property.Name] = property.Value.Clone();
            }

            return args;
        }

        private bool TryValidateAndStripDocumentSerialNumber(
            Dictionary<string, JsonElement> args,
            out ApiResponse? error)
        {
            error = null;
            if (!args.TryGetValue("documentSerialNumber", out var value))
            {
                return false;
            }

            args.Remove("documentSerialNumber");
            if (value.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            if (value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt64(out var serial) ||
                serial <= 0)
            {
                error = Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD property 'documentSerialNumber' must be a positive integer.",
                    400);
                return true;
            }

            return false;
        }

        private static void EnsureAllowedKeys(Dictionary<string, JsonElement> args, params string[] allowed)
        {
            var set = new HashSet<string>(allowed, StringComparer.Ordinal);
            foreach (var key in args.Keys)
            {
                if (!set.Contains(key))
                {
                    throw new ArgumentException($"Unexpected CAD request property '{key}'.");
                }
            }
        }

        private static string? GetRequiredOp(Dictionary<string, JsonElement> args)
        {
            if (!args.TryGetValue("op", out var value) || value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return value.GetString();
        }

        private static string? GetOptionalNonEmptyString(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"CAD property '{name}' must be a string.");
            }

            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException($"CAD property '{name}' must not be blank when provided.");
            }

            return text!.Trim();
        }

        private static bool GetOptionalBool(Dictionary<string, JsonElement> args, string name, bool defaultValue)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (value.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (value.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            throw new ArgumentException($"CAD property '{name}' must be a boolean.");
        }

        private static int GetOptionalInt(Dictionary<string, JsonElement> args, string name, int defaultValue)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
            {
                throw new ArgumentException($"CAD property '{name}' must be an integer.");
            }

            return parsed;
        }

        private static double GetOptionalDouble(Dictionary<string, JsonElement> args, string name, double defaultValue)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (value.ValueKind != JsonValueKind.Number ||
                !value.TryGetDouble(out var parsed) ||
                double.IsNaN(parsed) ||
                double.IsInfinity(parsed))
            {
                throw new ArgumentException($"CAD property '{name}' must be a finite number.");
            }

            return parsed;
        }

        private static IReadOnlyList<string>? GetOptionalStringArray(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"CAD property '{name}' must be an array of strings.");
            }

            var items = new List<string>();
            foreach (var element in value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
                {
                    throw new ArgumentException($"CAD property '{name}' must contain only non-empty strings.");
                }

                items.Add(element.GetString()!.Trim());
            }

            return items;
        }

        private static string GetRequiredHexHandle(Dictionary<string, JsonElement> args, string name)
        {
            var raw = GetOptionalNonEmptyString(args, name);
            if (raw == null || !IsValidHexHandle(raw))
            {
                throw new ArgumentException($"CAD property '{name}' must be a valid non-empty hexadecimal entity handle.");
            }

            return NormalizeHexHandle(raw);
        }

        private static IReadOnlyList<string> GetRequiredHexHandleArray(Dictionary<string, JsonElement> args, string name)
        {
            var handles = GetOptionalHexHandleArray(args, name);
            if (handles == null || handles.Count == 0)
            {
                throw new ArgumentException($"CAD property '{name}' must be a non-empty array of hexadecimal handles.");
            }

            return handles;
        }

        private static IReadOnlyList<string>? GetOptionalHexHandleArray(Dictionary<string, JsonElement> args, string name)
        {
            var rawList = GetOptionalStringArray(args, name);
            if (rawList == null)
            {
                return null;
            }

            var normalized = new List<string>(rawList.Count);
            foreach (var raw in rawList)
            {
                if (!IsValidHexHandle(raw))
                {
                    throw new ArgumentException($"Invalid CAD hexadecimal handle '{raw}' in '{name}'.");
                }

                normalized.Add(NormalizeHexHandle(raw));
            }

            return normalized;
        }

        private static double[] GetRequiredVector3(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"CAD property '{name}' must be a 3-element numeric array [x, y, z].");
            }

            var result = new double[3];
            var idx = 0;
            foreach (var element in value.EnumerateArray())
            {
                if (idx >= 3 ||
                    element.ValueKind != JsonValueKind.Number ||
                    !element.TryGetDouble(out var num) ||
                    double.IsNaN(num) ||
                    double.IsInfinity(num))
                {
                    throw new ArgumentException($"CAD property '{name}' must contain exactly 3 finite numbers.");
                }

                result[idx++] = num;
            }

            if (idx != 3)
            {
                throw new ArgumentException($"CAD property '{name}' must contain exactly 3 finite numbers.");
            }

            return result;
        }

        private static bool IsValidHexHandle(string raw)
        {
            var span = raw.Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span.Substring(2);
            }

            return !string.IsNullOrEmpty(span) &&
                   long.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed) &&
                   parsed > 0;
        }

        private static bool IsValidHexHandleChain(string raw)
        {
            var segments = raw.Trim().Split('>');
            if (segments.Length == 0)
            {
                return false;
            }

            foreach (var segment in segments)
            {
                if (!IsValidHexHandle(segment))
                {
                    return false;
                }
            }

            return true;
        }

        private static string NormalizeHexHandleChain(string raw)
        {
            var segments = raw.Trim().Split('>');
            for (var i = 0; i < segments.Length; i++)
            {
                segments[i] = NormalizeHexHandle(segments[i]);
            }

            return string.Join(">", segments);
        }

        private static string NormalizeHexHandle(string raw)
        {
            var span = raw.Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span.Substring(2);
            }

            var parsed = long.Parse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return parsed.ToString("X", CultureInfo.InvariantCulture);
        }

        internal static string MapErrorCode(CadErrorCode code)
        {
            return code switch
            {
                CadErrorCode.RookCadUnavailable => "rookcad_unavailable",
                CadErrorCode.NotRhinoInsideAutoCad => "not_rhino_inside_autocad",
                CadErrorCode.AutoCadUnavailable => "autocad_unavailable",
                CadErrorCode.NoActiveDocument => "no_active_document",
                CadErrorCode.InvalidRequest => "invalid_request",
                CadErrorCode.HostReadOnly => "host_read_only",
                CadErrorCode.AutoCadNotIdle => "autocad_not_idle",
                CadErrorCode.AutoCadOperationTimeout => "autocad_operation_timeout",
                CadErrorCode.ModalDialogBlocking => "modal_dialog_blocking",
                CadErrorCode.EntityNotFound => "entity_not_found",
                CadErrorCode.LayoutNotActive => "layout_not_active",
                CadErrorCode.DocumentMismatch => "document_mismatch",
                CadErrorCode.InternalError => "internal_error",
                CadErrorCode.None => "internal_error",
                _ => "internal_error",
            };
        }

        private static JsonObject? BuildDiagnosticForReason(string? reasonCode, string op)
        {
            if (string.IsNullOrWhiteSpace(reasonCode))
            {
                return null;
            }

            string failureKind;
            string ownedBy;
            string evidenceSource;
            bool retryable;
            bool userActionRequired;
            string recommendedNextStep;

            switch (reasonCode)
            {
                case "not_rhino_inside_autocad":
                    failureKind = "host_blocked";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_host_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Open Rhino through Rhino.Inside.AutoCAD, then retry.";
                    break;
                case "rookcad_unsupported_runtime":
                    failureKind = "dependency_unavailable";
                    ownedBy = "managed";
                    evidenceSource = "managed_rookcad_module_loader";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Ensure the net8.0 Rook companion child is registered for AutoCAD 2025+.";
                    break;
                case "rookcad_module_not_found":
                    failureKind = "dependency_unavailable";
                    ownedBy = "managed";
                    evidenceSource = "managed_rookcad_module_loader";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Verify RookCad.dll is deployed under net8.0 alongside Rook.rhp, then restart AutoCAD.";
                    break;
                case "rookcad_module_load_failed":
                    failureKind = "dependency_degraded";
                    ownedBy = "managed";
                    evidenceSource = "managed_rookcad_module_loader";
                    retryable = true;
                    userActionRequired = true;
                    recommendedNextStep = "Inspect RookCAD module load diagnostics, then restart AutoCAD.";
                    break;
                case "host_read_only":
                    failureKind = "policy_blocked";
                    ownedBy = "managed";
                    evidenceSource = "rookcad_write_policy";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = $"Host write policy is read_only. Set {CadWritePolicy.AllowHostWritesEnvVar}=1 to opt in.";
                    break;
                case "no_active_document":
                    failureKind = "operation_unavailable";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = true;
                    userActionRequired = true;
                    recommendedNextStep = "Open an active AutoCAD drawing, then retry.";
                    break;
                case "autocad_not_idle":
                    failureKind = "host_busy";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = true;
                    userActionRequired = true;
                    recommendedNextStep = "Finish or cancel the active AutoCAD command, then retry.";
                    break;
                case "document_mismatch":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Call GET /cad/status to inspect open documentKey values and retry with an open drawing.";
                    break;
                case "layout_not_active":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Activate the target AutoCAD layout or omit 'layout' to capture the active view.";
                    break;
                case "entity_not_found":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = false;
                    recommendedNextStep = "Verify the entity handle (and xref host reference if nested) via /cad/query-entities.";
                    break;
                default:
                    return null;
            }

            return new JsonObject
            {
                ["schemaVersion"] = 1,
                ["domainId"] = "cad.rhino_inside_autocad",
                ["route"] = RouteForOp(op),
                ["operation"] = op,
                ["reasonCode"] = reasonCode,
                ["failureKind"] = failureKind,
                ["retryable"] = retryable,
                ["userActionRequired"] = userActionRequired,
                ["diagnosticRoute"] = new JsonObject
                {
                    ["method"] = "GET",
                    ["path"] = "/capabilities",
                    ["domainId"] = "cad.rhino_inside_autocad",
                },
                ["recommendedNextStep"] = recommendedNextStep,
                ["ownedBy"] = ownedBy,
                ["evidenceSource"] = evidenceSource,
                ["emittedBy"] = "managed_route",
            };
        }

        private static string RouteForOp(string op)
        {
            return op switch
            {
                "status" => "GET /cad/status",
                "active_document" => "GET /cad/active-document",
                "xrefs" => "POST /cad/xrefs",
                "query_entities" => "POST /cad/query-entities",
                "entity_info" => "POST /cad/entity-info",
                "capture" => "POST /cad/capture",
                "select_entities" => "POST /cad/select-entities",
                "clear_selection" => "POST /cad/clear-selection",
                "zoom" => "POST /cad/zoom",
                _ => "POST /cad",
            };
        }

        private static JsonSerializerOptions CreateJsonOptions()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
            return options;
        }
    }
}
