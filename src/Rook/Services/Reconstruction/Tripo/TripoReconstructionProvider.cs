using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction.Tripo;

/// <summary>
/// Direct Tripo v3 reconstruction provider supporting <c>text_to_model</c>, <c>image_to_model</c>,
/// <c>multiview_to_model</c>, <c>retopology</c>, <c>convert</c>, and <c>account/balance</c>.
/// Preserves post-dispatch <see cref="SubmissionDisposition.Unknown"/> on indeterminate submit
/// outcomes and stops local polling cleanly (<see cref="LocalStopOnlyOutcome"/>) on cancel.
/// </summary>
public sealed class TripoReconstructionProvider : IReconstructionProvider, IReconstructionBalanceProvider
{
    public static readonly IReadOnlyCollection<string> SupportedExtensions = Array.AsReadOnly(
        new[] { ".png", ".jpg", ".jpeg" });

    private static readonly HashSet<string> MultiviewAllowedSlots = new(StringComparer.Ordinal)
    {
        "front", "left", "back", "right",
    };

    private static readonly Dictionary<string, string> ConvertFormatMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FBX"] = "FBX",
        ["OBJ"] = "OBJ",
        ["GLB"] = "GLTF",
        ["GLTF"] = "GLTF",
        ["STL"] = "STL",
        ["USDZ"] = "USDZ",
        ["3MF"] = "3MF",
    };

    private readonly ITripoTransport _transport;

    public TripoReconstructionProvider(ITripoTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public static bool IsAllowedDownloadUri(Uri? uri)
    {
        if (uri is null
            || !uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.HostNameType != UriHostNameType.Dns
            || uri.IsLoopback)
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.');
        if (string.Equals(host, "openapi.tripo3d.ai", StringComparison.OrdinalIgnoreCase))
            return false;

        return string.Equals(host, "openapi-dl.data.tripo3d.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".data.tripo3d.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".tripo3d.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".tripo3d.ai", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ProviderSubmitOutcome> SubmitAsync(
        ReconstructionProviderSubmitRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        if (!TryBuildSubmitEndpointAndPayload(request, out var endpoint, out var payload, out var validationError))
            return new FailedSubmitOutcome(validationError!, SubmissionDisposition.NotAccepted);

        // Pre-dispatch cancellation never incurs a remote charge.
        cancellationToken.ThrowIfCancellationRequested();

        TripoHttpResponse response;
        try
        {
            response = await _transport
                .PostJsonAsync(endpoint!, payload!.ToJsonString(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ReconstructionCredentialMissingException)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException)
        {
            return UnknownSubmission();
        }

        if ((response.StatusCode >= 300 && response.StatusCode <= 399)
            || response.StatusCode == 408
            || response.StatusCode >= 500)
        {
            return UnknownSubmission();
        }

        if (!response.IsSuccessStatusCode)
            return new FailedSubmitOutcome(MapErrorResponse(response), SubmissionDisposition.NotAccepted);

        if (!TryParseTaskSubmitResponse(response.Body, out var taskId))
            return UnknownSubmission();

        return new QueuedSubmitOutcome(new ProviderJobHandle(taskId!));
    }

    public async Task<ProviderStatusOutcome> GetStatusAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken)
    {
        if (handle is null) throw new ArgumentNullException(nameof(handle));
        if (!TripoApiClient.IsValidTaskId(handle.ProviderJobId))
            return new FailedStatusOutcome(InvalidTaskIdError());

        TripoHttpResponse response;
        try
        {
            response = await _transport
                .GetAsync($"tasks/{handle.ProviderJobId}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ReconstructionCredentialMissingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new FailedStatusOutcome(TransportError("status", "timed out"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            return new FailedStatusOutcome(TransportError("status", "failed due to a transport error"));
        }

        if (response.StatusCode >= 300 && response.StatusCode <= 399)
            return new FailedStatusOutcome(TransportError("status", "returned an unexpected redirect"));
        if (response.StatusCode == 408 || response.StatusCode == 429 || response.StatusCode >= 500)
            return new FailedStatusOutcome(MapTransientStatusError(response));
        if (!response.IsSuccessStatusCode)
            return new FailedStatusOutcome(MapErrorResponse(response));

        if (!TryParseSuccessData(response.Body, out var data, out var errorMessage, out var code))
        {
            return new FailedStatusOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                errorMessage ?? "Tripo status response was malformed.",
                Retryable: false,
                ProviderErrorCode: code));
        }

        var status = ReadString(data!, "status")?.Trim().ToLowerInvariant();
        var progress = ReadProgress(data!);

        return status switch
        {
            "queued" => new InFlightStatusOutcome(GenerationLifecycleState.Pending, progress),
            "running" => new InFlightStatusOutcome(GenerationLifecycleState.Running, progress),
            "success" => new ProviderCompleteStatusOutcome(handle),
            "banned" => new FailedStatusOutcome(new GenerationError(
                GenerationErrorCode.ContentPolicy,
                "Tripo rejected the generation under content policy.",
                Retryable: false,
                ProviderErrorCode: "tripo_banned")),
            "failed" or "cancelled" or "expired" or "unknown" => new FailedStatusOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                $"Tripo task ended with status '{status}'.",
                Retryable: false,
                ProviderErrorCode: $"tripo_{status}")),
            _ => new FailedStatusOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                $"Tripo returned unrecognized task status '{status ?? "<missing>"}'.",
                Retryable: false)),
        };
    }

    public async Task<ProviderResultOutcome> FetchResultAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken)
    {
        if (handle is null) throw new ArgumentNullException(nameof(handle));
        if (!TripoApiClient.IsValidTaskId(handle.ProviderJobId))
            return new FailedResultOutcome(InvalidTaskIdError());

        TripoHttpResponse response;
        try
        {
            response = await _transport
                .GetAsync($"tasks/{handle.ProviderJobId}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ReconstructionCredentialMissingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new FailedResultOutcome(TransportError("result", "timed out"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            return new FailedResultOutcome(TransportError("result", "failed due to a transport error"));
        }

        if (response.StatusCode >= 300 && response.StatusCode <= 399)
            return new FailedResultOutcome(TransportError("result", "returned an unexpected redirect"));
        if (response.StatusCode == 408 || response.StatusCode == 429 || response.StatusCode >= 500)
            return new FailedResultOutcome(MapTransientStatusError(response));
        if (!response.IsSuccessStatusCode)
            return new FailedResultOutcome(MapErrorResponse(response));

        if (!TryParseRootAndData(response.Body, out var root, out var data, out var errorMessage, out var code))
        {
            return new FailedResultOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                errorMessage ?? "Tripo result response was malformed.",
                Retryable: false,
                ProviderErrorCode: code));
        }

        var status = ReadString(data!, "status")?.Trim().ToLowerInvariant();
        if (!string.Equals(status, "success", StringComparison.Ordinal))
        {
            return new FailedResultOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                $"Tripo task is not complete (status '{status ?? "<missing>"}').",
                Retryable: false));
        }

        if (TripoResultMapper.MapArtifacts(root!).Count == 0)
        {
            return new FailedResultOutcome(new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                "Tripo result contained no downloadable model artifacts.",
                Retryable: false));
        }

        var envelope = TripoResultMapper.ToEnvelope(root!);
        return new SuccessResultOutcome(envelope);
    }

    public Task<ProviderCancelOutcome> CancelAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken)
    {
        if (handle is null) throw new ArgumentNullException(nameof(handle));
        // Tripo v3 has no remote cancellation endpoint; stop local monitoring cleanly.
        return Task.FromResult<ProviderCancelOutcome>(new LocalStopOnlyOutcome());
    }

    public async Task<ReconstructionProviderBalanceResult> GetBalanceAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        TripoHttpResponse response;
        try
        {
            response = await _transport.GetAsync("account/balance", ct).ConfigureAwait(false);
        }
        catch (ReconstructionCredentialMissingException)
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: false,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException)
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: "Could not reach Tripo balance endpoint.");
        }

        if (response.StatusCode == 401 || response.StatusCode == 403)
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: "Tripo API key was rejected.");
        }

        if (response.StatusCode >= 300 && response.StatusCode <= 399)
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: "Tripo balance endpoint returned an unexpected redirect.");
        }

        if (!response.IsSuccessStatusCode)
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: $"Tripo balance check failed with HTTP {response.StatusCode}.");
        }

        if (!TryParseSuccessData(response.Body, out var data, out var errorMessage, out _))
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: errorMessage ?? "Tripo balance payload was malformed.");
        }

        if (!TryReadFiniteDouble(data!["balance"], out var balance))
        {
            return new ReconstructionProviderBalanceResult(
                "tripo",
                Configured: true,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: now,
                Error: "Tripo balance response omitted a numeric balance.");
        }

        double? frozen = TryReadFiniteDouble(data["frozen"], out var frozenVal) ? frozenVal : null;
        return new ReconstructionProviderBalanceResult(
            "tripo",
            Configured: true,
            Available: true,
            Balance: balance,
            Frozen: frozen,
            Unit: "credits",
            FetchedAt: now);
    }

    private static bool TryBuildSubmitEndpointAndPayload(
        ReconstructionProviderSubmitRequest request,
        out string? endpoint,
        out JsonObject? payload,
        out GenerationError? error)
    {
        endpoint = null;
        payload = null;
        error = null;

        var obj = new JsonObject();
        foreach (var kvp in request.Options)
            obj[kvp.Key] = kvp.Value?.DeepClone();

        switch (request.OperationKind)
        {
            case ReconstructionOperationKind.TextToModel:
            {
                if (string.IsNullOrWhiteSpace(request.Prompt))
                {
                    error = InvalidRequestError("A non-empty prompt is required for text_to_model.", "prompt");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(request.ProviderModelId))
                {
                    error = InvalidRequestError("provider_model_id is required.", "model_id");
                    return false;
                }
                obj["model"] = request.ProviderModelId;
                obj["prompt"] = request.Prompt!.Trim();
                endpoint = "generation/text-to-model";
                payload = obj;
                return true;
            }

            case ReconstructionOperationKind.ImageToModel:
            {
                var front = FindFrontOrSingleView(request.Views);
                var scalarInput = front is null ? null : AssetInputString(front.Asset);
                if (string.IsNullOrWhiteSpace(scalarInput))
                {
                    error = InvalidRequestError("A front source image asset is required for image_to_model.", "source_artifact_id");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(request.ProviderModelId))
                {
                    error = InvalidRequestError("provider_model_id is required.", "model_id");
                    return false;
                }
                obj["model"] = request.ProviderModelId;
                // Verified live in Slice 0 audit: /v3/generation/image-to-model requires scalar "input".
                obj["input"] = scalarInput;
                endpoint = "generation/image-to-model";
                payload = obj;
                return true;
            }

            case ReconstructionOperationKind.MultiviewToModel:
            {
                if (request.Views.Count < 2)
                {
                    error = InvalidRequestError("Tripo multiview_to_model requires at least 2 views.", "views");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(request.ProviderModelId))
                {
                    error = InvalidRequestError("provider_model_id is required.", "model_id");
                    return false;
                }

                var seenSlots = new HashSet<string>(StringComparer.Ordinal);
                var inputsArray = new JsonArray();
                foreach (var view in request.Views)
                {
                    if (!MultiviewAllowedSlots.Contains(view.Slot))
                    {
                        error = InvalidRequestError($"Unsupported Tripo multiview slot '{view.Slot}'.", "views");
                        return false;
                    }
                    if (!seenSlots.Add(view.Slot))
                    {
                        error = InvalidRequestError($"Duplicate Tripo multiview slot '{view.Slot}'.", "views");
                        return false;
                    }
                    var scalar = AssetInputString(view.Asset);
                    if (string.IsNullOrWhiteSpace(scalar))
                    {
                        error = InvalidRequestError($"View slot '{view.Slot}' has an empty uploaded asset.", "views");
                        return false;
                    }
                    inputsArray.Add(new JsonObject { [view.Slot] = scalar });
                }

                obj["model"] = request.ProviderModelId;
                obj["inputs"] = inputsArray;
                endpoint = "generation/multiview-to-model";
                payload = obj;
                return true;
            }

            case ReconstructionOperationKind.Retopology:
            {
                var scalarInput = PostprocessScalarInput(request);
                if (string.IsNullOrWhiteSpace(scalarInput))
                {
                    error = InvalidRequestError("Retopology requires a parent Tripo task_id or uploaded model file_token.", "source_package_id");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(request.ProviderModelId))
                {
                    error = InvalidRequestError("provider_model_id is required for retopology.", "model_id");
                    return false;
                }
                obj["model"] = request.ProviderModelId;
                obj["input"] = scalarInput;
                endpoint = "mesh/decimate";
                payload = obj;
                return true;
            }

            case ReconstructionOperationKind.Convert:
            {
                var scalarInput = PostprocessScalarInput(request);
                if (string.IsNullOrWhiteSpace(scalarInput))
                {
                    error = InvalidRequestError("Convert requires a parent Tripo task_id or uploaded model file_token.", "source_package_id");
                    return false;
                }

                var requestedFormat = ReadString(obj, "target_format");
                obj.Remove("target_format");
                if (string.IsNullOrWhiteSpace(requestedFormat)
                    || !ConvertFormatMap.TryGetValue(requestedFormat!.Trim(), out var wireFormat))
                {
                    error = InvalidRequestError(
                        "target_format must be one of: FBX, OBJ, GLB, STL, USDZ.",
                        "options.target_format");
                    return false;
                }

                obj["input"] = scalarInput;
                obj["format"] = wireFormat;
                endpoint = "models/convert";
                payload = obj;
                return true;
            }

            default:
                error = InvalidRequestError($"Unsupported Tripo operation '{request.OperationKind}'.", "model_id");
                return false;
        }
    }

    private static ReconstructionProviderViewInput? FindFrontOrSingleView(IReadOnlyList<ReconstructionProviderViewInput> views)
    {
        if (views.Count == 0) return null;
        foreach (var v in views)
        {
            if (string.Equals(v.Slot, "front", StringComparison.Ordinal))
                return v;
        }
        return views[0];
    }

    private static string? AssetInputString(PublishedSourceAsset? asset)
    {
        if (asset is null) return null;
        if (!string.IsNullOrWhiteSpace(asset.Token)) return asset.Token!.Trim();
        return asset.Url?.ToString();
    }

    private static string? PostprocessScalarInput(ReconstructionProviderSubmitRequest request)
    {
        var tokenOrUrl = AssetInputString(request.ParentModelAsset);
        if (!string.IsNullOrWhiteSpace(tokenOrUrl))
            return tokenOrUrl;
        return string.IsNullOrWhiteSpace(request.ParentProviderTaskId)
            ? null
            : request.ParentProviderTaskId!.Trim();
    }

    private static bool TryParseTaskSubmitResponse(string body, out string? taskId)
    {
        taskId = null;
        if (!TryParseSuccessData(body, out var data, out _, out _))
            return false;
        var candidate = ReadString(data!, "task_id");
        if (!TripoApiClient.IsValidTaskId(candidate))
            return false;
        taskId = candidate!.Trim();
        return true;
    }

    private static bool TryParseSuccessData(
        string body,
        out JsonObject? data,
        out string? errorMessage,
        out string? code)
        => TryParseRootAndData(body, out _, out data, out errorMessage, out code);

    private static bool TryParseRootAndData(
        string body,
        out JsonObject? root,
        out JsonObject? data,
        out string? errorMessage,
        out string? code)
    {
        root = null;
        data = null;
        errorMessage = null;
        code = null;

        try
        {
            if (JsonNode.Parse(body) is not JsonObject parsedRoot)
            {
                errorMessage = "Tripo returned a non-object JSON payload.";
                return false;
            }

            if (parsedRoot.TryGetPropertyValue("code", out var codeNode) && codeNode is JsonValue cv)
            {
                if (!cv.TryGetValue<int>(out var codeInt))
                {
                    errorMessage = "Tripo returned an invalid numeric response code.";
                    return false;
                }
                if (codeInt != 0)
                {
                    code = $"tripo_{codeInt}";
                    errorMessage = ReadString(parsedRoot, "message") ?? $"Tripo error code {codeInt}.";
                    return false;
                }
            }

            if (parsedRoot["data"] is not JsonObject parsedData)
            {
                errorMessage = "Tripo response is missing data object.";
                return false;
            }

            root = parsedRoot;
            data = parsedData;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            errorMessage = "Tripo returned malformed JSON.";
            return false;
        }
    }

    private static GenerationError MapErrorResponse(TripoHttpResponse response)
    {
        if (response.StatusCode == 401 || response.StatusCode == 403)
            return new GenerationError(
                GenerationErrorCode.DependencyUnavailable,
                "Tripo rejected the API key.",
                Retryable: false,
                ProviderErrorCode: $"http_{response.StatusCode}");

        if (response.StatusCode == 429)
            return new GenerationError(
                GenerationErrorCode.QuotaExceeded,
                "Tripo API rate limit exceeded. Try again shortly.",
                Retryable: true,
                ProviderErrorCode: "http_429");

        int? tripoCode = null;
        string? apiMessage = null;
        try
        {
            if (JsonNode.Parse(response.Body) is JsonObject errObj)
            {
                if (errObj["code"] is JsonValue cv && cv.TryGetValue<int>(out var c))
                    tripoCode = c;
                apiMessage = ReadString(errObj, "message");
            }
        }
        catch (JsonException) { }

        var codeStr = tripoCode.HasValue ? $"tripo_{tripoCode.Value}" : $"http_{response.StatusCode}";
        if (tripoCode == 2010)
        {
            return new GenerationError(
                GenerationErrorCode.QuotaExceeded,
                apiMessage ?? "Tripo account has insufficient credits.",
                Retryable: false,
                ProviderErrorCode: codeStr);
        }

        if (response.StatusCode == 404)
        {
            return new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                apiMessage ?? "Tripo task or source was not found.",
                Retryable: false,
                ProviderErrorCode: codeStr);
        }

        return new GenerationError(
            GenerationErrorCode.InvalidRequest,
            apiMessage ?? $"Tripo request rejected with HTTP {response.StatusCode}.",
            Retryable: false,
            ProviderErrorCode: codeStr);
    }

    private static GenerationError MapTransientStatusError(TripoHttpResponse response)
        => new(
            response.StatusCode == 429 ? GenerationErrorCode.QuotaExceeded : GenerationErrorCode.DependencyUnavailable,
            $"Tripo status/result check failed with HTTP {response.StatusCode}.",
            Retryable: true,
            ProviderErrorCode: $"http_{response.StatusCode}");

    private static FailedSubmitOutcome UnknownSubmission()
        => new(new GenerationError(
            GenerationErrorCode.DependencyUnavailable,
            "Tripo may have accepted the request. Check job history before resubmitting to avoid a second charge.",
            Retryable: false,
            ProviderErrorCode: "tripo_submission_unknown"), SubmissionDisposition.Unknown);

    private static GenerationError InvalidRequestError(string message, string? field)
        => new(GenerationErrorCode.InvalidRequest, message, Retryable: false, Field: field);

    private static GenerationError InvalidTaskIdError()
        => new(GenerationErrorCode.ExecutionFailed, "Tripo task_id is missing or malformed.", Retryable: false);

    private static GenerationError TransportError(string phase, string detail)
        => new(GenerationErrorCode.DependencyUnavailable, $"Tripo {phase} {detail}.", Retryable: true);

    private static GenerationProgress? ReadProgress(JsonObject data)
    {
        if (!TryReadFiniteDouble(data["progress"], out var raw))
            return null;
        var clamped = Math.Max(0.0, Math.Min(100.0, raw));
        return new GenerationProgress(PercentComplete: clamped);
    }

    private static string? ReadString(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node)
            && node is JsonValue jv
            && jv.TryGetValue<string>(out var s)
                ? s
                : null;

    private static bool TryReadFiniteDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (!jv.TryGetValue<double>(out var parsed))
        {
            if (!jv.TryGetValue<decimal>(out var dec)) return false;
            parsed = (double)dec;
        }
        if (double.IsNaN(parsed) || double.IsInfinity(parsed)) return false;
        value = parsed;
        return true;
    }
}
