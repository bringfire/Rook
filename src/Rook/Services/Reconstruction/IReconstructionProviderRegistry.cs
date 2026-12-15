using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

public static class ReconstructionOperationKind
{
    public const string ImageToModel = "image_to_model";
    public const string MultiviewToModel = "multiview_to_model";
    public const string TextToModel = "text_to_model";
    public const string RemoveBackground = "remove_background";
    public const string Retopology = "retopology";
    public const string Convert = "convert";
}

/// <summary>
/// Provider-published source reference (either an ephemeral signed HTTPS URL, such as fal CDN,
/// or an opaque upload token, such as Tripo <c>file_token</c>).
/// </summary>
public sealed record PublishedSourceAsset(
    string Kind,
    Uri? Url,
    string? Token,
    string? FileExtension = null);

public interface IReconstructionSourceImagePublisher
{
    Task<PublishedSourceAsset> PublishAsync(
        byte[] bytes,
        string mimeType,
        string fileName,
        CancellationToken ct);
}

public interface IReconstructionModelAssetPublisher
{
    Task<PublishedSourceAsset> PublishModelAsync(
        string localPath,
        string mimeType,
        string fileName,
        CancellationToken ct);
}

public sealed record ReconstructionProviderBalanceResult(
    string Provider,
    bool Configured,
    bool Available,
    double? Balance,
    double? Frozen,
    string Unit,
    DateTimeOffset FetchedAt,
    string? Error = null);

public interface IReconstructionBalanceProvider
{
    Task<ReconstructionProviderBalanceResult> GetBalanceAsync(CancellationToken ct);
}

/// <summary>
/// One published source-image asset keyed to its logical slot and provider input field.
/// </summary>
public sealed record ReconstructionProviderViewInput(
    string Slot,
    string Field,
    PublishedSourceAsset Asset);

/// <summary>
/// Provider-neutral submit payload delivered to <see cref="IReconstructionProvider.SubmitAsync"/>.
/// Supports image generation, text-to-3D generation, multi-view generation, and post-processing.
/// </summary>
public sealed record ReconstructionProviderSubmitRequest(
    string ModelId,
    string ProviderModelId,
    string OperationKind,
    string? Prompt,
    IReadOnlyList<ReconstructionProviderViewInput> Views,
    string? ParentProviderTaskId,
    PublishedSourceAsset? ParentModelAsset,
    JsonObject Options);

/// <summary>
/// Reconstruction-specific provider contract returning shared, modality-neutral generation outcomes.
/// </summary>
public interface IReconstructionProvider
{
    Task<ProviderSubmitOutcome> SubmitAsync(
        ReconstructionProviderSubmitRequest request,
        CancellationToken cancellationToken);

    Task<ProviderStatusOutcome> GetStatusAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken);

    Task<ProviderResultOutcome> FetchResultAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken);

    Task<ProviderCancelOutcome> CancelAsync(
        ProviderJobHandle handle,
        CancellationToken cancellationToken);
}

public sealed record ReconstructionProviderRegistration(
    string ProviderId,
    IReconstructionProvider Provider,
    IReconstructionSourceImagePublisher SourceImagePublisher,
    Func<Uri, bool> IsAllowedDownloadUri,
    IReadOnlyCollection<string> SupportedSourceExtensions,
    IReconstructionModelAssetPublisher? ModelAssetPublisher = null,
    IReconstructionBalanceProvider? BalanceProvider = null);

public interface IReconstructionProviderRegistry
{
    bool TryGet(string providerId, out ReconstructionProviderRegistration? registration);
    IReadOnlyCollection<string> RegisteredProviderIds { get; }
}

public sealed class ReconstructionProviderRegistry : IReconstructionProviderRegistry
{
    private readonly Dictionary<string, ReconstructionProviderRegistration> _registrations =
        new(StringComparer.OrdinalIgnoreCase);

    public ReconstructionProviderRegistry()
    {
    }

    public ReconstructionProviderRegistry(IEnumerable<ReconstructionProviderRegistration> registrations)
    {
        if (registrations is null) throw new ArgumentNullException(nameof(registrations));
        foreach (var reg in registrations)
            Register(reg);
    }

    public void Register(ReconstructionProviderRegistration registration)
    {
        if (registration is null) throw new ArgumentNullException(nameof(registration));
        if (string.IsNullOrWhiteSpace(registration.ProviderId))
            throw new ArgumentException("ProviderId must be non-empty.", nameof(registration));
        _registrations[registration.ProviderId] = registration;
    }

    public bool TryGet(string providerId, out ReconstructionProviderRegistration? registration)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            registration = null;
            return false;
        }
        return _registrations.TryGetValue(providerId, out registration);
    }

    public IReadOnlyCollection<string> RegisteredProviderIds => _registrations.Keys;
}
