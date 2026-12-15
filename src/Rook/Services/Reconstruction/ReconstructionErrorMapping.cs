using System;
using System.Collections.Generic;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

/// <summary>
/// Internal signal that a provider's API key is not configured, raised at the provider/publisher
/// edge and mapped at the <see cref="ReconstructionJobManager"/> boundary to <c>missing_credential</c>.
/// </summary>
internal sealed class ReconstructionCredentialMissingException : Exception
{
    public string ProviderId { get; }

    public ReconstructionCredentialMissingException(string providerId = "fal")
        : base($"{providerId} API key is not configured.")
    {
        ProviderId = string.IsNullOrWhiteSpace(providerId) ? "fal" : providerId;
    }
}

/// <summary>
/// Internal signal that a source-asset upload to a provider failed (transient/transport/non-2xx),
/// mapped at <see cref="ReconstructionJobManager"/> to <c>provider_unavailable</c>.
/// </summary>
internal sealed class ReconstructionUploadException : Exception
{
    public string ProviderId { get; }
    public bool Retryable { get; }
    public string? ProviderErrorCode { get; }

    public ReconstructionUploadException(
        string providerId,
        string message,
        Exception? innerException = null,
        bool retryable = true,
        string? providerErrorCode = null)
        : base(message, innerException)
    {
        ProviderId = string.IsNullOrWhiteSpace(providerId) ? "unknown" : providerId;
        Retryable = retryable;
        ProviderErrorCode = providerErrorCode;
    }
}

/// <summary>
/// Boundary mapping from the shared, modality-neutral <see cref="GenerationError"/> to the
/// reconstruction subsystem's public <see cref="ReconstructionFailure"/> HTTP DTO.
/// </summary>
public static class ReconstructionErrorMapping
{
    public static ReconstructionFailure ToFailure(GenerationError error)
        => new(
            MapCode(error.Code),
            error.Message,
            error.Retryable,
            error.Field,
            new Dictionary<string, object?>
            {
                ["provider_error_code"] = error.ProviderErrorCode,
            });

    /// <summary>
    /// Public, user-facing remediation text for a missing fal credential.
    /// </summary>
    public const string MissingCredentialMessage =
        "fal API key is not configured. Set it in Vision settings before starting reconstruction.";

    /// <summary>
    /// Canonical missing-credential failure. Non-retryable configuration defect.
    /// </summary>
    public static ReconstructionFailure MissingCredentialFailure(string providerId = "fal")
    {
        var normalized = string.IsNullOrWhiteSpace(providerId) ? "fal" : providerId.Trim();
        var message = string.Equals(normalized, "fal", StringComparison.OrdinalIgnoreCase)
            ? MissingCredentialMessage
            : $"{normalized} API key is not configured. Set it in Vision settings before starting reconstruction.";

        return new ReconstructionFailure(
            "missing_credential",
            message,
            Retryable: false,
            Field: null,
            Details: new Dictionary<string, object?>
            {
                ["provider"] = normalized,
            });
    }

    private static string MapCode(GenerationErrorCode code) => code switch
    {
        GenerationErrorCode.InvalidRequest => "invalid_request",
        GenerationErrorCode.UnsupportedMedia => "invalid_source_file",
        GenerationErrorCode.DependencyUnavailable => "provider_unavailable",
        GenerationErrorCode.QuotaExceeded => "quota_exceeded",
        GenerationErrorCode.Cancelled => "cancelled",
        GenerationErrorCode.Interrupted => "interrupted",
        GenerationErrorCode.ContentPolicy => "content_policy",
        _ => "provider_failed",
    };
}
