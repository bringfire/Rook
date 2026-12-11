using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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

        internal const int MaxBridgeEnvelopeBytes = 768 * 1024;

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
            "dwg_health",
            "operation_receipt",
            "recover_dwg",
            "manage_xref",
            "write_dwg",
            "edit_dwg",
            "import_to_rhino",
            "diff",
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
                ["dwg_health"] = CadOpClass.ReadOnly,
                ["operation_receipt"] = CadOpClass.ReadOnly,
                ["recover_dwg"] = CadOpClass.HostMutation,
                ["manage_xref"] = CadOpClass.HostMutation,
                ["write_dwg"] = CadOpClass.HostMutation,
                ["edit_dwg"] = CadOpClass.HostMutation,
                ["import_to_rhino"] = CadOpClass.ReadOnly,
                ["diff"] = CadOpClass.ReadOnly,
            };

        private static readonly HashSet<string> ExpectedCadOpSet =
            new HashSet<string>(ExpectedCadOps, StringComparer.Ordinal);

        private static readonly HashSet<string> EnvelopeCappedCadOps =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "dwg_health",
                "operation_receipt",
                "recover_dwg",
                "manage_xref",
                "write_dwg",
                "edit_dwg",
                "import_to_rhino",
                "diff",
            };

        private static readonly HashSet<string> AllowedImportLayerPolicies =
            new HashSet<string>(StringComparer.Ordinal) { "prefix_root", "preserve" };

        private static readonly HashSet<string> AllowedImportOnExisting =
            new HashSet<string>(StringComparer.Ordinal) { "replace_by_identity", "skip", "duplicate" };

        private static readonly HashSet<string> AllowedDiffMatchBy =
            new HashSet<string>(StringComparer.Ordinal) { "provenance", "handle", "user_key" };

        private static readonly HashSet<string> AllowedDiffCadKeySource =
            new HashSet<string>(StringComparer.Ordinal) { "auto", "xdata", "attribute" };

        private static readonly HashSet<string> AllowedDiffOwners =
            new HashSet<string>(StringComparer.Ordinal) { "rhino_owned", "dwg_owned", "shared", "ignored" };

        private sealed class CadPathPolicyException : Exception
        {
            public CadPathPolicyException(string message) : base(message) { }
        }

        private static readonly HashSet<string> AllowedZoomModes =
            new HashSet<string>(StringComparer.Ordinal) { "extents", "entities", "bounds" };

        private static readonly HashSet<string> AllowedRecoverVersions =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "preserve", "ac1014", "ac1015", "ac1018", "ac1021", "ac1024", "ac1027", "ac1032",
            };

        private static readonly HashSet<string> AllowedWriteVersions =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "ac1018", "ac1021", "ac1024", "ac1027", "ac1032",
            };

        private static readonly HashSet<string> AllowedTargetUnits =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "millimeters", "centimeters", "meters", "inches", "feet",
            };

        private static readonly HashSet<string> AllowedImportTargetUnits =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "mm", "millimeter", "millimeters",
                "cm", "centimeter", "centimeters",
                "m", "meter", "meters",
                "km", "kilometer", "kilometers",
                "in", "inch", "inches",
                "ft", "foot", "feet",
                "yd", "yard", "yards",
                "mi", "mile", "miles",
            };

        private static readonly HashSet<string> AllowedUnsupportedPolicies =
            new HashSet<string>(StringComparer.Ordinal) { "skip_and_report", "fail" };

        private static readonly HashSet<string> AllowedLayerNamePolicies =
            new HashSet<string>(StringComparer.Ordinal) { "flatten_dash", "strip_parent_root", "leaf" };

        private static readonly HashSet<string> AllowedXDataOverflowPolicies =
            new HashSet<string>(StringComparer.Ordinal) { "truncate_and_warn", "fail" };

        private static readonly HashSet<string> AllowedDrawOrderKinds =
            new HashSet<string>(StringComparer.Ordinal) { "hatch", "curve", "block", "text", "point" };

        private static readonly HashSet<string> AllowedEditOps =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "set_layer", "set_text", "set_xdata", "move_vertex", "set_attribute", "transform", "erase",
            };

        private static readonly double[] ValidAutoCadLineweightMm =
        {
            0.00, 0.05, 0.09, 0.13, 0.15, 0.18, 0.20, 0.25, 0.30, 0.35, 0.40,
            0.50, 0.53, 0.60, 0.70, 0.80, 0.90, 1.00, 1.06, 1.20, 1.40, 1.58, 2.00, 2.11,
        };

        private static readonly HashSet<string> AllowedManageXrefActions =
            new HashSet<string>(StringComparer.Ordinal) { "reload", "unload", "repath", "attach", "detach" };

        private static readonly HashSet<string> AllowedXrefTypes =
            new HashSet<string>(StringComparer.Ordinal) { "overlay", "attach" };

        private static readonly HashSet<string> AllowedXrefPathTypes =
            new HashSet<string>(StringComparer.Ordinal) { "relative", "full" };

        private static readonly HashSet<string> AllowedXrefSpaces =
            new HashSet<string>(StringComparer.Ordinal) { "model_space", "paper_space" };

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
                return EnforceEnvelopeSizeCap("unknown", Fail(CadErrorCode.InvalidRequest, TruncateForError(ex.Message, 512), 400));
            }
            catch (JsonException ex)
            {
                return EnforceEnvelopeSizeCap("unknown", Fail(CadErrorCode.InvalidRequest, $"Invalid CAD request JSON: {TruncateForError(ex.Message, 512)}", 400));
            }

            var op = GetRequiredOp(args);
            if (string.IsNullOrWhiteSpace(op))
            {
                return EnforceEnvelopeSizeCap(
                    "unknown",
                    Fail(
                        CadErrorCode.InvalidRequest,
                        "CAD request missing required 'op' discriminator.",
                        400));
            }

            if (!ExpectedCadOpSet.Contains(op!))
            {
                return EnforceEnvelopeSizeCap(
                    "unknown",
                    Fail(
                        CadErrorCode.InvalidRequest,
                        $"Unknown CAD op '{TruncateForError(op!, 64)}'.",
                        400));
            }

            var opClass = OpClassifications[op!];
            var result = DispatchAccepted(op!, opClass, args);
            return EnvelopeCappedCadOps.Contains(op!)
                ? EnforceEnvelopeSizeCap(op!, result)
                : result;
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
                var reasonCode = MapErrorCode(CadErrorCode.HostReadOnly);
                return Fail(
                    CadErrorCode.HostReadOnly,
                    $"CAD operation '{op}' is blocked because host write policy is read_only. " +
                    $"Set {CadWritePolicy.AllowHostWritesEnvVar}=1 to allow host mutations.",
                    403,
                    diagnostic: BuildDiagnosticForReason(reasonCode, op),
                    op: op);
            }

            var isRhinoInside = IsRunningAsRhinoInside();
            var diagnostics = new CadDiagnosticContext
            {
                Operation = op,
                ObservedRhinoInside = isRhinoInside,
            };

            if (string.Equals(op, "status", StringComparison.Ordinal) && !isRhinoInside)
            {
                if (TryValidateAndStripDocumentSerialNumber(args, out _, out var snError))
                {
                    return snError!;
                }
                return EnforceEnvelopeSizeCap(op, DispatchStandaloneStatus());
            }

            try
            {
                if (TryValidateAndStripDocumentSerialNumber(args, out var documentSerialNumber, out var snError))
                {
                    return snError!;
                }

                ApiResponse response;
                switch (op)
                {
                    case "status":
                        EnsureAllowedKeys(args, "op");
                        moduleActivator(diagnostics);
                        response = DispatchStatus(runtimeProvider(), diagnostics);
                        break;
                    case "active_document":
                        EnsureAllowedKeys(args, "op");
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().ActiveDocument(diagnostics));
                        break;
                    case "xrefs":
                    {
                        var request = ParseXrefsRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().Xrefs(diagnostics, request));
                        break;
                    }
                    case "query_entities":
                    {
                        var request = ParseQueryEntitiesRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().QueryEntities(diagnostics, request));
                        break;
                    }
                    case "entity_info":
                    {
                        var request = ParseEntityInfoRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().EntityInfo(diagnostics, request));
                        break;
                    }
                    case "capture":
                    {
                        var request = ParseCaptureRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().Capture(diagnostics, request));
                        break;
                    }
                    case "select_entities":
                    {
                        var request = ParseSelectEntitiesRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().SelectEntities(diagnostics, request));
                        break;
                    }
                    case "clear_selection":
                    {
                        var request = ParseClearSelectionRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().ClearSelection(diagnostics, request));
                        break;
                    }
                    case "zoom":
                    {
                        var request = ParseZoomRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().Zoom(diagnostics, request));
                        break;
                    }
                    case "dwg_health":
                    {
                        var request = ParseDwgHealthRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().DwgHealth(diagnostics, request));
                        break;
                    }
                    case "operation_receipt":
                    {
                        var request = ParseOperationReceiptRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().OperationReceipt(diagnostics, request));
                        break;
                    }
                    case "recover_dwg":
                    {
                        var request = ParseRecoverDwgRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().RecoverDwg(diagnostics, request));
                        break;
                    }
                    case "manage_xref":
                    {
                        var request = ParseManageXrefRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().ManageXref(diagnostics, request));
                        break;
                    }
                    case "write_dwg":
                    {
                        var request = ParseWriteDwgRequest(args, documentSerialNumber);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().WriteDwg(diagnostics, request));
                        break;
                    }
                    case "edit_dwg":
                    {
                        var request = ParseEditDwgRequest(args);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().EditDwg(diagnostics, request));
                        break;
                    }
                    case "import_to_rhino":
                    {
                        var request = ParseImportToRhinoRequest(args, documentSerialNumber);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().ImportToRhino(diagnostics, request));
                        break;
                    }
                    case "diff":
                    {
                        var request = ParseDiffRequest(args, documentSerialNumber);
                        moduleActivator(diagnostics);
                        response = FromCadResponse(op, runtimeProvider().Diff(diagnostics, request));
                        break;
                    }
                    default:
                        return Fail(CadErrorCode.InvalidRequest, $"Unknown CAD op '{op}'.", 400, op: op);
                }

                return response;
            }
            catch (CadPathPolicyException ex)
            {
                return Fail(CadErrorCode.InvalidPathPolicy, TruncateForError(ex.Message, 512), 400, op: op);
            }
            catch (ArgumentException ex)
            {
                return Fail(CadErrorCode.InvalidRequest, TruncateForError(ex.Message, 512), 400, op: op);
            }
            catch (Exception ex)
            {
                return Fail(
                    CadErrorCode.InternalError,
                    $"CAD dispatch failed: {TruncateForError(ex.Message, 512)}",
                    500,
                    op: op);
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
            var diagnostic = BuildDiagnosticForReason(reasonCode, op, response);
            return Fail(
                response.ErrorCode,
                response.Message ?? "CAD operation failed.",
                response.HttpStatus,
                response.Data,
                diagnostic,
                op: op,
                retryableOverride: response.Retryable,
                outcomeOverride: response.Outcome,
                operationId: response.OperationId,
                hostSessionId: response.HostSessionId,
                recommendedNextStepOverride: response.RecommendedNextStep,
                autocadErrorStatus: response.AutocadErrorStatus,
                survivingPaths: response.SurvivingPaths);
        }

        private ApiResponse Fail(
            CadErrorCode code,
            string message,
            int httpStatus,
            object? details = null,
            JsonObject? diagnostic = null,
            string? op = null,
            bool? retryableOverride = null,
            string? outcomeOverride = null,
            string? operationId = null,
            string? hostSessionId = null,
            string? recommendedNextStepOverride = null,
            string? autocadErrorStatus = null,
            object? survivingPaths = null)
        {
            var reasonCode = MapErrorCode(code);
            diagnostic ??= BuildDiagnosticForReason(reasonCode, op ?? "unknown");
            var defaults = code.GetErrorPolicy();
            var retryable = retryableOverride ?? defaults.Retryable;
            var outcome = outcomeOverride ?? defaults.Outcome;
            var recommendedNextStep = !string.IsNullOrWhiteSpace(recommendedNextStepOverride)
                ? recommendedNextStepOverride!
                : defaults.RecommendedNextStep;

            if (diagnostic != null)
            {
                diagnostic["retryable"] = retryable;
                diagnostic["recommendedNextStep"] = recommendedNextStep;
            }

            var data = new JsonObject
            {
                ["errorCode"] = reasonCode,
                ["message"] = message,
                ["retryable"] = retryable,
                ["outcome"] = outcome,
                ["recommendedNextStep"] = recommendedNextStep,
            };

            if (!string.IsNullOrEmpty(operationId))
            {
                data["operationId"] = operationId;
            }

            if (!string.IsNullOrEmpty(hostSessionId))
            {
                data["hostSessionId"] = hostSessionId;
            }

            if (!string.IsNullOrEmpty(autocadErrorStatus))
            {
                data["autocadErrorStatus"] = autocadErrorStatus;
            }

            if (survivingPaths != null)
            {
                data["survivingPaths"] = JsonSerializer.SerializeToNode(survivingPaths, JsonOptions);
            }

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

        private static CadDwgHealthRequest ParseDwgHealthRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "filePath",
                "documentKey",
                "includeAudit",
                "includeFonts",
                "includeProxies",
                "includeXrefs",
                "allowLossyCodePageConversion",
                "maxAuditLines",
                "maxFonts",
                "maxProxies",
                "maxXrefs");

            var filePath = GetOptionalStrictNonEmptyString(args, "filePath");
            var documentKey = GetOptionalStrictNonEmptyString(args, "documentKey");
            if (filePath != null && documentKey != null)
            {
                throw new ArgumentException("CAD dwg_health 'filePath' and 'documentKey' are mutually exclusive.");
            }

            if (filePath != null && !HasDwgExtension(filePath))
            {
                throw new ArgumentException("CAD dwg_health 'filePath' must have a .dwg extension.");
            }

            var maxAuditLines = GetStrictBoundedInt(args, "maxAuditLines", 100, 1, 500, "dwg_health");
            var maxFonts = GetStrictBoundedInt(args, "maxFonts", 100, 1, 500, "dwg_health");
            var maxProxies = GetStrictBoundedInt(args, "maxProxies", 100, 1, 500, "dwg_health");
            var maxXrefs = GetStrictBoundedInt(args, "maxXrefs", 100, 1, 500, "dwg_health");

            return new CadDwgHealthRequest
            {
                FilePath = filePath,
                DocumentKey = documentKey,
                IncludeAudit = GetOptionalStrictBool(args, "includeAudit", defaultValue: true),
                IncludeFonts = GetOptionalStrictBool(args, "includeFonts", defaultValue: true),
                IncludeProxies = GetOptionalStrictBool(args, "includeProxies", defaultValue: true),
                IncludeXrefs = GetOptionalStrictBool(args, "includeXrefs", defaultValue: true),
                AllowLossyCodePageConversion = GetOptionalStrictBool(args, "allowLossyCodePageConversion", defaultValue: false),
                MaxAuditLines = maxAuditLines,
                MaxFonts = maxFonts,
                MaxProxies = maxProxies,
                MaxXrefs = maxXrefs,
            };
        }

        private static CadOperationReceiptRequest ParseOperationReceiptRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(args, "op", "operationId");
            var operationId = ValidateOptionalStrictOperationId(args, "operationId");
            return new CadOperationReceiptRequest
            {
                OperationId = operationId,
            };
        }

        private static CadRecoverDwgRequest ParseRecoverDwgRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "filePath",
                "outputPath",
                "inPlace",
                "overwrite",
                "createBackup",
                "targetVersion",
                "allowLossyCodePageConversion",
                "reloadReferencingXrefs",
                "skipUnloadedXrefs",
                "verifyAfterWrite",
                "maxAuditLines",
                "operationId");

            var filePath = GetRequiredNonEmptyString(args, "filePath");
            if (!HasDwgExtension(filePath))
            {
                throw new ArgumentException("CAD recover_dwg 'filePath' must have a .dwg extension.");
            }

            var inPlace = GetOptionalStrictBool(args, "inPlace", defaultValue: false);
            var outputPath = GetOptionalStrictNonEmptyString(args, "outputPath");
            if (inPlace && outputPath != null)
            {
                throw new ArgumentException("CAD recover_dwg 'inPlace' and 'outputPath' are mutually exclusive.");
            }

            if (!inPlace && outputPath == null)
            {
                throw new ArgumentException("CAD recover_dwg requires 'outputPath' unless 'inPlace' is true.");
            }

            if (outputPath != null && !HasDwgExtension(outputPath))
            {
                throw new ArgumentException("CAD recover_dwg 'outputPath' must have a .dwg extension.");
            }

            var rawVersion = GetOptionalStrictNonEmptyString(args, "targetVersion") ?? "preserve";
            var targetVersion = rawVersion.ToLowerInvariant();
            if (!AllowedRecoverVersions.Contains(targetVersion))
            {
                throw new ArgumentException(
                    "CAD recover_dwg 'targetVersion' must be one of: preserve, ac1014, ac1015, ac1018, ac1021, ac1024, ac1027, ac1032.");
            }

            return new CadRecoverDwgRequest
            {
                FilePath = filePath,
                OutputPath = outputPath,
                InPlace = inPlace,
                Overwrite = GetOptionalStrictBool(args, "overwrite", defaultValue: false),
                CreateBackup = GetOptionalStrictBool(args, "createBackup", defaultValue: true),
                TargetVersion = targetVersion,
                AllowLossyCodePageConversion = GetOptionalStrictBool(args, "allowLossyCodePageConversion", defaultValue: false),
                ReloadReferencingXrefs = GetOptionalStrictBool(args, "reloadReferencingXrefs", defaultValue: false),
                SkipUnloadedXrefs = GetOptionalStrictBool(args, "skipUnloadedXrefs", defaultValue: true),
                VerifyAfterWrite = GetOptionalStrictBool(args, "verifyAfterWrite", defaultValue: true),
                MaxAuditLines = GetStrictBoundedInt(args, "maxAuditLines", 100, 1, 500, "recover_dwg"),
                OperationId = ValidateOptionalStrictOperationId(args, "operationId"),
            };
        }

        private static CadManageXrefRequest ParseManageXrefRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "action",
                "documentKey",
                "xrefNames",
                "all",
                "name",
                "filePath",
                "xrefType",
                "pathType",
                "reloadAfterRepath",
                "space",
                "layer",
                "insertionPoint",
                "scale",
                "rotationDeg",
                "operationId");

            var rawAction = GetRequiredNonEmptyString(args, "action");
            var action = rawAction.ToLowerInvariant();
            if (!AllowedManageXrefActions.Contains(action))
            {
                throw new ArgumentException("CAD manage_xref 'action' must be one of: reload, unload, repath, attach, detach.");
            }

            var documentKey = GetOptionalStrictNonEmptyString(args, "documentKey");
            var operationId = ValidateOptionalStrictOperationId(args, "operationId");

            if (string.Equals(action, "reload", StringComparison.Ordinal) ||
                string.Equals(action, "unload", StringComparison.Ordinal))
            {
                EnsureKeysAbsent(args, "name", "filePath", "xrefType", "pathType", "reloadAfterRepath", "space", "layer", "insertionPoint", "scale", "rotationDeg");
                EnsureNonNullIfPresent(args, "all");
                var all = GetOptionalBool(args, "all", defaultValue: false);
                var xrefNames = GetOptionalUniqueStringArray(args, "xrefNames", 1, 100);
                if (all && args.ContainsKey("xrefNames"))
                {
                    throw new ArgumentException($"CAD manage_xref '{action}' accepts 'xrefNames' OR 'all=true', not both.");
                }

                if (!all && (xrefNames == null || xrefNames.Count == 0))
                {
                    throw new ArgumentException($"CAD manage_xref '{action}' requires 'xrefNames' or 'all=true'.");
                }

                return new CadManageXrefRequest
                {
                    Action = action,
                    DocumentKey = documentKey,
                    XrefNames = xrefNames,
                    All = all,
                    OperationId = operationId,
                };
            }

            if (string.Equals(action, "detach", StringComparison.Ordinal))
            {
                EnsureAllFalseOrAbsent(args, action);
                EnsureKeysAbsent(args, "name", "filePath", "xrefType", "pathType", "reloadAfterRepath", "space", "layer", "insertionPoint", "scale", "rotationDeg");
                var xrefNames = GetRequiredUniqueStringArray(args, "xrefNames", 1, 100);

                return new CadManageXrefRequest
                {
                    Action = action,
                    DocumentKey = documentKey,
                    XrefNames = xrefNames,
                    All = false,
                    OperationId = operationId,
                };
            }

            if (string.Equals(action, "repath", StringComparison.Ordinal))
            {
                EnsureAllFalseOrAbsent(args, action);
                EnsureKeysAbsent(args, "xrefType", "space", "layer", "insertionPoint", "scale", "rotationDeg");

                var filePath = GetRequiredNonEmptyString(args, "filePath");
                if (!HasDwgExtension(filePath))
                {
                    throw new ArgumentException("CAD manage_xref 'filePath' must have a .dwg extension.");
                }

                var hasName = args.ContainsKey("name");
                var hasXrefNames = args.ContainsKey("xrefNames");
                if (hasName == hasXrefNames)
                {
                    throw new ArgumentException("CAD manage_xref 'repath' requires exactly one of 'name' or 1-item 'xrefNames'.");
                }

                string targetName;
                if (hasName)
                {
                    targetName = GetRequiredNonEmptyString(args, "name");
                }
                else
                {
                    var names = GetRequiredUniqueStringArray(args, "xrefNames", 1, 1);
                    targetName = names[0];
                }

                var rawPathType = GetOptionalStrictNonEmptyString(args, "pathType") ?? "relative";
                var pathType = rawPathType.ToLowerInvariant();
                if (!AllowedXrefPathTypes.Contains(pathType))
                {
                    throw new ArgumentException("CAD manage_xref 'pathType' must be 'relative' or 'full'.");
                }

                EnsureNonNullIfPresent(args, "reloadAfterRepath");
                var reloadAfterRepath = GetOptionalBool(args, "reloadAfterRepath", defaultValue: true);

                return new CadManageXrefRequest
                {
                    Action = action,
                    DocumentKey = documentKey,
                    Name = targetName,
                    XrefNames = new[] { targetName },
                    FilePath = filePath,
                    PathType = pathType,
                    ReloadAfterRepath = reloadAfterRepath,
                    OperationId = operationId,
                };
            }

            // action == "attach"
            EnsureAllFalseOrAbsent(args, action);
            EnsureKeysAbsent(args, "xrefNames", "reloadAfterRepath");

            var attachPath = GetRequiredNonEmptyString(args, "filePath");
            if (!HasDwgExtension(attachPath))
            {
                throw new ArgumentException("CAD manage_xref 'filePath' must have a .dwg extension.");
            }

            var attachName = GetOptionalStrictNonEmptyString(args, "name");
            var rawXrefType = GetOptionalStrictNonEmptyString(args, "xrefType") ?? "overlay";
            var xrefType = rawXrefType.ToLowerInvariant();
            if (!AllowedXrefTypes.Contains(xrefType))
            {
                throw new ArgumentException("CAD manage_xref 'xrefType' must be 'overlay' or 'attach'.");
            }

            var attachRawPathType = GetOptionalStrictNonEmptyString(args, "pathType") ?? "relative";
            var attachPathType = attachRawPathType.ToLowerInvariant();
            if (!AllowedXrefPathTypes.Contains(attachPathType))
            {
                throw new ArgumentException("CAD manage_xref 'pathType' must be 'relative' or 'full'.");
            }

            var rawSpace = GetOptionalStrictNonEmptyString(args, "space") ?? "model_space";
            var space = rawSpace.ToLowerInvariant();
            if (!AllowedXrefSpaces.Contains(space))
            {
                throw new ArgumentException("CAD manage_xref 'space' must be 'model_space' or 'paper_space'.");
            }

            var layer = GetOptionalStrictNonEmptyString(args, "layer");
            var insertionPoint = args.ContainsKey("insertionPoint")
                ? GetRequiredVector3(args, "insertionPoint")
                : new[] { 0.0, 0.0, 0.0 };

            var scale = args.ContainsKey("scale")
                ? GetRequiredVector3(args, "scale")
                : new[] { 1.0, 1.0, 1.0 };
            for (var i = 0; i < 3; i++)
            {
                if (scale[i] == 0.0)
                {
                    throw new ArgumentException("CAD manage_xref 'scale' must contain non-zero finite numbers.");
                }
            }

            EnsureNonNullIfPresent(args, "rotationDeg");
            var rotationDeg = GetOptionalDouble(args, "rotationDeg", defaultValue: 0.0);

            return new CadManageXrefRequest
            {
                Action = action,
                DocumentKey = documentKey,
                Name = attachName,
                FilePath = attachPath,
                XrefType = xrefType,
                PathType = attachPathType,
                Space = space,
                Layer = layer,
                InsertionPoint = insertionPoint,
                Scale = scale,
                RotationDeg = rotationDeg,
                OperationId = operationId,
            };
        }

        private static CadWriteDwgRequest ParseWriteDwgRequest(
            Dictionary<string, JsonElement> args,
            uint? documentSerialNumber)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "outputPath",
                "outputDir",
                "parentLayers",
                "layers",
                "objectIds",
                "includeSublayers",
                "includeHidden",
                "includeLocked",
                "fileNameTemplate",
                "overwrite",
                "createBackup",
                "targetVersion",
                "allowLossyCodePageConversion",
                "targetUnits",
                "templatePath",
                "onUnsupportedGeometry",
                "verifyAfterWrite",
                "reloadReferencingXrefs",
                "skipUnloadedXrefs",
                "maxUnsupportedItems",
                "maxAuditLines",
                "mappingProfile",
                "operationId");

            var outputPath = GetOptionalStrictNonEmptyString(args, "outputPath");
            var outputDir = GetOptionalStrictNonEmptyString(args, "outputDir");
            if ((outputPath == null) == (outputDir == null))
            {
                throw new ArgumentException("CAD write_dwg requires exactly one of 'outputPath' or 'outputDir'.");
            }

            if (outputPath != null)
            {
                if (!HasDwgExtension(outputPath))
                {
                    throw new ArgumentException("CAD write_dwg 'outputPath' must have a .dwg extension.");
                }

                EnsureKeysAbsent(args, "parentLayers", "fileNameTemplate");
            }
            else
            {
                EnsureKeysAbsent(args, "layers");
            }

            var parentLayers = GetOptionalUniqueStringArray(args, "parentLayers", 1, 200);
            var layers = GetOptionalUniqueStringArray(args, "layers", 1, 500);
            var rawObjectIds = GetOptionalUniqueStringArray(args, "objectIds", 1, 5000);
            if (rawObjectIds != null)
            {
                foreach (var idStr in rawObjectIds)
                {
                    if (!Guid.TryParse(idStr, out _))
                    {
                        throw new ArgumentException($"CAD write_dwg 'objectIds' entry '{TruncateForError(idStr, 64)}' is not a valid GUID.");
                    }
                }
            }

            var fileNameTemplate = GetOptionalStrictNonEmptyString(args, "fileNameTemplate") ?? "{parentLayer}.dwg";
            if (fileNameTemplate.IndexOf("{parentLayer}", StringComparison.Ordinal) < 0 || !HasDwgExtension(fileNameTemplate))
            {
                throw new ArgumentException("CAD write_dwg 'fileNameTemplate' must contain '{parentLayer}' and end with '.dwg'.");
            }

            var rawVersion = GetOptionalStrictNonEmptyString(args, "targetVersion") ?? "ac1032";
            var targetVersion = rawVersion.ToLowerInvariant();
            if (!AllowedWriteVersions.Contains(targetVersion))
            {
                throw new ArgumentException(
                    "CAD write_dwg 'targetVersion' must be one of: ac1018, ac1021, ac1024, ac1027, ac1032.");
            }

            var rawUnits = GetOptionalStrictNonEmptyString(args, "targetUnits");
            string? targetUnits = null;
            if (rawUnits != null)
            {
                targetUnits = rawUnits.ToLowerInvariant();
                if (!AllowedTargetUnits.Contains(targetUnits))
                {
                    throw new ArgumentException(
                        "CAD write_dwg 'targetUnits' must be one of: millimeters, centimeters, meters, inches, feet.");
                }
            }

            var templatePath = GetOptionalStrictNonEmptyString(args, "templatePath");
            if (templatePath != null &&
                !HasDwgExtension(templatePath) &&
                !string.Equals(Path.GetExtension(templatePath.Trim()), ".dwt", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("CAD write_dwg 'templatePath' must have a .dwt or .dwg extension.");
            }

            var rawUnsupported = GetOptionalStrictNonEmptyString(args, "onUnsupportedGeometry") ?? "skip_and_report";
            var onUnsupported = rawUnsupported.ToLowerInvariant();
            if (!AllowedUnsupportedPolicies.Contains(onUnsupported))
            {
                throw new ArgumentException("CAD write_dwg 'onUnsupportedGeometry' must be 'skip_and_report' or 'fail'.");
            }

            var verifyAfterWrite = GetOptionalStrictBool(args, "verifyAfterWrite", defaultValue: true);
            if (!verifyAfterWrite)
            {
                throw new ArgumentException("CAD write_dwg 'verifyAfterWrite' cannot be false (mandatory verification gate).");
            }

            CadWriteMappingProfile? mappingProfile = null;
            if (args.TryGetValue("mappingProfile", out var profileEl))
            {
                if (profileEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD write_dwg 'mappingProfile' must be a JSON object when provided.");
                }

                mappingProfile = ParseWriteMappingProfile(profileEl);
            }

            return new CadWriteDwgRequest
            {
                DocumentSerialNumber = documentSerialNumber,
                OutputPath = outputPath,
                OutputDir = outputDir,
                ParentLayers = parentLayers,
                Layers = layers,
                ObjectIds = rawObjectIds,
                IncludeSublayers = GetOptionalStrictBool(args, "includeSublayers", defaultValue: true),
                IncludeHidden = GetOptionalStrictBool(args, "includeHidden", defaultValue: false),
                IncludeLocked = GetOptionalStrictBool(args, "includeLocked", defaultValue: true),
                FileNameTemplate = fileNameTemplate,
                Overwrite = GetOptionalStrictBool(args, "overwrite", defaultValue: false),
                CreateBackup = GetOptionalStrictBool(args, "createBackup", defaultValue: true),
                TargetVersion = targetVersion,
                AllowLossyCodePageConversion = GetOptionalStrictBool(args, "allowLossyCodePageConversion", defaultValue: false),
                TargetUnits = targetUnits,
                TemplatePath = templatePath,
                OnUnsupportedGeometry = onUnsupported,
                VerifyAfterWrite = true,
                ReloadReferencingXrefs = GetOptionalStrictBool(args, "reloadReferencingXrefs", defaultValue: false),
                SkipUnloadedXrefs = GetOptionalStrictBool(args, "skipUnloadedXrefs", defaultValue: true),
                MaxUnsupportedItems = GetStrictBoundedInt(args, "maxUnsupportedItems", 100, 1, 500, "write_dwg"),
                MaxAuditLines = GetStrictBoundedInt(args, "maxAuditLines", 100, 1, 500, "write_dwg"),
                MappingProfile = mappingProfile,
                OperationId = ValidateOptionalStrictOperationId(args, "operationId"),
            };
        }

        private static CadWriteMappingProfile ParseWriteMappingProfile(JsonElement profileEl)
        {
            var obj = ParseNestedObject(profileEl, "mappingProfile");
            EnsureAllowedKeys(obj, "layerNamePolicy", "layerOverrides", "textStyleMap", "hatchPolicy", "xdataPolicy", "drawOrder");

            var rawLayerPolicy = GetOptionalStrictNonEmptyString(obj, "layerNamePolicy") ?? "flatten_dash";
            var layerPolicy = rawLayerPolicy.ToLowerInvariant();
            if (!AllowedLayerNamePolicies.Contains(layerPolicy))
            {
                throw new ArgumentException("CAD mappingProfile 'layerNamePolicy' must be one of: flatten_dash, strip_parent_root, leaf.");
            }

            IReadOnlyDictionary<string, CadWriteLayerOverride>? layerOverrides = null;
            if (obj.TryGetValue("layerOverrides", out var loEl))
            {
                if (loEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD mappingProfile 'layerOverrides' must be a JSON object.");
                }

                var dict = new Dictionary<string, CadWriteLayerOverride>(StringComparer.Ordinal);
                foreach (var prop in loEl.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException("CAD mappingProfile 'layerOverrides' entries must map non-empty layer names to objects.");
                    }

                    dict[prop.Name.Trim()] = ParseLayerOverride(prop.Value, prop.Name);
                }

                layerOverrides = dict;
            }

            IReadOnlyDictionary<string, CadWriteTextStyleConfig>? textStyleMap = null;
            if (obj.TryGetValue("textStyleMap", out var tsEl))
            {
                if (tsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD mappingProfile 'textStyleMap' must be a JSON object.");
                }

                var dict = new Dictionary<string, CadWriteTextStyleConfig>(StringComparer.Ordinal);
                foreach (var prop in tsEl.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException("CAD mappingProfile 'textStyleMap' entries must map non-empty font/style names to objects.");
                    }

                    dict[prop.Name.Trim()] = ParseTextStyleConfig(prop.Value, prop.Name);
                }

                textStyleMap = dict;
            }

            CadWriteHatchPolicy? hatchPolicy = null;
            if (obj.TryGetValue("hatchPolicy", out var hpEl))
            {
                if (hpEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD mappingProfile 'hatchPolicy' must be a JSON object.");
                }

                hatchPolicy = ParseHatchPolicy(hpEl);
            }

            CadWriteXDataPolicy? xdataPolicy = null;
            if (obj.TryGetValue("xdataPolicy", out var xdEl))
            {
                if (xdEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD mappingProfile 'xdataPolicy' must be a JSON object.");
                }

                xdataPolicy = ParseXDataPolicy(xdEl);
            }

            CadWriteDrawOrderConfig? drawOrder = null;
            if (obj.TryGetValue("drawOrder", out var doEl))
            {
                if (doEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("CAD mappingProfile 'drawOrder' must be a JSON object.");
                }

                drawOrder = ParseDrawOrderConfig(doEl);
            }

            return new CadWriteMappingProfile
            {
                LayerNamePolicy = layerPolicy,
                LayerOverrides = layerOverrides,
                TextStyleMap = textStyleMap,
                HatchPolicy = hatchPolicy,
                XDataPolicy = xdataPolicy,
                DrawOrder = drawOrder,
            };
        }

        private static CadWriteLayerOverride ParseLayerOverride(JsonElement el, string layerKey)
        {
            var obj = ParseNestedObject(el, $"layerOverrides.{layerKey}");
            EnsureAllowedKeys(obj, "colorAci", "colorRgb", "lineweightMm", "transparencyPercent", "linetype", "isPlottable");

            int? colorAci = null;
            if (obj.ContainsKey("colorAci"))
            {
                colorAci = GetStrictBoundedInt(obj, "colorAci", 7, 1, 255, "mappingProfile");
            }

            int[]? colorRgb = null;
            if (obj.TryGetValue("colorRgb", out var rgbEl))
            {
                if (rgbEl.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException($"CAD layerOverrides['{layerKey}'].colorRgb must be a 3-element array [r,g,b].");
                }

                var rgb = new List<int>();
                foreach (var ch in rgbEl.EnumerateArray())
                {
                    if (ch.ValueKind != JsonValueKind.Number || !ch.TryGetInt32(out var v) || v < 0 || v > 255)
                    {
                        throw new ArgumentException($"CAD layerOverrides['{layerKey}'].colorRgb values must be integers in 0..255.");
                    }

                    rgb.Add(v);
                }

                if (rgb.Count != 3)
                {
                    throw new ArgumentException($"CAD layerOverrides['{layerKey}'].colorRgb must have exactly 3 integers [r,g,b].");
                }

                colorRgb = rgb.ToArray();
            }

            if (colorAci.HasValue && colorRgb != null)
            {
                throw new ArgumentException($"CAD layerOverrides['{layerKey}'] 'colorAci' and 'colorRgb' are mutually exclusive.");
            }

            double? lineweightMm = null;
            if (obj.ContainsKey("lineweightMm"))
            {
                EnsureNonNullIfPresent(obj, "lineweightMm");
                var lw = GetOptionalDouble(obj, "lineweightMm", -1.0);
                var matched = false;
                foreach (var allowed in ValidAutoCadLineweightMm)
                {
                    if (Math.Abs(lw - allowed) < 1e-6)
                    {
                        matched = true;
                        lineweightMm = allowed;
                        break;
                    }
                }

                if (!matched)
                {
                    throw new ArgumentException($"CAD layerOverrides['{layerKey}'].lineweightMm value {lw} is not a valid AutoCAD ISO lineweight.");
                }
            }

            int? transparencyPercent = null;
            if (obj.ContainsKey("transparencyPercent"))
            {
                transparencyPercent = GetStrictBoundedInt(obj, "transparencyPercent", 0, 0, 90, "mappingProfile");
            }

            var linetype = GetOptionalStrictNonEmptyString(obj, "linetype");
            if (string.Equals(linetype, "ByLayer", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"CAD layerOverrides['{layerKey}'].linetype cannot be 'ByLayer' on a LayerTableRecord.");
            }

            bool? isPlottable = null;
            if (obj.ContainsKey("isPlottable"))
            {
                isPlottable = GetOptionalStrictBool(obj, "isPlottable", defaultValue: true);
            }

            return new CadWriteLayerOverride
            {
                ColorAci = colorAci,
                ColorRgb = colorRgb,
                LineweightMm = lineweightMm,
                TransparencyPercent = transparencyPercent,
                Linetype = linetype,
                IsPlottable = isPlottable,
            };
        }

        private static CadWriteTextStyleConfig ParseTextStyleConfig(JsonElement el, string key)
        {
            var obj = ParseNestedObject(el, $"textStyleMap.{key}");
            EnsureAllowedKeys(obj, "styleName", "fontFile", "typeFace", "widthFactor");

            var styleName = GetRequiredNonEmptyString(obj, "styleName");
            var fontFile = GetOptionalStrictNonEmptyString(obj, "fontFile");
            var typeFace = GetOptionalStrictNonEmptyString(obj, "typeFace");
            if (fontFile != null && typeFace != null)
            {
                throw new ArgumentException($"CAD textStyleMap['{key}'] 'fontFile' and 'typeFace' are mutually exclusive.");
            }

            EnsureNonNullIfPresent(obj, "widthFactor");
            var widthFactor = GetOptionalDouble(obj, "widthFactor", 1.0);
            if (widthFactor < 0.1 || widthFactor > 10.0)
            {
                throw new ArgumentException($"CAD textStyleMap['{key}'].widthFactor must be between 0.1 and 10.0.");
            }

            return new CadWriteTextStyleConfig
            {
                StyleName = styleName,
                FontFile = fontFile,
                TypeFace = typeFace,
                WidthFactor = widthFactor,
            };
        }

        private static CadWriteHatchPolicy ParseHatchPolicy(JsonElement el)
        {
            var obj = ParseNestedObject(el, "hatchPolicy");
            EnsureAllowedKeys(obj, "associative", "boundaryReferenceKey", "boundaryLayer", "defaultPattern", "patternScale", "patternAngleDeg");

            EnsureNonNullIfPresent(obj, "patternScale");
            var patternScale = GetOptionalDouble(obj, "patternScale", 1.0);
            if (patternScale <= 0.0)
            {
                throw new ArgumentException("CAD hatchPolicy 'patternScale' must be > 0.");
            }

            EnsureNonNullIfPresent(obj, "patternAngleDeg");
            var patternAngleDeg = GetOptionalDouble(obj, "patternAngleDeg", 0.0);

            string? boundaryLayer = null;
            if (obj.TryGetValue("boundaryLayer", out var blEl) && blEl.ValueKind != JsonValueKind.Null)
            {
                boundaryLayer = GetOptionalStrictNonEmptyString(obj, "boundaryLayer");
            }

            return new CadWriteHatchPolicy
            {
                Associative = GetOptionalStrictBool(obj, "associative", defaultValue: true),
                BoundaryReferenceKey = GetOptionalStrictNonEmptyString(obj, "boundaryReferenceKey") ?? "hatchBoundaryId",
                BoundaryLayer = boundaryLayer,
                DefaultPattern = GetOptionalStrictNonEmptyString(obj, "defaultPattern") ?? "SOLID",
                PatternScale = patternScale,
                PatternAngleDeg = patternAngleDeg,
            };
        }

        private static CadWriteXDataPolicy ParseXDataPolicy(JsonElement el)
        {
            var obj = ParseNestedObject(el, "xdataPolicy");
            EnsureAllowedKeys(obj, "enabled", "regAppName", "includeUserText", "stampProvenance", "onOversizedValue");

            var regAppName = GetOptionalStrictNonEmptyString(obj, "regAppName") ?? "ROOKCAD";
            if (regAppName.Length > 31)
            {
                throw new ArgumentException("CAD xdataPolicy 'regAppName' must be at most 31 characters.");
            }

            var rawOverflow = GetOptionalStrictNonEmptyString(obj, "onOversizedValue") ?? "truncate_and_warn";
            var overflow = rawOverflow.ToLowerInvariant();
            if (!AllowedXDataOverflowPolicies.Contains(overflow))
            {
                throw new ArgumentException("CAD xdataPolicy 'onOversizedValue' must be 'truncate_and_warn' or 'fail'.");
            }

            return new CadWriteXDataPolicy
            {
                Enabled = GetOptionalStrictBool(obj, "enabled", defaultValue: true),
                RegAppName = regAppName,
                IncludeUserText = GetOptionalStrictBool(obj, "includeUserText", defaultValue: true),
                StampProvenance = GetOptionalStrictBool(obj, "stampProvenance", defaultValue: true),
                OnOversizedValue = overflow,
            };
        }

        private static CadWriteDrawOrderConfig ParseDrawOrderConfig(JsonElement el)
        {
            var obj = ParseNestedObject(el, "drawOrder");
            EnsureAllowedKeys(obj, "enabled", "layerOrder", "entityKindOrder");

            var layerOrder = GetOptionalUniqueStringArray(obj, "layerOrder", 1, 1000);
            var kindOrder = GetOptionalUniqueStringArray(obj, "entityKindOrder", 1, 5);
            if (kindOrder != null)
            {
                var normalizedKinds = new List<string>(kindOrder.Count);
                foreach (var k in kindOrder)
                {
                    var lower = k.ToLowerInvariant();
                    if (!AllowedDrawOrderKinds.Contains(lower))
                    {
                        throw new ArgumentException("CAD drawOrder 'entityKindOrder' entries must be from: hatch, curve, block, text, point.");
                    }

                    normalizedKinds.Add(lower);
                }

                kindOrder = normalizedKinds;
            }

            return new CadWriteDrawOrderConfig
            {
                Enabled = GetOptionalStrictBool(obj, "enabled", defaultValue: true),
                LayerOrder = layerOrder,
                EntityKindOrder = kindOrder ?? new[] { "hatch", "curve", "block", "text", "point" },
            };
        }

        private static CadEditDwgRequest ParseEditDwgRequest(Dictionary<string, JsonElement> args)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "filePath",
                "inPlace",
                "outputPath",
                "overwrite",
                "createBackup",
                "targetVersion",
                "allowLossyCodePageConversion",
                "createLayerIfMissing",
                "verifyAfterWrite",
                "reloadReferencingXrefs",
                "skipUnloadedXrefs",
                "maxAuditLines",
                "operationId",
                "operations");

            var filePath = GetRequiredNonEmptyString(args, "filePath");
            if (!HasDwgExtension(filePath))
            {
                throw new ArgumentException("CAD edit_dwg 'filePath' must have a .dwg extension.");
            }

            bool? inPlace = null;
            if (args.TryGetValue("inPlace", out var inPlaceEl))
            {
                if (inPlaceEl.ValueKind != JsonValueKind.True && inPlaceEl.ValueKind != JsonValueKind.False)
                {
                    throw new ArgumentException("CAD edit_dwg 'inPlace' must be a boolean.");
                }

                inPlace = inPlaceEl.GetBoolean();
            }

            var outputPath = GetOptionalStrictNonEmptyString(args, "outputPath");
            if (outputPath != null && !HasDwgExtension(outputPath))
            {
                throw new ArgumentException("CAD edit_dwg 'outputPath' must have a .dwg extension.");
            }

            bool effectiveInPlace;
            if (inPlace == true && outputPath != null)
            {
                throw new ArgumentException("CAD edit_dwg 'inPlace=true' and 'outputPath' are mutually exclusive.");
            }

            if (inPlace == false && outputPath == null)
            {
                throw new ArgumentException("CAD edit_dwg requires 'outputPath' when 'inPlace' is false.");
            }

            effectiveInPlace = outputPath == null;

            var rawVersion = GetOptionalStrictNonEmptyString(args, "targetVersion") ?? "preserve";
            var targetVersion = rawVersion.ToLowerInvariant();
            if (!AllowedRecoverVersions.Contains(targetVersion))
            {
                throw new ArgumentException(
                    "CAD edit_dwg 'targetVersion' must be one of: preserve, ac1014, ac1015, ac1018, ac1021, ac1024, ac1027, ac1032.");
            }

            var verifyAfterWrite = GetOptionalStrictBool(args, "verifyAfterWrite", defaultValue: true);
            if (!verifyAfterWrite)
            {
                throw new ArgumentException("CAD edit_dwg 'verifyAfterWrite' cannot be false (mandatory verification gate).");
            }

            var defaultReload = effectiveInPlace;
            var reloadReferencingXrefs = GetOptionalStrictBool(args, "reloadReferencingXrefs", defaultValue: defaultReload);

            if (!args.TryGetValue("operations", out var opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("CAD edit_dwg 'operations' is required and must be an array of 1..500 operation objects.");
            }

            var ops = new List<CadEditOperation>();
            var index = 0;
            foreach (var item in opsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"CAD edit_dwg operations[{index}] must be a JSON object.");
                }

                ops.Add(ParseEditOperation(item, index));
                index++;
                if (index > 500)
                {
                    throw new ArgumentException("CAD edit_dwg 'operations' must contain at most 500 operations.");
                }
            }

            if (ops.Count < 1)
            {
                throw new ArgumentException("CAD edit_dwg 'operations' must contain at least 1 operation.");
            }

            return new CadEditDwgRequest
            {
                FilePath = filePath,
                InPlace = inPlace,
                EffectiveInPlace = effectiveInPlace,
                OutputPath = outputPath,
                Overwrite = GetOptionalStrictBool(args, "overwrite", defaultValue: false),
                CreateBackup = GetOptionalStrictBool(args, "createBackup", defaultValue: true),
                TargetVersion = targetVersion,
                AllowLossyCodePageConversion = GetOptionalStrictBool(args, "allowLossyCodePageConversion", defaultValue: false),
                CreateLayerIfMissing = GetOptionalStrictBool(args, "createLayerIfMissing", defaultValue: false),
                VerifyAfterWrite = true,
                ReloadReferencingXrefs = reloadReferencingXrefs,
                SkipUnloadedXrefs = GetOptionalStrictBool(args, "skipUnloadedXrefs", defaultValue: true),
                MaxAuditLines = GetStrictBoundedInt(args, "maxAuditLines", 100, 1, 500, "edit_dwg"),
                OperationId = ValidateOptionalStrictOperationId(args, "operationId"),
                Operations = ops,
            };
        }

        private static CadEditOperation ParseEditOperation(JsonElement item, int index)
        {
            var obj = ParseNestedObject(item, $"operations[{index}]");
            var rawOp = GetRequiredNonEmptyString(obj, "op").ToLowerInvariant();
            if (!AllowedEditOps.Contains(rawOp))
            {
                throw new ArgumentException($"CAD edit_dwg operations[{index}].op '{TruncateForError(rawOp, 64)}' is invalid.");
            }

            var handle = GetRequiredHexHandle(obj, "handle");

            switch (rawOp)
            {
                case "set_layer":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "layer", "createLayerIfMissing");
                    var layer = GetRequiredNonEmptyString(obj, "layer");
                    bool? createMissing = null;
                    if (obj.TryGetValue("createLayerIfMissing", out var cmEl) && cmEl.ValueKind != JsonValueKind.Null)
                    {
                        if (cmEl.ValueKind != JsonValueKind.True && cmEl.ValueKind != JsonValueKind.False)
                        {
                            throw new ArgumentException($"CAD edit_dwg operations[{index}].createLayerIfMissing must be a boolean.");
                        }

                        createMissing = cmEl.GetBoolean();
                    }

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        Layer = layer,
                        CreateLayerIfMissing = createMissing,
                    };
                }
                case "set_text":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "text", "textStyle", "height");
                    if (!obj.TryGetValue("text", out var txtEl) || txtEl.ValueKind != JsonValueKind.String)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}].text must be a string.");
                    }

                    var text = txtEl.GetString() ?? string.Empty;
                    var textStyle = GetOptionalStrictNonEmptyString(obj, "textStyle");
                    double? height = null;
                    if (obj.ContainsKey("height"))
                    {
                        EnsureNonNullIfPresent(obj, "height");
                        var h = GetOptionalDouble(obj, "height", 0.0);
                        if (h <= 0.0)
                        {
                            throw new ArgumentException($"CAD edit_dwg operations[{index}].height must be > 0.");
                        }

                        height = h;
                    }

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        Text = text,
                        TextStyle = textStyle,
                        Height = height,
                    };
                }
                case "set_xdata":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "regAppName", "values", "remove");
                    var regAppName = GetRequiredNonEmptyString(obj, "regAppName");
                    if (regAppName.Length > 31)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}].regAppName must be at most 31 characters.");
                    }

                    var remove = GetOptionalStrictBool(obj, "remove", defaultValue: false);
                    var hasValuesProp = obj.TryGetValue("values", out var valuesEl) && valuesEl.ValueKind != JsonValueKind.Null;
                    if (remove && hasValuesProp)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}] cannot pass 'values' when 'remove' is true.");
                    }

                    Dictionary<string, string>? values = null;
                    if (!remove)
                    {
                        if (!hasValuesProp || valuesEl.ValueKind != JsonValueKind.Object)
                        {
                            throw new ArgumentException($"CAD edit_dwg operations[{index}].values must be a non-empty string map when remove is false.");
                        }

                        values = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var prop in valuesEl.EnumerateObject())
                        {
                            if (string.IsNullOrEmpty(prop.Name) || prop.Value.ValueKind != JsonValueKind.String)
                            {
                                throw new ArgumentException($"CAD edit_dwg operations[{index}].values entries must map non-empty string keys to string values.");
                            }

                            values[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }

                        if (values.Count == 0)
                        {
                            throw new ArgumentException($"CAD edit_dwg operations[{index}].values must contain at least 1 key/value pair.");
                        }
                    }

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        RegAppName = regAppName,
                        Values = values,
                        Remove = remove,
                    };
                }
                case "move_vertex":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "vertexIndex", "position", "delta");
                    if (!obj.TryGetValue("vertexIndex", out var viEl) ||
                        viEl.ValueKind != JsonValueKind.Number ||
                        !viEl.TryGetInt32(out var vertexIndex) ||
                        vertexIndex < 0)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}].vertexIndex must be an integer >= 0.");
                    }

                    var hasPos = obj.TryGetValue("position", out var posEl) && posEl.ValueKind != JsonValueKind.Null;
                    var hasDelta = obj.TryGetValue("delta", out var deltaEl) && deltaEl.ValueKind != JsonValueKind.Null;
                    if (hasPos == hasDelta)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}] requires strictly one of 'position' or 'delta'.");
                    }

                    var pos = hasPos ? GetFiniteDoubleArray2Or3(posEl, $"operations[{index}].position") : null;
                    var delta = hasDelta ? GetFiniteDoubleArray2Or3(deltaEl, $"operations[{index}].delta") : null;

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        VertexIndex = vertexIndex,
                        Position = pos,
                        Delta = delta,
                    };
                }
                case "set_attribute":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "tag", "value");
                    var tag = GetRequiredNonEmptyString(obj, "tag");
                    if (!obj.TryGetValue("value", out var valEl) || valEl.ValueKind != JsonValueKind.String)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}].value must be a string.");
                    }

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        Tag = tag,
                        Value = valEl.GetString() ?? string.Empty,
                    };
                }
                case "transform":
                {
                    EnsureAllowedKeys(obj, "op", "handle", "translation", "rotationDeg", "rotationOrigin", "scale", "scaleOrigin");
                    var translation = obj.ContainsKey("translation") ? GetRequiredVector3(obj, "translation") : null;
                    double? rotationDeg = null;
                    if (obj.ContainsKey("rotationDeg"))
                    {
                        EnsureNonNullIfPresent(obj, "rotationDeg");
                        rotationDeg = GetOptionalDouble(obj, "rotationDeg", 0.0);
                    }

                    var rotationOrigin = obj.ContainsKey("rotationOrigin") ? GetRequiredVector3(obj, "rotationOrigin") : null;
                    double? scale = null;
                    if (obj.ContainsKey("scale"))
                    {
                        EnsureNonNullIfPresent(obj, "scale");
                        var s = GetOptionalDouble(obj, "scale", 1.0);
                        if (s <= 0.0)
                        {
                            throw new ArgumentException($"CAD edit_dwg operations[{index}].scale must be > 0.");
                        }

                        scale = s;
                    }

                    var scaleOrigin = obj.ContainsKey("scaleOrigin") ? GetRequiredVector3(obj, "scaleOrigin") : null;

                    if (translation == null && !rotationDeg.HasValue && !scale.HasValue)
                    {
                        throw new ArgumentException($"CAD edit_dwg operations[{index}] requires at least one of 'translation', 'rotationDeg', or 'scale'.");
                    }

                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                        Translation = translation,
                        RotationDeg = rotationDeg,
                        RotationOrigin = rotationOrigin,
                        Scale = scale,
                        ScaleOrigin = scaleOrigin,
                    };
                }
                default: // erase
                    EnsureAllowedKeys(obj, "op", "handle");
                    return new CadEditOperation
                    {
                        Op = rawOp,
                        Handle = handle,
                    };
            }
        }

        private static CadImportToRhinoRequest ParseImportToRhinoRequest(
            Dictionary<string, JsonElement> args,
            uint? documentSerialNumber)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "filePath",
                "documentKey",
                "outputPath",
                "sidecarPath",
                "overwrite",
                "sourceUnits",
                "targetUnits",
                "spaces",
                "includeXrefs",
                "entityTypes",
                "layers",
                "xdataApp",
                "xdataKey",
                "layerPolicy",
                "targetRootLayer",
                "onExisting",
                "explodeBlocks",
                "includeInvisibleAttributes",
                "excludeGeneratedHatchBoundaries",
                "onUnsupportedGeometry",
                "operationId",
                "maxUnsupportedItems",
                "maxReturnedItems");

            var filePath = ParseOptionalLexicalPathWithExtension(args, "filePath", ".dwg", "CAD import_to_rhino 'filePath' must have a .dwg extension.");
            var documentKey = GetOptionalStrictNonEmptyString(args, "documentKey");
            if (filePath != null && documentKey != null)
            {
                throw new ArgumentException("CAD import_to_rhino 'filePath' and 'documentKey' are mutually exclusive.");
            }

            var outputPath = ParseOptionalLexicalPathWithExtension(args, "outputPath", ".3dm", "CAD import_to_rhino 'outputPath' must have a .3dm extension.");
            var sidecarPath = ParseOptionalLexicalPathWithExtension(args, "sidecarPath", ".json", "CAD import_to_rhino 'sidecarPath' must have a .json extension.");

            var sourceUnits = GetOptionalStrictNonEmptyString(args, "sourceUnits")?.ToLowerInvariant();
            if (sourceUnits != null && string.Equals(sourceUnits, "none", StringComparison.Ordinal))
            {
                throw new ArgumentException("CAD import_to_rhino 'sourceUnits' cannot be 'none'.");
            }

            var targetUnits = GetOptionalStrictNonEmptyString(args, "targetUnits")?.ToLowerInvariant();
            if (targetUnits != null && !AllowedImportTargetUnits.Contains(targetUnits))
            {
                throw new ArgumentException("CAD import_to_rhino 'targetUnits' must be a supported Rhino length unit.");
            }

            var spaces = GetOptionalStringArray(args, "spaces");
            if (spaces != null)
            {
                var normalizedSpaces = new List<string>(spaces.Count);
                foreach (var sp in spaces)
                {
                    var lower = sp.ToLowerInvariant();
                    if (lower != "model_space" && lower != "paper_space" && lower != "all_layouts")
                    {
                        throw new ArgumentException("CAD import_to_rhino 'spaces' entries must be 'model_space', 'paper_space', or 'all_layouts'.");
                    }

                    normalizedSpaces.Add(lower);
                }

                spaces = normalizedSpaces;
            }

            var layerPolicy = (GetOptionalStrictNonEmptyString(args, "layerPolicy") ?? "prefix_root").ToLowerInvariant();
            if (!AllowedImportLayerPolicies.Contains(layerPolicy))
            {
                throw new ArgumentException("CAD import_to_rhino 'layerPolicy' must be 'prefix_root' or 'preserve'.");
            }

            var onExisting = (GetOptionalStrictNonEmptyString(args, "onExisting") ?? "replace_by_identity").ToLowerInvariant();
            if (!AllowedImportOnExisting.Contains(onExisting))
            {
                throw new ArgumentException("CAD import_to_rhino 'onExisting' must be 'replace_by_identity', 'skip', or 'duplicate'.");
            }

            var onUnsupported = (GetOptionalStrictNonEmptyString(args, "onUnsupportedGeometry") ?? "skip_and_report").ToLowerInvariant();
            if (!AllowedUnsupportedPolicies.Contains(onUnsupported))
            {
                throw new ArgumentException("CAD import_to_rhino 'onUnsupportedGeometry' must be 'skip_and_report' or 'fail'.");
            }

            return new CadImportToRhinoRequest
            {
                FilePath = filePath,
                DocumentKey = documentKey,
                DocumentSerialNumber = documentSerialNumber,
                OutputPath = outputPath,
                SidecarPath = sidecarPath,
                Overwrite = GetOptionalStrictBool(args, "overwrite", defaultValue: false),
                SourceUnits = sourceUnits,
                TargetUnits = targetUnits,
                Spaces = spaces,
                IncludeXrefs = GetOptionalStrictBool(args, "includeXrefs", defaultValue: true),
                EntityTypes = GetOptionalStringArray(args, "entityTypes"),
                Layers = GetOptionalStringArray(args, "layers"),
                XdataApp = GetOptionalStrictNonEmptyString(args, "xdataApp"),
                XdataKey = GetOptionalStrictNonEmptyString(args, "xdataKey"),
                LayerPolicy = layerPolicy,
                TargetRootLayer = GetOptionalStrictNonEmptyString(args, "targetRootLayer") ?? "RookCad",
                OnExisting = onExisting,
                ExplodeBlocks = GetOptionalStrictBool(args, "explodeBlocks", defaultValue: false),
                IncludeInvisibleAttributes = GetOptionalStrictBool(args, "includeInvisibleAttributes", defaultValue: false),
                ExcludeGeneratedHatchBoundaries = GetOptionalStrictBool(args, "excludeGeneratedHatchBoundaries", defaultValue: true),
                OnUnsupportedGeometry = onUnsupported,
                OperationId = ValidateOptionalStrictOperationId(args, "operationId"),
                MaxUnsupportedItems = GetStrictBoundedInt(args, "maxUnsupportedItems", 100, 0, 1000, "import_to_rhino"),
                MaxReturnedItems = GetStrictBoundedInt(args, "maxReturnedItems", 200, 0, 1000, "import_to_rhino"),
            };
        }

        private static CadDiffRequest ParseDiffRequest(
            Dictionary<string, JsonElement> args,
            uint? documentSerialNumber)
        {
            EnsureAllowedKeys(
                args,
                "op",
                "rhino",
                "cad",
                "matching",
                "tolerances",
                "ownershipManifest",
                "includeMatched",
                "maxFindings");

            CadDiffRhinoSelector? rhinoSel = null;
            if (args.TryGetValue("rhino", out var rhinoEl) && rhinoEl.ValueKind != JsonValueKind.Null)
            {
                var rObj = ParseNestedObject(rhinoEl, "rhino");
                EnsureAllowedKeys(rObj, "parentLayers", "layers", "objectIds", "includeSublayers", "includeHidden", "includeLocked");
                rhinoSel = new CadDiffRhinoSelector
                {
                    ParentLayers = GetOptionalStringArray(rObj, "parentLayers"),
                    Layers = GetOptionalStringArray(rObj, "layers"),
                    ObjectIds = GetOptionalStringArray(rObj, "objectIds"),
                    IncludeSublayers = GetOptionalStrictBool(rObj, "includeSublayers", defaultValue: true),
                    IncludeHidden = GetOptionalStrictBool(rObj, "includeHidden", defaultValue: false),
                    IncludeLocked = GetOptionalStrictBool(rObj, "includeLocked", defaultValue: true),
                };
            }

            CadDiffCadSelector? cadSel = null;
            if (args.TryGetValue("cad", out var cadEl) && cadEl.ValueKind != JsonValueKind.Null)
            {
                var cObj = ParseNestedObject(cadEl, "cad");
                EnsureAllowedKeys(cObj, "filePath", "documentKey", "spaces", "includeXrefs", "layers", "entityTypes", "sourceUnits");
                var filePath = ParseOptionalLexicalPathWithExtension(cObj, "filePath", ".dwg", "CAD diff cad.filePath must have a .dwg extension.");
                var documentKey = GetOptionalStrictNonEmptyString(cObj, "documentKey");
                if (filePath != null && documentKey != null)
                {
                    throw new ArgumentException("CAD diff 'cad.filePath' and 'cad.documentKey' are mutually exclusive.");
                }

                var spaces = GetOptionalStringArray(cObj, "spaces");
                if (spaces != null)
                {
                    var normalizedSpaces = new List<string>(spaces.Count);
                    foreach (var sp in spaces)
                    {
                        var lower = sp.ToLowerInvariant();
                        if (lower != "model_space" && lower != "paper_space" && lower != "all_layouts")
                        {
                            throw new ArgumentException("CAD diff 'cad.spaces' entries must be 'model_space', 'paper_space', or 'all_layouts'.");
                        }

                        normalizedSpaces.Add(lower);
                    }

                    spaces = normalizedSpaces;
                }

                var sourceUnits = GetOptionalStrictNonEmptyString(cObj, "sourceUnits")?.ToLowerInvariant();
                if (sourceUnits != null && string.Equals(sourceUnits, "none", StringComparison.Ordinal))
                {
                    throw new ArgumentException("CAD diff 'cad.sourceUnits' cannot be 'none'.");
                }

                cadSel = new CadDiffCadSelector
                {
                    FilePath = filePath,
                    DocumentKey = documentKey,
                    Spaces = spaces,
                    IncludeXrefs = GetOptionalStrictBool(cObj, "includeXrefs", defaultValue: true),
                    Layers = GetOptionalStringArray(cObj, "layers"),
                    EntityTypes = GetOptionalStringArray(cObj, "entityTypes"),
                    SourceUnits = sourceUnits,
                };
            }

            CadDiffMatchingOptions? matching = null;
            if (args.TryGetValue("matching", out var matchEl) && matchEl.ValueKind != JsonValueKind.Null)
            {
                var mObj = ParseNestedObject(matchEl, "matching");
                EnsureAllowedKeys(mObj, "matchBy", "keyName", "rhinoKeyName", "cadKeySource", "xdataRegAppName", "groupByKey", "excludeLegacyUnstampedHatchBoundaries");
                var matchBy = (GetOptionalStrictNonEmptyString(mObj, "matchBy") ?? "provenance").ToLowerInvariant();
                if (!AllowedDiffMatchBy.Contains(matchBy))
                {
                    throw new ArgumentException("CAD diff matching.matchBy must be 'provenance', 'handle', or 'user_key'.");
                }

                var keyName = GetOptionalStrictNonEmptyString(mObj, "keyName");
                if (matchBy == "user_key" && string.IsNullOrWhiteSpace(keyName))
                {
                    throw new ArgumentException("CAD diff matching.keyName is required when matchBy='user_key'.");
                }

                var cadKeySource = (GetOptionalStrictNonEmptyString(mObj, "cadKeySource") ?? "auto").ToLowerInvariant();
                if (!AllowedDiffCadKeySource.Contains(cadKeySource))
                {
                    throw new ArgumentException("CAD diff matching.cadKeySource must be 'auto', 'xdata', or 'attribute'.");
                }

                var regAppName = GetOptionalStrictNonEmptyString(mObj, "xdataRegAppName") ?? "ROOKCAD";
                if (regAppName.Length > 31)
                {
                    throw new ArgumentException("CAD diff matching.xdataRegAppName must be at most 31 characters.");
                }

                matching = new CadDiffMatchingOptions
                {
                    MatchBy = matchBy,
                    KeyName = keyName,
                    RhinoKeyName = GetOptionalStrictNonEmptyString(mObj, "rhinoKeyName"),
                    CadKeySource = cadKeySource,
                    XdataRegAppName = regAppName,
                    GroupByKey = GetOptionalStrictBool(mObj, "groupByKey", defaultValue: false),
                    ExcludeLegacyUnstampedHatchBoundaries = GetOptionalStrictBool(mObj, "excludeLegacyUnstampedHatchBoundaries", defaultValue: true),
                };
            }

            CadDiffTolerances? tolerances = null;
            if (args.TryGetValue("tolerances", out var tolEl) && tolEl.ValueKind != JsonValueKind.Null)
            {
                var tObj = ParseNestedObject(tolEl, "tolerances");
                EnsureAllowedKeys(tObj, "areaRelativeTolerance", "areaAbsoluteTolerance", "positionTolerance", "checkPosition", "textCaseSensitive", "textNormalizeWhitespace");
                EnsureNonNullIfPresent(tObj, "areaRelativeTolerance");
                EnsureNonNullIfPresent(tObj, "areaAbsoluteTolerance");
                EnsureNonNullIfPresent(tObj, "positionTolerance");

                var areaRel = GetOptionalDouble(tObj, "areaRelativeTolerance", 0.001);
                var areaAbs = GetOptionalDouble(tObj, "areaAbsoluteTolerance", 0.0001);
                var posTol = GetOptionalDouble(tObj, "positionTolerance", 0.01);
                if (areaRel < 0.0 || areaAbs < 0.0 || posTol < 0.0)
                {
                    throw new ArgumentException("CAD diff tolerance values must be finite numbers >= 0.");
                }

                tolerances = new CadDiffTolerances
                {
                    AreaRelativeTolerance = areaRel,
                    AreaAbsoluteTolerance = areaAbs,
                    PositionTolerance = posTol,
                    CheckPosition = GetOptionalStrictBool(tObj, "checkPosition", defaultValue: true),
                    TextCaseSensitive = GetOptionalStrictBool(tObj, "textCaseSensitive", defaultValue: false),
                    TextNormalizeWhitespace = GetOptionalStrictBool(tObj, "textNormalizeWhitespace", defaultValue: true),
                };
            }

            CadDiffOwnershipManifest? manifest = null;
            if (args.TryGetValue("ownershipManifest", out var ownEl) && ownEl.ValueKind != JsonValueKind.Null)
            {
                var oObj = ParseNestedObject(ownEl, "ownershipManifest");
                EnsureAllowedKeys(oObj, "layers", "defaultOwner");
                Dictionary<string, string>? layerMap = null;
                if (oObj.TryGetValue("layers", out var layersEl) && layersEl.ValueKind != JsonValueKind.Null)
                {
                    if (layersEl.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException("CAD diff ownershipManifest.layers must be an object mapping layer patterns to owners.");
                    }

                    layerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in layersEl.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.String)
                        {
                            throw new ArgumentException("CAD diff ownershipManifest.layers must map non-empty layer patterns to owner strings.");
                        }

                        var pat = prop.Name.Trim();
                        var ownerVal = (prop.Value.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                        if (!AllowedDiffOwners.Contains(ownerVal))
                        {
                            throw new ArgumentException($"CAD diff ownershipManifest.layers['{TruncateForError(pat, 64)}'] must be rhino_owned, dwg_owned, shared, or ignored.");
                        }

                        if (layerMap.ContainsKey(pat))
                        {
                            throw new ArgumentException($"CAD diff ownershipManifest.layers contains case-duplicate pattern '{TruncateForError(pat, 64)}'.");
                        }

                        layerMap[pat] = ownerVal;
                    }
                }

                var defaultOwner = (GetOptionalStrictNonEmptyString(oObj, "defaultOwner") ?? "shared").ToLowerInvariant();
                if (!AllowedDiffOwners.Contains(defaultOwner))
                {
                    throw new ArgumentException("CAD diff ownershipManifest.defaultOwner must be rhino_owned, dwg_owned, shared, or ignored.");
                }

                manifest = new CadDiffOwnershipManifest
                {
                    Layers = layerMap,
                    DefaultOwner = defaultOwner,
                };
            }

            return new CadDiffRequest
            {
                DocumentSerialNumber = documentSerialNumber,
                Rhino = rhinoSel,
                Cad = cadSel,
                Matching = matching,
                Tolerances = tolerances,
                OwnershipManifest = manifest,
                IncludeMatched = GetOptionalStrictBool(args, "includeMatched", defaultValue: false),
                MaxFindings = GetStrictBoundedInt(args, "maxFindings", 200, 1, 2000, "diff"),
            };
        }

        private static string? ParseOptionalLexicalPathWithExtension(
            Dictionary<string, JsonElement> args,
            string fieldName,
            string requiredExtension,
            string invalidExtMessage)
        {
            var raw = GetOptionalStrictNonEmptyString(args, fieldName);
            if (raw == null)
            {
                return null;
            }

            ValidateLexicalPathPolicyBeforeExtension(raw, fieldName);
            if (!string.Equals(Path.GetExtension(raw), requiredExtension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(invalidExtMessage);
            }

            return raw;
        }

        private static void ValidateLexicalPathPolicyBeforeExtension(string rawPath, string fieldName)
        {
            var trimmed = rawPath.Trim();
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                throw new CadPathPolicyException($"CAD path '{fieldName}' must be a rooted local drive path (UNC and extended device prefixes are disallowed).");
            }

            var colonIdx = trimmed.IndexOf(':', 2);
            if (colonIdx >= 2)
            {
                throw new CadPathPolicyException($"CAD path '{fieldName}' contains disallowed alternate data stream or colon syntax.");
            }

            if (trimmed.EndsWith(".", StringComparison.Ordinal))
            {
                throw new CadPathPolicyException($"CAD path '{fieldName}' cannot end with a trailing dot.");
            }

            var fileName = Path.GetFileName(trimmed);
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (!string.IsNullOrEmpty(stem) && IsLexicalReservedDosName(stem))
            {
                throw new CadPathPolicyException($"CAD path '{fieldName}' uses reserved Windows device name '{fileName}'.");
            }
        }

        private static bool IsLexicalReservedDosName(string stem)
        {
            var u = stem.Trim().ToUpperInvariant();
            if (u == "CON" || u == "PRN" || u == "AUX" || u == "NUL")
            {
                return true;
            }

            if (u.Length == 4 && (u.StartsWith("COM", StringComparison.Ordinal) || u.StartsWith("LPT", StringComparison.Ordinal)))
            {
                return u[3] >= '1' && u[3] <= '9';
            }

            return false;
        }

        private static Dictionary<string, JsonElement> ParseNestedObject(JsonElement el, string path)
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"CAD property '{path}' must be a JSON object.");
            }

            var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in el.EnumerateObject())
            {
                args[prop.Name] = prop.Value.Clone();
            }

            return args;
        }

        private static double[] GetFiniteDoubleArray2Or3(JsonElement value, string fieldName)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"CAD property '{fieldName}' must be a 2- or 3-element numeric array.");
            }

            var list = new List<double>(3);
            foreach (var element in value.EnumerateArray())
            {
                if (list.Count >= 3 ||
                    element.ValueKind != JsonValueKind.Number ||
                    !element.TryGetDouble(out var num) ||
                    double.IsNaN(num) ||
                    double.IsInfinity(num))
                {
                    throw new ArgumentException($"CAD property '{fieldName}' must contain 2 or 3 finite numbers.");
                }

                list.Add(num);
            }

            if (list.Count < 2 || list.Count > 3)
            {
                throw new ArgumentException($"CAD property '{fieldName}' must contain 2 or 3 finite numbers.");
            }

            return list.ToArray();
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
            out uint? documentSerialNumber,
            out ApiResponse? error)
        {
            documentSerialNumber = null;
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
                serial <= 0 ||
                serial > uint.MaxValue)
            {
                error = Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD property 'documentSerialNumber' must be a positive integer.",
                    400);
                return true;
            }

            documentSerialNumber = (uint)serial;
            return false;
        }

        private static void EnsureAllowedKeys(Dictionary<string, JsonElement> args, params string[] allowed)
        {
            var set = new HashSet<string>(allowed, StringComparer.Ordinal);
            foreach (var key in args.Keys)
            {
                if (!set.Contains(key))
                {
                    throw new ArgumentException($"Unexpected CAD request property '{TruncateForError(key, 64)}'.");
                }
            }
        }

        private static string TruncateForError(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value) || value!.Length <= maxLen)
            {
                return value ?? string.Empty;
            }

            return value.Substring(0, maxLen) + "...";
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

        private static int GetStrictBoundedInt(
            Dictionary<string, JsonElement> args,
            string name,
            int defaultValue,
            int min,
            int max,
            string op)
        {
            EnsureNonNullIfPresent(args, name);
            var value = GetOptionalInt(args, name, defaultValue);
            if (value < min || value > max)
            {
                throw new ArgumentException($"CAD {op} '{name}' must be between {min} and {max}.");
            }

            return value;
        }

        private static bool GetOptionalStrictBool(Dictionary<string, JsonElement> args, string name, bool defaultValue)
        {
            EnsureNonNullIfPresent(args, name);
            return GetOptionalBool(args, name, defaultValue);
        }

        private static string GetRequiredNonEmptyString(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"CAD property '{name}' is required and must be a non-empty string.");
            }

            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException($"CAD property '{name}' must not be blank.");
            }

            return text!.Trim();
        }

        private static string? GetOptionalStrictNonEmptyString(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"CAD property '{name}' must be a non-empty string when provided.");
            }

            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException($"CAD property '{name}' must not be blank when provided.");
            }

            return text!.Trim();
        }

        private static void EnsureKeysAbsent(Dictionary<string, JsonElement> args, params string[] forbidden)
        {
            foreach (var key in forbidden)
            {
                if (args.ContainsKey(key))
                {
                    throw new ArgumentException($"CAD parameter '{key}' is not allowed for this action.");
                }
            }
        }

        private static void EnsureNonNullIfPresent(Dictionary<string, JsonElement> args, string key)
        {
            if (args.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Null)
            {
                throw new ArgumentException($"CAD property '{key}' cannot be null.");
            }
        }

        private static void EnsureAllFalseOrAbsent(Dictionary<string, JsonElement> args, string action)
        {
            if (args.TryGetValue("all", out var value) && value.ValueKind != JsonValueKind.False)
            {
                throw new ArgumentException($"CAD parameter 'all' is not allowed with action '{action}'.");
            }
        }

        private static IReadOnlyList<string> GetRequiredUniqueStringArray(
            Dictionary<string, JsonElement> args,
            string name,
            int minItems,
            int maxItems)
        {
            var items = GetOptionalUniqueStringArray(args, name, minItems, maxItems);
            if (items == null || items.Count < minItems)
            {
                throw new ArgumentException($"CAD property '{name}' is required and must contain {minItems}..{maxItems} items.");
            }

            return items;
        }

        private static IReadOnlyList<string>? GetOptionalUniqueStringArray(
            Dictionary<string, JsonElement> args,
            string name,
            int minItems,
            int maxItems)
        {
            if (!args.TryGetValue(name, out var value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"CAD property '{name}' must be a non-empty array of unique strings.");
            }

            var items = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
                {
                    throw new ArgumentException($"CAD property '{name}' must contain only non-empty strings.");
                }

                var trimmed = element.GetString()!.Trim();
                if (!seen.Add(trimmed))
                {
                    throw new ArgumentException($"CAD property '{name}' contains duplicate entry '{trimmed}'.");
                }

                items.Add(trimmed);
            }

            if (items.Count < minItems || items.Count > maxItems)
            {
                throw new ArgumentException($"CAD property '{name}' must contain between {minItems} and {maxItems} items.");
            }

            return items;
        }

        private static string? ValidateOptionalStrictOperationId(Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"CAD property '{name}' must be a non-empty string when provided.");
            }

            var id = value.GetString();
            if (string.IsNullOrEmpty(id))
            {
                throw new ArgumentException($"CAD property '{name}' must not be blank when provided.");
            }

            if (id!.Length > 64)
            {
                throw new ArgumentException("CAD 'operationId' must be at most 64 characters.");
            }

            foreach (var ch in id)
            {
                var ok = (ch >= 'A' && ch <= 'Z') ||
                         (ch >= 'a' && ch <= 'z') ||
                         (ch >= '0' && ch <= '9') ||
                         ch == '.' || ch == '_' || ch == '-';
                if (!ok)
                {
                    throw new ArgumentException("CAD 'operationId' may only contain ASCII letters, digits, '.', '_', and '-'.");
                }
            }

            return id;
        }

        private static bool HasDwgExtension(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   string.Equals(Path.GetExtension(path.Trim()), ".dwg", StringComparison.OrdinalIgnoreCase);
        }

        private ApiResponse EnforceEnvelopeSizeCap(string op, ApiResponse response)
        {
            var dataNode = response.Data as JsonNode ?? JsonSerializer.SerializeToNode(response.Data, JsonOptions);
            var diagNode = response.Diagnostic as JsonNode ?? (response.Diagnostic != null ? JsonSerializer.SerializeToNode(response.Diagnostic, JsonOptions) : null);

            if (MeasureEnvelopeBytes(response.Success, dataNode, diagNode) <= MaxBridgeEnvelopeBytes)
            {
                return response;
            }

            if (dataNode is JsonObject rootObj)
            {
                TryTrimEnvelopeArrays(rootObj, response.Success, diagNode);
                if (MeasureEnvelopeBytes(response.Success, rootObj, diagNode) <= MaxBridgeEnvelopeBytes)
                {
                    response.Data = rootObj;
                    return response;
                }

                if (rootObj["resultData"] is JsonObject receiptDataObj)
                {
                    TryTrimEnvelopeArrays(receiptDataObj, response.Success, diagNode, rootObj);
                    if (MeasureEnvelopeBytes(response.Success, rootObj, diagNode) <= MaxBridgeEnvelopeBytes)
                    {
                        response.Data = rootObj;
                        return response;
                    }

                    rootObj["resultData"] = BuildCompactResultDataNode(receiptDataObj, rootObj);
                    rootObj["envelopeTruncated"] = true;
                    if (MeasureEnvelopeBytes(response.Success, rootObj, diagNode) <= MaxBridgeEnvelopeBytes)
                    {
                        response.Data = rootObj;
                        return response;
                    }
                }

                if (rootObj.TryGetPropertyValue("details", out var detailsNode) &&
                    detailsNode != null &&
                    Encoding.UTF8.GetByteCount(detailsNode.ToJsonString(JsonOptions)) > 2048)
                {
                    rootObj["details"] = BuildBoundedDetailsNode(detailsNode as JsonObject);
                    rootObj["envelopeTruncated"] = true;
                    if (MeasureEnvelopeBytes(response.Success, rootObj, diagNode) <= MaxBridgeEnvelopeBytes)
                    {
                        response.Data = rootObj;
                        return response;
                    }
                }

                if (TruncateOversizedEnvelopeScalars(rootObj, diagNode))
                {
                    rootObj["envelopeTruncated"] = true;
                    if (MeasureEnvelopeBytes(response.Success, rootObj, diagNode) <= MaxBridgeEnvelopeBytes)
                    {
                        response.Data = rootObj;
                        return response;
                    }
                }
            }

            if (diagNode is JsonObject oversizedDiag &&
                oversizedDiag["recommendedNextStep"] is JsonValue diagStepVal &&
                diagStepVal.TryGetValue<string>(out var diagStepText) &&
                diagStepText.Length > 512)
            {
                oversizedDiag["recommendedNextStep"] = TruncateForError(diagStepText, 512);
            }

            if (!response.Success)
            {
                var compactFail = BuildCompactErrorEnvelope(op, dataNode as JsonObject, diagNode);
                return new ApiResponse
                {
                    Success = false,
                    Data = compactFail,
                    HttpStatus = response.HttpStatus,
                    Diagnostic = MeasureEnvelopeBytes(false, compactFail, diagNode) <= MaxBridgeEnvelopeBytes ? diagNode : null,
                };
            }

            if (string.Equals(op, "operation_receipt", StringComparison.Ordinal) &&
                dataNode is JsonObject receiptRoot)
            {
                var compactReceipt = BuildCompactReceiptEnvelope(receiptRoot, diagNode);
                return new ApiResponse
                {
                    Success = true,
                    Data = compactReceipt,
                    HttpStatus = response.HttpStatus,
                    Diagnostic = diagNode != null && MeasureEnvelopeBytes(true, compactReceipt, diagNode) <= MaxBridgeEnvelopeBytes
                        ? diagNode
                        : null,
                };
            }

            if (dataNode is JsonObject committedRoot &&
                committedRoot["commitState"] is JsonValue commitVal &&
                commitVal.TryGetValue<string>(out var commitState) &&
                string.Equals(commitState, "committed", StringComparison.Ordinal))
            {
                var compactSuccess = BuildCompactCommittedSuccessEnvelope(committedRoot);
                return new ApiResponse
                {
                    Success = true,
                    Data = compactSuccess,
                    HttpStatus = response.HttpStatus,
                    Diagnostic = diagNode != null && MeasureEnvelopeBytes(true, compactSuccess, diagNode) <= MaxBridgeEnvelopeBytes
                        ? diagNode
                        : null,
                };
            }

            return new ApiResponse
            {
                Success = false,
                Data = new JsonObject
                {
                    ["errorCode"] = "response_too_large",
                    ["message"] = $"CAD '{op}' response exceeded maximum bridge envelope size ({MaxBridgeEnvelopeBytes} bytes) after truncation.",
                    ["retryable"] = false,
                    ["outcome"] = "not_committed",
                    ["recommendedNextStep"] = "Reduce 'maxAuditLines'/'maxFonts'/'maxProxies'/'maxXrefs'/'limit' and retry.",
                },
                HttpStatus = 400,
                Diagnostic = BuildDiagnosticForReason("response_too_large", op),
            };
        }

        private static bool TruncateOversizedEnvelopeScalars(JsonObject rootObj, JsonNode? diagNode)
        {
            var changed = false;
            changed |= TruncateJsonStringField(rootObj, "message", 512);
            changed |= TruncateJsonStringField(rootObj, "recommendedNextStep", 512);
            changed |= TruncateJsonStringField(rootObj, "resultSummary", 512);
            changed |= TruncateJsonStringField(rootObj, "sourcePath", 512);
            changed |= TruncateJsonStringField(rootObj, "outputPath", 512);
            changed |= TruncateJsonStringField(rootObj, "backupPath", 512);

            if (rootObj["resultData"] is JsonObject receiptDataObj)
            {
                changed |= TruncateJsonStringField(receiptDataObj, "message", 512);
                changed |= TruncateJsonStringField(receiptDataObj, "recommendedNextStep", 512);
            }

            if (diagNode is JsonObject diagObj)
            {
                changed |= TruncateJsonStringField(diagObj, "recommendedNextStep", 512);
            }

            return changed;
        }

        private static bool TruncateJsonStringField(JsonObject obj, string key, int maxChars)
        {
            if (obj[key] is JsonValue val &&
                val.TryGetValue<string>(out var s) &&
                s.Length > maxChars)
            {
                obj[key] = TruncateForError(s, maxChars);
                return true;
            }

            return false;
        }

        private static void CopyStringFieldBounded(JsonObject source, JsonObject target, string key, int maxChars)
        {
            if (source[key] is JsonValue val && val.TryGetValue<string>(out var s))
            {
                target[key] = s.Length > maxChars ? TruncateForError(s, maxChars) : s;
            }
        }

        private static void CopyScalarFieldIfFits(JsonObject source, JsonObject target, string key)
        {
            if (source.TryGetPropertyValue(key, out var node) && node != null)
            {
                target[key] = node.DeepClone();
            }
        }

        private static JsonObject BuildCompactErrorEnvelope(string op, JsonObject? source, JsonNode? diagNode)
        {
            var compact = new JsonObject();
            if (source != null)
            {
                CopyStringFieldBounded(source, compact, "errorCode", 128);
            }

            if (!compact.ContainsKey("errorCode"))
            {
                compact["errorCode"] = MapErrorCode(CadErrorCode.InternalError);
            }

            if (source != null && source["message"] is JsonValue msgVal && msgVal.TryGetValue<string>(out var origMsg) && !string.IsNullOrEmpty(origMsg))
            {
                compact["message"] = TruncateForError(origMsg, 256);
            }
            else
            {
                compact["message"] = $"CAD '{op}' error response exceeded maximum bridge envelope size ({MaxBridgeEnvelopeBytes} bytes).";
            }

            if (source != null && source["retryable"] is JsonValue retryVal && retryVal.TryGetValue<bool>(out var retryable))
            {
                compact["retryable"] = retryable;
            }
            else
            {
                compact["retryable"] = false;
            }

            if (source != null && source["outcome"] is JsonValue outcomeVal && outcomeVal.TryGetValue<string>(out var outcome) && !string.IsNullOrEmpty(outcome))
            {
                compact["outcome"] = TruncateForError(outcome, 64);
            }
            else
            {
                compact["outcome"] = "indeterminate";
            }

            if (source != null)
            {
                CopyStringFieldBounded(source, compact, "operationId", 64);
                CopyStringFieldBounded(source, compact, "hostSessionId", 128);
                CopyStringFieldBounded(source, compact, "autocadErrorStatus", 128);
                CopyStringFieldBounded(source, compact, "recommendedNextStep", 512);
                if (source.TryGetPropertyValue("details", out var detailsNode) && detailsNode != null)
                {
                    compact["details"] = BuildBoundedDetailsNode(detailsNode as JsonObject) ?? detailsNode.DeepClone();
                }

                if (source.TryGetPropertyValue("survivingPaths", out var sp) && sp != null)
                {
                    compact["survivingPaths"] = BuildCompactSurvivingPathsNode(sp);
                }
            }

            compact["envelopeTruncated"] = true;
            return compact;
        }

        private static JsonObject BuildCompactReceiptEnvelope(JsonObject source, JsonNode? diagNode)
        {
            var compact = new JsonObject();
            CopyStringFieldBounded(source, compact, "hostSessionId", 128);
            CopyStringFieldBounded(source, compact, "operationId", 64);
            CopyStringFieldBounded(source, compact, "op", 64);
            CopyStringFieldBounded(source, compact, "state", 32);
            CopyStringFieldBounded(source, compact, "outcome", 64);
            CopyScalarFieldIfFits(source, compact, "retryable");
            CopyScalarFieldIfFits(source, compact, "httpStatus");
            CopyStringFieldBounded(source, compact, "errorCode", 128);
            CopyStringFieldBounded(source, compact, "message", 256);
            CopyStringFieldBounded(source, compact, "startedUtc", 64);
            CopyStringFieldBounded(source, compact, "updatedUtc", 64);
            CopyStringFieldBounded(source, compact, "completedUtc", 64);
            CopyStringFieldBounded(source, compact, "expiresUtc", 64);
            CopyStringFieldBounded(source, compact, "recommendedNextStep", 512);
            CopyStringFieldBounded(source, compact, "autocadErrorStatus", 128);
            if (source.TryGetPropertyValue("details", out var detailsNode) && detailsNode != null)
            {
                compact["details"] = BuildBoundedDetailsNode(detailsNode as JsonObject) ?? detailsNode.DeepClone();
            }

            if (source.TryGetPropertyValue("survivingPaths", out var sp) && sp != null)
            {
                compact["survivingPaths"] = BuildCompactSurvivingPathsNode(sp);
            }

            compact["resultData"] = BuildCompactResultDataNode(source["resultData"] as JsonObject, source);
            compact["envelopeTruncated"] = true;
            return compact;
        }

        private static JsonNode BuildCompactSurvivingPathsNode(JsonNode source)
        {
            var rawBytes = Encoding.UTF8.GetByteCount(source.ToJsonString(JsonOptions));
            if (rawBytes <= 4096)
            {
                return source.DeepClone();
            }

            var locator = new JsonObject();
            if (source is JsonObject obj)
            {
                CopyStringFieldBounded(obj, locator, "manifestPath", 512);
                CopyStringFieldBounded(obj, locator, "stageRoot", 512);
                CopyScalarFieldIfFits(obj, locator, "totalPlanned");
                CopyScalarFieldIfFits(obj, locator, "publishedCount");
                CopyScalarFieldIfFits(obj, locator, "failedIndex");
                CopyScalarFieldIfFits(obj, locator, "manifestStale");
                if (obj.TryGetPropertyValue("failedFile", out var ff) && ff is JsonObject ffObj)
                {
                    var ffBytes = Encoding.UTF8.GetByteCount(ffObj.ToJsonString(JsonOptions));
                    if (ffBytes <= 2048)
                    {
                        locator["failedFile"] = ffObj.DeepClone();
                    }
                }
            }
            else if (source is JsonArray arr)
            {
                locator["entryCount"] = arr.Count;
                if (arr.Count > 0 && arr[0] is JsonObject firstObj)
                {
                    var firstBytes = Encoding.UTF8.GetByteCount(firstObj.ToJsonString(JsonOptions));
                    if (firstBytes <= 1536)
                    {
                        locator["firstEntry"] = firstObj.DeepClone();
                    }
                }
            }

            locator["truncated"] = true;
            return locator;
        }

        private static JsonObject BuildCompactCommittedSuccessEnvelope(JsonObject source)
        {
            var compact = new JsonObject
            {
                ["commitState"] = "committed",
            };
            CopyStringFieldBounded(source, compact, "hostSessionId", 128);
            CopyStringFieldBounded(source, compact, "operationId", 64);
            CopyStringFieldBounded(source, compact, "mode", 64);
            CopyStringFieldBounded(source, compact, "bundleId", 64);
            CopyStringFieldBounded(source, compact, "targetVersion", 32);
            CopyStringFieldBounded(source, compact, "targetUnits", 32);
            CopyStringFieldBounded(source, compact, "writtenVersion", 32);
            CopyStringFieldBounded(source, compact, "filePath", 512);
            CopyStringFieldBounded(source, compact, "outputPath", 512);
            CopyStringFieldBounded(source, compact, "model3dmPath", 512);
            CopyStringFieldBounded(source, compact, "sidecarPath", 512);
            CopyStringFieldBounded(source, compact, "observedUtc", 64);
            CopyScalarFieldIfFits(source, compact, "rhinoDocumentSerialNumber");
            CopyScalarFieldIfFits(source, compact, "totalExportedFiles");
            CopyScalarFieldIfFits(source, compact, "totalExportedEntities");
            CopyScalarFieldIfFits(source, compact, "importedCount");
            CopyScalarFieldIfFits(source, compact, "replacedCount");
            CopyScalarFieldIfFits(source, compact, "skippedCount");
            CopyScalarFieldIfFits(source, compact, "unsupportedCount");
            CopyScalarFieldIfFits(source, compact, "appliedCount");
            if (source.ContainsKey("files"))
            {
                compact["filesReturnedCount"] = 0;
                compact["filesTruncated"] = true;
            }

            if (source.ContainsKey("results") || source.ContainsKey("records"))
            {
                compact["returnedCount"] = 0;
                compact["truncated"] = true;
            }

            compact["envelopeTruncated"] = true;
            return compact;
        }

        private static JsonObject BuildCompactResultDataNode(JsonObject? resultData, JsonObject receiptRoot)
        {
            var compact = new JsonObject();
            var isCommitted =
                (resultData?["commitState"] is JsonValue csVal && csVal.TryGetValue<string>(out var cs) && string.Equals(cs, "committed", StringComparison.Ordinal)) ||
                (receiptRoot["outcome"] is JsonValue outVal && outVal.TryGetValue<string>(out var outcome) && string.Equals(outcome, "committed", StringComparison.Ordinal)) ||
                (receiptRoot["state"] is JsonValue stVal && stVal.TryGetValue<string>(out var st) && string.Equals(st, "completed", StringComparison.Ordinal));

            if (isCommitted && resultData != null)
            {
                compact["commitState"] = "committed";
                CopyStringFieldBounded(resultData, compact, "mode", 64);
                CopyStringFieldBounded(resultData, compact, "bundleId", 64);
                CopyStringFieldBounded(resultData, compact, "model3dmPath", 512);
                CopyStringFieldBounded(resultData, compact, "sidecarPath", 512);
                CopyScalarFieldIfFits(resultData, compact, "totalExportedFiles");
                CopyScalarFieldIfFits(resultData, compact, "totalExportedEntities");
                CopyScalarFieldIfFits(resultData, compact, "importedCount");
                CopyScalarFieldIfFits(resultData, compact, "replacedCount");
                CopyScalarFieldIfFits(resultData, compact, "skippedCount");
                CopyScalarFieldIfFits(resultData, compact, "appliedCount");
                CopyScalarFieldIfFits(resultData, compact, "rhinoDocumentSerialNumber");
            }

            compact["truncated"] = true;
            return compact;
        }

        private static JsonObject? BuildBoundedDetailsNode(JsonObject? detailsObj)
        {
            if (detailsObj == null)
            {
                return null;
            }

            var clone = detailsObj.DeepClone();
            if (Encoding.UTF8.GetByteCount(clone.ToJsonString(JsonOptions)) <= 2048)
            {
                return clone as JsonObject;
            }

            var bounded = new JsonObject();
            CopyScalarFieldIfFits(detailsObj, bounded, "operationIndex");
            CopyStringFieldBounded(detailsObj, bounded, "op", 32);
            CopyStringFieldBounded(detailsObj, bounded, "handle", 64);
            CopyStringFieldBounded(detailsObj, bounded, "targetErrorCode", 64);
            CopyScalarFieldIfFits(detailsObj, bounded, "liveRhinoCommitted");
            CopyScalarFieldIfFits(detailsObj, bounded, "rollbackIncomplete");
            CopyScalarFieldIfFits(detailsObj, bounded, "documentSerialNumber");
            CopyStringFieldBounded(detailsObj, bounded, "bundleId", 64);
            CopyStringFieldBounded(detailsObj, bounded, "manifestPath", 512);
            if (bounded.Count == 0)
            {
                bounded["truncated"] = true;
            }

            return bounded;
        }

        private static int MeasureEnvelopeBytes(bool success, JsonNode? dataNode, JsonNode? diagNode)
        {
            var envelope = new JsonObject
            {
                ["success"] = success,
                ["data"] = dataNode?.DeepClone(),
            };
            if (diagNode != null)
            {
                envelope["diagnostic"] = diagNode.DeepClone();
            }

            return Encoding.UTF8.GetByteCount(envelope.ToJsonString(JsonOptions));
        }

        private static void TryTrimEnvelopeArrays(
            JsonObject targetObj,
            bool success,
            JsonNode? diagNode,
            JsonObject? measureRoot = null)
        {
            var rootToMeasure = measureRoot ?? targetObj;
            var candidates = new (string? Parent, string ArrayKey, string? CountKey, string? TruncKey)[]
            {
                ("audit", "findings", "findingsReturnedCount", "truncated"),
                ("fixAudit", "findings", "findingsReturnedCount", "truncated"),
                ("fonts", "issues", "returnedCount", "truncated"),
                ("proxies", "groups", "returnedGroupCount", "truncated"),
                ("xrefs", "unresolved", "returnedUnresolvedCount", "truncated"),
                ("xrefReload", "documents", null, null),
                (null, "records", "returnedCount", "truncated"),
                (null, "findings", "returnedCount", "truncated"),
                (null, "entities", "returnedCount", "truncated"),
                (null, "xrefs", "xrefCount", "truncated"),
                (null, "unsupportedGeometry", "unsupportedReturnedCount", "unsupportedTruncated"),
                (null, "files", "filesReturnedCount", "filesTruncated"),
                (null, "results", "returnedCount", "truncated"),
                (null, "layers", null, null),
                (null, "incompleteScopes", null, null),
                (null, "receipts", null, null),
                (null, "warnings", null, null),
                (null, "recommendedActions", null, null),
            };

            for (var round = 0; round < 32; round++)
            {
                if (MeasureEnvelopeBytes(success, rootToMeasure, diagNode) <= MaxBridgeEnvelopeBytes)
                {
                    return;
                }

                var trimmedAny = false;
                foreach (var (parentKey, arrayKey, countKey, truncKey) in candidates)
                {
                    var owner = parentKey == null ? targetObj : targetObj[parentKey] as JsonObject;
                    if (owner == null || owner[arrayKey] is not JsonArray arr || arr.Count == 0)
                    {
                        continue;
                    }

                    var keep = arr.Count / 2;
                    while (arr.Count > keep)
                    {
                        arr.RemoveAt(arr.Count - 1);
                    }

                    if (!string.IsNullOrEmpty(countKey))
                    {
                        owner[countKey!] = arr.Count;
                    }

                    if (!string.IsNullOrEmpty(truncKey))
                    {
                        owner[truncKey!] = true;
                    }

                    targetObj["envelopeTruncated"] = true;
                    rootToMeasure["envelopeTruncated"] = true;
                    trimmedAny = true;

                    if (MeasureEnvelopeBytes(success, rootToMeasure, diagNode) <= MaxBridgeEnvelopeBytes)
                    {
                        return;
                    }
                }

                if (!trimmedAny)
                {
                    return;
                }
            }
        }

        internal static string MapErrorCode(CadErrorCode code) => code.ToErrorCodeString();

        private static JsonObject? BuildDiagnosticForReason(string? reasonCode, string op, CadApiResponse? response = null)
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
                case "autocad_operation_timeout":
                    failureKind = "host_busy";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_dispatcher";
                    retryable = true;
                    userActionRequired = false;
                    recommendedNextStep = "AutoCAD dispatcher timed out before execution started. Retry shortly.";
                    break;
                case "cad_operation_in_flight":
                    failureKind = "operation_indeterminate";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_dispatcher";
                    retryable = false;
                    userActionRequired = false;
                    recommendedNextStep = "Operation already started on AutoCAD UI thread. Query rookcad_operation_receipt with operationId before retrying.";
                    break;
                case "document_mismatch":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Call GET /cad/status to inspect open documentKey values and retry with an open drawing.";
                    break;
                case "document_not_active":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = "Activate the target AutoCAD drawing tab or omit documentKey to act on the active drawing.";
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
                case "invalid_request":
                case "invalid_path_policy":
                case "same_file_requires_in_place":
                case "file_not_found":
                case "file_already_exists":
                case "dwg_open_in_editor":
                case "code_page_conversion_unavailable":
                case "unsupported_dwg_version":
                case "dwg_unreadable":
                case "dwg_verification_failed":
                case "edit_operation_failed":
                case "unsupported_geometry":
                case "layer_not_found":
                case "attribute_not_found":
                case "operation_id_conflict":
                case "operation_receipt_not_found":
                case "xref_not_found":
                case "xref_file_not_found":
                case "nested_xref_not_mutable":
                case "relative_path_unavailable":
                case "xref_name_conflict":
                case "xref_cycle_detected":
                case "xref_path_resolution_mismatch":
                case "response_too_large":
                    failureKind = "invalid_target";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = response?.RecommendedNextStep ?? "Review error details and retry with corrected arguments.";
                    break;
                case "no_active_rhino_document":
                    failureKind = "operation_unavailable";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_autocad_runtime";
                    retryable = true;
                    userActionRequired = true;
                    recommendedNextStep = response?.RecommendedNextStep ?? "Open or activate the target Rhino document, then retry.";
                    break;
                case "file_locked":
                case "file_modified_concurrently":
                    failureKind = "resource_contention";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_file_identity";
                    retryable = true;
                    userActionRequired = true;
                    recommendedNextStep = response?.RecommendedNextStep ?? "Wait for concurrent file locks/modifications to clear, then retry.";
                    break;
                case "partial_publication":
                    failureKind = "partial_commit";
                    ownedBy = "rookcad";
                    evidenceSource = "rookcad_file_identity";
                    retryable = false;
                    userActionRequired = true;
                    recommendedNextStep = response?.RecommendedNextStep ?? "Inspect survivingPaths immediately before issuing any further writes.";
                    break;
                default:
                    return null;
            }

            if (response?.Retryable is bool overrideRetryable)
            {
                retryable = overrideRetryable;
            }

            if (!string.IsNullOrWhiteSpace(response?.RecommendedNextStep))
            {
                recommendedNextStep = response!.RecommendedNextStep!;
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
                "dwg_health" => "POST /cad/dwg-health",
                "operation_receipt" => "POST /cad/operation-receipt",
                "recover_dwg" => "POST /cad/recover-dwg",
                "manage_xref" => "POST /cad/manage-xref",
                "write_dwg" => "POST /cad/write-dwg",
                "edit_dwg" => "POST /cad/edit-dwg",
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
