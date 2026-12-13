using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Image.Fal;
using Rook.Services.Vision.Image.Gemini;

namespace Rook.Services.Vision.Image.Jobs
{
    internal delegate ImageArtifactRequestFactory? ImageArtifactRequestFactorySelector(
        ResolvedImageModel model,
        ResultArtifact artifact);

    public sealed class ImageJobManager : IImageJobManager, IDisposable
    {
        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);
        public const int DefaultMaxConcurrentJobs = 2;

        private const int MaxListLimit = 100;

        public static readonly TimeSpan ExecutionDeadline = TimeSpan.FromSeconds(180);
        public static readonly TimeSpan ConfiguredQueueExecutionDeadline = TimeSpan.FromMinutes(10);
        public const long MaxConfiguredOutputAggregateBytes = 256L * 1024 * 1024;
        internal static readonly TimeSpan ConfiguredCleanupTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MaxStatusRetryBackoff = TimeSpan.FromSeconds(5);
        private static readonly Regex RoleNamePattern = new(@"^[a-z0-9][a-z0-9_-]*$", RegexOptions.Compiled);
        private string LocksDir => _ledger is JsonlImageJobLedger jsonl
            ? jsonl.FilePath + ".locks"
            : Path.Combine(_artifactStore.Root, "locks");
        private string StagingRoot => Path.Combine(_artifactStore.Root, "staging");
        private readonly ImageSubmissionExecutor _submissionExecutor;
        private readonly Func<TimeSpan, CancellationTokenSource> _deadlineFactory;
        private readonly IImageProviderRegistry _registry;
        private readonly ArtifactStore _artifactStore;
        private readonly ImageArtifactMaterializer _materializer;
        private readonly IImageJobClock _clock;
        private readonly IImageJobIdGenerator _idGenerator;
        private readonly IImageJobLedger _ledger;
        private readonly FalExecutionRecovery? _configuredRecovery;
        private readonly Func<CancellationTokenSource> _configuredDurabilityBudgetFactory;
        private readonly ImageArtifactRequestFactorySelector? _requestFactorySelector;
        private readonly TimeSpan _pollInterval;
        private readonly SemaphoreSlim _concurrency;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly ConcurrentDictionary<Guid, RunningJob> _runningJobs = new();
        private readonly ConcurrentDictionary<Guid, ImageJobRecord> _records = new();
        private readonly object _lifecycleGate = new();
        private bool _shuttingDown;
        private int _inFlightAdmissions;
        private int _disposeState;
        private int _resourcesDisposed;

        private readonly ConcurrentDictionary<Guid, object> _transitionGates = new();
        private readonly ConcurrentDictionary<Guid, ImageJobRecord> _diagnostics = new();
        private readonly ConcurrentDictionary<Guid, byte> _pendingPublicationRepairs = new();
        private readonly object _ledgerCacheGate = new();
        private (long Length, long Ticks, IReadOnlyDictionary<Guid, ImageJobLedgerRecord> Map)? _ledgerReadCache;
        private object TransitionGate(Guid id) => _transitionGates.GetOrAdd(id, _ => new object());
        internal Action<Guid>? BeforeTransitionGateForTests { get; set; }
        internal Action? BeforeArtifactSweepForTests { get; set; }
        internal Func<Guid, bool>? TrySetPublicationFlagOverrideForTests { get; set; }

        internal Action<Guid>? BeforeLocalCancelTryUpdateForTests { get; set; }
        internal Action<Guid>? BeforeCompleteTransitionForTests { get; set; }

        public ImageJobManager(
            IImageProviderRegistry registry,
            ArtifactStore artifactStore,
            IImageJobClock? clock = null,
            IImageJobIdGenerator? idGenerator = null,
            TimeSpan? pollInterval = null,
            int maxConcurrentJobs = DefaultMaxConcurrentJobs)
            : this(
                registry,
                artifactStore,
                clock,
                idGenerator,
                pollInterval,
                maxConcurrentJobs,
                materializer: null,
                requestFactorySelector: null,
                ledger: null)
        {
        }

        internal ImageJobManager(
            IImageProviderRegistry registry,
            ArtifactStore artifactStore,
            ImageArtifactRequestFactorySelector? requestFactorySelector)
            : this(
                registry,
                artifactStore,
                clock: null,
                idGenerator: null,
                pollInterval: null,
                maxConcurrentJobs: DefaultMaxConcurrentJobs,
                materializer: null,
                requestFactorySelector: requestFactorySelector,
                ledger: null)
        {
        }

        internal ImageJobManager(
            IImageProviderRegistry registry,
            ArtifactStore artifactStore,
            IImageJobClock? clock,
            IImageJobIdGenerator? idGenerator,
            TimeSpan? pollInterval,
            int maxConcurrentJobs,
            ImageArtifactMaterializer? materializer,
            ImageArtifactRequestFactorySelector? requestFactorySelector,
            IImageJobLedger? ledger = null,
            ImageSubmissionExecutor? submissionExecutor = null,
            Func<TimeSpan, CancellationTokenSource>? deadlineFactory = null,
            FalExecutionRecovery? configuredRecovery = null,
            Func<CancellationTokenSource>? configuredDurabilityBudgetFactory = null)
        {
            if (maxConcurrentJobs <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(maxConcurrentJobs),
                    "Max concurrent jobs must be positive.");

            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _submissionExecutor = submissionExecutor ?? new ImageSubmissionExecutor(registry);
            _deadlineFactory = deadlineFactory ?? (duration => new CancellationTokenSource(duration));
            _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
            _materializer = materializer ?? new ImageArtifactMaterializer();
            _clock = clock ?? new SystemImageJobClock();
            _idGenerator = idGenerator ?? new GuidImageJobIdGenerator();
            _ledger = ledger ?? new JsonlImageJobLedger();
            _configuredRecovery = configuredRecovery;
            _configuredDurabilityBudgetFactory = configuredDurabilityBudgetFactory ?? FalDurableExecutionObserver.NewDurabilityBudget;
            _requestFactorySelector = requestFactorySelector;
            _pollInterval = pollInterval ?? DefaultPollInterval;
            _concurrency = new SemaphoreSlim(maxConcurrentJobs, maxConcurrentJobs);
        }

        public Task<ImageJobSubmitResult> SubmitAsync(
            ImageJobStartRequest start,
            CancellationToken ct)
        {
            FalMediaSnapshot? configuredMedia = start?.ConfiguredMedia;
            try
            {
                if (Volatile.Read(ref _disposeState) != 0)
                    return Task.FromResult(ImageJobSubmitResult.Fail(new GenerationError(
                        GenerationErrorCode.DependencyUnavailable, "Image job manager is shutting down.", false)));
                if (start is null)
                    return Task.FromResult(ImageJobSubmitResult.Fail(InvalidRequest(
                        "Request is null.",
                        nameof(start))));

                var request = start.Request;
                var model = start.ResolvedModel;
                if (model is null && !_registry.TryResolve(request.Model, out model))
                    return Task.FromResult(ImageJobSubmitResult.Fail(InvalidRequest(
                        $"Unknown image model: '{request.Model ?? "<null>"}'.",
                        nameof(request.Model))));

                var validation = model.OptionsCodec.Validate(
                    request,
                    request.Options,
                    model.Capability);
                if (!validation.Success)
                    return Task.FromResult(ImageJobSubmitResult.Fail(new GenerationError(
                        GenerationErrorCode.InvalidRequest,
                        validation.Message ?? "Image provider request is invalid.",
                        Retryable: false,
                        Field: validation.Field)));

                FalExecutionSnapshot? configuredSnapshot = null;
                FalQuote? configuredQuote = null;
                if (model.Provider is IConfiguredGenerationProvider && model.OptionsCodec is ConfiguredFalImageOptionsCodec codec && request.Options is FalModelOptions options)
                {
                    if (start.ConfiguredConfirmation == null) return Task.FromResult(ImageJobSubmitResult.Fail(FalQuoteService.ConfirmationRequired()));
                    if (_ledger is not ICancellationAwareImageJobLedger)
                        return Task.FromResult(ImageJobSubmitResult.Fail(FalExecutionRecovery.Unavailable("Configured execution requires cancellation-aware ledger admission.")));
                    var input = options.Input;
                    var normalized = codec.Normalize(new FalModelInput(input.RequestFields, input.Options, options.SelectedOperation, input.Media, input.OutputCount));
                    if (!normalized.Success) return Task.FromResult(ImageJobSubmitResult.Fail(InvalidRequest(normalized.Errors[0].Message, normalized.Errors[0].Field)));
                    var canonical = normalized.Request!;
                    if (start.ConfiguredRequest is { } pinned)
                    {
                        if (pinned.Binding.DefinitionHash != canonical.Binding.DefinitionHash || pinned.Binding.OperationId != canonical.Binding.OperationId
                            || pinned.Binding.ModelId != canonical.Binding.ModelId || FalCanonicalJson.Hash(pinned.Binding.ToJson()) != FalCanonicalJson.Hash(canonical.Binding.ToJson())
                            || FalCanonicalJson.Hash(pinned.SuppliedRequestFields) != FalCanonicalJson.Hash(canonical.SuppliedRequestFields)
                            || FalCanonicalJson.Hash(pinned.SuppliedOptions) != FalCanonicalJson.Hash(canonical.SuppliedOptions)
                            || !pinned.Media.Select(m => (m.Role, m.Ordinal, m.Input.Source)).SequenceEqual(canonical.Media.Select(m => (m.Role, m.Ordinal, m.Input.Source))))
                            return Task.FromResult(ImageJobSubmitResult.Fail(InvalidRequest("Pinned configured request does not match admission controls or binding.")));
                        canonical = pinned;
                    }
                    ct.ThrowIfCancellationRequested();
                    configuredMedia ??= FalMediaSnapshot.Capture(canonical, start.ResolvedMedia);
                    if (configuredMedia.Validate(canonical) is { } mediaError) return Task.FromResult(ImageJobSubmitResult.Fail(mediaError));
                    var quotes = new FalQuoteService();
                    var quoted = quotes.Estimate(canonical, configuredMedia);
                    if (!quoted.Success) return Task.FromResult(ImageJobSubmitResult.Fail(quoted.Error!));
                    configuredQuote = quoted.Quote!;
                    if (quotes.Validate(configuredQuote, canonical, configuredMedia, start.ConfiguredConfirmation) is { } confirmationError)
                        return Task.FromResult(ImageJobSubmitResult.Fail(confirmationError));
                    configuredSnapshot = FalExecutionSnapshot.Create(canonical, configuredMedia, configuredQuote.Pricing);
                }

                bool admissionAcquired = false;
                JobProcessLease? jobLease = null;
                try
                {
                    lock (_lifecycleGate)
                    {
                        if (_shuttingDown || Volatile.Read(ref _disposeState) != 0)
                            return Task.FromResult(ImageJobSubmitResult.Fail(new GenerationError(
                                GenerationErrorCode.DependencyUnavailable, "Image job manager is shutting down.", false)));
                        _inFlightAdmissions++;
                        admissionAcquired = true;
                    }

                    var jobId = _idGenerator.NewJobId();
                    var now = _clock.UtcNow();
                    jobLease = JobProcessLease.TryAcquire(LocksDir, jobId);
                    if (jobLease == null)
                        return Task.FromResult(ImageJobSubmitResult.Fail(new GenerationError(
                            GenerationErrorCode.DependencyUnavailable,
                            "Unable to acquire exclusive lease for new image job.",
                            Retryable: true)));

                    var initial = new ImageJobRecord(
                        jobId,
                        ImageJobState.Queued,
                        model.ModelId,
                        model.ProviderName,
                        createdAt: now,
                        updatedAt: now,
                        falDispatchState: ImageRoutingCodec.IsAffected(model.ProviderName, model.ModelId) ? ImageFalDispatchState.NotStarted : null,
                        configuredFalExecution: configuredSnapshot == null ? null : FalExecutionSnapshotReadResult.FromSnapshot(configuredSnapshot));
                    var durable = ImageJobLedgerRecordFactory.FromInitial(
                        jobId,
                        model.ProviderName,
                        model.ModelId,
                        ImageJobState.Queued,
                        now) with { FalDispatchState = initial.FalDispatchState, ConfiguredFalExecution = initial.ConfiguredFalExecution };
                    if (!TryAppendLedger(durable, out var appendError))
                    { return Task.FromResult(ImageJobSubmitResult.Fail(appendError!)); }

                    _records[jobId] = initial;

                    var jobCts = new CancellationTokenSource();
                    var running = new RunningJob(initial, jobCts, model, start, _shutdownCts.Token, jobLease) { ConfiguredMedia = configuredMedia, ConfiguredQuote = configuredQuote };
                    configuredMedia = null; // transferred to the worker, including queue cancellation
                    jobLease = null; // ownership transferred to RunningJob
                    _runningJobs[jobId] = running;

                    running.WorkerTask = Task.Run(() => RunJobAsync(jobId, running));

                    return Task.FromResult(ImageJobSubmitResult.Ok(jobId, ImageJobState.Queued)
                        .WithRouting(initial.Provider, initial.Model, initial.Routing, initial.FalDispatchState));
                }
                finally
                {
                    jobLease?.Dispose();
                    if (admissionAcquired)
                    {
                        lock (_lifecycleGate)
                        {
                            _inFlightAdmissions--;
                            Monitor.PulseAll(_lifecycleGate);
                        }
                        DisposeSettledResources();
                    }
                }
            }
            catch (ArgumentException ex) when (configuredMedia != null)
            { return Task.FromResult(ImageJobSubmitResult.Fail(InvalidRequest(ex.Message))); }
            finally { configuredMedia?.Dispose(); }
        }

        public Task<ImageJobStatusResult> GetStatusAsync(
            Guid jobId,
            CancellationToken ct)
        {
            if (jobId == Guid.Empty)
                return Task.FromResult(ImageJobStatusResult.Failed(
                    ImageJobState.Error,
                    InvalidRequest("JobId must be non-empty.", nameof(jobId))));

            ImageJobRecord? record;
            lock (TransitionGate(jobId))
            {
                record = FindLatestMergedRecord(jobId);
            }
            if (record is null)
                return Task.FromResult(ImageJobStatusResult.Failed(
                    ImageJobState.Error,
                    UnknownJob(jobId)));

            return Task.FromResult(TranslateToStatus(record));
        }

        public async Task<ImageJobCancelResult> CancelAsync(Guid jobId, CancellationToken ct)
        {
            var result = await CancelCoreAsync(jobId, ct).ConfigureAwait(false);
            var record = FindLatestMergedRecord(jobId);
            return record == null ? result : result.WithRouting(record.Provider, record.Model, record.Routing, record.FalDispatchState);
        }

        private async Task<ImageJobCancelResult> CancelCoreAsync(
            Guid jobId,
            CancellationToken ct)
        {
            if (jobId == Guid.Empty)
                return ImageJobCancelResult.Fail(
                    InvalidRequest("JobId must be non-empty.", nameof(jobId)));

            if (FindLatestMergedRecord(jobId)?.ConfiguredFalExecution != null)
                return await CancelConfiguredAsync(jobId, ct).ConfigureAwait(false);

            if (_runningJobs.TryGetValue(jobId, out var running))
            {
                var latest = LatestRecord(jobId, running.LatestRecord);
                if (IsTerminal(latest.State))
                    return ImageJobCancelResult.Ok(latest.State);

                if (ImageSubmissionExecutor.UsesExecutionDeadline(running.Model) && latest.ProviderHandle == null)
                {
                    running.Context.SetCredentialFailure(null);
                    running.Context.SetPhase(ImageExecutionPhase.Interruption);
                    try { running.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
                var freshest = FindLatestMergedRecord(jobId);
                if (freshest is not null
                    && IsTerminal(freshest.State)
                    && freshest.State != ImageJobState.Interrupted)
                {
                    return ImageJobCancelResult.Ok(freshest.State);
                }

                if (latest.ProviderHandle is { } handle)
                {
                    var remote = await TryRemoteCancelAsync(
                            running.Model.Provider,
                            running.Model.ModelId,
                            handle,
                            ct)
                        .ConfigureAwait(false);
                    if (remote.Error is not null)
                        return ImageJobCancelResult.Fail(remote.Error);

                    latest = LatestRecord(jobId, latest);
                    if (IsTerminal(latest.State))
                        return ImageJobCancelResult.Ok(latest.State);
                    if (remote.AlreadyTerminal
                        && latest.State != ImageJobState.Materializing)
                        return ImageJobCancelResult.Ok(latest.State);
                }

                latest = LatestRecord(jobId, latest);
                if (IsTerminal(latest.State))
                    return ImageJobCancelResult.Ok(latest.State);

                var cancelled = TryTransitionToLocalCancelled(latest, running);
                if (cancelled.AppendError is not null)
                    return ImageJobCancelResult.Fail(cancelled.AppendError);
                if (cancelled.Record.State == ImageJobState.Cancelled)
                    try { running.Cts.Cancel(); } catch { }
                return ImageJobCancelResult.Ok(cancelled.Record.State);
            }

            using var recoveryLease = JobProcessLease.TryAcquire(LocksDir, jobId);
            if (recoveryLease == null)
            {
                return ImageJobCancelResult.Fail(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Image job {jobId:D} is actively owned by another running Rhino instance; cancel it from that instance.",
                    Retryable: true));
            }

            var record = FindLatestMergedRecordUncached(jobId);
            if (record is null)
                return ImageJobCancelResult.Fail(UnknownJob(jobId));

            if (IsTerminal(record.State))
            {
                if (record.State == ImageJobState.Interrupted)
                    return await CancelInterruptedRecordAsync(record, ct)
                        .ConfigureAwait(false);

                return ImageJobCancelResult.Ok(record.State);
            }

            if (record.ProviderHandle is { } providerHandle)
            {
                if (!ResolveProviderForRecord(record, out var provider))
                    return ImageJobCancelResult.Fail(InvalidRequest(
                        $"Cannot cancel job {jobId:D}: provider/model '{record.Provider}/{record.Model}' is no longer registered.",
                        nameof(record.Provider)));

                var remote = await TryRemoteCancelAsync(
                        provider,
                        record.Model,
                        providerHandle,
                        ct)
                    .ConfigureAwait(false);
                if (remote.Error is not null)
                    return ImageJobCancelResult.Fail(remote.Error);

                record = LatestRecord(jobId, record);
                if (IsTerminal(record.State))
                    return ImageJobCancelResult.Ok(record.State);
                if (remote.AlreadyTerminal)
                    return ImageJobCancelResult.Ok(record.State);
            }

            record = LatestRecord(jobId, record);
            if (IsTerminal(record.State))
                return ImageJobCancelResult.Ok(record.State);

            var localCancelled = TryTransitionToLocalCancelled(record, running: null);
            if (localCancelled.AppendError is not null)
                return ImageJobCancelResult.Fail(localCancelled.AppendError);
            return ImageJobCancelResult.Ok(localCancelled.Record.State);
        }

        public void ReconcileInterruptedJobs()
        {
            var read = _ledger.ReadAll();
            var now = _clock.UtcNow();
            var initialSnapshot = new Dictionary<Guid, ImageJobLedgerRecord>(read.Records.Count);
            foreach (var rec in read.Records)
                initialSnapshot[rec.JobId] = rec;

            foreach (var record in read.Records)
            {
                if (IsTerminal(record.State)) continue;

                using var lease = JobProcessLease.TryAcquire(LocksDir, record.JobId);
                if (lease == null) continue; // live owner in another process holds this job

                lock (TransitionGate(record.JobId))
                {
                    var latest = FindDurableRecord(record.JobId);
                    if (latest != null && IsTerminal(latest.State)) continue;
                    var effectiveRecord = latest == null ? record : ToLedgerRecord(latest);
                    var beforeSubmission = effectiveRecord.State == ImageJobState.Queued
                        && effectiveRecord.ProviderJobId == null
                        && effectiveRecord.FalDispatchState is not (ImageFalDispatchState.IntentRecorded or ImageFalDispatchState.Attempted);
                    var interrupted = ImageJobLedgerRecordFactory.WithState(
                        effectiveRecord,
                        ImageJobState.Interrupted,
                        now,
                        error: effectiveRecord.ConfiguredFalExecution is { } configuredRead ? new GenerationError(GenerationErrorCode.Interrupted,
                            configuredRead.Diagnostic ?? (configuredRead.Snapshot?.OutcomeUnknown == true
                                ? "Image job interrupted after dispatch; remote submission outcome is unknown. No work was resumed."
                                : "Configured image job interrupted by reload; no work was resumed."), false,
                            ProviderErrorCode: configuredRead.Snapshot?.OutcomeUnknown == true ? "fal_submission_unknown" : null) : new GenerationError(
                            GenerationErrorCode.Interrupted,
                            effectiveRecord.FalDispatchState is ImageFalDispatchState.IntentRecorded or ImageFalDispatchState.Attempted
                                ? "Image job interrupted after fal dispatch admission; submission outcome is unknown. A deliberately new request may create another billed generation."
                                : beforeSubmission ? "Image job interrupted before submission."
                                : "Image monitoring stopped. Check the original job before submitting again to avoid a second charge.",
                            Retryable: beforeSubmission),
                        routing: effectiveRecord.ImageRoute == null ? null : new(effectiveRecord.ImageRoute with { Phase = ImageExecutionPhase.Interruption }, null));
                    _ledger.Append(interrupted);
                    InvalidateLedgerCache();
                    initialSnapshot[record.JobId] = interrupted;
                    _records[record.JobId] = FromLedgerRecord(interrupted);
                }
            }

            BeforeArtifactSweepForTests?.Invoke();
            _artifactStore.SweepAbandonedArtifacts(
                jobId => _runningJobs.ContainsKey(jobId) ? null : JobProcessLease.TryAcquire(LocksDir, jobId),
                artifact => ReconcileOwnedArtifactIfAbandoned(artifact, initialSnapshot));
        }

        private void ReconcileOwnedArtifactIfAbandoned(
            Artifact artifact,
            IReadOnlyDictionary<Guid, ImageJobLedgerRecord> initialSnapshot)
        {
            if (artifact.Kind != VisionHandler.ArtifactKindGeneratedImage
                || !TryGetOwningJobId(artifact, out var ownerJobId)
                || _runningJobs.ContainsKey(ownerJobId))
                return;

            var publicationFlag = artifact.Flags.TryGetValue("image_publication", out var pubNode)
                ? pubNode?.ToString()
                : null;
            bool isMarkedPublished = string.Equals(publicationFlag, "published", StringComparison.Ordinal);
            bool isMarkedProvisional = string.Equals(publicationFlag, "provisional", StringComparison.Ordinal);

            if (isMarkedPublished
                && initialSnapshot.TryGetValue(ownerJobId, out var snap)
                && snap.State == ImageJobState.Complete
                && snap.ResultArtifactId == artifact.Id)
            {
                return;
            }

            using var ownerLease = JobProcessLease.TryAcquire(LocksDir, ownerJobId);
            if (ownerLease == null) return;

            var durable = FindDurableRecordUncached(ownerJobId);
            if (durable != null
                && durable.State == ImageJobState.Complete
                && durable.ResultArtifactId == artifact.Id)
            {
                if (!isMarkedPublished)
                    TryFinalizePublicationFlag(artifact.Id);
                return;
            }

            if (isMarkedPublished)
            {
                if (durable != null
                    && durable.State == ImageJobState.Complete
                    && durable.ResultArtifactId.HasValue
                    && durable.ResultArtifactId.Value != artifact.Id)
                {
                    _artifactStore.Delete(artifact.Id);
                }
                return;
            }

            if (durable == null || IsTerminal(durable.State) || isMarkedProvisional)
                _artifactStore.Delete(artifact.Id);
        }

        private bool TryFinalizePublicationFlag(Guid artifactId, string? artifactDir = null)
        {
            try
            {
                if (TrySetPublicationFlagOverrideForTests != null)
                {
                    if (!TrySetPublicationFlagOverrideForTests(artifactId))
                    {
                        _pendingPublicationRepairs[artifactId] = 0;
                        return false;
                    }
                }
                else
                {
                    _artifactStore.SetFlag(artifactId, "image_publication", JsonValue.Create("published")!, artifactDir);
                }

                _pendingPublicationRepairs.TryRemove(artifactId, out _);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _pendingPublicationRepairs[artifactId] = 0;
                return false;
            }
        }

        internal bool IsArtifactVisible(Artifact artifact) =>
            IsArtifactVisible(artifact, artifactDir: null);

        internal bool IsArtifactVisible(Artifact artifact, string? artifactDir)
        {
            if (artifact is null) return false;
            if (artifactDir != null)
            {
                if (!ArtifactStore.HasRequiredBlobFilesInDirectory(artifact, artifactDir)) return false;
            }
            else
            {
                if (_artifactStore.HasDeletingMarker(artifact.Id)) return false;
                if (!_artifactStore.HasRequiredBlobFiles(artifact)) return false;
            }

            return IsImagePublicationVisible(artifact, artifactDir);
        }

        internal bool IsImagePublicationVisible(Artifact artifact, string? artifactDir = null)
        {
            if (artifact is null) return false;
            if (artifact.Kind != VisionHandler.ArtifactKindGeneratedImage
                || !TryGetOwningJobId(artifact, out var ownerJobId))
                return true;

            var record = FindLatestMergedRecord(ownerJobId);
            if (record == null
                || record.State != ImageJobState.Complete
                || record.ResultArtifactId != artifact.Id)
                return false;

            bool markedProvisional = artifact.Flags.TryGetValue("image_publication", out var pubNode)
                && string.Equals(pubNode?.ToString(), "provisional", StringComparison.Ordinal);
            if ((markedProvisional || _pendingPublicationRepairs.ContainsKey(artifact.Id))
                && !TryFinalizePublicationFlag(artifact.Id, artifactDir))
            {
                return false;
            }

            return true;
        }

        private static bool TryGetOwningJobId(Artifact artifact, out Guid jobId)
        {
            jobId = Guid.Empty;
            if (!artifact.Metadata.TryGetValue("image_job_id", out var node)
                || node is not JsonValue value
                || !value.TryGetValue<string>(out var raw))
                return false;
            return Guid.TryParse(raw, out jobId) && jobId != Guid.Empty;
        }

        public async Task<ImageJobFetchResult> FetchResultAsync(Guid jobId, CancellationToken ct)
        {
            var result = await FetchCoreAsync(jobId, ct).ConfigureAwait(false);
            ImageJobRecord? record;
            lock (TransitionGate(jobId))
            {
                record = FindLatestMergedRecord(jobId);
            }
            return record == null ? result : result.WithRouting(record.Provider, record.Model, record.Routing, record.FalDispatchState);
        }

        private Task<ImageJobFetchResult> FetchCoreAsync(
            Guid jobId,
            CancellationToken ct)
        {
            if (jobId == Guid.Empty)
                return Task.FromResult(ImageJobFetchResult.Failed(
                    ImageJobState.Error,
                    InvalidRequest("JobId must be non-empty.", nameof(jobId))));

            ImageJobRecord? record;
            lock (TransitionGate(jobId))
            {
                record = FindLatestMergedRecord(jobId);
            }
            if (record is null)
                return Task.FromResult(ImageJobFetchResult.Failed(
                    ImageJobState.Error,
                    UnknownJob(jobId)));

            if (record.State != ImageJobState.Complete)
                return Task.FromResult(ImageJobFetchResult.Failed(
                    record.State,
                    record.Error ?? new GenerationError(
                        GenerationErrorCode.InvalidRequest,
                        $"Image job is not complete; current state is {record.State}.",
                        Retryable: false)));

            if (record.ResultArtifactId is not { } artifactId)
                return Task.FromResult(ImageJobFetchResult.Failed(
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Complete image job is missing a result artifact id.",
                        Retryable: false)));

            try
            {
                if (_pendingPublicationRepairs.ContainsKey(artifactId))
                    TryFinalizePublicationFlag(artifactId);

                var artifact = _artifactStore.Get(artifactId);
                if (artifact == null || !IsArtifactVisible(artifact))
                {
                    if (artifact != null && _pendingPublicationRepairs.ContainsKey(artifactId))
                    {
                        return Task.FromResult(ImageJobFetchResult.Failed(
                            ImageJobState.Error,
                            new GenerationError(
                                GenerationErrorCode.DependencyUnavailable,
                                $"Image job result publication marker is pending repair: {artifactId:D}.",
                                Retryable: true,
                                Field: "result_artifact_id")));
                    }
                    return Task.FromResult(ImageJobFetchResult.Failed(
                        ImageJobState.Error,
                        new GenerationError(
                            GenerationErrorCode.DependencyUnavailable,
                            $"Image job result artifact is unavailable: {artifactId:D}.",
                            Retryable: false,
                            Field: "result_artifact_id")));
                }

                var files = new List<ImageJobResultFile>(artifact.Files.Count);
                foreach (var file in artifact.Files)
                {
                    _ = _artifactStore.GetBlobAbsolutePath(artifactId, file.Role);
                    files.Add(new ImageJobResultFile(file.Role, $"/blob/{artifactId:D}/{file.Role}"));
                }

                return Task.FromResult(ImageJobFetchResult.Complete(artifactId, files));
            }
            catch (Exception ex) when (
                ex is KeyNotFoundException
                || ex is FileNotFoundException
                || ex is InvalidDataException)
            {
                return Task.FromResult(ImageJobFetchResult.Failed(
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        $"Image job result artifact is unavailable: {artifactId:D}.",
                        Retryable: false,
                        Field: "result_artifact_id")));
            }
        }

        public Task<ImageJobListResult> ListJobsAsync(int limit, CancellationToken ct)
        {
            var appliedLimit = Math.Min(MaxListLimit, Math.Max(1, limit));
            var merged = new Dictionary<Guid, ImageJobRecord>();

            var read = _ledger.ReadAll();
            foreach (var record in read.Records)
                merged[record.JobId] = FromLedgerRecord(record);

            foreach (var record in _records.Values)
                merged[record.JobId] = FreshestForRead(
                    record,
                    merged.TryGetValue(record.JobId, out var existing) ? existing : null)!;

            foreach (var running in _runningJobs.Values)
            {
                var record = running.LatestRecord;
                merged[record.JobId] = FreshestForRead(
                    record,
                    merged.TryGetValue(record.JobId, out var existing) ? existing : null)!;
            }

            foreach (var diagnostic in _diagnostics.Values)
                if (!merged.TryGetValue(diagnostic.JobId, out var committed) || !IsTerminal(committed.State))
                    merged[diagnostic.JobId] = diagnostic;

            var jobs = merged.Values
                .OrderByDescending(r => r.UpdatedAt)
                .ThenByDescending(r => r.JobId)
                .Take(appliedLimit)
                .ToArray();
            return Task.FromResult(new ImageJobListResult(jobs, appliedLimit));
        }

        public void Dispose()
        {
            lock (_lifecycleGate)
            {
                if (_shuttingDown || Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
                    return;
                _shuttingDown = true;
            }

            try { _shutdownCts.Cancel(); } catch { }

            var deadline = DateTime.UtcNow.AddSeconds(2);
            lock (_lifecycleGate)
            {
                while (_inFlightAdmissions > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                        break;
                    Monitor.Wait(_lifecycleGate, remaining);
                }
            }

            var tasks = _runningJobs.Values
                .Select(job => job.WorkerTask)
                .Where(task => task != null)
                .Cast<Task>()
                .ToArray();
            if (tasks.Length > 0)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    try { Task.WaitAll(tasks, remaining); } catch { }
                }
            }

            Volatile.Write(ref _disposeState, 2);
            DisposeSettledResources();
        }

        private void DisposeSettledResources()
        {
            bool shouldDispose = false;
            lock (_lifecycleGate)
            {
                if (Volatile.Read(ref _disposeState) == 2
                    && _inFlightAdmissions == 0
                    && _runningJobs.IsEmpty
                    && Interlocked.Exchange(ref _resourcesDisposed, 1) == 0)
                {
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                _shutdownCts.Dispose();
                _concurrency.Dispose();
            }
        }
        private async Task RunJobAsync(Guid jobId, RunningJob running)
        {
            var ct = running.QueueCts.Token;
            var budget = running.ExecutionBudget;
            var current = running.LatestRecord;
            var provider = running.Model.Provider;
            FalDurableExecutionObserver? configuredObserver = null;
            FalOperationBinding? configuredBinding = current.ConfiguredFalExecution?.Snapshot?.Binding;

            try
            {
                await _concurrency.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (budget != null)
                    {
                        var deadline = ExecutionDeadlineFor(current, running.RequestedModel);
                        running.EffectiveDeadline = deadline;
                        budget.StartDeadline(_deadlineFactory(deadline));
                        ct = budget.Token;
                    }
                    if (!TryTransitionWithLedger(
                            current,
                            ImageJobState.Submitting,
                            out current,
                            out var appendError))
                    {
                        running.LatestRecord = appendError is null
                            ? current
                            : MarkAppendFailure(current, appendError);
                        return;
                    }
                    running.LatestRecord = current;

                    ProviderSubmitOutcome submit;
                    if (current.ConfiguredFalExecution?.Snapshot is { } configured)
                    {
                        configuredBinding = configured.Binding;
                        var observer = new FalDurableExecutionObserver((handle, token) => CommitConfiguredExecution(jobId,
                            snapshot => snapshot.WithDispatchState(handle == null ? "dispatch_intent" : "accepted", handle), token, handle == null), _configuredDurabilityBudgetFactory,
                            () => new FalQuoteService().Validate(running.ConfiguredQuote!, configured.Request, running.ConfiguredMedia!, running.Start.ConfiguredConfirmation));
                        configuredObserver = observer;
                        try
                        {
                            submit = await ((IConfiguredGenerationProvider)provider).SubmitConfiguredAsync(configured.Request, running.ConfiguredMedia!, observer, ct).ConfigureAwait(false);
                        }
                        finally { running.ConfiguredMedia?.Dispose(); running.ConfiguredMedia = null; }
                        Exception? settlementException = null;
                        try
                        {
                            using (var durability = _configuredDurabilityBudgetFactory())
                                CommitConfiguredExecution(jobId, snapshot => observer.Settled(snapshot, submit), durability.Token, false);
                            current = LatestRecord(jobId, current);
                            running.LatestRecord = current;
                        }
                        catch (Exception ex)
                        {
                            settlementException = ex;
                        }

                        var cleanupHandle = current.ConfiguredFalExecution?.Snapshot?.Handle ?? observer.KnownHandle;
                        if (cleanupHandle != null
                            && (settlementException != null
                                || ct.IsCancellationRequested
                                || submit is FailedSubmitOutcome { Disposition: SubmissionDisposition.Unknown }))
                        {
                            await CoordinateConfiguredHandleCleanupAsync(
                                    running, current, configuredBinding, cleanupHandle, automatic: true, CancellationToken.None)
                                .ConfigureAwait(false);
                            current = LatestRecord(jobId, current);
                            running.LatestRecord = current;
                        }

                        if (settlementException != null) throw settlementException;
                        ct.ThrowIfCancellationRequested();
                    }
                    else if (ImageSubmissionExecutor.UsesExecutionDeadline(running.RequestedModel))
                    {
                        var execution = await _submissionExecutor.SubmitAsync(running.Start.Request, running.RequestedModel,
                            running.Start.ResolvedMedia, running.Context, ct,
                            (snapshot, token) => PrepareEffectiveRouteAsync(jobId, snapshot, token),
                            (context, token) => PrepareGenerationDispatchAsync(jobId, context, token)).ConfigureAwait(false);
                        submit = execution.Outcome;
                        provider = running.Model.Provider;
                        current = LatestRecord(jobId, current);
                        ct.ThrowIfCancellationRequested();
                    }
                    else submit = await provider.SubmitAsync(running.Start.Request, running.Start.ResolvedMedia, ct).ConfigureAwait(false);

                    switch (submit)
                    {
                        case FailedSubmitOutcome failed:
                            current = TransitionOrMarkAppendFailure(
                                current,
                                ImageJobState.Error,
                                failed.Disposition == SubmissionDisposition.Unknown
                                    ? failed.Error with { Retryable = false, ProviderErrorCode =
                                        current.Provider == "gemini" ? "gemini_submission_unknown" : "fal_submission_unknown" }
                                    : failed.Error);
                            running.LatestRecord = current;
                            return;

                        case SyncSubmitOutcome sync:
                            await CompleteResultAsync(
                                    running,
                                    current,
                                    sync.Result,
                                    ct)
                                .ConfigureAwait(false);
                            return;

                        case QueuedSubmitOutcome queued:
                            if (!TryTransitionWithLedger(
                                    current,
                                    ImageJobState.Polling,
                                    out current,
                                    out appendError,
                                    providerHandle: queued.Handle))
                            {
                                if (appendError is not null)
                                {
                                    if (configuredBinding != null)
                                    {
                                        await CoordinateConfiguredHandleCleanupAsync(
                                                running, current, configuredBinding, queued.Handle, automatic: true, CancellationToken.None)
                                            .ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        _ = await TryRemoteCancelAsync(
                                                provider,
                                                running.Model.ModelId,
                                                queued.Handle,
                                                CancellationToken.None)
                                            .ConfigureAwait(false);
                                    }
                                    current = MarkAppendFailure(current, appendError);
                                }
                                running.LatestRecord = current;
                                return;
                            }
                            running.LatestRecord = current;
                            break;

                        default:
                            current = TransitionOrMarkAppendFailure(
                                current,
                                ImageJobState.Error,
                                UnknownOutcomeError(
                                    "submit",
                                    submit.GetType().Name));
                            running.LatestRecord = current;
                            return;
                    }

                    var handle = current.ProviderHandle!;
                    int statusRetryCount = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var status = await GetProviderStatusAsync(
                                provider,
                                running.Model.ModelId,
                                handle,
                                ct, current.ConfiguredFalExecution?.Snapshot?.Binding)
                            .ConfigureAwait(false);

                        switch (status)
                        {
                            case InFlightStatusOutcome:
                                statusRetryCount = 0;
                                await Task.Delay(_pollInterval, ct)
                                    .ConfigureAwait(false);
                                continue;

                            case ProviderCompleteStatusOutcome complete:
                                handle = complete.UpdatedHandle;
                                if (!TryTransitionWithLedger(
                                        current,
                                        ImageJobState.Materializing,
                                        out current,
                                        out appendError,
                                        providerHandle: handle))
                                {
                                    running.LatestRecord = appendError is null
                                        ? current
                                        : MarkAppendFailure(current, appendError);
                                    return;
                                }
                                running.LatestRecord = current;
                                break;

                            case FailedStatusOutcome failed:
                                if (current.ConfiguredFalExecution != null
                                    && failed.Error.Retryable
                                    && !ct.IsCancellationRequested)
                                {
                                    statusRetryCount++;
                                    var retryDelay = ComputeStatusRetryDelay(_pollInterval, statusRetryCount);
                                    if (retryDelay > TimeSpan.Zero)
                                        await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                                    continue;
                                }
                                current = TransitionOrMarkAppendFailure(
                                    current,
                                    ImageJobState.Error,
                                    failed.Error);
                                running.LatestRecord = current;
                                return;

                            default:
                                current = TransitionOrMarkAppendFailure(
                                    current,
                                    ImageJobState.Error,
                                    UnknownOutcomeError(
                                        "status",
                                        status.GetType().Name));
                                running.LatestRecord = current;
                                return;
                        }

                        break;
                    }

                    ProviderResultOutcome fetch;
                    int resultRetryCount = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        fetch = await FetchProviderResultAsync(
                                provider,
                                running.Model.ModelId,
                                handle,
                                ct, current.ConfiguredFalExecution?.Snapshot?.Binding)
                            .ConfigureAwait(false);
                        if (current.ConfiguredFalExecution != null
                            && fetch is FailedResultOutcome failedResult
                            && failedResult.Error.Retryable
                            && !ct.IsCancellationRequested)
                        {
                            resultRetryCount++;
                            var retryDelay = ComputeStatusRetryDelay(_pollInterval, resultRetryCount);
                            if (retryDelay > TimeSpan.Zero)
                                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }
                    await CompleteResultAsync(running, current, fetch, ct)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _concurrency.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!IsTerminal(current.State))
                {
                    running.Context.SetCredentialFailure(null);
                    running.Context.SetPhase(ImageExecutionPhase.Interruption);
                    var error = StopError(running);
                    var cancelled = TransitionOrMarkAppendFailure(current,
                        error.Code == GenerationErrorCode.Interrupted ? ImageJobState.Interrupted : ImageJobState.Cancelled, error);
                    running.LatestRecord = cancelled;
                    current = cancelled;
                }

                var cancelHandle = current.ConfiguredFalExecution?.Snapshot?.Handle ?? configuredObserver?.KnownHandle;
                if (configuredBinding != null && cancelHandle != null)
                {
                    await CoordinateConfiguredHandleCleanupAsync(
                            running, current, configuredBinding, cancelHandle, automatic: !running.CancelRequestedByCaller, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!IsTerminal(current.State))
                {
                    var errored = TransitionOrMarkAppendFailure(
                        current,
                        ImageJobState.Error,
                        new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            $"Unexpected error during image job: {ex.Message}",
                            Retryable: false));
                    running.LatestRecord = errored;
                }
            }
            finally
            {
                running.ConfiguredMedia?.Dispose();
                running.Lease?.Dispose();
                budget?.Dispose();
                running.QueueCts.Dispose();
                running.Cts.Dispose();
                _runningJobs.TryRemove(jobId, out _);
                DisposeSettledResources();
            }
        }

        private async Task CompleteResultAsync(
            RunningJob running,
            ImageJobRecord current,
            ProviderResultOutcome result,
            CancellationToken ct)
        {
            if (result is FailedResultOutcome failed)
            {
                var errored = TransitionOrMarkAppendFailure(
                    current,
                    failed.Error.Code == GenerationErrorCode.Interrupted ? ImageJobState.Interrupted : ImageJobState.Error,
                    failed.Error);
                running.LatestRecord = errored;
                return;
            }

            if (result is not SuccessResultOutcome success)
            {
                var errored = TransitionOrMarkAppendFailure(
                    current,
                    ImageJobState.Error,
                    UnknownOutcomeError(
                        "result",
                        result.GetType().Name));
                running.LatestRecord = errored;
                return;
            }

            var configuredSnapshot = current.ConfiguredFalExecution?.Snapshot;
            if (configuredSnapshot != null
                && configuredSnapshot.Binding.Result.MaxCardinality > 1
                && configuredSnapshot.Request.EffectiveOptions.TryGetPropertyValue("num_layers", out var layersNode)
                && layersNode is JsonValue layersVal
                && layersVal.TryGetValue<int>(out int expectedLayers)
                && success.Envelope.Artifacts.Count != expectedLayers)
            {
                running.LatestRecord = TransitionOrMarkAppendFailure(
                    current,
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        $"Expected {expectedLayers} decomposed layer(s) but provider returned {success.Envelope.Artifacts.Count}.",
                        Retryable: false));
                return;
            }

            var imageArtifact = success.Envelope.Artifacts
                .FirstOrDefault(a => string.Equals(
                    a.Role,
                    ImageMediaRoles.Image,
                    StringComparison.Ordinal));
            if (imageArtifact is null)
            {
                var errored = TransitionOrMarkAppendFailure(
                    current,
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Provider result envelope did not contain an image artifact.",
                        Retryable: false));
                running.LatestRecord = errored;
                return;
            }

            if (current.State != ImageJobState.Materializing)
            {
                if (!TryTransitionWithLedger(
                        current,
                        ImageJobState.Materializing,
                        out current,
                        out var appendError))
                {
                    running.LatestRecord = appendError is null
                        ? current
                        : MarkAppendFailure(current, appendError);
                    return;
                }
                running.LatestRecord = current;
            }

            running.Context.SetPhase(ImageExecutionPhase.Materialization);

            Artifact artifact;
            var metadata = new Dictionary<string, JsonNode?>
            {
                ["image_job_id"] = JsonValue.Create(current.JobId.ToString("D")),
                ["prompt"] = running.Start.Request.Prompt,
                ["model"] = running.Model.ModelId,
                ["provider"] = running.Model.ProviderName,
                ["resolution"] = running.Request.Resolution,
                ["aspect_ratio"] = running.Request.AspectRatio,
            };
            ImageFailureProjection.AddArtifactRouting(metadata, running.Context.Snapshot());
            var publicationFlags = new Dictionary<string, JsonNode?>
            {
                ["image_publication"] = JsonValue.Create("provisional"),
            };

            if (GeminiImageCapabilities.IsNanoBanana3(running.Model.ModelId) ||
                (configuredSnapshot != null && (success.Envelope.Artifacts.Count > 1 || imageArtifact.Body is RemoteArtifactBody)))
            {
                var orderedArtifacts = new List<ResultArtifact>(success.Envelope.Artifacts.Count) { imageArtifact };
                var seenRoles = new HashSet<string>(StringComparer.Ordinal) { ImageMediaRoles.Image };
                foreach (var candidate in success.Envelope.Artifacts)
                {
                    if (ReferenceEquals(candidate, imageArtifact)) continue;
                    if (string.IsNullOrWhiteSpace(candidate.Role)
                        || !RoleNamePattern.IsMatch(candidate.Role)
                        || !seenRoles.Add(candidate.Role))
                    {
                        running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Error,
                            new GenerationError(GenerationErrorCode.ExecutionFailed,
                                $"Invalid or duplicate result artifact role '{candidate.Role}'.", Retryable: false));
                        return;
                    }
                    orderedArtifacts.Add(candidate);
                }

                bool multiLayer = running.Model.ModelId == GeminiImageCapabilities.NanoBanana3Layers ||
                    configuredSnapshot?.Binding.Result.MaxCardinality > 1;
                long maxPixelArea = multiLayer
                    ? ImageDimensionValidator.MaxLayerPixelArea
                    : ImageDimensionValidator.MaxSingleOutputPixelArea;
                long remainingAggregateBytes = MaxConfiguredOutputAggregateBytes;
                var stagingDir = Path.Combine(StagingRoot, $"rook-vision-stage-{current.JobId:D}");
                Directory.CreateDirectory(stagingDir);

                try
                {
                    var stagedFiles = new List<BlobFileInput>(orderedArtifacts.Count);
                    var rolesArray = new JsonArray();
                    ValidatedImageDimensions? primaryDims = null;
                    string primaryMime = "image/png";

                    for (int i = 0; i < orderedArtifacts.Count; i++)
                    {
                        var layerArtifact = orderedArtifacts[i];
                        long fileCap = Math.Min(ImageArtifactMaterializer.MaxConfiguredImageBytes, remainingAggregateBytes);
                        if (fileCap <= 0)
                        {
                            running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Error,
                                new GenerationError(GenerationErrorCode.ExecutionFailed,
                                    "Configured image outputs exceeded aggregate encoded size budget.", Retryable: false));
                            return;
                        }

                        var stagedPath = Path.Combine(stagingDir, $"stage_{i:D2}.bin");
                        ImageArtifactFileMaterializationResult materializedFile;
                        int downloadRetryCount = 0;
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            materializedFile = await ImageSubmissionExecutor.AwaitAsync(
                                    _materializer.MaterializeConfiguredToFileAsync(layerArtifact, stagedPath, fileCap, ct), ct)
                                .ConfigureAwait(false);
                            if (!materializedFile.Success
                                && materializedFile.Error is { Retryable: true }
                                && !ct.IsCancellationRequested)
                            {
                                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
                                downloadRetryCount++;
                                var retryDelay = ComputeStatusRetryDelay(_pollInterval, downloadRetryCount);
                                if (retryDelay > TimeSpan.Zero)
                                    await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                                continue;
                            }
                            break;
                        }
                        if (!materializedFile.Success || materializedFile.FilePath is null || materializedFile.MimeType is null)
                        {
                            if (materializedFile.Error is { Code: GenerationErrorCode.Cancelled or GenerationErrorCode.Interrupted }
                                && ct.IsCancellationRequested)
                                ct.ThrowIfCancellationRequested();

                            running.LatestRecord = TransitionOrMarkAppendFailure(
                                current,
                                ImageJobState.Error,
                                materializedFile.Error ?? new GenerationError(
                                    GenerationErrorCode.ExecutionFailed,
                                    "Configured image artifact could not be materialized.",
                                    Retryable: false));
                            return;
                        }

                        remainingAggregateBytes -= materializedFile.ByteLength;
                        if (multiLayer && !string.Equals(materializedFile.MimeType, "image/png", StringComparison.Ordinal))
                        {
                            running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Error,
                                new GenerationError(GenerationErrorCode.ExecutionFailed,
                                    $"Decomposed layer '{layerArtifact.Role}' must be canonical image/png; got '{materializedFile.MimeType}'.",
                                    Retryable: false));
                            return;
                        }

                        if (!ImageDimensionValidator.TryValidateFile(
                                materializedFile.FilePath,
                                materializedFile.MimeType,
                                maxPixelArea,
                                out var dims,
                                out var dimError))
                        {
                            running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Error,
                                new GenerationError(GenerationErrorCode.ExecutionFailed, dimError!, Retryable: false));
                            return;
                        }

                        if (i == 0)
                        {
                            primaryDims = dims;
                            primaryMime = materializedFile.MimeType;
                        }
                        else if (multiLayer && dims != primaryDims)
                        {
                            running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Error,
                                new GenerationError(GenerationErrorCode.ExecutionFailed,
                                    $"Decomposed layer '{layerArtifact.Role}' dimensions ({dims.Width}x{dims.Height}) do not match Layer 0 ({primaryDims!.Value.Width}x{primaryDims.Value.Height}).",
                                    Retryable: false));
                            return;
                        }

                        var ext = ExtensionForMime(materializedFile.MimeType);
                        stagedFiles.Add(new BlobFileInput(layerArtifact.Role, materializedFile.FilePath, ext, fileCap));
                        rolesArray.Add(layerArtifact.Role);
                    }

                    ct.ThrowIfCancellationRequested();

                    var latestBeforeCreate = LatestRecord(current.JobId, current);
                    if (IsTerminal(latestBeforeCreate.State))
                    {
                        running.LatestRecord = latestBeforeCreate;
                        return;
                    }

                    running.Context.SetPhase(ImageExecutionPhase.Publication);
                    metadata["mime_type"] = primaryMime;
                    metadata["output_count"] = stagedFiles.Count;
                    metadata["file_roles"] = rolesArray;
                    var parents = running.Start.ParentArtifactIds;
                    if (configuredSnapshot != null)
                    {
                        var fields = configuredSnapshot.Request.EffectiveRequestFields;
                        metadata["prompt"] = fields["prompt"]?.DeepClone();
                        metadata["resolution"] = fields["resolution"]?.DeepClone();
                        metadata["aspect_ratio"] = fields["aspect_ratio"]?.DeepClone();
                        metadata[FalExecutionSnapshot.ExtensionKey] = FalExecutionSnapshotCodec.SerializePublic(configuredSnapshot);
                        parents = configuredSnapshot.Request.Media
                            .Select(m => m.Input.Source.ArtifactId)
                            .Where(id => id.HasValue)
                            .Select(id => id!.Value)
                            .Distinct()
                            .ToArray();
                    }
                    else
                    {
                        metadata["options"] = running.Model.OptionsCodec.Serialize(running.Request.Options);
                    }

                    artifact = _artifactStore.CreateFromFiles(
                        kind: VisionHandler.ArtifactKindGeneratedImage,
                        files: stagedFiles,
                        parentIds: parents,
                        metadata: metadata,
                        flags: publicationFlags,
                        ownerJobId: current.JobId);
                }
                finally
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }
            else
            {
                var requestFactory = ResolveRequestFactory(running.Model, imageArtifact);
                var materialized = await ImageSubmissionExecutor.AwaitAsync(_materializer.MaterializeAsync(
                        imageArtifact,
                        ct,
                        requestFactory), ct)
                    .ConfigureAwait(false);
                if (!materialized.Success || materialized.Bytes is null)
                {
                    if (IsCancellationMaterializationFailure(materialized, ct))
                        ct.ThrowIfCancellationRequested();

                    var errored = TransitionOrMarkAppendFailure(
                        current,
                        ImageJobState.Error,
                        materialized.Error ?? new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            "Image artifact could not be materialized.",
                            Retryable: false));
                    running.LatestRecord = errored;
                    return;
                }

                ct.ThrowIfCancellationRequested();

                var latestBeforeCreate = LatestRecord(current.JobId, current);
                if (IsTerminal(latestBeforeCreate.State))
                {
                    running.LatestRecord = latestBeforeCreate;
                    return;
                }

                if (running.Model.Provider is IGenerationPublicationGuard beforeGuard)
                {
                    var error = await beforeGuard.ValidatePublicationAsync(success.Envelope.EnvelopeMetadata, ct).ConfigureAwait(false);
                    if (error is not null)
                    { running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Interrupted, error); return; }
                    ct.ThrowIfCancellationRequested();
                }

                running.Context.SetPhase(ImageExecutionPhase.Publication);
                var mimeType = materialized.MimeType ?? "image/png";
                metadata["mime_type"] = mimeType;
                if (configuredSnapshot != null)
                {
                    var fields = configuredSnapshot.Request.EffectiveRequestFields;
                    metadata["prompt"] = fields["prompt"]?.DeepClone();
                    metadata["resolution"] = fields["resolution"]?.DeepClone();
                    metadata["aspect_ratio"] = fields["aspect_ratio"]?.DeepClone();
                    metadata[FalExecutionSnapshot.ExtensionKey] = FalExecutionSnapshotCodec.SerializePublic(configuredSnapshot);
                }

                artifact = _artifactStore.Create(
                    kind: VisionHandler.ArtifactKindGeneratedImage,
                    blobs: new[]
                    {
                        new BlobInput(
                            ImageMediaRoles.Image,
                            materialized.Bytes,
                            ExtensionForMime(mimeType)),
                    },
                    parentIds: configuredSnapshot == null ? running.Start.ParentArtifactIds
                        : configuredSnapshot.Request.Media.Select(m => m.Input.Source.ArtifactId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray(),
                    metadata: metadata,
                    flags: publicationFlags,
                    ownerJobId: current.JobId);
            }

            BeforeCompleteTransitionForTests?.Invoke(current.JobId);

            if (running.Model.Provider is IGenerationPublicationGuard finalGuard)
            {
                GenerationError? error;
                try { error = await finalGuard.ValidatePublicationAsync(success.Envelope.EnvelopeMetadata, ct).ConfigureAwait(false); }
                catch { await DeleteArtifactQuietlyAsync(artifact.Id).ConfigureAwait(false); throw; }
                if (error is not null || ct.IsCancellationRequested)
                {
                    await DeleteArtifactQuietlyAsync(artifact.Id).ConfigureAwait(false);
                    if (error is not null) running.LatestRecord = TransitionOrMarkAppendFailure(current, ImageJobState.Interrupted, error);
                    ct.ThrowIfCancellationRequested();
                    return;
                }
            }

            var transitionWon = TryTransitionWithLedger(
                current,
                ImageJobState.Complete,
                out var complete,
                out var completeAppendError,
                resultArtifactId: artifact.Id,
                completionAdmission: () => !ct.IsCancellationRequested,
                afterDurableAppend: () => TryFinalizePublicationFlag(artifact.Id));
            if (!transitionWon && completeAppendError is not null)
                complete = MarkAppendFailure(complete, completeAppendError);

            if (complete.State != ImageJobState.Complete
                || complete.ResultArtifactId != artifact.Id)
            {
                await DeleteArtifactQuietlyAsync(artifact.Id).ConfigureAwait(false);
            }
            else
            {
                try { UI.Vision.VisionWebSurface.TryWarmThumbnail(_artifactStore, artifact.Id, ImageMediaRoles.Image, 512); } catch { }
            }

            running.LatestRecord = complete;
            if (!transitionWon) ct.ThrowIfCancellationRequested();
        }

        private async Task DeleteArtifactQuietlyAsync(Guid artifactId)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (_artifactStore.Delete(artifactId))
                        return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }

                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private ImageArtifactRequestFactory? ResolveRequestFactory(
            ResolvedImageModel model,
            ResultArtifact artifact)
        {
            if (!RequiresAuthenticatedFetch(artifact))
                return null;

            var factory = _requestFactorySelector?.Invoke(model, artifact);
            if (factory is not null)
                return factory;

            return _ => ImageArtifactFetchRequest.Failed(new GenerationError(
                GenerationErrorCode.DependencyUnavailable,
                "Authenticated image artifact fetch is not configured.",
                Retryable: false));
        }

        private static bool RequiresAuthenticatedFetch(ResultArtifact artifact)
        {
            if (!artifact.ProviderMetadata.TryGetValue(
                    "requires_authenticated_fetch",
                    out var node)
                || node is null)
            {
                return false;
            }

            try { return node.GetValue<bool>(); }
            catch { return false; }
        }

        private bool TryTransitionWithLedger(
            ImageJobRecord prior, ImageJobState state, out ImageJobRecord next,
            out GenerationError? appendError, ProviderJobHandle? providerHandle = null,
            Guid? resultArtifactId = null, GenerationError? error = null,
            ResolvedImageModel? effectiveModel = null, ImageRoutingContext? routing = null,
            ImageFalDispatchState? falDispatchState = null, Func<bool>? completionAdmission = null,
            Action? afterDurableAppend = null)
        {
            BeforeTransitionGateForTests?.Invoke(prior.JobId);
            lock (TransitionGate(prior.JobId))
            {
                appendError = null;
                var latest = LatestRecord(prior.JobId, prior);
                next = latest;
                if (IsTerminal(latest.State) || completionAdmission != null && !completionAdmission()) return false;
                if (_runningJobs.TryGetValue(latest.JobId, out var executing))
                {
                    var snapshot = executing.Context.Snapshot();
                    effectiveModel ??= snapshot.EffectiveModel;
                    routing ??= snapshot.Routing;
                    falDispatchState ??= snapshot.FalDispatchState;
                }
                var durable = ImageJobLedgerRecordFactory.WithState(ToLedgerRecord(latest), state, _clock.UtcNow(),
                    providerHandle?.ProviderJobId, resultArtifactId, error, effectiveModel, routing, falDispatchState);
                if (!TryAppendLedger(durable, out appendError)) return false;
                afterDurableAppend?.Invoke();
                next = FromLedgerRecord(durable);
                _records[latest.JobId] = next;
                _diagnostics.TryRemove(latest.JobId, out _);
                if (_runningJobs.TryGetValue(latest.JobId, out var running)) running.LatestRecord = next;
                return true;
            }
        }

        internal Task<GenerationError?> PrepareEffectiveRouteAsync(Guid jobId,
            ImageExecutionSnapshot execution, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromResult<GenerationError?>(StoppedError());
            var prior = FindLatestMergedRecord(jobId);
            if (prior == null) return Task.FromResult<GenerationError?>(UnknownJob(jobId));
            var committed = TryTransitionWithLedger(prior, ImageJobState.Submitting, out _, out var error,
                effectiveModel: execution.EffectiveModel, routing: execution.Routing,
                falDispatchState: execution.FalDispatchState, completionAdmission: () => !ct.IsCancellationRequested);
            return Task.FromResult<GenerationError?>(error ?? (!committed || ct.IsCancellationRequested ? StoppedError() : null));
        }

        internal Task<GenerationError?> PrepareGenerationDispatchAsync(Guid jobId,
            ImageExecutionContext context, CancellationToken ct)
        {
            lock (TransitionGate(jobId))
            {
                if (ct.IsCancellationRequested) return Task.FromResult<GenerationError?>(StoppedError());
                var prior = FindLatestMergedRecord(jobId);
                if (prior == null) return Task.FromResult<GenerationError?>(UnknownJob(jobId));
                var execution = context.Snapshot();
                var committed = TryTransitionWithLedger(prior, ImageJobState.Submitting, out _, out var error,
                    effectiveModel: execution.EffectiveModel, routing: execution.Routing,
                    falDispatchState: ImageFalDispatchState.IntentRecorded,
                    completionAdmission: () => !ct.IsCancellationRequested);
                if (committed) context.MarkFalDispatchIntentRecorded();
                return Task.FromResult<GenerationError?>(error ?? (!committed || ct.IsCancellationRequested ? StoppedError() : null));
            }
        }

        private static GenerationError StoppedError() =>
            new(GenerationErrorCode.Interrupted, "Image execution stopped before dispatch.", false);

        private ImageJobRecord TransitionOrMarkAppendFailure(
            ImageJobRecord prior,
            ImageJobState state,
            GenerationError error,
            ProviderJobHandle? providerHandle = null,
            Guid? resultArtifactId = null)
        {
            if (error.Code == GenerationErrorCode.Interrupted) state = ImageJobState.Interrupted;
            _ = TryTransitionWithLedger(
                prior,
                state,
                out var transitioned,
                out var appendError,
                providerHandle,
                resultArtifactId,
                error);
            return appendError is null
                ? transitioned
                : MarkAppendFailure(transitioned, appendError);
        }

        private ImageJobRecord MarkAppendFailure(ImageJobRecord candidate, GenerationError appendError)
        {
            lock (TransitionGate(candidate.JobId))
            {
                var latest = LatestRecord(candidate.JobId, candidate);
                if (IsTerminal(latest.State)) return latest;
                var durable = ImageJobLedgerRecordFactory.WithState(ToLedgerRecord(latest), ImageJobState.Error,
                    _clock.UtcNow(), error: appendError);
                var diagnostic = FromLedgerRecord(durable);
                if (TryAppendLedger(durable, out _)) _records[candidate.JobId] = diagnostic;
                else _diagnostics[candidate.JobId] = diagnostic; // Uncommitted diagnostic, separate from durable state.
                if (_runningJobs.TryGetValue(candidate.JobId, out var running))
                {
                    running.LatestRecord = diagnostic;
                    try { running.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
                return diagnostic;
            }
        }

        private ImageJobLedgerRecord ToLedgerRecord(ImageJobRecord record) =>
            new(
                ImageJobLedgerRecordFactory.CurrentSchemaVersion,
                record.JobId,
                record.Provider,
                record.Model,
                record.ProviderHandle?.ProviderJobId,
                record.State,
                record.ResultArtifactId,
                ImageJobLedgerRecordFactory.SanitizeError(record.Error),
                record.CreatedAt,
                record.UpdatedAt, record.Routing?.Route, record.Routing?.CredentialFailure, record.FalDispatchState, record.ConfiguredFalExecution);

        private LocalCancelTransitionResult TryTransitionToLocalCancelled(ImageJobRecord prior, RunningJob? running)
        {
            BeforeLocalCancelTryUpdateForTests?.Invoke(prior.JobId);
            lock (TransitionGate(prior.JobId))
            {
                var latest = LatestRecord(prior.JobId, prior);
                if (IsTerminal(latest.State)) return new(latest, null);
                var error = StopError(running);
                var committed = TryTransitionWithLedger(latest,
                    error.Code == GenerationErrorCode.Interrupted ? ImageJobState.Interrupted : ImageJobState.Cancelled,
                    out var cancelled, out var appendError, error: error);
                if (!committed && appendError != null) cancelled = MarkAppendFailure(latest, appendError);
                if (running != null) running.LatestRecord = cancelled;
                return new(cancelled, appendError);
            }
        }

        private ImageJobRecord BuildTransition(
            ImageJobRecord prior,
            ImageJobState state,
            ProviderJobHandle? providerHandle = null,
            Guid? resultArtifactId = null,
            GenerationError? error = null) =>
            new(
                prior.JobId,
                state,
                prior.Model,
                prior.Provider,
                prior.CreatedAt,
                _clock.UtcNow(),
                providerHandle ?? prior.ProviderHandle,
                resultArtifactId ?? prior.ResultArtifactId,
                error, prior.Routing, prior.FalDispatchState, prior.ConfiguredFalExecution);

        private void InvalidateLedgerCache()
        {
            lock (_ledgerCacheGate) { _ledgerReadCache = null; }
        }

        private bool TryAppendLedger(
            ImageJobLedgerRecord record,
            out GenerationError? error)
        {
            try
            {
                _ledger.Append(record);
                InvalidateLedgerCache();
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                error = new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Image job ledger is unavailable: {ex.Message}",
                    Retryable: true);
                return false;
            }
        }

        private async Task<RemoteCancelResult> TryRemoteCancelAsync(
            IImageProvider provider,
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            ProviderCancelOutcome outcome;
            try
            {
                outcome = await CancelProviderAsync(provider, modelId, handle, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                return RemoteCancelResult.Failed(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Provider cancel failed: {ex.Message}",
                    Retryable: true));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return RemoteCancelResult.Failed(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Provider cancel failed: {ex.Message}",
                    Retryable: true));
            }

            switch (outcome)
            {
                case FailedCancelOutcome failed:
                    return RemoteCancelResult.Failed(failed.Error);

                case AlreadyTerminalOutcome:
                    return RemoteCancelResult.Terminal();

                case LocalStopOnlyOutcome:
                    return RemoteCancelResult.Failed(new GenerationError(GenerationErrorCode.Interrupted, LocalStopOnlyOutcome.Message, false));

                case CanceledOutcome:
                    return RemoteCancelResult.Cancelled();

                default:
                    return RemoteCancelResult.Failed(UnknownOutcomeError(
                        "cancel",
                        outcome.GetType().Name));
            }
        }

        private ImageJobRecord CommitConfiguredExecution(Guid jobId, Func<FalExecutionSnapshot, FalExecutionSnapshot> update, CancellationToken ct, bool dispatch)
        {
            using (FalDurableExecutionObserver.EnterGate(TransitionGate(jobId), ct))
            {
                ct.ThrowIfCancellationRequested();
                var ledger = _ledger as ICancellationAwareImageJobLedger ?? throw new IOException("Configured execution requires cancellation-aware ledger admission.");
                var durableRecord = ledger.ReadAll(ct).Records.FirstOrDefault(r => r.JobId == jobId);
                _records.TryGetValue(jobId, out var live);
                var latest = FreshestForRead(live, durableRecord == null ? null : FromLedgerRecord(durableRecord)) ?? throw new IOException("Configured job is missing.");
                if (dispatch && IsTerminal(latest.State)) throw new OperationCanceledException();
                var snapshot = update(latest.ConfiguredFalExecution!.Snapshot!);
                var durable = ToLedgerRecord(latest) with { ConfiguredFalExecution = FalExecutionSnapshotReadResult.FromSnapshot(snapshot),
                    ProviderJobId = snapshot.Handle?.ProviderJobId ?? latest.ProviderHandle?.ProviderJobId, UpdatedAt = _clock.UtcNow(),
                    Error = snapshot.ReconcileStopError(latest.Error) };
                ct.ThrowIfCancellationRequested();
                ledger.Append(durable, ct);
                InvalidateLedgerCache();
                var next = FromLedgerRecord(durable); _records[jobId] = next;
                if (_runningJobs.TryGetValue(jobId, out var running)) running.LatestRecord = next;
                return next;
            }
        }

        private async Task<ImageJobCancelResult> CancelConfiguredAsync(Guid jobId, CancellationToken ct)
        {
            if (_runningJobs.TryGetValue(jobId, out var running))
            {
                ImageJobRecord record;
                lock (TransitionGate(jobId))
                {
                    record = FindLatestMergedRecordUncached(jobId)!;
                    if (record.State == ImageJobState.Complete) return ImageJobCancelResult.Ok(record.State);
                    if (record.ConfiguredFalExecution?.Snapshot?.Cancellation is { HasDefinitiveRemoteOutcome: true } definitive)
                        return ImageJobCancelResult.Configured(record.State, definitive, definitive.RetainedOutcomeError());
                    if (!IsTerminal(record.State))
                    {
                        running.CancelRequestedByCaller = true;
                        try { running.Cts.Cancel(); } catch (ObjectDisposedException) { }
                        var stopped = TryTransitionToLocalCancelled(record, running);
                        if (stopped.AppendError != null) return ImageJobCancelResult.Fail(stopped.AppendError);
                        record = stopped.Record;
                    }
                }
                if (record.ConfiguredFalExecution?.Snapshot is { } snap && snap.Handle is { } handle)
                {
                    return await CoordinateConfiguredHandleCleanupAsync(
                        running, record, snap.Binding, handle, automatic: false, ct).ConfigureAwait(false);
                }
                return await CleanupConfiguredAsync(record, running, false, ct).ConfigureAwait(false);
            }

            using var recoveryLease = JobProcessLease.TryAcquire(LocksDir, jobId);
            if (recoveryLease == null)
            {
                return ImageJobCancelResult.Fail(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Image job {jobId:D} is actively owned by another running Rhino instance; cancel it from that instance.",
                    Retryable: true));
            }

            ImageJobRecord recoveryRecord;
            lock (TransitionGate(jobId))
            {
                recoveryRecord = FindLatestMergedRecordUncached(jobId)!;
                if (recoveryRecord.State == ImageJobState.Complete) return ImageJobCancelResult.Ok(recoveryRecord.State);
                if (!IsTerminal(recoveryRecord.State))
                {
                    var stopped = TryTransitionToLocalCancelled(recoveryRecord, running: null);
                    if (stopped.AppendError != null) return ImageJobCancelResult.Fail(stopped.AppendError);
                    recoveryRecord = stopped.Record;
                }
                if (recoveryRecord.ConfiguredFalExecution?.Snapshot?.Cancellation is { HasDefinitiveRemoteOutcome: true } definitive)
                    return ImageJobCancelResult.Configured(recoveryRecord.State, definitive, definitive.RetainedOutcomeError());
            }
            return await CleanupConfiguredAsync(recoveryRecord, null, false, ct).ConfigureAwait(false);
        }

        internal Func<Task>? BeforeConfiguredNoHandleCleanupCommitForTests { get; set; }

        private Task<ImageJobCancelResult> CoordinateConfiguredHandleCleanupAsync(
            RunningJob running,
            ImageJobRecord record,
            FalOperationBinding binding,
            ProviderJobHandle handle,
            bool automatic,
            CancellationToken callerCt)
        {
            lock (running.ConfiguredCleanupGate)
            {
                running.ConfiguredHandleCleanupTask ??= ExecuteConfiguredHandleCleanupOnceAsync(
                    running, record, binding, handle, automatic, callerCt);
                return running.ConfiguredHandleCleanupTask;
            }
        }

        private async Task<ImageJobCancelResult> ExecuteConfiguredHandleCleanupOnceAsync(
            RunningJob running,
            ImageJobRecord record,
            FalOperationBinding binding,
            ProviderJobHandle handle,
            bool automatic,
            CancellationToken callerCt)
        {
            using var cleanupCts = callerCt.CanBeCanceled && !callerCt.IsCancellationRequested
                ? CancellationTokenSource.CreateLinkedTokenSource(callerCt)
                : new CancellationTokenSource();
            cleanupCts.CancelAfter(ConfiguredCleanupTimeout);

            ProviderCancelOutcome outcome;
            try
            {
                if (running.Model.Provider is IConfiguredGenerationProvider provider)
                    outcome = await provider.CancelConfiguredAsync(binding, handle, cleanupCts.Token).ConfigureAwait(false);
                else if (_configuredRecovery != null)
                {
                    var fallbackSnapshot = record.ConfiguredFalExecution?.Snapshot
                        ?? new FalExecutionSnapshot(
                            record.ConfiguredFalExecution!.Snapshot?.Request!,
                            new JsonArray(), null, "unknown", handle);
                    outcome = await _configuredRecovery.CancelAsync(fallbackSnapshot, cleanupCts.Token).ConfigureAwait(false);
                }
                else
                {
                    outcome = new FailedCancelOutcome(FalExecutionRecovery.Unavailable());
                }
            }
            catch (Exception)
            {
                outcome = new FailedCancelOutcome(FalExecutionRecovery.Unavailable("Local monitoring stopped; remote cleanup could not be confirmed."));
            }

            var (evidence, error) = FalCancellationSnapshot.Observe(outcome, automatic);
            try
            {
                using var durability = _configuredDurabilityBudgetFactory();
                record = CommitConfiguredExecution(record.JobId, snapshot =>
                {
                    var updated = snapshot.Handle == null
                        ? snapshot.WithDispatchState(snapshot.DispatchState == "prepared" ? "accepted" : "unknown", handle)
                        : snapshot;
                    return updated.WithCancellation(evidence);
                }, durability.Token, false);
                evidence = record.ConfiguredFalExecution!.Snapshot!.Cancellation!;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException || ex is TimeoutException)
            {
                error = new GenerationError(GenerationErrorCode.DependencyUnavailable, "Remote cleanup result could not be persisted in the image ledger.", false);
            }

            return ImageJobCancelResult.Configured(record.State, evidence, error);
        }

        private async Task<ImageJobCancelResult> CleanupConfiguredAsync(ImageJobRecord record, RunningJob? running, bool automatic, CancellationToken ct)
        {
            var read = record.ConfiguredFalExecution!;
            FalCancellationSnapshot evidence;
            GenerationError? error;
            if (read.Snapshot == null)
                return ImageJobCancelResult.Configured(record.State, new FalCancellationSnapshot(true, "unavailable", automatic), FalExecutionRecovery.Unavailable(read.Diagnostic));
            if (read.Snapshot.Handle == null)
            {
                (evidence, error) = read.Snapshot.ReconcileNoHandleCancellation(automatic);
                if (BeforeConfiguredNoHandleCleanupCommitForTests is { } beforeCommit)
                    await beforeCommit().ConfigureAwait(false);
            }
            else
            {
                ProviderCancelOutcome outcome;
                try
                {
                    if (running?.Model.Provider is IConfiguredGenerationProvider provider)
                        outcome = await provider.CancelConfiguredAsync(read.Snapshot.Binding, read.Snapshot.Handle, ct).ConfigureAwait(false);
                    else if (_configuredRecovery != null) outcome = await _configuredRecovery.CancelAsync(read.Snapshot, ct).ConfigureAwait(false);
                    else outcome = new FailedCancelOutcome(FalExecutionRecovery.Unavailable());
                }
                catch (Exception)
                {
                    outcome = new FailedCancelOutcome(FalExecutionRecovery.Unavailable("Local monitoring stopped; remote cleanup could not be confirmed."));
                }
                (evidence, error) = FalCancellationSnapshot.Observe(outcome, automatic);
            }
            try
            {
                using var durability = _configuredDurabilityBudgetFactory();
                record = CommitConfiguredExecution(record.JobId, snapshot =>
                {
                    if (read.Snapshot.Handle == null)
                        (evidence, error) = snapshot.ReconcileNoHandleCancellation(automatic);
                    return snapshot.WithCancellation(evidence);
                }, durability.Token, false);
                evidence = record.ConfiguredFalExecution!.Snapshot!.Cancellation!;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException || ex is TimeoutException)
            {
                error = new GenerationError(GenerationErrorCode.DependencyUnavailable, "Remote cleanup result could not be persisted in the image ledger.", false);
            }
            return ImageJobCancelResult.Configured(record.State, evidence, error);
        }

        private async Task<ImageJobCancelResult> CancelInterruptedRecordAsync(
            ImageJobRecord record,
            CancellationToken ct)
        {
            if (record.ProviderHandle is not { } providerHandle
                || string.IsNullOrWhiteSpace(providerHandle.ProviderJobId))
            {
                return ImageJobCancelResult.Ok(ImageJobState.Interrupted);
            }

            if (!ResolveProviderForRecord(record, out var provider))
                return ImageJobCancelResult.Fail(InvalidRequest(
                    $"Cannot cancel job {record.JobId:D}: provider/model '{record.Provider}/{record.Model}' is no longer registered.",
                    nameof(record.Provider)));

            var handle = new ProviderJobHandle(providerHandle.ProviderJobId);
            var remote = await TryRemoteCancelAsync(provider, record.Model, handle, ct)
                .ConfigureAwait(false);
            if (remote.Error is not null)
                return ImageJobCancelResult.Fail(remote.Error);
            if (remote.AlreadyTerminal)
                return ImageJobCancelResult.Ok(ImageJobState.Interrupted);

            lock (TransitionGate(record.JobId))
            {
                var latest = FindLatestMergedRecord(record.JobId) ?? record;
                if (latest.State != ImageJobState.Interrupted) return ImageJobCancelResult.Ok(latest.State);
                var durable = ImageJobLedgerRecordFactory.WithState(
                    ToLedgerRecord(latest),
                    ImageJobState.Cancelled,
                    _clock.UtcNow(),
                    error: CancelledError());
                if (!TryAppendLedger(durable, out var appendError))
                    return ImageJobCancelResult.Fail(appendError!);

                var cancelled = FromLedgerRecord(durable);
                _records[record.JobId] = cancelled;
                return ImageJobCancelResult.Ok(ImageJobState.Cancelled);
            }
        }

        private bool ResolveProviderForRecord(
            ImageJobRecord record,
            out IImageProvider provider)
        {
            provider = null!;
            if (!_registry.TryResolve(record.Model, out var resolved))
                return false;
            if (!string.Equals(
                    resolved.ProviderName,
                    record.Provider,
                    StringComparison.Ordinal))
            {
                return false;
            }

            provider = resolved.Provider;
            return true;
        }

        private static Task<ProviderStatusOutcome> GetProviderStatusAsync(
            IImageProvider provider,
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct, FalOperationBinding? binding = null) =>
            binding != null && provider is IConfiguredGenerationProvider configured ? configured.GetStatusConfiguredAsync(binding, handle, ct) :
            provider is IModelAwareImageProvider modelAware
                ? modelAware.GetStatusAsync(modelId, handle, ct)
                : provider.GetStatusAsync(handle, ct);

        private static Task<ProviderCancelOutcome> CancelProviderAsync(
            IImageProvider provider,
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct) =>
            provider is IModelAwareImageProvider modelAware
                ? modelAware.CancelAsync(modelId, handle, ct)
                : provider.CancelAsync(handle, ct);

        private static Task<ProviderResultOutcome> FetchProviderResultAsync(
            IImageProvider provider,
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct, FalOperationBinding? binding = null) =>
            binding != null && provider is IConfiguredGenerationProvider configured ? configured.FetchResultConfiguredAsync(binding, handle, ct) :
            provider is IModelAwareImageProvider modelAware
                ? modelAware.FetchResultAsync(modelId, handle, ct)
                : provider.FetchResultAsync(handle, ct);

        private static ImageJobStatusResult TranslateToStatus(ImageJobRecord record)
        {
            return (record.State switch
            {
                ImageJobState.Complete when record.ResultArtifactId is { } id =>
                    ImageJobStatusResult.Complete(id),

                ImageJobState.Error or ImageJobState.Cancelled or ImageJobState.Interrupted =>
                    ImageJobStatusResult.Failed(
                        record.State,
                        record.Error ?? new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            $"Terminal state {record.State} without error record.",
                            Retryable: false)),

                _ => ImageJobStatusResult.InFlight(record.State, progress: null),
            }).WithRouting(record.Provider, record.Model, record.Routing, record.FalDispatchState, record.ConfiguredFalExecution);
        }

        private static bool IsTerminal(ImageJobState state) =>
            state is ImageJobState.Complete
              or ImageJobState.Error
              or ImageJobState.Cancelled
              or ImageJobState.Interrupted;

        private ImageJobRecord? FindLatestMergedRecord(Guid jobId)
        {
            _runningJobs.TryGetValue(jobId, out var running);
            var live = running?.LatestRecord
                ?? (_records.TryGetValue(jobId, out var local) ? local : null);
            var durable = FindDurableRecord(jobId);
            if (_diagnostics.TryGetValue(jobId, out var diagnostic) && !IsTerminal(durable?.State ?? ImageJobState.Queued))
                return diagnostic;
            return FreshestForRead(live, durable);
        }

        private ImageJobRecord? FindLatestMergedRecordUncached(Guid jobId)
        {
            _runningJobs.TryGetValue(jobId, out var running);
            var live = running?.LatestRecord
                ?? (_records.TryGetValue(jobId, out var local) ? local : null);
            var durable = FindDurableRecordUncached(jobId);
            if (_diagnostics.TryGetValue(jobId, out var diagnostic) && !IsTerminal(durable?.State ?? ImageJobState.Queued))
                return diagnostic;
            return FreshestForRead(live, durable);
        }

        private ImageJobRecord? FindDurableRecord(Guid jobId)
        {
            if (_ledger is not JsonlImageJobLedger jsonl)
                return FindDurableRecordUncached(jobId);

            IReadOnlyDictionary<Guid, ImageJobLedgerRecord> map;
            var info = new FileInfo(jsonl.FilePath);
            long len = info.Exists ? info.Length : -1;
            long ticks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
            lock (_ledgerCacheGate)
            {
                if (_ledgerReadCache is { } cached && cached.Length == len && cached.Ticks == ticks)
                {
                    map = cached.Map;
                }
                else
                {
                    var records = _ledger.ReadAll().Records;
                    var dict = new Dictionary<Guid, ImageJobLedgerRecord>(records.Count);
                    foreach (var rec in records) dict[rec.JobId] = rec;
                    _ledgerReadCache = (len, ticks, dict);
                    map = dict;
                }
            }
            return map.TryGetValue(jobId, out var found) ? FromLedgerRecord(found) : null;
        }

        private ImageJobRecord? FindDurableRecordUncached(Guid jobId)
        {
            var read = _ledger.ReadAll();
            foreach (var record in read.Records)
                if (record.JobId == jobId)
                    return FromLedgerRecord(record);
            return null;
        }

        private static ImageJobRecord? FreshestForRead(
            ImageJobRecord? live,
            ImageJobRecord? durable)
        {
            if (live is null) return durable;
            if (durable is null) return live;
            if (durable.UpdatedAt > live.UpdatedAt) return durable;
            if (live.UpdatedAt > durable.UpdatedAt) return live;
            if (IsTerminal(durable.State)) return durable;
            return live;
        }

        private static ImageJobRecord FromLedgerRecord(ImageJobLedgerRecord record) =>
            new(
                record.JobId,
                record.State,
                record.Model,
                record.Provider,
                createdAt: record.CreatedAt,
                updatedAt: record.UpdatedAt,
                providerHandle: record.ConfiguredFalExecution != null ? record.ConfiguredFalExecution.Snapshot?.Handle : string.IsNullOrWhiteSpace(record.ProviderJobId)
                    ? null
                    : new ProviderJobHandle(record.ProviderJobId),
                resultArtifactId: record.ResultArtifactId,
                error: record.Error,
                routing: record.ImageRoute == null && record.CredentialFailure == null ? null : new(record.ImageRoute, record.CredentialFailure),
                falDispatchState: record.FalDispatchState, configuredFalExecution: record.ConfiguredFalExecution);

        private ImageJobRecord LatestRecord(
            Guid jobId,
            ImageJobRecord fallback) =>
            _records.TryGetValue(jobId, out var record)
                ? Freshest(record, fallback)
                : fallback;

        private static ImageJobRecord Freshest(
            ImageJobRecord record,
            ImageJobRecord running) =>
            record.UpdatedAt >= running.UpdatedAt ? record : running;

        private static bool IsCancellationMaterializationFailure(
            ImageArtifactMaterializationResult materialized,
            CancellationToken ct) =>
            ct.IsCancellationRequested
            && materialized.Error is { } error
            && (error.Code == GenerationErrorCode.Cancelled
                || error.Code == GenerationErrorCode.Interrupted);

        private static string ExtensionForMime(string mimeType) =>
            mimeType.ToLowerInvariant() switch
            {
                "image/png" => "png",
                "image/jpeg" => "jpg",
                "image/jpg" => "jpg",
                "image/webp" => "webp",
                "image/gif" => "gif",
                "image/bmp" => "bmp",
                _ => "bin",
            };

        private static GenerationError InvalidRequest(
            string message,
            string? field = null) =>
            new(
                GenerationErrorCode.InvalidRequest,
                message,
                Retryable: false,
                Field: field);

        private static GenerationError UnknownJob(Guid jobId) =>
            InvalidRequest($"Unknown jobId: {jobId:D}.", nameof(jobId));

        private static GenerationError CancelledError() =>
            new(
                GenerationErrorCode.Cancelled,
                "Job cancelled.",
                Retryable: false);

        private static TimeSpan ExecutionDeadlineFor(ImageJobRecord record, ResolvedImageModel requestedModel)
        {
            if (GeminiImageCapabilities.IsNanoBanana3(requestedModel.ModelId))
                return ConfiguredQueueExecutionDeadline;
            if (record.ConfiguredFalExecution?.Snapshot?.Binding is { } binding)
            {
                return string.Equals(binding.Invocation, "queue", StringComparison.Ordinal)
                    ? ConfiguredQueueExecutionDeadline
                    : ExecutionDeadline;
            }

            return ExecutionDeadline;
        }

        private static TimeSpan ComputeStatusRetryDelay(TimeSpan basePollInterval, int retryCount)
        {
            double baseMs = Math.Max(0, basePollInterval.TotalMilliseconds);
            if (baseMs <= 0) return TimeSpan.Zero;
            double scaled = baseMs * Math.Pow(2, Math.Min(Math.Max(retryCount - 1, 0), 4));
            return TimeSpan.FromMilliseconds(Math.Min(MaxStatusRetryBackoff.TotalMilliseconds, scaled));
        }

        private static GenerationError StopError(RunningJob? running)
        {
            if (running?.LatestRecord.ConfiguredFalExecution?.Snapshot is { } configured && configured.OutcomeUnknown)
                return new GenerationError(GenerationErrorCode.Interrupted, "Local monitoring stopped after dispatch; remote submission outcome is unknown.", false, ProviderErrorCode: "fal_submission_unknown");
            if (running == null || running.ExecutionBudget == null)
                return CancelledError();

            var reason = running.ExecutionBudget!.StopReason;
            return reason switch
            {
                ImageStopReason.Deadline => new GenerationError(GenerationErrorCode.Interrupted,
                    $"Image generation execution deadline exceeded ({(int)(running.EffectiveDeadline ?? ExecutionDeadline).TotalSeconds}s).", false),
                ImageStopReason.Shutdown => new GenerationError(GenerationErrorCode.Interrupted,
                    "Image job interrupted by plugin shutdown.", false),
                _ => CancelledError()
            };
        }

        private static GenerationError UnknownOutcomeError(
            string phase,
            string outcomeType) =>
            new(
                GenerationErrorCode.ExecutionFailed,
                $"Unknown provider {phase} outcome: {outcomeType}.",
                Retryable: false);

        private sealed class RunningJob
        {
            public ImageJobRecord LatestRecord;
            public readonly CancellationTokenSource Cts;
            public readonly CancellationTokenSource QueueCts;
            public readonly ImageExecutionBudget? ExecutionBudget;
            public readonly ResolvedImageModel RequestedModel;
            public readonly ImageExecutionContext Context = new();
            public ResolvedImageModel Model => Context.Snapshot().EffectiveModel ?? RequestedModel;
            public ImageGenerationRequest Request => Context.Snapshot().EffectiveRequest ?? Start.Request;
            public readonly ImageJobStartRequest Start;
            public FalMediaSnapshot? ConfiguredMedia;
            public FalQuote? ConfiguredQuote;
            public JobProcessLease? Lease;
            public Task? WorkerTask;
            public TimeSpan? EffectiveDeadline;
            public readonly object ConfiguredCleanupGate = new();
            public Task<ImageJobCancelResult>? ConfiguredHandleCleanupTask;
            public bool CancelRequestedByCaller;

            public RunningJob(
                ImageJobRecord initial,
                CancellationTokenSource cts,
                ResolvedImageModel model,
                ImageJobStartRequest start,
                CancellationToken shutdown,
                JobProcessLease? lease = null)
            {
                LatestRecord = initial;
                Cts = cts;
                RequestedModel = model;
                Start = start;
                Lease = lease;
                // Latch provenance before queue cancellation can wake the worker.
                ExecutionBudget = ImageSubmissionExecutor.UsesExecutionDeadline(model) || model.Provider is IConfiguredGenerationProvider
                    ? new ImageExecutionBudget(cts.Token, shutdown, null) : null;
                QueueCts = ExecutionBudget != null
                    ? CancellationTokenSource.CreateLinkedTokenSource(ExecutionBudget.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(cts.Token, shutdown);
                Context.Initialize(start.Request, model);
            }
        }

        private sealed class JobProcessLease : IDisposable
        {
            private readonly FileStream _stream;
            private readonly string _path;
            private int _disposed;

            private JobProcessLease(FileStream stream, string path)
            {
                _stream = stream;
                _path = path;
            }

            public static JobProcessLease? TryAcquire(string locksDir, Guid jobId)
            {
                try
                {
                    Directory.CreateDirectory(locksDir);
                    var path = Path.Combine(locksDir, $"{jobId:D}.lock");
                    var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return new JobProcessLease(stream, path);
                }
                catch (IOException)
                {
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }

            public static bool IsLeaseHeld(string locksDir, Guid jobId)
            {
                var path = Path.Combine(locksDir, $"{jobId:D}.lock");
                if (!File.Exists(path)) return false;
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    return false;
                }
                catch (IOException)
                {
                    return true;
                }
                catch (UnauthorizedAccessException)
                {
                    return true;
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _stream.Dispose(); } catch { }
                try { if (File.Exists(_path)) File.Delete(_path); } catch { }
            }
        }

        private sealed class RemoteCancelResult
        {
            private RemoteCancelResult(GenerationError? error, bool alreadyTerminal)
            {
                Error = error;
                AlreadyTerminal = alreadyTerminal;
            }

            public GenerationError? Error { get; }
            public bool AlreadyTerminal { get; }

            public static RemoteCancelResult Cancelled() =>
                new(error: null, alreadyTerminal: false);

            public static RemoteCancelResult Terminal() =>
                new(error: null, alreadyTerminal: true);

            public static RemoteCancelResult Failed(GenerationError error) =>
                new(error, alreadyTerminal: false);
        }

        private sealed class LocalCancelTransitionResult
        {
            public LocalCancelTransitionResult(
                ImageJobRecord record,
                GenerationError? appendError)
            {
                Record = record;
                AppendError = appendError;
            }

            public ImageJobRecord Record { get; }
            public GenerationError? AppendError { get; }
        }
    }
}
