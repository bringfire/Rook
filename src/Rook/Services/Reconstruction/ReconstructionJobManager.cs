using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

public sealed record ReconstructionSubmitResult(
    bool Success,
    ReconstructionJobLedgerRecord? Job,
    ReconstructionFailure? Failure);

public sealed record ReconstructionJobStatusResult(
    bool Success,
    ReconstructionJobLedgerRecord? Job,
    bool ResultAvailable,
    ReconstructionFailure? Failure);

public sealed record ReconstructionCancelResult(
    ReconstructionJobState State,
    ReconstructionFailure? Failure,
    bool LocalStopOnly = false);

public sealed record ReconstructionPostprocessRequest(
    Guid SourcePackageId,
    string Operation,
    string? ModelId,
    JsonObject Options,
    bool AllowExperimentalModel = false);

public sealed record ReconstructionJobResultEnvelope(
    bool Success,
    Guid JobId,
    Guid? ResultArtifactId,
    bool ResultAvailable,
    IReadOnlyList<ReconstructionWarning> Warnings,
    ReconstructionFailure? Failure,
    string ResultKind = "",
    IReadOnlyList<string>? AssetRoles = null);

public sealed class ReconstructionJobManager : IDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);
    public const int DefaultMaxConcurrentJobs = 2;

    private readonly ArtifactStore _store;
    private readonly ReconstructionModelCatalog _catalog;
    private readonly JsonlReconstructionJobLedger _ledger;
    private string LocksDir => _ledger.FilePath + ".locks";
    private readonly IReconstructionProviderRegistry _registry;
    private readonly ReconstructionPackageMaterializer _materializer;
    private readonly ReconstructionPreprocessMaterializer _preprocessMaterializer;

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _pollLocks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _stateLocks = new();
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<Guid, RunningJob> _runningJobs = new();
    private readonly ConcurrentDictionary<Guid, InFlightSubmit> _inFlightSubmits = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activePollCts = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<Guid>> _jobSourceArtifactIds = new();
    private readonly ConcurrentDictionary<Guid, int> _transientPollFailures = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _nextPollAllowedAt = new();
    private const int MaxConsecutiveTransientPollFailures = 5;

    private readonly object _leaseGate = new();
    private readonly object _lifecycleGate = new();
    private readonly ConcurrentDictionary<Guid, RetainedJobLease> _activeLeases = new();

    private readonly SemaphoreSlim _concurrency = new(DefaultMaxConcurrentJobs, DefaultMaxConcurrentJobs);
    private int _disposed;
    internal TimeSpan InFlightCancelWaitForTests { get; set; } = TimeSpan.FromSeconds(10);

    private sealed class InFlightSubmit
    {
        private int _cancelRequested;
        private int _providerCancelClaimed;

        public InFlightSubmit(CancellationTokenSource deadlineCts, TaskCompletionSource<bool> settled)
        {
            DeadlineCts = deadlineCts;
            Settled = settled;
        }

        public CancellationTokenSource DeadlineCts { get; }
        public TaskCompletionSource<bool> Settled { get; }
        public TaskCompletionSource<ProviderCancelOutcome?> ProviderCancelResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsCancelRequested => Volatile.Read(ref _cancelRequested) != 0;
        public void RequestCancel() => Interlocked.Exchange(ref _cancelRequested, 1);
        public bool TryClaimProviderCancel() => Interlocked.CompareExchange(ref _providerCancelClaimed, 1, 0) == 0;
    }

    public ReconstructionJobManager(
        ArtifactStore store,
        ReconstructionModelCatalog catalog,
        JsonlReconstructionJobLedger ledger,
        IReconstructionProviderRegistry registry,
        ReconstructionPackageMaterializer materializer,
        ReconstructionPreprocessMaterializer preprocessMaterializer,
        TimeSpan? pollInterval = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _materializer = materializer ?? throw new ArgumentNullException(nameof(materializer));
        _preprocessMaterializer = preprocessMaterializer ?? throw new ArgumentNullException(nameof(preprocessMaterializer));
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    private sealed class RunningJob
    {
        public RunningJob(ReconstructionJobLedgerRecord initial, CancellationTokenSource cts)
        {
            Latest = initial;
            Cts = cts;
        }

        public ReconstructionJobLedgerRecord Latest { get; }
        public CancellationTokenSource Cts { get; }
        public Task Loop { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// Ref-counted handle over a single process-wide <see cref="JobProcessLease"/> so
    /// <see cref="RunJobAsync"/>, <see cref="PollOwnedJobAsync"/>, and <see cref="CancelAsync"/>
    /// in the same manager hold shared ownership without premature lock release.
    /// </summary>
    private sealed class RetainedJobLease
    {
        private readonly JobProcessLease _inner;
        private readonly Action<RetainedJobLease> _onZeroRefs;
        private int _refCount;
        private int _released;

        public RetainedJobLease(
            Guid jobId,
            JobProcessLease inner,
            Action<RetainedJobLease> onZeroRefs)
        {
            JobId = jobId;
            _inner = inner;
            _onZeroRefs = onZeroRefs;
            _refCount = 1;
        }

        public Guid JobId { get; }

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0 || Volatile.Read(ref _released) != 0)
                    return false;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public IDisposable CreateHandle() => new LeaseHandle(this);

        public void DisposeInner() => _inner.Dispose();

        private void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 && Interlocked.Exchange(ref _released, 1) == 0)
                _onZeroRefs(this);
        }

        private sealed class LeaseHandle : IDisposable
        {
            private RetainedJobLease? _owner;

            public LeaseHandle(RetainedJobLease owner) => _owner = owner;

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.ReleaseRef();
            }
        }
    }

    private IDisposable? RetainLease(Guid jobId)
    {
        if (jobId == Guid.Empty) return null;
        lock (_leaseGate)
        {
            if (_activeLeases.TryGetValue(jobId, out var existing) && existing.TryAddRef())
                return existing.CreateHandle();

            var raw = JobProcessLease.TryAcquire(LocksDir, jobId);
            if (raw is null)
                return null;

            var created = new RetainedJobLease(jobId, raw, OnLeaseZeroRefs);
            _activeLeases[jobId] = created;
            return created.CreateHandle();
        }
    }

    private void OnLeaseZeroRefs(RetainedJobLease lease)
    {
        lock (_leaseGate)
        {
            if (_activeLeases.TryGetValue(lease.JobId, out var current) && ReferenceEquals(current, lease))
                _activeLeases.TryRemove(lease.JobId, out _);
            lease.DisposeInner();
        }
    }

    internal IDisposable? TryAcquireReconArtifactLease(Guid jobId) => RetainLease(jobId);

    public async Task<ReconstructionSubmitResult> SubmitAsync(
        ReconstructionSubmitRequest request,
        CancellationToken ct,
        ReconstructionExecutionContext? executionContext = null)
    {
        var model = _catalog.Find(request.ModelId);
        if (!IsSubmittable3DModel(model, request.AllowExperimentalModel))
            return SubmitFail("invalid_request", "Requested reconstruction model is not available.", "model_id");

        if (request.PreprocessingChain.Count != 0)
        {
            return SubmitFail(
                "invalid_request",
                "preprocessing_chain execution is not implemented in v0.",
                "preprocessing_chain");
        }

        if (model!.Options is not null)
        {
            var optionsResult = ReconstructionOptionsValidator.Validate(request.Options, model);
            if (!optionsResult.Success)
                return new ReconstructionSubmitResult(false, null, optionsResult.Failure);
            request = request with { Options = optionsResult.Options };
        }
        else
        {
            if (IsJsonTrue(request.Options, "enable_pbr") && IsJsonTrue(request.Options, "enable_geometry"))
            {
                return SubmitFail(
                    "invalid_request",
                    "enable_geometry=true requests geometry-only output and cannot be combined with "
                    + "enable_pbr=true. Remove enable_geometry to request textured output, or remove "
                    + "enable_pbr to request geometry-only output.",
                    "options");
            }

            if (IsJsonTrue(request.Options, "enable_pbr") && !model.SupportsPbr)
            {
                return SubmitFail(
                    "invalid_request",
                    $"Model '{model.ModelId}' does not support reliable PBR output. Submit without "
                    + "enable_pbr for the model's default output, or choose a PBR-capable model.",
                    "options");
            }
        }

        var prompt = request.Prompt?.Trim();
        var hasPrompt = !string.IsNullOrWhiteSpace(prompt);
        if (hasPrompt && prompt!.Length > 2000)
            return SubmitFail("invalid_request", "prompt must not exceed 2000 characters.", "prompt");
        if (model.Prompt?.Required == true && !hasPrompt)
            return SubmitFail("invalid_request", $"Model '{model.ModelId}' requires a non-empty prompt.", "prompt");
        if (hasPrompt && model.Prompt?.Supported != true)
            return SubmitFail("invalid_request", $"Model '{model.ModelId}' does not support text prompts.", "prompt");

        return await SubmitCoreAsync(
            request with { Prompt = hasPrompt ? prompt : null },
            model,
            model.Task,
            ct,
            executionContext).ConfigureAwait(false);
    }

    public async Task<ReconstructionSubmitResult> SubmitRemoveBackgroundAsync(
        ReconstructionSubmitRequest request,
        CancellationToken ct,
        ReconstructionExecutionContext? executionContext = null)
    {
        var model = ResolveRemoveBackgroundModel(request.ModelId);
        if (model is null)
            return SubmitFail("invalid_request", "No background-removal model is available.", "model_id");

        return await SubmitCoreAsync(request with { ModelId = model.ModelId }, model, "remove_background", ct, executionContext)
            .ConfigureAwait(false);
    }

    public async Task<ReconstructionSubmitResult> PostprocessAsync(
        ReconstructionPostprocessRequest request,
        CancellationToken ct,
        ReconstructionExecutionContext? executionContext = null)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        if (!string.Equals(request.Operation, ReconstructionOperationKind.Retopology, StringComparison.Ordinal)
            && !string.Equals(request.Operation, ReconstructionOperationKind.Convert, StringComparison.Ordinal))
        {
            return SubmitFail("invalid_request", "operation must be 'retopology' or 'convert'.", "operation");
        }

        Artifact? sourcePackage;
        try
        {
            sourcePackage = _store.Get(request.SourcePackageId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            return SubmitFail("postprocess_source_ineligible", "Source package metadata could not be read or is corrupted.", "source_package_id");
        }
        if (sourcePackage is null)
            return SubmitFail("invalid_request", "source_package_id was not found.", "source_package_id");
        if (!string.Equals(sourcePackage.Kind, ReconstructionArtifactKinds.Package, StringComparison.Ordinal))
            return SubmitFail("invalid_request", "source_package_id is not a reconstruction_package.", "source_package_id");

        var sourceProvider = ReadMetadataString(sourcePackage, "provider") ?? "fal";
        var model = ResolvePostprocessModel(request.Operation, request.ModelId, sourceProvider, request.AllowExperimentalModel);
        if (model is null)
            return SubmitFail("invalid_request", $"Requested postprocess model is not available for operation '{request.Operation}'.", "model_id");

        var effectiveOptions = request.Options ?? new JsonObject();
        if (model.Options is not null)
        {
            var optionsResult = ReconstructionOptionsValidator.Validate(effectiveOptions, model);
            if (!optionsResult.Success)
                return new ReconstructionSubmitResult(false, null, optionsResult.Failure);
            effectiveOptions = optionsResult.Options;
        }

        if (!_registry.TryGet(model.Provider, out var registration) || registration is null)
            return SubmitFail("invalid_request", $"Reconstruction provider '{model.Provider}' is not registered.", "model_id");

        var sourceOp = ReadMetadataString(sourcePackage, "operation");
        var sourceTaskId = ReadMetadataString(sourcePackage, "provider_job_id");
        var filesExpired = ReadMetadataBool(sourcePackage, "files_expired") == true;
        var filesExpireAt = ReadMetadataDateTimeOffset(sourcePackage, "files_expire_at");
        var retentionSafe = !filesExpired
            && (!filesExpireAt.HasValue || DateTimeOffset.UtcNow < filesExpireAt.Value.AddMinutes(-10));

        var canUseDirectTaskId = string.Equals(sourceProvider, model.Provider, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(sourceTaskId)
            && !string.Equals(sourceOp, ReconstructionOperationKind.Convert, StringComparison.Ordinal)
            && retentionSafe;

        string? uploadRole = null;
        string? uploadPath = null;
        if (!canUseDirectTaskId)
        {
            if (registration.ModelAssetPublisher is null
                || !TryResolveUploadableMesh(sourcePackage, out uploadRole, out uploadPath))
            {
                return SubmitFail(
                    "postprocess_source_ineligible",
                    "Source package cannot be post-processed (expired or external task with no valid uploadable mesh).",
                    "source_package_id");
            }
        }

        var jobId = Guid.NewGuid();
        executionContext?.SetAllocatedJobId(jobId);

        var sourceArtifactIds = new[] { sourcePackage.Id };
        var queued = ReconstructionJobLedgerRecord.Queued(
            jobId,
            model.ModelId,
            sourcePackage.Id,
            uploadRole ?? ReconstructionFileRoles.ModelGlb,
            DeriveTextureExpected(effectiveOptions, model),
            "postprocess_3d",
            provider: model.Provider,
            sourceArtifactIds: sourceArtifactIds,
            intendedResultArtifactId: Guid.NewGuid(),
            operation: model.EffectiveOperationKind) with
        {
            ParentPackageId = sourcePackage.Id,
        };

        return await ExecuteProviderSubmitCoreAsync(
            model,
            registration,
            queued,
            sourceArtifactIds,
            prompt: null,
            effectiveOptions,
            async linkedCt =>
            {
                PublishedSourceAsset? uploadedModel = null;
                if (!canUseDirectTaskId && uploadPath is not null)
                {
                    var ext = Path.GetExtension(uploadPath).TrimStart('.');
                    var mime = string.Equals(ext, "glb", StringComparison.OrdinalIgnoreCase)
                        ? "model/gltf-binary"
                        : "application/octet-stream";
                    var fileName = $"rook-postprocess-{sourcePackage.Id:D}.{ (string.IsNullOrEmpty(ext) ? "bin" : ext) }";
                    uploadedModel = await registration.ModelAssetPublisher!
                        .PublishModelAsync(uploadPath, mime, fileName, linkedCt)
                        .ConfigureAwait(false);
                }

                return (
                    (IReadOnlyList<ReconstructionProviderViewInput>)Array.Empty<ReconstructionProviderViewInput>(),
                    canUseDirectTaskId ? sourceTaskId : null,
                    uploadedModel);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<ReconstructionProviderBalanceResult> GetBalanceAsync(
        string providerId,
        CancellationToken ct)
    {
        if (!_registry.TryGet(providerId, out var registration) || registration is null)
        {
            return new ReconstructionProviderBalanceResult(
                providerId,
                Configured: false,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: DateTimeOffset.UtcNow,
                Error: $"Provider '{providerId}' is not registered.");
        }

        if (registration.BalanceProvider is null)
        {
            return new ReconstructionProviderBalanceResult(
                registration.ProviderId,
                Configured: false,
                Available: false,
                Balance: null,
                Frozen: null,
                Unit: "credits",
                FetchedAt: DateTimeOffset.UtcNow,
                Error: $"Provider '{registration.ProviderId}' does not expose a credit balance endpoint.");
        }

        return await registration.BalanceProvider.GetBalanceAsync(ct).ConfigureAwait(false);
    }

    private async Task<ReconstructionSubmitResult> SubmitCoreAsync(
        ReconstructionSubmitRequest request,
        ReconstructionModelEntry model,
        string task,
        CancellationToken ct,
        ReconstructionExecutionContext? executionContext = null)
    {
        if (!_registry.TryGet(model.Provider, out var registration) || registration is null)
            return SubmitFail("invalid_request", $"Reconstruction provider '{model.Provider}' is not registered.", "model_id");

        if (Volatile.Read(ref _disposed) != 0)
            return SubmitFail("provider_unavailable", "Reconstruction service is shutting down.", null);

        // Pass A: resolve the effective slot->artifact map and validate every slot pre-ledger so a
        // rejected submit creates no phantom ledger job.
        var resolution = ResolveViews(request, model);
        if (!resolution.Success)
            return new ReconstructionSubmitResult(false, null, resolution.Failure);

        var validatedViews = new List<(ResolvedView View, string AbsolutePath)>();
        foreach (var rv in resolution.Views)
        {
            var isFront = string.Equals(rv.Slot, "front", StringComparison.Ordinal);
            var artifact = _store.Get(rv.ArtifactId);
            if (artifact is null)
                return isFront
                    ? SubmitFail("invalid_request", "source_artifact_id was not found.", "source_artifact_id")
                    : SubmitFail("invalid_request", $"artifact for slot '{rv.Slot}' was not found.", "views");

            var validation = ReconstructionSourceValidator.Validate(
                _store,
                artifact,
                rv.Role,
                registration.SupportedSourceExtensions);
            if (!validation.Success)
            {
                if (isFront)
                    return new ReconstructionSubmitResult(false, null, validation.Failure);
                var f = validation.Failure!;
                var details = f.Details.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                details["slot"] = rv.Slot;
                return new ReconstructionSubmitResult(false, null, new ReconstructionFailure(
                    f.Code, f.Message, f.Retryable, f.Field ?? "views", details));
            }
            validatedViews.Add((rv, validation.AbsolutePath!));
        }

        var jobId = Guid.NewGuid();
        executionContext?.SetAllocatedJobId(jobId);

        var sourceArtifactIds = validatedViews
            .Select(v => v.View.ArtifactId)
            .Where(id => id != Guid.Empty)
            .ToArray();

        var queued = ReconstructionJobLedgerRecord.Queued(
            jobId,
            request.ModelId,
            request.SourceArtifactId,
            request.SourceRole,
            DeriveTextureExpected(request.Options, model),
            task,
            provider: model.Provider,
            sourceArtifactIds: sourceArtifactIds,
            intendedResultArtifactId: Guid.NewGuid(),
            operation: model.EffectiveOperationKind,
            prompt: request.Prompt);

        return await ExecuteProviderSubmitCoreAsync(
            model,
            registration,
            queued,
            sourceArtifactIds,
            request.Prompt,
            request.Options,
            async linkedCt =>
            {
                var providerViews = new List<ReconstructionProviderViewInput>();
                foreach (var (rv, absolutePath) in validatedViews)
                {
                    var bytes = await ReadFileBytesAsync(absolutePath, linkedCt).ConfigureAwait(false);
                    var mime = MimeForExtension(absolutePath);
                    var fileName = $"rook-reconstruction-{rv.ArtifactId:D}-{rv.Slot}{Path.GetExtension(absolutePath)}";
                    var published = await registration.SourceImagePublisher
                        .PublishAsync(bytes, mime, fileName, linkedCt)
                        .ConfigureAwait(false);
                    providerViews.Add(new ReconstructionProviderViewInput(rv.Slot, rv.Field, published));
                }
                return (
                    (IReadOnlyList<ReconstructionProviderViewInput>)providerViews,
                    (string?)null,
                    (PublishedSourceAsset?)null);
            },
            ct).ConfigureAwait(false);
    }

    private async Task<ReconstructionSubmitResult> ExecuteProviderSubmitCoreAsync(
        ReconstructionModelEntry model,
        ReconstructionProviderRegistration registration,
        ReconstructionJobLedgerRecord queued,
        IReadOnlyList<Guid> sourceArtifactIds,
        string? prompt,
        JsonObject options,
        Func<CancellationToken, Task<(
            IReadOnlyList<ReconstructionProviderViewInput> Views,
            string? ParentProviderTaskId,
            PublishedSourceAsset? ParentModelAsset)>> prepareAssetsAsync,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return SubmitFail("provider_unavailable", "Reconstruction service is shutting down.", null);

        // Link to _shutdownCts so Dispose() cancels source preparation before dispatch and waits
        // for any in-flight submit to settle durably.
        CancellationTokenSource deadline;
        try
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return SubmitFail("provider_unavailable", "Reconstruction service is shutting down.", null);
        }

        var jobId = queued.JobId;
        var lease = RetainLease(jobId);
        if (lease == null)
        {
            deadline.Dispose();
            return SubmitFail("dependency_unavailable", "Could not acquire the reconstruction job lock.", null);
        }

        var inFlight = new InFlightSubmit(
            deadline,
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                lease.Dispose();
                deadline.Dispose();
                return SubmitFail("provider_unavailable", "Reconstruction service is shutting down.", null);
            }
            _inFlightSubmits[jobId] = inFlight;
        }

        var loopStarted = false;
        try
        {
            return await SubmitPreparedAsync(
                model,
                registration,
                queued,
                sourceArtifactIds,
                prompt,
                options,
                prepareAssetsAsync,
                inFlight,
                lease,
                () => loopStarted = true,
                deadline.Token,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var isShutdown = Volatile.Read(ref _disposed) != 0;
            var isCancelled = isShutdown || inFlight.IsCancelRequested;
            return new ReconstructionSubmitResult(
                false,
                null,
                Failure(
                    isCancelled ? "cancelled" : "provider_unavailable",
                    isCancelled
                        ? (isShutdown
                            ? "Reconstruction cancelled before submission during shutdown."
                            : "Reconstruction was cancelled before provider dispatch.")
                        : "Reconstruction source preparation timed out before submission.",
                    null,
                    retryable: !isCancelled));
        }
        finally
        {
            _inFlightSubmits.TryRemove(jobId, out _);
            inFlight.Settled.TrySetResult(true);
            deadline.Dispose();
            if (!loopStarted)
                lease.Dispose();
        }
    }

    private async Task<ReconstructionSubmitResult> SubmitPreparedAsync(
        ReconstructionModelEntry model,
        ReconstructionProviderRegistration registration,
        ReconstructionJobLedgerRecord queued,
        IReadOnlyList<Guid> sourceArtifactIds,
        string? prompt,
        JsonObject options,
        Func<CancellationToken, Task<(
            IReadOnlyList<ReconstructionProviderViewInput> Views,
            string? ParentProviderTaskId,
            PublishedSourceAsset? ParentModelAsset)>> prepareAssetsAsync,
        InFlightSubmit inFlight,
        IDisposable lease,
        Action markLoopStarted,
        CancellationToken linkedCt,
        CancellationToken callerCt)
    {
        var jobId = queued.JobId;
        var stateGate = _stateLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await stateGate.WaitAsync(linkedCt).ConfigureAwait(false);
        ReconstructionJobLedgerRecord submitting;
        try
        {
            _ledger.Append(queued);
            submitting = WithState(
                queued,
                ReconstructionJobState.Running,
                ReconstructionJobStage.Submitting);
            _ledger.Append(submitting);
        }
        finally
        {
            stateGate.Release();
        }

        ProviderSubmitOutcome submitOutcome;
        CancellationTokenSource? prepareCts = null;
        try
        {
            prepareCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
            prepareCts.CancelAfter(TimeSpan.FromSeconds(120));
            var (providerViews, parentProviderTaskId, parentModelAsset) =
                await prepareAssetsAsync(prepareCts.Token).ConfigureAwait(false);

            // Re-check under stateGate right before sending the paid POST so a cancel during upload
            // prevents dispatch instead of being overwritten by a later Polling append.
            await stateGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                var preDispatch = FindJob(jobId);
                if (linkedCt.IsCancellationRequested
                    || preDispatch is null
                    || IsTerminal(preDispatch.State)
                    || preDispatch.State == ReconstructionJobState.CancellationRequested)
                {
                    if (preDispatch is not null && !IsTerminal(preDispatch.State))
                    {
                        _ledger.Append(preDispatch with
                        {
                            State = ReconstructionJobState.Cancelled,
                            Stage = ReconstructionJobStage.Cancelled,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        });
                    }
                    return new ReconstructionSubmitResult(
                        false,
                        null,
                        Failure("cancelled", "Reconstruction was cancelled before provider dispatch.", null));
                }
            }
            finally
            {
                stateGate.Release();
            }

            using var submitCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
            submitCts.CancelAfter(TimeSpan.FromSeconds(165));
            try
            {
                submitOutcome = await registration.Provider.SubmitAsync(
                    new ReconstructionProviderSubmitRequest(
                        model.ModelId,
                        model.EffectiveProviderModelId,
                        model.EffectiveOperationKind,
                        prompt,
                        providerViews,
                        parentProviderTaskId,
                        parentModelAsset,
                        options),
                    submitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested || linkedCt.IsCancellationRequested || submitCts.IsCancellationRequested)
            {
                submitOutcome = new FailedSubmitOutcome(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Provider submission interrupted or timed out after dispatch. Check job status before retrying.",
                        Retryable: false),
                    SubmissionDisposition.Unknown);
            }
            catch (ReconstructionCredentialMissingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                submitOutcome = new FailedSubmitOutcome(
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        $"Provider submission outcome was indeterminate after dispatch ({ex.GetType().Name}).",
                        Retryable: false),
                    SubmissionDisposition.Unknown);
            }
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (prepareCts is not null && prepareCts.IsCancellationRequested && !linkedCt.IsCancellationRequested)
        {
            return RecordSubmitFailure(
                FindJob(jobId) ?? submitting,
                Failure(
                    "provider_unavailable",
                    "Reconstruction source preparation timed out before submission.",
                    null,
                    retryable: true));
        }
        catch (OperationCanceledException) when (linkedCt.IsCancellationRequested)
        {
            var isShutdown = Volatile.Read(ref _disposed) != 0;
            var isCancelled = isShutdown || inFlight.IsCancelRequested;

            await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var current = FindJob(jobId) ?? submitting;
                if (isCancelled)
                {
                    if (!IsTerminal(current.State))
                    {
                        _ledger.Append(current with
                        {
                            State = ReconstructionJobState.Cancelled,
                            Stage = ReconstructionJobStage.Cancelled,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        });
                    }
                    return new ReconstructionSubmitResult(
                        false,
                        null,
                        Failure(
                            "cancelled",
                            isShutdown
                                ? "Reconstruction cancelled before submission during shutdown."
                                : "Reconstruction was cancelled before provider dispatch.",
                            null));
                }

                if (!IsTerminal(current.State))
                {
                    return RecordSubmitFailure(
                        current,
                        Failure(
                            "provider_unavailable",
                            "Reconstruction source preparation timed out before submission.",
                            null,
                            retryable: true));
                }

                return new ReconstructionSubmitResult(
                    false,
                    null,
                    current.State == ReconstructionJobState.Error && current.Error is not null
                        ? current.Error
                        : Failure("cancelled", "Reconstruction was cancelled before provider dispatch.", null));
            }
            finally
            {
                stateGate.Release();
            }
        }
        catch (ReconstructionCredentialMissingException ex)
        {
            return RecordSubmitFailure(submitting, ReconstructionErrorMapping.MissingCredentialFailure(ex.ProviderId));
        }
        catch (ReconstructionUploadException ex)
        {
            var details = new Dictionary<string, object?>
            {
                ["exception_type"] = (ex.InnerException ?? ex).GetType().Name,
                ["provider"] = ex.ProviderId,
            };
            if (!string.IsNullOrWhiteSpace(ex.ProviderErrorCode))
                details["provider_error_code"] = ex.ProviderErrorCode;
            var message = !ex.Retryable && !string.IsNullOrWhiteSpace(ex.Message)
                ? ex.Message
                : "Reconstruction source image upload to the provider failed.";
            return RecordSubmitFailure(submitting, Failure(
                "provider_unavailable",
                message,
                null,
                retryable: ex.Retryable,
                details));
        }
        catch (FalApiException ex)
        {
            return RecordSubmitFailure(submitting, Failure(
                "provider_unavailable",
                "Reconstruction source image upload to the provider failed.",
                null,
                retryable: true,
                new Dictionary<string, object?>
                {
                    ["exception_type"] = ex.GetType().Name,
                }));
        }
        catch (Exception ex)
        {
            return RecordSubmitFailure(submitting, Failure(
                "submit_failed",
                "Reconstruction submit failed.",
                null,
                retryable: true,
                new Dictionary<string, object?>
                {
                    ["exception_type"] = ex.GetType().Name,
                }));
        }
        finally
        {
            prepareCts?.Dispose();
        }

        switch (submitOutcome)
        {
            case QueuedSubmitOutcome queuedOutcome:
            {
                var handle = queuedOutcome.Handle;
                var polling = submitting with
                {
                    Stage = ReconstructionJobStage.Polling,
                    ProviderJobId = handle.ProviderJobId,
                    ProviderStatusUrl = handle.StatusUrl?.ToString(),
                    ProviderResponseUrl = handle.ResponseUrl?.ToString(),
                    ProviderCancelUrl = handle.CancelUrl?.ToString(),
                    ProviderCancelHttpMethod = handle.CancelHttpMethod,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                try
                {
                    await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        var latest = FindJob(jobId);
                        if (latest is not null && latest.State == ReconstructionJobState.CancellationRequested)
                            polling = polling with { State = ReconstructionJobState.CancellationRequested };

                        _ledger.Append(polling);
                        _jobSourceArtifactIds[jobId] = sourceArtifactIds.ToArray();
                        StartBackgroundLoop(
                            polling,
                            lease,
                            markLoopStarted,
                            cancelInFlight: polling.State == ReconstructionJobState.CancellationRequested ? inFlight : null);
                    }
                    finally
                    {
                        stateGate.Release();
                    }
                    return new ReconstructionSubmitResult(true, queued, null);
                }
                catch (Exception ex)
                {
                    // Provider accepted the job; surface non-retryable failure carrying both IDs
                    // so callers never blindly issue a second paid POST.
                    return new ReconstructionSubmitResult(
                        false,
                        null,
                        Failure(
                            "submit_failed",
                            "Provider accepted the reconstruction, but persisting the job handle failed. Check job history before resubmitting.",
                            null,
                            retryable: false,
                            new Dictionary<string, object?>
                            {
                                ["job_id"] = jobId.ToString("D"),
                                ["provider_job_id"] = handle.ProviderJobId,
                                ["disposition"] = "accepted",
                                ["exception_type"] = ex.GetType().Name,
                            }));
                }
            }

            case FailedSubmitOutcome failedOutcome:
                var submitFailure = ReconstructionErrorMapping.ToFailure(failedOutcome.Error);
                var unknown = failedOutcome.Disposition == SubmissionDisposition.Unknown;
                if (unknown)
                {
                    var details = submitFailure.Details.ToDictionary(pair => pair.Key, pair => pair.Value);
                    details["job_id"] = jobId.ToString("D");
                    details["disposition"] = "unknown";
                    submitFailure = submitFailure with { Retryable = false, Details = details };
                }
                try
                {
                    _ledger.Append(submitting with
                    {
                        State = unknown ? ReconstructionJobState.Interrupted : ReconstructionJobState.Error,
                        Stage = ReconstructionJobStage.Error,
                        Error = submitFailure,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                }
                catch (Exception ex) when (unknown)
                {
                    var details = submitFailure.Details.ToDictionary(pair => pair.Key, pair => pair.Value);
                    details["ledger_exception"] = ex.GetType().Name;
                    return new ReconstructionSubmitResult(
                        false,
                        null,
                        submitFailure with { Details = details });
                }
                return new ReconstructionSubmitResult(false, null, submitFailure);

            default:
                var unexpected = Failure(
                    "submit_failed",
                    "Reconstruction provider returned an unexpected synchronous result.",
                    null);
                _ledger.Append(submitting with
                {
                    State = ReconstructionJobState.Error,
                    Stage = ReconstructionJobStage.Error,
                    Error = unexpected,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                return new ReconstructionSubmitResult(false, null, unexpected);
        }
    }

    private ReconstructionSubmitResult RecordSubmitFailure(
        ReconstructionJobLedgerRecord submitting,
        ReconstructionFailure failure)
    {
        _ledger.Append(submitting with
        {
            State = ReconstructionJobState.Error,
            Stage = ReconstructionJobStage.Error,
            Error = failure,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        return new ReconstructionSubmitResult(false, null, failure);
    }

    // net48-safe async file read (File.ReadAllBytesAsync does not exist on net48).
    private static async Task<byte[]> ReadFileBytesAsync(string path, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms, 81920, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static string MimeForExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "image/png",
    };

    public ReconstructionJobListResult List(int limit)
        => _ledger.List(limit);

    public ReconstructionJobStatusResult Status(Guid jobId)
    {
        var job = FindJob(jobId);
        if (job is null)
            return new ReconstructionJobStatusResult(
                false,
                null,
                false,
                Failure("not_found", "Reconstruction job was not found.", "job_id"));
        return new ReconstructionJobStatusResult(
            true,
            job,
            ResultAvailable(job),
            null);
    }

    public async Task<ReconstructionJobStatusResult> StatusAsync(Guid jobId, CancellationToken ct)
    {
        var job = FindJob(jobId);
        if (job is null)
            return new ReconstructionJobStatusResult(
                false,
                null,
                false,
                Failure("not_found", "Reconstruction job was not found.", "job_id"));

        var inBackoff = !IsTerminal(job.State)
            && _runningJobs.ContainsKey(jobId)
            && _nextPollAllowedAt.TryGetValue(jobId, out var retryAt)
            && DateTimeOffset.UtcNow < retryAt;
        if (!inBackoff
            && (!IsTerminal(job.State)
                || IsRecoverablePollError(job)
                || (job.State == ReconstructionJobState.Interrupted && job.IntendedResultArtifactId.HasValue)))
        {
            await PollActiveJobAsync(jobId, ct).ConfigureAwait(false);
            job = FindJob(jobId) ?? job;
        }

        return new ReconstructionJobStatusResult(
            true,
            job,
            ResultAvailable(job),
            null);
    }

    public async Task<ReconstructionCancelResult> CancelAsync(Guid jobId, CancellationToken ct)
    {
        // Retain lease BEFORE reading initial ledger state so a racing session/worker cannot steal
        // or modify the lock around cancellation transitions.
        using var lease = RetainLease(jobId);
        if (lease is null)
        {
            var other = FindJob(jobId);
            if (other is null)
                return new ReconstructionCancelResult(
                    ReconstructionJobState.Error,
                    Failure("not_found", "Reconstruction job was not found.", "job_id"));
            if (IsTerminal(other.State))
                return new ReconstructionCancelResult(other.State, null, HasLocalStopOnlyDetail(other));
            return new ReconstructionCancelResult(
                other.State,
                Failure(
                    "dependency_unavailable",
                    "Cancel this reconstruction in the Rhino session that is running it.",
                    "job_id"));
        }

        var stateGate = _stateLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        InFlightSubmit? activeSubmit = null;
        await stateGate.WaitAsync(ct).ConfigureAwait(false);
        ReconstructionJobLedgerRecord job;
        try
        {
            var current = FindJob(jobId);
            if (current is null)
                return new ReconstructionCancelResult(
                    ReconstructionJobState.Error,
                    Failure("not_found", "Reconstruction job was not found.", "job_id"));

            if (IsTerminal(current.State))
                return new ReconstructionCancelResult(current.State, null, HasLocalStopOnlyDetail(current));

            if (TryReconcileCommittedResult(current, out _))
                return new ReconstructionCancelResult(ReconstructionJobState.Complete, null);

            job = current;
            _ledger.Append(current with
            {
                State = ReconstructionJobState.CancellationRequested,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            if (string.IsNullOrWhiteSpace(job.ProviderJobId)
                && _inFlightSubmits.TryGetValue(jobId, out activeSubmit))
            {
                activeSubmit.RequestCancel();
            }
        }
        finally
        {
            stateGate.Release();
        }

        if (string.IsNullOrWhiteSpace(job.ProviderJobId) && activeSubmit is not null)
        {
            // Cancel source upload before POST and wait for the in-flight submit to settle so we never
            // report Cancelled while a paid POST completes or slips past pre-dispatch.
            try { activeSubmit.DeadlineCts.Cancel(); }
            catch (ObjectDisposedException) { }

            var waitTask = activeSubmit.Settled.Task;
            var submitSettled = waitTask.IsCompleted;
            if (!submitSettled)
            {
                var timer = Task.Delay(InFlightCancelWaitForTests, ct);
                var finished = await Task.WhenAny(waitTask, timer).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                submitSettled = ReferenceEquals(finished, waitTask) && waitTask.IsCompleted;
            }

            await stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var settled = FindJob(jobId);
                if (settled is null)
                    return new ReconstructionCancelResult(
                        ReconstructionJobState.Error,
                        Failure("not_found", "Reconstruction job was not found.", "job_id"));
                if (IsTerminal(settled.State))
                    return new ReconstructionCancelResult(
                        settled.State,
                        settled.State == ReconstructionJobState.Error ? settled.Error : null,
                        HasLocalStopOnlyDetail(settled));
                if (TryReconcileCommittedResult(settled, out _))
                    return new ReconstructionCancelResult(ReconstructionJobState.Complete, null);
                if (string.IsNullOrWhiteSpace(settled.ProviderJobId) && !submitSettled)
                {
                    return new ReconstructionCancelResult(
                        ReconstructionJobState.CancellationRequested,
                        Failure(
                            "cancellation_pending",
                            "Cancellation requested, but the provider submission is still settling. Poll status to confirm cancellation before resubmitting.",
                            null));
                }
                job = settled;
            }
            finally
            {
                stateGate.Release();
            }
        }

        ProviderCancelOutcome? cancelOutcome = null;
        if (!string.IsNullOrWhiteSpace(job.ProviderJobId))
        {
            if (!_registry.TryGet(EffectiveProviderId(job), out var registration) || registration is null)
            {
                return new ReconstructionCancelResult(
                    ReconstructionJobState.CancellationRequested,
                    Failure("provider_unavailable", $"Reconstruction provider '{job.Provider}' is not registered.", null));
            }

            if (activeSubmit is null || activeSubmit.TryClaimProviderCancel())
            {
                ProviderCancelOutcome? publishedOutcome = null;
                try
                {
                    cancelOutcome = await registration.Provider.CancelAsync(HandleFor(job), ct).ConfigureAwait(false);
                    publishedOutcome = cancelOutcome;
                }
                catch (ReconstructionCredentialMissingException ex)
                {
                    return new ReconstructionCancelResult(
                        ReconstructionJobState.CancellationRequested,
                        ReconstructionErrorMapping.MissingCredentialFailure(ex.ProviderId));
                }
                finally
                {
                    activeSubmit?.ProviderCancelResult.TrySetResult(publishedOutcome);
                }
            }
            else
            {
                var sharedTask = activeSubmit.ProviderCancelResult.Task;
                if (!sharedTask.IsCompleted)
                {
                    var cancelGate = Task.Delay(Timeout.Infinite, ct);
                    await Task.WhenAny(sharedTask, cancelGate).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                cancelOutcome = await sharedTask.ConfigureAwait(false);
                if (cancelOutcome is null)
                {
                    try
                    {
                        cancelOutcome = await registration.Provider.CancelAsync(HandleFor(job), ct).ConfigureAwait(false);
                    }
                    catch (ReconstructionCredentialMissingException ex)
                    {
                        return new ReconstructionCancelResult(
                            ReconstructionJobState.CancellationRequested,
                            ReconstructionErrorMapping.MissingCredentialFailure(ex.ProviderId));
                    }
                }
            }
        }
        else if (job.Stage == ReconstructionJobStage.Queued)
        {
            cancelOutcome = new CanceledOutcome();
        }
        else
        {
            // Stage is Submitting (or later) with no ProviderJobId and no active in-flight submit:
            // dispatch disposition is uncertain (e.g. failed ledger append after POST or crash).
            var uncertain = Failure(
                "interrupted",
                "Cannot confirm cancellation because provider submission state is uncertain without a provider handle. Check provider history before resubmitting.",
                null);
            await stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var latestUncertain = FindJob(jobId);
                if (latestUncertain is not null && !IsTerminal(latestUncertain.State) && !TryReconcileCommittedResult(latestUncertain, out _))
                {
                    _ledger.Append(latestUncertain with
                    {
                        State = ReconstructionJobState.Interrupted,
                        Stage = ReconstructionJobStage.Error,
                        Error = uncertain,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                }
            }
            finally
            {
                stateGate.Release();
            }
            return new ReconstructionCancelResult(ReconstructionJobState.Interrupted, uncertain);
        }

        await stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latest = FindJob(jobId);
            if (latest is null)
                return new ReconstructionCancelResult(
                    ReconstructionJobState.Error,
                    Failure("not_found", "Reconstruction job was not found.", "job_id"));

            if (IsTerminal(latest.State))
                return new ReconstructionCancelResult(latest.State, null, HasLocalStopOnlyDetail(latest));

            if (TryReconcileCommittedResult(latest, out _))
                return new ReconstructionCancelResult(ReconstructionJobState.Complete, null);

            switch (cancelOutcome)
            {
                case CanceledOutcome:
                    _ledger.Append(latest with
                    {
                        State = ReconstructionJobState.Cancelled,
                        Stage = ReconstructionJobStage.Cancelled,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                    CancelActivePollers(jobId);
                    return new ReconstructionCancelResult(ReconstructionJobState.Cancelled, null);

                case LocalStopOnlyOutcome:
                    _ledger.Append(latest with
                    {
                        State = ReconstructionJobState.Cancelled,
                        Stage = ReconstructionJobStage.Cancelled,
                        Error = LocalStopOnlyFailure(),
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                    CancelActivePollers(jobId);
                    return new ReconstructionCancelResult(ReconstructionJobState.Cancelled, null, LocalStopOnly: true);

                case AlreadyTerminalOutcome:
                    return new ReconstructionCancelResult(latest.State, null);

                case FailedCancelOutcome failedCancel
                    when string.Equals(failedCancel.Error.ProviderErrorCode, "fal_cancellation_requested", StringComparison.Ordinal):
                    return new ReconstructionCancelResult(ReconstructionJobState.CancellationRequested, null);

                case FailedCancelOutcome failedCancel:
                    // Keep polling so a still-running job settles, but surface the provider error so the
                    // UI does not claim cancellation succeeded when the provider rejected or timed out.
                    return new ReconstructionCancelResult(
                        latest.State,
                        ReconstructionErrorMapping.ToFailure(failedCancel.Error));

                default:
                    return new ReconstructionCancelResult(latest.State, null);
            }
        }
        finally
        {
            stateGate.Release();
        }
    }

    private void CancelActivePollers(Guid jobId)
    {
        if (_runningJobs.TryGetValue(jobId, out var running))
        {
            try { running.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (_activePollCts.TryGetValue(jobId, out var pollCts))
        {
            try { pollCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public ReconstructionJobResultEnvelope Result(Guid jobId)
    {
        var job = FindJob(jobId);
        if (job is null)
            return new ReconstructionJobResultEnvelope(
                false,
                jobId,
                null,
                false,
                Array.Empty<ReconstructionWarning>(),
                Failure("not_found", "Reconstruction job was not found.", "job_id"));

        var warnings = new List<ReconstructionWarning>();
        var available = ResultAvailable(job);
        var assetRoles = Array.Empty<string>();
        if (job.ResultArtifactId.HasValue && !available)
        {
            warnings.Add(new ReconstructionWarning(
                "result_artifact_missing",
                "The result artifact referenced by the job ledger is missing.",
                new Dictionary<string, object?>
                {
                    ["result_artifact_id"] = job.ResultArtifactId.Value.ToString("D"),
                }));
        }
        else if (available)
        {
            var package = _store.Get(job.ResultArtifactId!.Value)!;
            assetRoles = package.Files
                .Select(f => f.Role)
                .ToArray();
            if (string.Equals(job.Task, "remove_background", StringComparison.Ordinal) == false)
            {
                var hasEmbeddedTextures = (ReadMetadataBool(package, "has_embedded_textures") == true)
                    || PackageHasEmbeddedFbxTextures(package);
                warnings.AddRange(BuildTextureWarnings(
                    job.TextureExpected,
                    _catalog.Find(job.ModelId),
                    assetRoles,
                    hasEmbeddedTextures));
                var mm = BuildMaterialMapsMissingWarning(package);
                if (mm is not null) warnings.Add(mm);
            }
        }

        return new ReconstructionJobResultEnvelope(
            true,
            jobId,
            job.ResultArtifactId,
            available,
            warnings,
            null,
            ResultKindForTask(job.Task),
            assetRoles);
    }

    private static string ResultKindForTask(string task)
        => string.Equals(task, "remove_background", StringComparison.Ordinal)
            ? ReconstructionArtifactKinds.PreprocessedImage
            : ReconstructionArtifactKinds.Package;

    public async Task PollActiveJobAsync(Guid jobId, CancellationToken ct)
    {
        using var lease = RetainLease(jobId);
        if (lease is null)
            return;
        await PollOwnedJobAsync(jobId, ct).ConfigureAwait(false);
    }

    private async Task PollOwnedJobAsync(Guid jobId, CancellationToken ct)
    {
        var pollGate = _pollLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        var stateGate = _stateLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await pollGate.WaitAsync(ct).ConfigureAwait(false);

        using var linkedPollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activePollCts[jobId] = linkedPollCts;
        var pollCt = linkedPollCts.Token;

        try
        {
            ReconstructionJobLedgerRecord job;
            ReconstructionProviderRegistration? registration;

            await stateGate.WaitAsync(pollCt).ConfigureAwait(false);
            try
            {
                job = FindJob(jobId)
                    ?? throw new KeyNotFoundException($"Reconstruction job '{jobId:D}' was not found.");

                if (TryReconcileCommittedResult(job, out _))
                    return;

                if ((IsTerminal(job.State) && !IsRecoverablePollError(job)) || string.IsNullOrWhiteSpace(job.ProviderJobId))
                    return;

                if (!_registry.TryGet(EffectiveProviderId(job), out registration) || registration is null)
                {
                    AppendError(job, new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        $"Reconstruction provider '{job.Provider}' is not registered.",
                        Retryable: false));
                    return;
                }
            }
            finally
            {
                stateGate.Release();
            }

            var statusOutcome = await registration.Provider.GetStatusAsync(HandleFor(job), pollCt).ConfigureAwait(false);

            ReconstructionJobLedgerRecord? materializing = null;
            ReconstructionJobLedgerRecord? resumePollRecord = null;
            var wasRecoveringFromError = IsRecoverablePollError(job);
            Guid intendedArtifactId = Guid.Empty;
            await stateGate.WaitAsync(pollCt).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId) ?? job;
                if (TryReconcileCommittedResult(latest, out _))
                    return;
                if (IsTerminal(latest.State) && !IsRecoverablePollError(latest))
                    return;
                wasRecoveringFromError = wasRecoveringFromError || IsRecoverablePollError(latest);

                switch (statusOutcome)
                {
                    case InFlightStatusOutcome:
                        _transientPollFailures.TryRemove(jobId, out _);
                        _nextPollAllowedAt.TryRemove(jobId, out _);
                        var updatedInFlight = latest with
                        {
                            State = latest.State == ReconstructionJobState.CancellationRequested
                                ? ReconstructionJobState.CancellationRequested
                                : ReconstructionJobState.Running,
                            Stage = ReconstructionJobStage.Polling,
                            Error = null,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        };
                        _ledger.Append(updatedInFlight);
                        if (latest.State == ReconstructionJobState.Error)
                            resumePollRecord = updatedInFlight;
                        return;

                    case FailedStatusOutcome failedStatus:
                        if (latest.State != ReconstructionJobState.Error && failedStatus.Error.Retryable)
                        {
                            var transientCount = _transientPollFailures.AddOrUpdate(jobId, 1, (_, c) => c + 1);
                            if (transientCount < MaxConsecutiveTransientPollFailures)
                            {
                                _nextPollAllowedAt[jobId] = DateTimeOffset.UtcNow + ComputeTransientBackoff(transientCount);
                                _ledger.Append(latest with
                                {
                                    State = latest.State == ReconstructionJobState.CancellationRequested
                                        ? ReconstructionJobState.CancellationRequested
                                        : ReconstructionJobState.Running,
                                    Stage = ReconstructionJobStage.Polling,
                                    UpdatedAt = DateTimeOffset.UtcNow,
                                });
                                return;
                            }
                        }
                        _transientPollFailures.TryRemove(jobId, out _);
                        _nextPollAllowedAt.TryRemove(jobId, out _);
                        AppendError(latest, failedStatus.Error, pollRecoverable: true);
                        return;

                    case ProviderCompleteStatusOutcome:
                        intendedArtifactId = latest.IntendedResultArtifactId ?? Guid.NewGuid();
                        materializing = latest with
                        {
                            State = ReconstructionJobState.Running,
                            Stage = ReconstructionJobStage.Materializing,
                            IntendedResultArtifactId = intendedArtifactId,
                            Error = null,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        };
                        _ledger.Append(materializing);
                        break;

                    default:
                        _transientPollFailures.TryRemove(jobId, out _);
                        _nextPollAllowedAt.TryRemove(jobId, out _);
                        AppendError(latest, new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            "Reconstruction provider returned an unexpected status outcome.",
                            Retryable: false));
                        return;
                }
            }
            finally
            {
                stateGate.Release();
                if (resumePollRecord is not null)
                    TryResumeBackgroundPolling(resumePollRecord);
            }

            var completeOutcome = (ProviderCompleteStatusOutcome)statusOutcome;
            var fetch = await registration.Provider.FetchResultAsync(completeOutcome.UpdatedHandle, pollCt).ConfigureAwait(false);

            ReconstructionJobLedgerRecord? resumeAfterResultFailure = null;
            await stateGate.WaitAsync(pollCt).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId) ?? materializing!;
                if (TryReconcileCommittedResult(latest, out _))
                    return;

                if (fetch is FailedResultOutcome failedResult)
                {
                    if (!IsTerminal(latest.State))
                    {
                        if (failedResult.Error.Retryable)
                        {
                            var transientCount = _transientPollFailures.AddOrUpdate(jobId, 1, (_, c) => c + 1);
                            if (transientCount < MaxConsecutiveTransientPollFailures)
                            {
                                _nextPollAllowedAt[jobId] = DateTimeOffset.UtcNow + ComputeTransientBackoff(transientCount);
                                var retryRecord = latest with
                                {
                                    State = latest.State == ReconstructionJobState.CancellationRequested
                                        ? ReconstructionJobState.CancellationRequested
                                        : ReconstructionJobState.Running,
                                    Stage = ReconstructionJobStage.Polling,
                                    UpdatedAt = DateTimeOffset.UtcNow,
                                };
                                _ledger.Append(retryRecord);
                                if (wasRecoveringFromError)
                                    resumeAfterResultFailure = retryRecord;
                                return;
                            }
                        }
                        _transientPollFailures.TryRemove(jobId, out _);
                        _nextPollAllowedAt.TryRemove(jobId, out _);
                        AppendError(latest, failedResult.Error, pollRecoverable: true);
                    }
                    return;
                }
                if (fetch is not SuccessResultOutcome)
                {
                    if (!IsTerminal(latest.State))
                    {
                        _transientPollFailures.TryRemove(jobId, out _);
                        _nextPollAllowedAt.TryRemove(jobId, out _);
                        AppendError(latest, new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            $"Reconstruction provider returned an unexpected result outcome: {fetch.GetType().Name}.",
                            Retryable: false));
                    }
                    return;
                }
                _transientPollFailures.TryRemove(jobId, out _);
                _nextPollAllowedAt.TryRemove(jobId, out _);

                if (IsTerminal(latest.State))
                    return;
                materializing = latest;
                intendedArtifactId = materializing.IntendedResultArtifactId ?? intendedArtifactId;
            }
            finally
            {
                stateGate.Release();
                if (resumeAfterResultFailure is not null)
                    TryResumeBackgroundPolling(resumeAfterResultFailure);
            }

            var success = (SuccessResultOutcome)fetch;
            var sourceIds = ResolvePersistedSourceArtifactIds(materializing!);

            var materialized = string.Equals(
                materializing.Task, "remove_background", StringComparison.Ordinal)
                ? await _preprocessMaterializer.MaterializeAsync(
                    materializing.JobId,
                    intendedArtifactId,
                    sourceIds,
                    EffectiveProviderId(materializing),
                    materializing.ModelId,
                    success.Envelope,
                    pollCt).ConfigureAwait(false)
                : await _materializer.MaterializeAsync(
                    materializing.JobId,
                    intendedArtifactId,
                    sourceIds,
                    EffectiveProviderId(materializing),
                    materializing.ModelId,
                    success.Envelope,
                    pollCt,
                    providerJobId: materializing.ProviderJobId,
                    parentPackageId: materializing.ParentPackageId,
                    rootPackageId: ResolveRootPackageId(materializing.ParentPackageId),
                    operation: materializing.Operation ?? _catalog.Find(materializing.ModelId)?.EffectiveOperationKind,
                    topology: _catalog.Find(materializing.ModelId)?.OutputTopology).ConfigureAwait(false);

            await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId) ?? materializing;
                if (latest.State == ReconstructionJobState.Cancelled)
                {
                    // Confirmed local/remote cancel beat materialization commit: discard orphan artifact
                    // and preserve terminal Cancelled without clobbering it with Complete.
                    if (materialized.Package is { } orphan)
                        _store.Delete(orphan.Id);
                    return;
                }

                if (!materialized.Success)
                {
                    var recoverable = materialized.Error is { Retryable: true }
                        && !string.IsNullOrWhiteSpace(latest.ProviderJobId);
                    if (!TryReconcileCommittedResult(latest, out _) && !IsTerminal(latest.State))
                        AppendError(latest, materialized.Error!, pollRecoverable: recoverable);
                    return;
                }

                _ledger.Append(latest with
                {
                    State = ReconstructionJobState.Complete,
                    Stage = ReconstructionJobStage.Complete,
                    IntendedResultArtifactId = intendedArtifactId,
                    ResultArtifactId = materialized.Package!.Id,
                    ResultAvailable = true,
                    Error = null,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            }
            finally
            {
                stateGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (pollCt.IsCancellationRequested)
        {
            // Cancelled cleanly by CancelActivePollers during confirmed local/remote cancellation.
            return;
        }
        catch (ReconstructionCredentialMissingException ex)
        {
            await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId);
                if (latest is null)
                    throw;

                if (!TryReconcileCommittedResult(latest, out _) && !IsTerminal(latest.State))
                {
                    _ledger.Append(latest with
                    {
                        State = ReconstructionJobState.Error,
                        Stage = ReconstructionJobStage.Error,
                        Error = ReconstructionErrorMapping.MissingCredentialFailure(ex.ProviderId),
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                }
            }
            finally
            {
                stateGate.Release();
            }
        }
        catch (Exception ex)
        {
            await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId);
                if (latest is null)
                    throw;

                if (!TryReconcileCommittedResult(latest, out _) && !IsTerminal(latest.State))
                {
                    _ledger.Append(latest with
                    {
                        State = ReconstructionJobState.Error,
                        Stage = ReconstructionJobStage.Error,
                        Error = Failure(
                            "poll_failed",
                            "Reconstruction polling or materialization failed.",
                            null,
                            retryable: true,
                            new Dictionary<string, object?>
                            {
                                ["exception_type"] = ex.GetType().Name,
                                ["exception_message"] = ex.Message,
                            }),
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                }
            }
            finally
            {
                stateGate.Release();
            }
        }
        finally
        {
            if (_activePollCts.TryGetValue(jobId, out var currentCts) && ReferenceEquals(currentCts, linkedPollCts))
                _activePollCts.TryRemove(jobId, out _);
            pollGate.Release();
        }
    }

    private IReadOnlyList<Guid> ResolvePersistedSourceArtifactIds(ReconstructionJobLedgerRecord job)
    {
        if (job.SourceArtifactIds is { Count: > 0 })
            return job.SourceArtifactIds;
        if (_jobSourceArtifactIds.TryGetValue(job.JobId, out var inMemory) && inMemory.Count > 0)
            return inMemory;
        return job.SourceArtifactId == Guid.Empty
            ? Array.Empty<Guid>()
            : new[] { job.SourceArtifactId };
    }

    private bool TryReconcileCommittedResult(
        ReconstructionJobLedgerRecord job,
        out ReconstructionJobLedgerRecord completed)
    {
        completed = job;
        if (job.State == ReconstructionJobState.Complete)
            return true;

        var candidateId = job.IntendedResultArtifactId ?? job.ResultArtifactId;
        if (!candidateId.HasValue || candidateId.Value == Guid.Empty)
            return false;

        var artifact = _store.Get(candidateId.Value);
        if (artifact is null || !_store.HasRequiredBlobFiles(artifact))
            return false;

        completed = job with
        {
            State = ReconstructionJobState.Complete,
            Stage = ReconstructionJobStage.Complete,
            IntendedResultArtifactId = candidateId.Value,
            ResultArtifactId = artifact.Id,
            ResultAvailable = true,
            Error = null,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        _ledger.Append(completed);
        return true;
    }

    private static string EffectiveProviderId(ReconstructionJobLedgerRecord job)
        => string.IsNullOrWhiteSpace(job.Provider) ? "fal" : job.Provider;

    private ReconstructionJobLedgerRecord? FindJob(Guid jobId)
        => _ledger.List(int.MaxValue).Jobs.FirstOrDefault(j => j.JobId == jobId);

    private bool ResultAvailable(ReconstructionJobLedgerRecord job)
        => job.ResultArtifactId.HasValue && _store.Get(job.ResultArtifactId.Value) is not null;

    private static ReconstructionJobLedgerRecord WithState(
        ReconstructionJobLedgerRecord job,
        ReconstructionJobState state,
        ReconstructionJobStage stage)
        => job with
        {
            State = state,
            Stage = stage,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static bool IsTerminal(ReconstructionJobState state)
        => state is ReconstructionJobState.Complete
            or ReconstructionJobState.Error
            or ReconstructionJobState.Cancelled
            or ReconstructionJobState.Interrupted;

    internal static bool IsSubmittable3DModel(ReconstructionModelEntry? model, bool allowExperimental = false)
        => model is not null
            && model.Enabled
            && !string.Equals(model.Task, "remove_background", StringComparison.Ordinal)
            && !string.Equals(model.Task, "postprocess_3d", StringComparison.Ordinal)
            && (allowExperimental || string.Equals(model.Status, "stable", StringComparison.OrdinalIgnoreCase))
            && model.OutputRoles.Any(r => ReconstructionPackageMaterializer.ImportableAssetRoles.Contains(r))
            && (string.Equals(model.Input?.Mode, "text_only", StringComparison.Ordinal)
                || !string.IsNullOrWhiteSpace(model.Input?.SourceField)
                || (model.Input?.ViewSlots is { Length: > 0 }));

    private ReconstructionModelEntry? ResolvePostprocessModel(
        string operation,
        string? requestedModelId,
        string sourceProvider,
        bool allowExperimental)
    {
        bool Matches(ReconstructionModelEntry m)
            => m.Enabled
                && string.Equals(m.Task, "postprocess_3d", StringComparison.Ordinal)
                && string.Equals(m.EffectiveOperationKind, operation, StringComparison.Ordinal)
                && (allowExperimental || string.Equals(m.Status, "stable", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(requestedModelId))
        {
            var found = _catalog.Find(requestedModelId!);
            return found is not null && Matches(found) ? found : null;
        }

        var candidates = _catalog
            .List(includeExperimental: allowExperimental, includeHidden: false)
            .Where(Matches)
            .ToArray();

        return candidates.FirstOrDefault(m => string.Equals(m.Provider, sourceProvider, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault();
    }

    private sealed record ResolvedView(string Slot, Guid ArtifactId, string Role, string Field);
    private sealed record ViewResolution(bool Success, IReadOnlyList<ResolvedView> Views, ReconstructionFailure? Failure);

    private static ViewResolution ResolveViews(ReconstructionSubmitRequest request, ReconstructionModelEntry model)
    {
        if (string.Equals(model.Input?.Mode, "text_only", StringComparison.Ordinal))
        {
            if (request.SourceArtifactId != Guid.Empty)
                return Conflict("source_artifact_id", "text_only models must not supply source_artifact_id.", "unexpected_source");
            if (request.Views.Count > 0)
                return Conflict("views", "text_only models must not supply views.", "unexpected_views");
            return new ViewResolution(true, Array.Empty<ResolvedView>(), null);
        }

        if (request.SourceArtifactId == Guid.Empty)
            return Conflict("source_artifact_id", "source_artifact_id is required.", "missing_source");

        var slots = model.Input?.ViewSlots ?? Array.Empty<ReconstructionViewSlot>();
        var byRole = slots.ToDictionary(s => s.Role, StringComparer.Ordinal);

        var frontField = byRole.TryGetValue("front", out var frontSlot)
            ? frontSlot.Field
            : (model.Input?.SourceField ?? "input_image_url");

        var ordered = new Dictionary<string, ResolvedView>(StringComparer.Ordinal)
        {
            ["front"] = new ResolvedView("front", request.SourceArtifactId, request.SourceRole, frontField),
        };

        foreach (var v in request.Views)
        {
            if (string.Equals(v.Slot, "front", StringComparison.Ordinal))
            {
                if (v.ArtifactId != request.SourceArtifactId
                    || !string.Equals(v.Role, request.SourceRole, StringComparison.Ordinal))
                {
                    return Conflict("views", "views.front must match source_artifact_id and source_role.", "conflicting_front");
                }
                continue;
            }

            if (!byRole.ContainsKey(v.Slot))
                return Conflict("views", $"slot '{v.Slot}' is not supported by this model.", "unsupported_slot");

            if (ordered.ContainsKey(v.Slot))
                return Conflict("views", $"slot '{v.Slot}' appears more than once.", "duplicate_slot");

            ordered[v.Slot] = new ResolvedView(v.Slot, v.ArtifactId, v.Role, byRole[v.Slot].Field);
        }

        var result = new List<ResolvedView> { ordered["front"] };
        foreach (var slot in slots)
        {
            if (string.Equals(slot.Role, "front", StringComparison.Ordinal)) continue;
            if (ordered.TryGetValue(slot.Role, out var rv)) result.Add(rv);
        }

        var minViews = Math.Max(1, model.Input?.MinViews ?? 1);
        if (result.Count < minViews)
        {
            return Conflict(
                "views",
                $"Model '{model.ModelId}' requires at least {minViews} views.",
                "insufficient_views");
        }

        return new ViewResolution(true, result, null);
    }

    private static ViewResolution Conflict(string field, string message, string reason)
        => new(false, Array.Empty<ResolvedView>(),
            new ReconstructionFailure("invalid_request", message, false, field,
                new Dictionary<string, object?> { ["reason"] = reason }));

    private static bool IsSubmittableRemoveBackgroundModel(ReconstructionModelEntry? model)
        => model is not null
            && model.Enabled
            && string.Equals(model.Task, "remove_background", StringComparison.Ordinal);

    private ReconstructionModelEntry? ResolveRemoveBackgroundModel(string? requestedModelId)
    {
        if (!string.IsNullOrWhiteSpace(requestedModelId))
        {
            var requested = _catalog.Find(requestedModelId!);
            return IsSubmittableRemoveBackgroundModel(requested) ? requested : null;
        }

        return _catalog
            .List(includeExperimental: true, includeHidden: true)
            .FirstOrDefault(IsSubmittableRemoveBackgroundModel);
    }

    private static bool? ReadStrictBool(JsonObject options, string key)
    {
        if (options is null) return null;
        if (!options.TryGetPropertyValue(key, out var node)) return null;
        if (node is not JsonValue value) return null;
        return value.TryGetValue<bool>(out var parsed) ? parsed : (bool?)null;
    }

    private static string? ReadString(JsonObject options, string key)
        => options is not null
            && options.TryGetPropertyValue(key, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var text)
                ? text
                : null;

    internal static bool DeriveTextureExpected(JsonObject options, ReconstructionModelEntry model)
    {
        if (string.Equals(model.EffectiveOperationKind, ReconstructionOperationKind.Convert, StringComparison.Ordinal)
            && string.Equals(ReadString(options, "target_format"), "STL", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ReadString(options, "generate_type") is { } generateType)
        {
            if (string.Equals(generateType, "Geometry", StringComparison.Ordinal)) return false;
            if (string.Equals(generateType, "Normal", StringComparison.Ordinal)) return true;
        }

        if (ModelDeclaresOption(model, "should_texture"))
        {
            var shouldTexture = ReadStrictBool(options, "should_texture");
            if (shouldTexture == true) return true;
            if (shouldTexture == false) return false;
            return model.DefaultTextureExpected;
        }

        if (ModelDeclaresOption(model, "texture"))
        {
            var texture = ReadStrictBool(options, "texture");
            if (texture == true) return true;
            if (texture == false) return false;
            return model.DefaultTextureExpected;
        }

        if (ReadStrictBool(options, "enable_geometry") == true) return false;
        var pbr = ReadStrictBool(options, "enable_pbr");
        if (pbr == true) return true;
        if (pbr == false) return false;
        return model.DefaultTextureExpected;
    }

    private static bool ModelDeclaresOption(ReconstructionModelEntry model, string key)
        => model.Options is { } opts
            && Array.Exists(opts, o => string.Equals(o.Key, key, StringComparison.Ordinal));

    private TimeSpan ComputeTransientBackoff(int failCount)
    {
        var scale = 1 << Math.Min(Math.Max(1, failCount), 4);
        return TimeSpan.FromMilliseconds(Math.Min(_pollInterval.TotalMilliseconds * scale, 60_000.0));
    }

    private static bool IsRecoverablePollError(ReconstructionJobLedgerRecord job)
        => job.State == ReconstructionJobState.Error
            && job.Error is { Retryable: true }
            && !string.IsNullOrWhiteSpace(job.ProviderJobId)
            && !job.ResultArtifactId.HasValue
            && HasBoolDetail(job.Error, "poll_recoverable");

    private static bool IsContainedRegularPath(string packageDir, string candidatePath)
    {
        try
        {
            var root = Path.GetFullPath(packageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(candidatePath);
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                return false;

            var current = target;
            while (!string.IsNullOrEmpty(current) && current.Length >= root.Length)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
                    return true;
                current = Path.GetDirectoryName(current)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private void TryResumeBackgroundPolling(ReconstructionJobLedgerRecord record)
    {
        if (Volatile.Read(ref _disposed) != 0 || _shutdownCts.IsCancellationRequested)
            return;
        if (_runningJobs.ContainsKey(record.JobId))
            return;
        var lease = RetainLease(record.JobId);
        if (lease is null)
            return;
        StartBackgroundLoop(record, lease);
    }

    internal static IReadOnlyList<ReconstructionWarning> BuildTextureWarnings(
        bool textureExpected,
        ReconstructionModelEntry? model,
        IReadOnlyCollection<string> deliveredRoles,
        bool hasEmbeddedTextures = false)
    {
        if (!textureExpected || model is null)
            return Array.Empty<ReconstructionWarning>();

        var hasMaterial = deliveredRoles.Any(r =>
            string.Equals(r, ReconstructionFileRoles.MaterialMtl, StringComparison.Ordinal));
        var hasTexture = deliveredRoles.Any(r => r.StartsWith("texture", StringComparison.Ordinal));
        if (hasMaterial || hasTexture || hasEmbeddedTextures)
            return Array.Empty<ReconstructionWarning>();

        return new[]
        {
            new ReconstructionWarning(
                "result_missing_texture",
                "Texture output was expected, but the delivered package contains no material or texture assets.",
                new Dictionary<string, object?>
                {
                    ["model_id"] = model.ModelId,
                    ["delivered_roles"] = deliveredRoles.ToArray(),
                }),
        };
    }

    private ReconstructionWarning? BuildMaterialMapsMissingWarning(Artifact package)
    {
        bool Has(string role) => package.Files.Any(f => string.Equals(f.Role, role, StringComparison.Ordinal));
        if (!Has(ReconstructionFileRoles.ModelObj) || !Has(ReconstructionFileRoles.MaterialMtl)) return null;

        string mtl;
        try
        {
            mtl = File.ReadAllText(_store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.MaterialMtl));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }

        var resolved = ReconstructionProviderFileNames.ResolveForPackage(_store, package);
        var delivered = new HashSet<string>(
            resolved.Where(kv => kv.Key.StartsWith("texture", StringComparison.Ordinal)).Select(kv => kv.Value),
            StringComparer.OrdinalIgnoreCase);
        var referenced = ObjMaterialReferences.ReferencedMapFileNames(mtl);
        var missing = referenced.Where(r => !delivered.Contains(r)).ToList();
        if (missing.Count == 0) return null;

        var baseColorRef = ObjMaterialReferences.MapFileName(mtl, "map_Kd");
        var missingBaseColor = baseColorRef is not null && missing.Contains(baseColorRef);

        return new ReconstructionWarning(
            "material_maps_missing",
            "The OBJ material references texture maps not present in the package; the model will import "
            + (missingBaseColor
                ? "without its base-color texture (it will appear untextured)."
                : "with some maps missing."),
            new Dictionary<string, object?>
            {
                ["missing_maps"] = missing,
                ["missing_base_color"] = missingBaseColor,
                ["material_role"] = ReconstructionFileRoles.MaterialMtl,
                ["asset_role"] = ReconstructionFileRoles.ModelObj,
            });
    }

    private Guid? ResolveRootPackageId(Guid? parentPackageId)
    {
        if (!parentPackageId.HasValue || parentPackageId.Value == Guid.Empty)
            return null;

        var parent = _store.Get(parentPackageId.Value);
        if (parent is not null
            && parent.Metadata.TryGetValue("root_package_id", out var rootNode)
            && rootNode is JsonValue jv
            && jv.TryGetValue<string>(out var raw)
            && Guid.TryParse(raw, out var rootGuid)
            && rootGuid != Guid.Empty)
        {
            return rootGuid;
        }

        return parentPackageId.Value;
    }

    private bool TryResolveUploadableMesh(Artifact package, out string? role, out string? path)
    {
        role = null;
        path = null;
        string? packageDir;
        try
        {
            packageDir = _store.TryFindFinalizedDir(package.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
        if (string.IsNullOrEmpty(packageDir))
            return false;

        var candidates = new List<string>();
        foreach (var meshRole in new[] { ReconstructionFileRoles.ModelGlb, ReconstructionFileRoles.ModelFbx })
        {
            if (package.Files.Any(f => string.Equals(f.Role, meshRole, StringComparison.Ordinal)))
                candidates.Add(meshRole);
        }

        if (package.Files.Any(f => string.Equals(f.Role, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal)))
        {
            var hasCompanions = package.Files.Any(f =>
                string.Equals(f.Role, ReconstructionFileRoles.MaterialMtl, StringComparison.Ordinal)
                || f.Role.StartsWith("texture", StringComparison.Ordinal));
            if (!hasCompanions)
                candidates.Add(ReconstructionFileRoles.ModelObj);
        }

        foreach (var candidateRole in candidates)
        {
            try
            {
                var candidatePath = _store.GetBlobAbsolutePath(package.Id, candidateRole);
                if (!File.Exists(candidatePath) || !IsContainedRegularPath(packageDir!, candidatePath))
                    continue;
                if (string.Equals(candidateRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                    && !ReconstructionAssetConfinement.ValidateBinaryFbxFile(candidatePath, Array.Empty<string>(), out _))
                {
                    continue;
                }
                if (string.Equals(candidateRole, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal)
                    && !ReconstructionAssetConfinement.ValidateGlbFile(candidatePath, out _))
                {
                    continue;
                }
                if (string.Equals(candidateRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal)
                    && !ReconstructionAssetConfinement.ValidateObjAndMtlBundle(
                        candidatePath,
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        out _))
                {
                    continue;
                }

                role = candidateRole;
                path = candidatePath;
                return true;
            }
            catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
            }
        }

        return false;
    }

    private static ReconstructionFailure LocalStopOnlyFailure()
        => new(
            "cancelled",
            LocalStopOnlyOutcome.Message,
            Retryable: false,
            Field: null,
            Details: new Dictionary<string, object?> { ["local_stop_only"] = true });

    private static bool HasLocalStopOnlyDetail(ReconstructionJobLedgerRecord job)
        => job.State == ReconstructionJobState.Cancelled
            && HasBoolDetail(job.Error, "local_stop_only");

    private static bool HasBoolDetail(ReconstructionFailure? failure, string key)
    {
        if (failure?.Details is not { } details)
            return false;
        if (!details.TryGetValue(key, out var raw) || raw is null)
            return false;
        return raw switch
        {
            bool b => b,
            System.Text.Json.JsonElement je => je.ValueKind == System.Text.Json.JsonValueKind.True,
            JsonValue jv => jv.TryGetValue<bool>(out var b2) && b2,
            _ => false,
        };
    }

    private bool PackageHasEmbeddedFbxTextures(Artifact package)
    {
        if (!package.Files.Any(f => string.Equals(f.Role, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)))
            return false;
        try
        {
            var fbxPath = _store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ModelFbx);
            return ReconstructionAssetConfinement.HasEmbeddedTextures(ReconstructionFileRoles.ModelFbx, fbxPath);
        }
        catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadMetadataString(Artifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var node)
            && node is JsonValue jv
            && jv.TryGetValue<string>(out var s)
                ? s
                : null;

    private static bool? ReadMetadataBool(Artifact artifact, string key)
        => artifact.Metadata.TryGetValue(key, out var node)
            && node is JsonValue jv
            && jv.TryGetValue<bool>(out var b)
                ? b
                : (bool?)null;

    private static DateTimeOffset? ReadMetadataDateTimeOffset(Artifact artifact, string key)
        => ReadMetadataString(artifact, key) is { } raw
            && DateTimeOffset.TryParse(
                raw,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var dto)
                ? dto
                : null;

    private static bool IsJsonTrue(JsonObject options, string key)
    {
        if (options is null) return false;
        if (!options.TryGetPropertyValue(key, out var node)) return false;
        if (node is not JsonValue value) return false;
        return value.TryGetValue<bool>(out var parsed) && parsed;
    }

    private static ReconstructionSubmitResult SubmitFail(
        string code,
        string message,
        string? field)
        => new(false, null, Failure(code, message, field));

    private static ReconstructionFailure Failure(
        string code,
        string message,
        string? field,
        bool retryable = false,
        IReadOnlyDictionary<string, object?>? details = null)
        => new(code, message, retryable, field, details ?? new Dictionary<string, object?>());

    private static Uri? OptionalUri(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    private static ProviderJobHandle HandleFor(ReconstructionJobLedgerRecord job)
        => new(
            job.ProviderJobId!,
            OptionalUri(job.ProviderStatusUrl),
            OptionalUri(job.ProviderResponseUrl),
            OptionalUri(job.ProviderCancelUrl),
            string.IsNullOrWhiteSpace(job.ProviderCancelHttpMethod) ? null : job.ProviderCancelHttpMethod);

    private void AppendError(ReconstructionJobLedgerRecord job, GenerationError error, bool pollRecoverable = false)
    {
        var cancelled = error.Code == GenerationErrorCode.Cancelled;
        var failure = ReconstructionErrorMapping.ToFailure(error);
        if (!cancelled && pollRecoverable && failure.Retryable)
        {
            var details = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in failure.Details)
                details[kv.Key] = kv.Value;
            details["poll_recoverable"] = true;
            failure = failure with { Details = details };
        }
        _ledger.Append(job with
        {
            State = cancelled ? ReconstructionJobState.Cancelled : ReconstructionJobState.Error,
            Stage = cancelled ? ReconstructionJobStage.Cancelled : ReconstructionJobStage.Error,
            Error = failure,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
    }

    public void ReconcileInterruptedJobs()
    {
        foreach (var snapshot in _ledger.List(int.MaxValue).Jobs)
        {
            if (IsTerminal(snapshot.State) && !snapshot.IntendedResultArtifactId.HasValue)
                continue;
            if (IsTerminal(snapshot.State) && snapshot.State != ReconstructionJobState.Interrupted)
                continue;

            using var lease = RetainLease(snapshot.JobId);
            if (lease == null) continue;

            var record = FindJob(snapshot.JobId);
            if (record == null) continue;

            if (TryReconcileCommittedResult(record, out _))
                continue;

            if (IsTerminal(record.State))
                continue;

            var beforeSubmission = record.State == ReconstructionJobState.Queued
                && record.Stage == ReconstructionJobStage.Queued && record.ProviderJobId == null;
            _ledger.Append(record with
            {
                State = ReconstructionJobState.Interrupted,
                Stage = ReconstructionJobStage.Error,
                Error = new ReconstructionFailure(
                    "interrupted",
                    beforeSubmission ? "Reconstruction interrupted before submission."
                        : "Reconstruction monitoring stopped. Check the original job before submitting again to avoid a second charge.",
                    Retryable: beforeSubmission,
                    Field: null,
                    Details: new Dictionary<string, object?>()),
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        }
    }

    private void StartBackgroundLoop(
        ReconstructionJobLedgerRecord record,
        IDisposable lease,
        Action? onOwnershipTransferred = null,
        InFlightSubmit? cancelInFlight = null)
    {
        bool shutdownRaced;
        lock (_lifecycleGate)
        {
            shutdownRaced = Volatile.Read(ref _disposed) != 0 || _shutdownCts.IsCancellationRequested;
            if (!shutdownRaced)
            {
                var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                var running = new RunningJob(record, linked);
                _runningJobs[record.JobId] = running;
                running.Loop = Task.Run(async () =>
                {
                    using (lease) await RunJobAsync(record.JobId, running, cancelInFlight).ConfigureAwait(false);
                }, CancellationToken.None);
                onOwnershipTransferred?.Invoke();
            }
        }

        if (shutdownRaced)
        {
            try
            {
                // Persist Interrupted cleanly if shutdown raced with POST acceptance.
                if (!IsTerminal(record.State))
                {
                    _ledger.Append(record with
                    {
                        State = ReconstructionJobState.Interrupted,
                        Stage = ReconstructionJobStage.Error,
                        Error = new ReconstructionFailure(
                            "interrupted",
                            "Reconstruction monitoring stopped during shutdown. Check the original job before submitting again to avoid a second charge.",
                            Retryable: false,
                            Field: null,
                            Details: new Dictionary<string, object?> { ["job_id"] = record.JobId.ToString("D") }),
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
                }
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    private async Task SendDeferredProviderCancelAsync(
        Guid jobId,
        InFlightSubmit inFlight,
        CancellationToken ct)
    {
        if (!inFlight.TryClaimProviderCancel())
            return;

        ProviderCancelOutcome? publishedOutcome = null;
        try
        {
            var stateGate = _stateLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
            ReconstructionJobLedgerRecord? job = null;
            ReconstructionProviderRegistration? registration = null;

            await stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = FindJob(jobId);
                if (current is null
                    || IsTerminal(current.State)
                    || TryReconcileCommittedResult(current, out _)
                    || string.IsNullOrWhiteSpace(current.ProviderJobId))
                    return;
                if (!_registry.TryGet(EffectiveProviderId(current), out registration) || registration is null)
                    return;
                job = current;
            }
            finally
            {
                stateGate.Release();
            }

            ProviderCancelOutcome cancelOutcome;
            try
            {
                cancelOutcome = await registration!.Provider.CancelAsync(HandleFor(job!), ct).ConfigureAwait(false);
                publishedOutcome = cancelOutcome;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return;
            }

            if (cancelOutcome is not (CanceledOutcome or LocalStopOnlyOutcome))
                return;

            await stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var latest = FindJob(jobId);
                if (latest is null || IsTerminal(latest.State) || TryReconcileCommittedResult(latest, out _))
                    return;

                _ledger.Append(latest with
                {
                    State = ReconstructionJobState.Cancelled,
                    Stage = ReconstructionJobStage.Cancelled,
                    Error = cancelOutcome is LocalStopOnlyOutcome ? LocalStopOnlyFailure() : latest.Error,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            }
            finally
            {
                stateGate.Release();
            }
        }
        finally
        {
            inFlight.ProviderCancelResult.TrySetResult(publishedOutcome);
        }
    }

    private async Task RunJobAsync(Guid jobId, RunningJob running, InFlightSubmit? cancelInFlight = null)
    {
        var ct = running.Cts.Token;
        var acquired = false;
        try
        {
            // Dispatch any pending cancellation before queuing on _concurrency so two busy jobs cannot
            // delay stopping a third job that just received its provider handle.
            if (cancelInFlight is not null)
            {
                await SendDeferredProviderCancelAsync(jobId, cancelInFlight, ct).ConfigureAwait(false);
                var afterCancel = FindJob(jobId);
                if (afterCancel is null || IsTerminal(afterCancel.State))
                    return;
            }

            await _concurrency.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await PollOwnedJobAsync(jobId, ct).ConfigureAwait(false);

                var job = FindJob(jobId);
                if (job is null || IsTerminal(job.State))
                    return;

                var delay = _pollInterval;
                if (_transientPollFailures.TryGetValue(jobId, out var failCount) && failCount > 0)
                    delay = ComputeTransientBackoff(failCount);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var latest = FindJob(jobId);
            if (latest is not null && !IsTerminal(latest.State))
                AppendError(latest, new GenerationError(
                    GenerationErrorCode.ExecutionFailed, ex.Message, Retryable: false));
        }
        finally
        {
            _runningJobs.TryRemove(jobId, out _);
            _jobSourceArtifactIds.TryRemove(jobId, out _);
            if (acquired) _concurrency.Release();
            running.Cts.Dispose();
        }
    }

    public void Dispose()
    {
        Task[] tasks;
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { _shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }

            tasks = _runningJobs.Values
                .Select(r => r.Loop)
                .Concat(_inFlightSubmits.Values.Select(s => (Task)s.Settled.Task))
                .ToArray();
        }

        bool drained;
        try
        {
            drained = tasks.Length == 0 || Task.WaitAll(tasks, TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            drained = true;
        }

        if (drained)
        {
            _shutdownCts.Dispose();
            _concurrency.Dispose();
        }
    }
}
