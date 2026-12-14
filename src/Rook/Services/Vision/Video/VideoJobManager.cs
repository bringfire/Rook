using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video.Framing;
using System.IO;
using System.Linq;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Video.Fal;

namespace Rook.Services.Vision.Video
{
    /// <summary>
    /// Orchestrates video-job lifecycle. Singleton on the companion
    /// plugin (per-Rhino-process); survives tab open/close and is
    /// disposed on plugin unload. The per-job <see cref="CancellationTokenSource"/>
    /// chains to a manager-wide shutdown CTS so unloading Rhino mid-job
    /// triggers clean cancellation.
    ///
    /// V1c: provider resolution moved from a constructor-bound
    /// <see cref="IVideoProvider"/> + <c>providerName</c> string into
    /// <see cref="IVideoProviderRegistry.TryResolve"/>, called per-submit
    /// against <see cref="VideoGenerationRequest.Model"/>. The resolved
    /// <see cref="ResolvedVideoModel"/> rides on each
    /// <see cref="RunningJob"/> so cancel/poll/fetch in the background
    /// loop never re-resolve.
    ///
    /// Translation responsibilities (from the V1b contract repair):
    ///   - <see cref="ProviderSubmitOutcome"/> → ledger record + JobSubmitResult
    ///   - <see cref="ProviderStatusOutcome"/> → ledger record + JobStatusResult
    ///   - <see cref="ProviderResultOutcome"/> bytes → ArtifactStore write → artifact id
    ///   - reads of latest ledger record → JobStatusResult / JobFetchResult
    ///
    /// Restart semantics (v3.1 D4): no auto-resume in V1b. On startup,
    /// <see cref="ReconcileInterruptedJobs"/> appends an Interrupted
    /// snapshot for any non-terminal jobs found in the ledger. The
    /// persisted <c>provider_job_id</c> remains so explicit cancel can
    /// clean up remote provider jobs.
    /// </summary>
    public sealed partial class VideoJobManager : IVideoJobManager, IVideoConfirmedJobManager, IConfiguredVideoJobManager, IDisposable
    {
        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);
        public const int DefaultMaxConcurrentJobs = 2;

        internal Action<Guid>? AfterRunForTests { get; set; }
        internal Func<Guid,Task>? AfterSubmitForTests { get; set; }

        private readonly IVideoProviderRegistry _registry;
        private readonly IMediaResolver _mediaResolver;
        private readonly IVideoJobLedger _ledger;
        private readonly IVideoCostEstimator _estimator;
        private readonly ArtifactStore _artifactStore;
        private readonly VideoArtifactMaterializer _materializer;
        private readonly IVideoPosterSidecarProducer _posterProducer;
        private readonly IVideoFrameSidecarProducer _frameProducer;
        private readonly IVideoJobClock _clock;
        private readonly IVideoJobIdGenerator _idGenerator;
        private readonly TimeSpan _pollInterval;
        private readonly FalExecutionRecovery? _configuredRecovery;
        private readonly Func<CancellationTokenSource> _configuredDurabilityBudgetFactory;

        private readonly SemaphoreSlim _concurrency;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly ConcurrentDictionary<Guid, RunningJob> _runningJobs = new();
        private readonly ConcurrentDictionary<Guid, byte> _observedJobs = new();
        private string? LocksDir => (_ledger as JsonlVideoJobLedger)?.FilePath is string path
            ? path + ".locks" : null;

        private JobProcessLease? AppendInitialSnapshot(VideoJobRecord record)
        {
            JobProcessLease? lease = null;
            if (LocksDir is { } dir)
                lease = JobProcessLease.TryAcquire(dir, record.JobId)
                    ?? throw new IOException("Could not acquire the video job lock.");
            try
            {
                AppendCommittedSnapshot(record);
                return lease;
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
        }

        public VideoJobManager(
            IVideoProviderRegistry registry,
            IMediaResolver mediaResolver,
            IVideoJobLedger ledger,
            IVideoCostEstimator estimator,
            ArtifactStore artifactStore,
            IVideoJobClock? clock = null,
            IVideoJobIdGenerator? idGenerator = null,
            TimeSpan? pollInterval = null,
            int maxConcurrentJobs = DefaultMaxConcurrentJobs)
            : this(
                registry,
                mediaResolver,
                ledger,
                estimator,
                artifactStore,
                clock,
                idGenerator,
                pollInterval,
                maxConcurrentJobs,
                materializer: null,
                posterProducer: null,
                frameProducer: null)
        {
        }

        internal VideoJobManager(
            IVideoProviderRegistry registry,
            IMediaResolver mediaResolver,
            IVideoJobLedger ledger,
            IVideoCostEstimator estimator,
            ArtifactStore artifactStore,
            IVideoJobClock? clock,
            IVideoJobIdGenerator? idGenerator,
            TimeSpan? pollInterval,
            int maxConcurrentJobs,
            VideoArtifactMaterializer? materializer,
            IVideoPosterSidecarProducer? posterProducer = null,
            IVideoFrameSidecarProducer? frameProducer = null,
            VideoSubmissionCoordinator? coordinator = null,
            VideoRouteQuoteService? routeQuotes = null,
            IVideoDeadlineTimer? deadlineTimer = null,
            VideoPublicationService? publication = null,
            FalExecutionRecovery? configuredRecovery = null,
            Func<CancellationTokenSource>? configuredDurabilityBudgetFactory = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _configuredRecovery = configuredRecovery;
            _configuredDurabilityBudgetFactory = configuredDurabilityBudgetFactory ?? FalDurableExecutionObserver.NewDurabilityBudget;
            _mediaResolver = mediaResolver ?? throw new ArgumentNullException(nameof(mediaResolver));
            _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
            _estimator = estimator ?? throw new ArgumentNullException(nameof(estimator));
            _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
            _materializer = materializer ?? new VideoArtifactMaterializer();
            _posterProducer = posterProducer ?? new VideoPosterSidecarProducer(_artifactStore);
            _frameProducer = frameProducer ?? new VideoFrameSidecarProducer(_artifactStore);
            _publication = publication ?? new VideoPublicationService(_artifactStore, _materializer);
            _clock = clock ?? new SystemVideoJobClock();
            _routeCoordinator = coordinator;
            _routeQuotes = routeQuotes;
            _routeTimer = deadlineTimer ?? new SystemVideoDeadlineTimer(_clock);
            _idGenerator = idGenerator ?? new GuidVideoJobIdGenerator();
            _pollInterval = pollInterval ?? DefaultPollInterval;
            _concurrency = new SemaphoreSlim(maxConcurrentJobs, maxConcurrentJobs);
        }

        // ─── Submit ───────────────────────────────────────────────────

        public async Task<JobSubmitResult> SubmitAsync(
            VideoGenerationRequest request, CancellationToken ct)
        {
            if (request != null && VideoFramingPreparationService.ValidateUse(request) is { } framingError)
                return JobSubmitResult.Fail(framingError);
            if (request?.SourceFraming != null)
                return JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "Framed video requires confirmed submission with a fresh estimate fingerprint and numeric cost cap.", false, "estimate_fingerprint"));
            if (request != null && _routeQuotes != null && VideoSubmissionCoordinator.IsAffectedModel(request.Model))
            {
                var supplied = _registry.TryResolve(request.Model, out var requestedModel) ? requestedModel.OptionsCodec.Serialize(request.Options) : new JsonObject();
                return await SubmitRoutedAsync(VideoRequestIntent.Normalize(request, supplied), new VideoSubmitConfirmation(null, null), ct).ConfigureAwait(false);
            }
            if (request is null)
                return JobSubmitResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: "Request is null.",
                    Retryable: false,
                    Field: nameof(request)));

            if (!_registry.TryResolve(request.Model, out var model))
                return JobSubmitResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: $"Unknown model: '{request.Model ?? "<null>"}'.",
                    Retryable: false,
                    Field: nameof(request.Model)));

            if (model.Provider is IConfiguredGenerationProvider && model.OptionsCodec is ConfiguredFalVideoOptionsCodec codec && request.Options is FalModelOptions options)
            {
                return JobSubmitResult.Fail(FalQuoteService.ConfirmationRequired());
            }

            var estimate = _estimator.Estimate(model, request);
            if (!estimate.Success)
                return JobSubmitResult.Fail(estimate.Error!);

            // Resolve media refs to bytes. Failures translate to typed
            // JobSubmitResult.Fail before any background work starts.
            var mediaResult = await ResolveAllMediaAsync(request, ct).ConfigureAwait(false);
            if (!mediaResult.Success)
            {
                mediaResult.Dispose();
                return JobSubmitResult.Fail(
                    VideoProviderOutcomeAdapters.ToVideoJobError(mediaResult.Error!));
            }
            var resolved = mediaResult.Resolved!;

            var jobId = _idGenerator.NewJobId();
            var now = _clock.UtcNow();
            var initial = VideoJobRecordFactory.From(
                jobId, request, model, estimate.Estimate!,
                VideoJobState.Queued, now);

            JobProcessLease? lease;
            try { lease = AppendInitialSnapshot(initial); }
            catch { mediaResult.Dispose(); throw; }

            // Kick off background task. Caller returns immediately with
            // Queued state; the task drives the state machine.
            var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            if (model.Provider is ILocalMonitoringProvider) jobCts.CancelAfter(TimeSpan.FromMinutes(15));
            var running = new RunningJob(initial, jobCts, model) { MediaOwner = mediaResult, Lease = lease };
            _runningJobs[jobId] = running;

            // Always enter the worker's finally, even if cancellation preceded scheduling.
            _ = Task.Run(() => RunJobAsync(jobId, request, resolved, running));

            return JobSubmitResult.Ok(jobId, VideoJobState.Queued);
        }

        /// <summary>Transfers admitted media ownership to the job; all rejection paths dispose it.
        /// The manager recomputes pricing; the pricing argument is ignored compatibility input.</summary>
        public Task<JobSubmitResult> SubmitConfiguredAsync(VideoGenerationRequest request, FalNormalizedRequest normalized,
            FalMediaSnapshot media, FalPricingSnapshot? pricing, CancellationToken ct, FalSubmitConfirmation? confirmation = null)
        {
            bool transferred = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (confirmation == null) return Task.FromResult(JobSubmitResult.Fail(FalQuoteService.ConfirmationRequired()));
                if (_ledger is not ICancellationAwareVideoJobLedger)
                    return Task.FromResult(JobSubmitResult.Fail(FalExecutionRecovery.Unavailable("Configured execution requires cancellation-aware ledger admission.")));
                if (_shutdownCts.IsCancellationRequested) return Task.FromResult(JobSubmitResult.Fail(FalExecutionRecovery.Unavailable("Video manager is shutting down.")));
                if (!_registry.TryResolve(request.Model, out var model) || model.Provider is not IConfiguredGenerationProvider configured
                    || normalized.Binding.ModelId != request.Model)
                    return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "Configured request binding does not match the model.", false)));
                var pinned = configured.GetBinding(normalized.Binding.OperationId);
                if (pinned.DefinitionHash != normalized.Binding.DefinitionHash || FalCanonicalJson.Hash(pinned.ToJson()) != FalCanonicalJson.Hash(normalized.Binding.ToJson()))
                    return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "Configured model revision changed before admission.", false)));
                if (model.OptionsCodec is not ConfiguredFalVideoOptionsCodec codec || request.Options is not FalModelOptions options)
                    return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "Configured request options are required.", false)));
                var validated = codec.Validate(request, options, model.Capability);
                if (!validated.Success) return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, validated.Message!, false, validated.Field)));
                var supplied = options.Input;
                var checkedRequest = codec.Normalize(new FalModelInput(supplied.RequestFields, supplied.Options, options.SelectedOperation, supplied.Media, supplied.OutputCount));
                if (!checkedRequest.Success) return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, checkedRequest.Errors[0].Message, false, checkedRequest.Errors[0].Field)));
                if (FalCanonicalJson.Hash(checkedRequest.Request!.EffectiveRequestFields) != FalCanonicalJson.Hash(normalized.EffectiveRequestFields)
                    || FalCanonicalJson.Hash(checkedRequest.Request.EffectiveOptions) != FalCanonicalJson.Hash(normalized.EffectiveOptions)
                    || FalCanonicalJson.Hash(checkedRequest.Request.SuppliedRequestFields) != FalCanonicalJson.Hash(normalized.SuppliedRequestFields)
                    || FalCanonicalJson.Hash(checkedRequest.Request.SuppliedOptions) != FalCanonicalJson.Hash(normalized.SuppliedOptions)
                    || checkedRequest.Request.Binding.OperationId != normalized.Binding.OperationId
                    || !checkedRequest.Request.Media.Select(m => (m.Role, m.Ordinal, m.Input.Source)).SequenceEqual(normalized.Media.Select(m => (m.Role, m.Ordinal, m.Input.Source))))
                    return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "Pinned request does not match admission controls.", false)));
                if (media.Validate(normalized) is { } error) return Task.FromResult(JobSubmitResult.Fail(error));
                var quotes = new FalQuoteService(); var quoted = quotes.Estimate(normalized, media);
                if (!quoted.Success) return Task.FromResult(JobSubmitResult.Fail(quoted.Error!));
                if (quotes.Validate(quoted.Quote!, normalized, media, confirmation) is { } confirmationError) return Task.FromResult(JobSubmitResult.Fail(confirmationError));
                var snapshot = FalExecutionSnapshot.Create(normalized, media, quoted.Quote!.Pricing);
                var initial = VideoJobRecordFactory.FromConfigured(_idGenerator.NewJobId(), request, model, snapshot, _clock.UtcNow());
                JobProcessLease? lease;
                try { lease = AppendInitialSnapshot(initial); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Task.FromResult(JobSubmitResult.Fail(PersistenceError())); }
                var budget = new VideoExecutionBudget(_clock.UtcNow().AddMinutes(20), _clock, _routeTimer);
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, budget.Token);
                var running = new RunningJob(initial, cts, model) { Lease = lease, ConfiguredMedia = media, ConfiguredBudget = budget, ConfiguredQuote = quoted.Quote, ConfiguredConfirmation = confirmation };
                _runningJobs[initial.JobId] = running; transferred = true;
                _ = Task.Run(() => RunJobAsync(initial.JobId, request, new Dictionary<MediaRef, ResolvedMedia>(), running));
                return Task.FromResult(JobSubmitResult.Ok(initial.JobId, VideoJobState.Queued));
            }
            catch (ArgumentException ex)
            { return Task.FromResult(JobSubmitResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, ex.Message, false))); }
            finally { if (!transferred) media.Dispose(); }
        }

        private VideoJobRecord CommitConfiguredExecution(RunningJob running, Func<FalExecutionSnapshot, FalExecutionSnapshot> update, CancellationToken ct, bool dispatch) =>
            CommitConfiguredExecution(running.LatestRecord.JobId, running, update, ct, dispatch);

        private VideoJobRecord CommitConfiguredExecution(Guid jobId, RunningJob? running, Func<FalExecutionSnapshot, FalExecutionSnapshot> update, CancellationToken ct, bool dispatch)
        {
            using (FalDurableExecutionObserver.EnterGate(running?.TransitionGate ?? _ledger, ct))
            {
                ct.ThrowIfCancellationRequested();
                var ledger = _ledger as ICancellationAwareVideoJobLedger ?? throw new IOException("Configured execution requires cancellation-aware ledger admission.");
                var latest = ledger.ReadAll(ct).Records.FirstOrDefault(r => r.JobId == jobId) ?? running?.LatestRecord ?? throw new IOException("Configured job is missing.");
                if (dispatch && (IsTerminal(latest.State) || running?.Cts.IsCancellationRequested == true)) throw new OperationCanceledException();
                var snapshot = update(latest.ConfiguredFalExecution!.Snapshot!);
                var next = VideoJobRecordFactory.WithConfiguredExecution(latest, snapshot) with { UpdatedAt = _clock.UtcNow(), Error = snapshot.ReconcileStopError(latest.Error) };
                ct.ThrowIfCancellationRequested();
                ledger.Append(next, ct);
                _routeRecordCache[next.JobId] = next;
                if (running != null) running.LatestRecord = next;
                return next;
            }
        }

        private static JobCancelResult ConfiguredCancelFailure(GenerationError error) => JobCancelResult.Fail(VideoProviderOutcomeAdapters.ToVideoJobError(error));
        private async Task<JobCancelResult> CancelConfiguredAsync(Guid jobId, CancellationToken ct)
        {
            _runningJobs.TryGetValue(jobId, out var running);
            VideoJobRecord record;
            lock (running?.TransitionGate ?? _ledger)
            {
                record = FindLedgerRecord(jobId)!;
                if (record.State == VideoJobState.Complete) return JobCancelResult.Ok(record.State);
                if (!IsTerminal(record.State))
                {
                    try { running?.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    var unknown = record.ConfiguredFalExecution?.Snapshot?.OutcomeUnknown == true;
                    record = VideoJobRecordFactory.WithState(record, unknown ? VideoJobState.Interrupted : VideoJobState.Cancelled, _clock.UtcNow(),
                        error: unknown ? new GenerationError(GenerationErrorCode.Interrupted, "Local monitoring stopped; remote submission outcome is unknown.", false, ProviderErrorCode: "fal_submission_unknown") : (GenerationError)CancelledError());
                    try { AppendCommittedSnapshot(record); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return ConfiguredCancelFailure(PersistenceError()); }
                    if (running != null) running.LatestRecord = record;
                }
            }
            return await CleanupConfiguredAsync(record, running, false, ct).ConfigureAwait(false);
        }

        internal Func<Task>? BeforeConfiguredNoHandleCleanupCommitForTests { get; set; }

        private async Task<JobCancelResult> CleanupConfiguredAsync(VideoJobRecord record, RunningJob? running, bool automatic, CancellationToken ct)
        {
            var read = record.ConfiguredFalExecution!;
            FalCancellationSnapshot evidence;
            GenerationError? error;
            if (read.Snapshot == null)
                return JobCancelResult.Configured(record.State, new FalCancellationSnapshot(true, "unavailable", automatic), VideoProviderOutcomeAdapters.ToVideoJobError(FalExecutionRecovery.Unavailable(read.Diagnostic)));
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
                record = CommitConfiguredExecution(record.JobId, running, snapshot =>
                {
                    if (read.Snapshot.Handle == null)
                        (evidence, error) = snapshot.ReconcileNoHandleCancellation(automatic);
                    return snapshot.WithCancellation(evidence);
                }, durability.Token, false);
                evidence = record.ConfiguredFalExecution!.Snapshot!.Cancellation!;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException || ex is TimeoutException)
            {
                error = PersistenceError();
            }
            return JobCancelResult.Configured(record.State, evidence, (error == null ? null : VideoProviderOutcomeAdapters.ToVideoJobError(error)));
        }

        // ─── Status ───────────────────────────────────────────────────

        public Task<JobStatusResult> GetStatusAsync(Guid jobId, CancellationToken ct)
        {
            if (TryGetRoutedRecord(jobId, out var routedRecord)) return Task.FromResult(RoutedStatus(routedRecord!));
            if (jobId == Guid.Empty)
                return Task.FromResult(JobStatusResult.Failed(
                    VideoJobState.Error,
                    new VideoJobError(
                        Code: VideoErrorCode.InvalidRequest,
                        Message: "JobId must be non-empty.",
                        Retryable: false,
                        Field: nameof(jobId))));

            var record = FindLatestRecord(jobId);
            if (record is null)
                return Task.FromResult(JobStatusResult.Failed(
                    VideoJobState.Error,
                    new VideoJobError(
                        Code: VideoErrorCode.InvalidRequest,
                        Message: $"Unknown jobId: {jobId:D}.",
                        Retryable: false,
                        Field: nameof(jobId))));

            return Task.FromResult(TranslateToStatus(record) with { Execution = ConfiguredProjection(record) });
        }

        // ─── Cancel ───────────────────────────────────────────────────
        //
        // Cancel is cost-correctness-critical: this is the path that
        // prevents Veo (or any provider) from continuing to bill for jobs
        // the user asked to stop. Invariants:
        //
        //   1. Interrupted records with a persisted provider_job_id MUST
        //      still be cancellable — that's the entire reason the
        //      ProviderJobId was persisted across restart per v3.1 D4.
        //      Otherwise the cancel-after-restart path leaks money.
        //
        //   2. CancelAsync MUST NOT report Ok when the provider rejects
        //      cancel. The remote may keep running. Surface Fail to the
        //      caller and don't kill the local CTS, so the local task
        //      can still observe the eventual provider-side terminal.
        //
        //   3. The Cancelled error is always persisted alongside the
        //      state transition so JobStatusResult.Failed translation
        //      never has to synthesize a fallback error.
        //
        //   4. ProviderJobId for the remote-cancel call is read from the
        //      ledger, not from the in-memory RunningJob.LatestRecord.
        //      The background task writes ledger.Append BEFORE assigning
        //      LatestRecord, so a forced ledger read is the same-or-newer
        //      view of state with a memory barrier (the ledger's lock).
        //      Reading from LatestRecord risks seeing a stale snapshot
        //      under .NET's relaxed memory model and missing a remote
        //      handle that the background task just persisted (M6).
        //
        //   5. For the not-running case, the cancel-target provider is
        //      resolved by record.Provider NAME (not record.Model). The
        //      model id may have been deprecated between runs — e.g.
        //      Google sunsets veo-3.0-fast-generate-001 while a job is
        //      still mid-flight from yesterday. Per H1, refusing to
        //      cancel because the model is unknown strands a remote job
        //      and leaks billing. Provider-name resolution requires only
        //      that the same provider implementation is still registered,
        //      which is the realistic case.
        //
        //   6. CancelAsync's _runningJobs probe runs BEFORE any ledger
        //      read used for the cancel decision. Reading the ledger
        //      first races against the background task's terminal-state
        //      sequence (BG appends Complete to ledger, THEN removes
        //      from _runningJobs). A pre-ledger read could capture a
        //      stale Polling snapshot, then the post-runningJobs probe
        //      sees "absent", and the not-running branch would persist
        //      Cancelled — overwriting the BG's Complete record. By
        //      probing _runningJobs first, an "absent" result implies
        //      BG has already finished its ledger.Append, so the
        //      subsequent ledger read sees the terminal state and the
        //      terminal short-circuit fires (no overwrite).
        //
        //   7. The in-flight branch (probe present) ALSO checks for
        //      terminal ledger state before using ProviderJobId. The BG
        //      task's terminal write may land after the _runningJobs
        //      probe but before the in-flight branch's ledger read,
        //      leaving the branch with a "live" probe and a "terminal"
        //      ledger view. Calling provider.CancelAsync in that window
        //      would return Cancelled to the user even though the
        //      durable state is Complete — the wrong outcome plus a
        //      paid extra provider request. Short-circuit on terminal
        //      symmetrically with invariant 6.

        public async Task<JobCancelResult> CancelAsync(Guid jobId, CancellationToken ct)
        {
            // Preserve the running-job probe before ledger reads, including on the legacy path.
            _runningJobs.TryGetValue(jobId, out var configuredRunning);
            if (configuredRunning == null && !_routedJobs.ContainsKey(jobId)
                && LocksDir is { } dir && JobProcessLease.IsLeaseHeld(dir, jobId))
                return JobCancelResult.Fail(new VideoJobError(VideoErrorCode.DependencyUnavailable,
                    "Cancel this video in the Rhino session that is running it.", false));
            if (configuredRunning?.LatestRecord.ConfiguredFalExecution != null
                || configuredRunning == null && FindLedgerRecord(jobId)?.ConfiguredFalExecution != null)
                return await CancelConfiguredAsync(jobId, ct).ConfigureAwait(false);
            if (TryGetRoutedRecord(jobId, out var routedRecord)) return await CancelRoutedAsync(routedRecord!, ct).ConfigureAwait(false);
            if (jobId == Guid.Empty)
                return JobCancelResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: "JobId must be non-empty.",
                    Retryable: false,
                    Field: nameof(jobId)));

            // ── In-flight branch (probe _runningJobs FIRST per invariant 6) ──
            if (_runningJobs.TryGetValue(jobId, out var running))
            {
                // Now read ledger for ProviderJobId per M6 (in-memory
                // LatestRecord is racy under relaxed memory).
                var inFlightRecord = FindLedgerRecord(jobId);

                // F1b: even with _runningJobs probed first, a second race
                // exists inside the in-flight branch — the BG task may
                // have appended a terminal record to the ledger between
                // the _runningJobs probe and this ledger read, but not
                // yet executed its finally-block TryRemove. In that
                // window the in-flight branch sees BOTH a live
                // _runningJobs entry AND a terminal ledger view. Calling
                // provider.CancelAsync now would return Cancelled (or
                // Fail) to the user even though the durable state is
                // already Complete/Error — the wrong outcome plus a paid
                // unneeded cancel request. Short-circuit on terminal,
                // mirroring the not-running branch's protection.
                if (inFlightRecord is not null && IsTerminal(inFlightRecord.State))
                    return JobCancelResult.Ok(inFlightRecord.State);

                if (running.Model.Provider is ILocalMonitoringProvider)
                {
                    lock(running.TransitionGate)
                    {
                        // Submission may have persisted its operation and binding
                        // while this stop was waiting for the transition gate.
                        var latest = FindLedgerRecord(jobId) ?? running.LatestRecord;
                        if (IsTerminal(latest.State))
                            return JobCancelResult.Ok(latest.State);
                        var stopped = AppendTransition(latest, VideoJobState.Interrupted,
                            error: LocalStopError(running));
                        running.LatestRecord = stopped;
                        if (stopped.State == VideoJobState.Interrupted) try { running.Cts.Cancel(); } catch { }
                        return JobCancelResult.Ok(stopped.State);
                    }
                }

                var inFlightProviderHandle = inFlightRecord?.ProviderHandle;
                var inFlightProviderJobId = inFlightProviderHandle?.ProviderJobId
                    ?? inFlightRecord?.ProviderJobId;

                if (!string.IsNullOrEmpty(inFlightProviderJobId))
                {
                    var remote = await TryRemoteCancelAsync(
                        running.Model,
                        inFlightProviderHandle ?? new ProviderJobHandle(inFlightProviderJobId!),
                        ct)
                        .ConfigureAwait(false);
                    if (remote.Error is not null)
                        return remote;  // Fail; local task untouched

                    if (remote.State == VideoJobState.Interrupted)
                        running.LatestRecord = AppendTransition(inFlightRecord ?? running.LatestRecord, VideoJobState.Interrupted,
                            error: new GenerationError(GenerationErrorCode.Interrupted, LocalStopOnlyOutcome.Message, false));
                    try { running.Cts.Cancel(); } catch { /* already cancelled */ }
                    // Background task will write its own Cancelled record
                    // with the Cancelled error on its catch path; we just
                    // surface the provider-reported state.
                    return remote;
                }

                // No provider_job_id yet (job never reached provider
                // SubmitAsync). Killing the local CTS is sufficient;
                // nothing remote to cancel. The background task's catch
                // path persists Cancelled with the Cancelled error.
                try { running.Cts.Cancel(); } catch { /* already cancelled */ }
                return JobCancelResult.Ok(VideoJobState.Cancelled);
            }

            // ── Not-in-flight branch ──
            //
            // _runningJobs absence at this point implies BG either never
            // started for this id, or finished and removed itself. In the
            // latter case, BG's ledger.Append (terminal) precedes its
            // _runningJobs.TryRemove (per RunJobAsync's finally block),
            // so reading the ledger NOW sees the terminal state.
            var record = FindLedgerRecord(jobId);
            if (record is null)
                return JobCancelResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: $"Unknown jobId: {jobId:D}.",
                    Retryable: false,
                    Field: nameof(jobId)));

            // Already terminal (Complete / Error / Cancelled, or
            // Interrupted without a remote handle) — nothing to do.
            // This branch is the load-bearing protection against the
            // race in invariant 6: if BG just finished and removed
            // itself, this short-circuit fires before any provider call
            // or ledger overwrite.
            if (IsTerminal(record.State) && record.State != VideoJobState.Interrupted)
                return JobCancelResult.Ok(record.State);

            // Interrupted records with a persisted provider_job_id are
            // still cancellable — that's the cost-cleanup contract from
            // v3.1 D4 + v5 amendments. Non-terminal records with
            // provider_job_id but no in-flight task are the same shape
            // (orphaned by a manager that didn't get to Reconcile).
            var providerHandle = record.ProviderHandle;
            var providerJobId = providerHandle?.ProviderJobId ?? record.ProviderJobId;
            var hasRemote = !string.IsNullOrEmpty(providerJobId);
            var canRemoteCancel = hasRemote
                && (record.State == VideoJobState.Interrupted
                    || !IsTerminal(record.State));

            if (canRemoteCancel)
            {
                var remoteHandle = providerHandle ?? new ProviderJobHandle(providerJobId!);
                if (IsRequestIdOnlyFalHandle(record.Provider, remoteHandle))
                {
                    if (!_registry.TryResolve(record.Model, out var resolvedModel))
                        return JobCancelResult.Fail(new VideoJobError(
                            Code: VideoErrorCode.InvalidRequest,
                            Message: $"Cannot cancel job {jobId:D}: model '{record.Model}' " +
                                     "is no longer registered with this manager.",
                            Retryable: false,
                            Field: nameof(record.Model)));

                    if (!string.Equals(
                            resolvedModel.ProviderName,
                            record.Provider,
                            StringComparison.OrdinalIgnoreCase))
                        return JobCancelResult.Fail(new VideoJobError(
                            Code: VideoErrorCode.InvalidRequest,
                            Message: $"Cannot cancel job {jobId:D}: model '{record.Model}' " +
                                     $"resolves to provider '{resolvedModel.ProviderName}', " +
                                     $"not persisted provider '{record.Provider}'.",
                            Retryable: false,
                            Field: nameof(record.Provider)));

                    var modelAwareRemote = await TryModelAwareRemoteCancelAsync(
                        resolvedModel,
                        remoteHandle,
                        ct).ConfigureAwait(false);
                    if (modelAwareRemote.Error is not null)
                        return modelAwareRemote;  // Fail; ledger state unchanged

                    var modelAwareCancelled = VideoJobRecordFactory.WithState(
                        record, modelAwareRemote.State == VideoJobState.Interrupted ? VideoJobState.Interrupted : VideoJobState.Cancelled, _clock.UtcNow(),
                        error: modelAwareRemote.State == VideoJobState.Interrupted ? new VideoJobError(VideoErrorCode.Interrupted, LocalStopOnlyOutcome.Message, false) : CancelledError());
                    AppendCommittedSnapshot(modelAwareCancelled);
                    return modelAwareRemote;
                }

                // H1: legacy handles resolve by provider NAME, not model
                // id. A deprecated model whose provider is still
                // registered must still be cancellable.
                if (!_registry.TryResolveProviderByName(record.Provider, out var provider))
                    return JobCancelResult.Fail(new VideoJobError(
                        Code: VideoErrorCode.InvalidRequest,
                        Message: $"Cannot cancel job {jobId:D}: provider '{record.Provider}' " +
                                 "is no longer registered with this manager.",
                        Retryable: false,
                        Field: nameof(record.Provider)));

                var remote = await TryLegacyRemoteCancelAsync(
                    provider,
                    remoteHandle,
                    ct).ConfigureAwait(false);
                if (remote.Error is not null)
                    return remote;  // Fail; ledger state unchanged

                // Provider confirmed cancel; persist Cancelled with
                // the explicit Cancelled error so durable terminal
                // state matches the result-factory invariant.
                var cancelled = VideoJobRecordFactory.WithState(
                    record, remote.State == VideoJobState.Interrupted ? VideoJobState.Interrupted : VideoJobState.Cancelled, _clock.UtcNow(),
                    error: remote.State == VideoJobState.Interrupted ? new VideoJobError(VideoErrorCode.Interrupted, LocalStopOnlyOutcome.Message, false) : CancelledError());
                AppendCommittedSnapshot(cancelled);
                return remote;
            }

            // Interrupted without a remote handle — nothing to clean up
            // on the provider side. Surface its persisted terminal state.
            if (record.State == VideoJobState.Interrupted)
                return JobCancelResult.Ok(record.State);

            // Non-terminal, no provider_job_id, no in-flight task —
            // degenerate edge case. Persist a Cancelled snapshot with
            // the Cancelled error.
            var localCancelled = VideoJobRecordFactory.WithState(
                record, VideoJobState.Cancelled, _clock.UtcNow(),
                error: CancelledError());
            AppendCommittedSnapshot(localCancelled);
            return JobCancelResult.Ok(VideoJobState.Cancelled);
        }

        private static Task<JobCancelResult> TryRemoteCancelAsync(
            ResolvedVideoModel model, ProviderJobHandle handle, CancellationToken ct) =>
            TryRemoteCancelAsync(model.Provider, model.ModelId, handle, ct);

        private static Task<JobCancelResult> TryModelAwareRemoteCancelAsync(
            ResolvedVideoModel model, ProviderJobHandle handle, CancellationToken ct)
        {
            if (model.Provider is not IModelAwareVideoProvider)
                return Task.FromResult(JobCancelResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: $"Provider '{model.ProviderName}' does not support model-aware cancellation.",
                    Retryable: false,
                    Field: nameof(model.ProviderName))));

            return TryRemoteCancelAsync(model.Provider, model.ModelId, handle, ct);
        }

        private static Task<JobCancelResult> TryLegacyRemoteCancelAsync(
            IVideoProvider provider, ProviderJobHandle handle, CancellationToken ct) =>
            TryRemoteCancelAsync(provider, modelId: null, handle, ct);

        private static async Task<JobCancelResult> TryRemoteCancelAsync(
            IVideoProvider provider, string? modelId, ProviderJobHandle handle, CancellationToken ct)
        {
            try
            {
                var outcome = modelId is not null && provider is IModelAwareVideoProvider modelAwareProvider
                    ? await modelAwareProvider.CancelAsync(modelId, handle, ct).ConfigureAwait(false)
                    : await provider.CancelAsync(handle, ct).ConfigureAwait(false);

                return TranslateCancelOutcome(outcome);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return JobCancelResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.DependencyUnavailable,
                    Message: $"Provider cancel failed: {ex.Message}",
                    Retryable: true));
            }
        }

        private static JobCancelResult TranslateCancelOutcome(ProviderCancelOutcome outcome)
        {
            return outcome switch
            {
                LocalStopOnlyOutcome => JobCancelResult.Ok(VideoJobState.Interrupted),
                CanceledOutcome =>
                    JobCancelResult.Ok(VideoJobState.Cancelled),
                AlreadyTerminalOutcome terminal =>
                    JobCancelResult.Ok(ToVideoTerminalState(terminal.TerminalState)),
                FailedCancelOutcome failed =>
                    JobCancelResult.Fail(
                        VideoProviderOutcomeAdapters.ToVideoJobError(failed.Error)),
                _ => JobCancelResult.Fail(new VideoJobError(
                    Code: VideoErrorCode.ExecutionFailed,
                    Message: $"Unknown provider cancel outcome: {outcome.GetType().Name}.",
                    Retryable: false)),
            };
        }

        private static bool IsRequestIdOnlyFalHandle(
            string providerName, ProviderJobHandle handle) =>
            string.Equals(providerName, "fal", StringComparison.OrdinalIgnoreCase)
            && handle.StatusUrl is null
            && handle.ResponseUrl is null
            && handle.CancelUrl is null;

        private static VideoJobError CancelledError() => new(
            Code: VideoErrorCode.Cancelled,
            Message: "Job cancelled.",
            Retryable: false);

        private static VideoJobState ToVideoTerminalState(GenerationLifecycleState state) =>
            state switch
            {
                GenerationLifecycleState.Completed => VideoJobState.Complete,
                GenerationLifecycleState.Canceled => VideoJobState.Cancelled,
                GenerationLifecycleState.Failed => VideoJobState.Error,
                _ => VideoJobState.Error,
            };

        // ─── Fetch result ─────────────────────────────────────────────

        public Task<JobFetchResult> FetchResultAsync(Guid jobId, CancellationToken ct)
        {
            if (TryGetRoutedRecord(jobId, out var routedRecord)) return Task.FromResult(FetchRouted(routedRecord!));
            if (jobId == Guid.Empty)
                return Task.FromResult(JobFetchResult.Failed(
                    VideoJobState.Error,
                    new VideoJobError(
                        Code: VideoErrorCode.InvalidRequest,
                        Message: "JobId must be non-empty.",
                        Retryable: false,
                        Field: nameof(jobId))));

            var record = FindLatestRecord(jobId);
            if (record is null)
                return Task.FromResult(JobFetchResult.Failed(
                    VideoJobState.Error,
                    new VideoJobError(
                        Code: VideoErrorCode.InvalidRequest,
                        Message: $"Unknown jobId: {jobId:D}.",
                        Retryable: false,
                        Field: nameof(jobId))));

            return Task.FromResult(FetchExisting(record) with { Execution = ConfiguredProjection(record) });
        }

        private JobFetchResult FetchExisting(VideoJobRecord record)
        {
            if (record.State != VideoJobState.Complete || record.ResultArtifactId is null)
                return JobFetchResult.Failed(record.State, ToVideoJobError(record.Error,
                    new VideoJobError(VideoErrorCode.ExecutionFailed, $"Job not complete (state={record.State}).", false)));
            var artifact = _artifactStore.Get(record.ResultArtifactId.Value);
            if (artifact == null) return JobFetchResult.Failed(VideoJobState.Error,
                new VideoJobError(VideoErrorCode.ExecutionFailed, $"Result artifact {record.ResultArtifactId:D} not found.", false));
            var files = new List<JobResultFile>(artifact.Files.Count);
            foreach (var file in artifact.Files) files.Add(new JobResultFile(file.Role, file.Path));
            return JobFetchResult.Complete(record.ResultArtifactId.Value, files);
        }

        /// <summary>
        /// Hard ceiling for <see cref="ListJobsAsync"/>'s
        /// <c>limit</c> argument. Any caller-supplied value above this
        /// is clamped and surfaced via
        /// <see cref="JobListResult.AppliedLimit"/>. The ceiling exists
        /// so a malformed request (or future MCP client) cannot demand
        /// an unbounded ledger scan + JSON projection.
        /// </summary>
        public const int MaxListLimit = 200;

        public Task<JobListResult> ListJobsAsync(int limit, CancellationToken ct)
        {
            if (limit < 1)
                throw new ArgumentOutOfRangeException(
                    nameof(limit), limit,
                    "limit must be a positive integer; reject before calling.");

            var applied = limit > MaxListLimit ? MaxListLimit : limit;

            var read = ReadConsumerLedger();
            var warnings = ProjectWarnings(read.Errors);

            // Snapshot the in-memory running records. ConcurrentDictionary
            // enumeration is safe; we capture the LatestRecord field (a
            // reference read) per running job into a plain list so the
            // merge step is over an immutable snapshot.
            var runningSnapshots = new List<VideoJobRecord>(_runningJobs.Count);
            foreach (var kvp in _runningJobs)
            {
                var live = kvp.Value.LatestRecord;
                if (live is not null) runningSnapshots.Add(live);
            }

            var merged = MergeByFreshness(read.Records, runningSnapshots);

            // Sort newest first; tie-break on JobId descending so the
            // order is deterministic across reads.
            var ordered = new List<VideoJobRecord>(merged.Values);
            ordered.Sort((a, b) =>
            {
                int byTime = b.UpdatedAt.CompareTo(a.UpdatedAt);
                if (byTime != 0) return byTime;
                return b.JobId.CompareTo(a.JobId);
            });

            // Apply limit AFTER sorting — caller asked for the N newest.
            if (ordered.Count > applied)
                ordered.RemoveRange(applied, ordered.Count - applied);

            var entries = new List<JobListEntry>(ordered.Count);
            foreach (var r in ordered)
                entries.Add(ProjectEntry(r) with { Execution = r.ConfiguredFalExecution != null ? ConfiguredProjection(r) : r.Extensions?.ContainsKey("video_execution") == true ? RouteProjection(r) : null });

            return Task.FromResult(new JobListResult(entries, warnings, applied));
        }

        /// <summary>
        /// Pure freshness-merge over (ledger snapshot, in-memory running
        /// snapshots). Codex sign-off correction (v3 implementation
        /// review): the tie rule is stricter than the original "terminal
        /// wins on tie" — when timestamps are equal, ledger only wins if
        /// ledger is terminal; otherwise running wins. The asymmetry
        /// protects against a future ordering inversion in
        /// <c>RunJobAsync</c> (assigning <c>LatestRecord</c> before
        /// <c>ledger.Append</c>) that would otherwise let a stale
        /// non-terminal ledger pin the in-memory record.
        ///
        /// Rule per job_id:
        /// <list type="bullet">
        ///   <item>only ledger → use ledger</item>
        ///   <item>only running → use running (defensive — current submit
        ///         path appends initial ledger record before adding to
        ///         <c>_runningJobs</c>, so this shouldn't happen)</item>
        ///   <item>both, running newer → running wins</item>
        ///   <item>both, ledger newer → ledger wins</item>
        ///   <item>both, tied + ledger terminal → ledger wins</item>
        ///   <item>both, tied + ledger non-terminal → running wins</item>
        /// </list>
        ///
        /// Note that the tied-non-terminal-ledger case includes the
        /// "running is also non-terminal" path: if both records are at
        /// the same instant and neither is terminal, prefer the in-memory
        /// view because that's the side that races ahead in the future-
        /// ordering scenario.
        ///
        /// Internal so it's unit-testable in isolation (the integration
        /// path goes through a real background task, which is harder to
        /// pose specific freshness scenarios on).
        /// </summary>
        internal static IReadOnlyDictionary<Guid, VideoJobRecord> MergeByFreshness(
            IReadOnlyList<VideoJobRecord> ledgerRecords,
            IReadOnlyList<VideoJobRecord> runningSnapshots)
        {
            var merged = new Dictionary<Guid, VideoJobRecord>(ledgerRecords.Count);
            foreach (var r in ledgerRecords)
                merged[r.JobId] = r;

            foreach (var live in runningSnapshots)
            {
                if (!merged.TryGetValue(live.JobId, out var ledger))
                {
                    merged[live.JobId] = live;
                    continue;
                }

                if (live.UpdatedAt > ledger.UpdatedAt)
                {
                    merged[live.JobId] = live;
                }
                else if (live.UpdatedAt < ledger.UpdatedAt)
                {
                    // ledger wins (already in dict).
                }
                else
                {
                    // Tied. Ledger keeps the slot ONLY if it is itself
                    // terminal — otherwise running wins (Codex tie rule).
                    if (!IsTerminal(ledger.State))
                        merged[live.JobId] = live;
                }
            }

            return merged;
        }

        private static VideoExecutionProjection? ConfiguredProjection(VideoJobRecord record)
        {
            var read = record.ConfiguredFalExecution;
            if (read == null) return null;
            var summary = read.Snapshot?.Request.EffectiveRequestFields;
            if (summary != null) { summary["model"] = record.Model; summary["operation"] = read.Snapshot!.Binding.OperationId; }
            return new VideoExecutionProjection(new JsonObject { [FalExecutionSnapshot.ExtensionKey] = read.PublicJson, ["request_summary"] = summary });
        }

        private static JobListEntry ProjectEntry(VideoJobRecord record)
        {
            // Model id comes from the top-level VideoJobRecord.Model, not
            // NormalizedRequest (which by contract does not carry the
            // model id — see NormalizedRequest docstring).
            var summary = new JobRequestSummary(
                Model: record.Model,
                Mode: record.NormalizedRequest.Mode,
                DurationSeconds: record.NormalizedRequest.DurationSeconds,
                Resolution: record.NormalizedRequest.Resolution,
                AspectRatio: record.NormalizedRequest.AspectRatio);

            return new JobListEntry(
                JobId: record.JobId,
                State: record.State,
                UpdatedAt: record.UpdatedAt,
                Summary: summary,
                ResultArtifactId: record.ResultArtifactId,
                Error: record.Error is null
                    ? null
                    : VideoProviderOutcomeAdapters.ToVideoJobError(record.Error));
        }

        private static IReadOnlyList<LedgerWarning> ProjectWarnings(
            IReadOnlyList<LedgerReadError> errors)
        {
            if (errors.Count == 0) return System.Array.Empty<LedgerWarning>();
            var list = new List<LedgerWarning>(errors.Count);
            foreach (var e in errors)
            {
                // PR-V3 sanitization (Codex review of v3 implementation):
                // Drop RawLineExcerpt and OffendingValue (handled by not
                // copying them) AND synthesize a per-reason message
                // rather than forwarding e.Message. The original
                // LedgerReadError.Message can interpolate user-supplied
                // content (e.g. JsonlVideoJobLedger emits
                //   "Unknown pricing.kind: '{kindStr}'."
                // — which round-trips a raw provider-options value into
                // any consumer that surfaces the warning). The
                // synthesized message is reason-only; the line number +
                // field path are sufficient operator triage signal.
                list.Add(new LedgerWarning(
                    LineNumber: e.LineNumber,
                    Reason: e.Reason,
                    Message: SanitizedWarningMessage(e.Reason),
                    FieldPath: e.FieldPath));
            }
            return list;
        }

        private static string SanitizedWarningMessage(LedgerReadErrorReason reason) => reason switch
        {
            LedgerReadErrorReason.MalformedJson =>
                "Ledger line could not be parsed as JSON.",
            LedgerReadErrorReason.UnsupportedSchemaVersion =>
                "Ledger line uses an unsupported schema version.",
            LedgerReadErrorReason.UnknownPricingKind =>
                "Ledger line carries an unknown pricing kind.",
            LedgerReadErrorReason.MissingRequiredField =>
                "Ledger line is missing a required field.",
            _ => "Ledger line could not be loaded.",
        };

        // ─── Reconcile ────────────────────────────────────────────────

        public void ReconcileInterruptedJobs()
        {
            var read = _ledger.ReadAll();
            _routeReadErrors = read.Errors;
            var now = _clock.UtcNow();

            foreach (var snapshot in read.Records)
            {
                _routeRecordCache[snapshot.JobId] = snapshot;
                if (IsTerminal(snapshot.State)) continue;
                // Another Rhino may be polling or publishing this exact job.
                var dir = LocksDir;
                using var lease = dir == null ? null : JobProcessLease.TryAcquire(dir, snapshot.JobId);
                if (dir != null && lease == null)
                {
                    if (!_routedJobs.ContainsKey(snapshot.JobId) && !_runningJobs.ContainsKey(snapshot.JobId))
                        _observedJobs.TryAdd(snapshot.JobId, 0);
                    continue;
                }
                // The owner could have completed between the first read and acquisition.
                var record = lease == null ? snapshot : FindLedgerRecord(snapshot.JobId);
                if (record == null) continue;
                _routeRecordCache[record.JobId] = record;
                if (IsTerminal(record.State)) continue;
                if (record.Extensions?.ContainsKey("video_execution") == true)
                {
                    ReconcileRoutedRecord(record);
                    continue;
                }
                // Mid-flight at last shutdown. Per v3.1 D4: append
                // Interrupted; don't auto-resume. provider_job_id stays
                // in the record so explicit cancel can still clean up.
                var beforeSubmission = record.State == VideoJobState.Queued && record.ProviderJobId == null;
                var interrupted = VideoJobRecordFactory.WithState(
                    record,
                    VideoJobState.Interrupted,
                    now,
                    error: record.ConfiguredFalExecution is { } configuredRead ? new GenerationError(GenerationErrorCode.Interrupted,
                        configuredRead.Diagnostic ?? (configuredRead.Snapshot?.OutcomeUnknown == true
                            ? "Video job interrupted after dispatch; remote submission outcome is unknown. No work was resumed."
                            : "Configured video job interrupted by reload; no work was resumed."), false,
                        ProviderErrorCode: configuredRead.Snapshot?.OutcomeUnknown == true ? "fal_submission_unknown" : null) : (GenerationError)new VideoJobError(
                        Code: VideoErrorCode.Interrupted,
                        Message: beforeSubmission ? "Video job interrupted before submission."
                            : "Video monitoring stopped. Check the original job before submitting again to avoid a second charge.",
                        Retryable: beforeSubmission));
                AppendCommittedSnapshot(interrupted);
            }
            RepairRoutedArtifacts();
        }

        // ─── Disposal ─────────────────────────────────────────────────

        public void Dispose()
        {
            foreach (var routed in _routedJobs.Values) ObserveStop(routed, VideoStopReason.Shutdown);
            try { _shutdownCts.Cancel(); } catch { /* already cancelled */ }
            _shutdownCts.Dispose();
            _concurrency.Dispose();
        }

        // ─── Background task ──────────────────────────────────────────

        private async Task RunJobAsync(
            Guid jobId,
            VideoGenerationRequest request,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
            RunningJob running)
        {
            var ct = running.Cts.Token;
            var current = running.LatestRecord;
            var provider = running.Model.Provider;

            try
            {
                await _concurrency.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    current = AppendTransition(current, VideoJobState.Submitting);
                    running.LatestRecord = current;
                    ct.ThrowIfCancellationRequested();

                    ProviderSubmitOutcome submitOutcome;
                    if (current.ConfiguredFalExecution?.Snapshot is { } configured)
                    {
                        var observer = new FalDurableExecutionObserver((handle, token) => CommitConfiguredExecution(running,
                            snapshot => snapshot.WithDispatchState(handle == null ? "dispatch_intent" : "accepted", handle), token, handle == null), _configuredDurabilityBudgetFactory,
                            () => new FalQuoteService().Validate(running.ConfiguredQuote!, configured.Request, running.ConfiguredMedia!, running.ConfiguredConfirmation));
                        try
                        {
                            submitOutcome = await ((IConfiguredGenerationProvider)provider).SubmitConfiguredAsync(configured.Request, running.ConfiguredMedia!, observer, ct).ConfigureAwait(false);
                        }
                        finally { running.ConfiguredMedia?.Dispose(); running.ConfiguredMedia = null; }
                        using (var durability = _configuredDurabilityBudgetFactory())
                            CommitConfiguredExecution(running, snapshot => observer.Settled(snapshot, submitOutcome), durability.Token, false);
                        current = running.LatestRecord;
                        if (ct.IsCancellationRequested && current.ConfiguredFalExecution?.Snapshot?.Handle != null)
                            await CleanupConfiguredAsync(current, running, true, CancellationToken.None).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    else submitOutcome = provider is ISubmissionDispatchAwareVideoProvider dispatchAware
                        ? await dispatchAware.SubmitWithDispatchAsync(request,resolvedMedia,() =>
                        {
                            lock(running.TransitionGate)
                            {
                                ct.ThrowIfCancellationRequested();
                                if(FindLedgerRecord(jobId) is { } durable && IsTerminal(durable.State))
                                    throw new OperationCanceledException(ct);
                                running.SubmissionDispatched = true;
                            }
                        },ct).ConfigureAwait(false)
                        : await provider.SubmitAsync(request,resolvedMedia,ct).ConfigureAwait(false);
                    running.MediaOwner?.Dispose();
                    running.MediaOwner = null;
                    lock(running.TransitionGate)
                    {
                        running.SubmissionOutcomeUnknown = submitOutcome is FailedSubmitOutcome failedSubmit
                            && (failedSubmit.Disposition == SubmissionDisposition.Unknown
                                || failedSubmit.Error.ProviderErrorCode == "vertex_submission_unknown");
                        running.SubmissionSettled = true;
                    }
                    if(AfterSubmitForTests is { } afterSubmit) await afterSubmit(jobId).ConfigureAwait(false);

                    ProviderJobHandle handle;
                    switch (submitOutcome)
                    {
                        case QueuedSubmitOutcome queued:
                            handle = queued.Handle;
                            break;

                        case FailedSubmitOutcome failed:
                            current = AppendTransition(
                            current,
                            VideoJobState.Error,
                            error: failed.Disposition == SubmissionDisposition.Unknown
                                ? failed.Error with { Retryable = false, ProviderErrorCode = "fal_submission_unknown" }
                                : failed.Error);
                            running.LatestRecord = current;
                            return;

                        case SyncSubmitOutcome sync:
                            await CompleteSyncSubmitAsync(
                                current, running, request, sync.Result, ct)
                                .ConfigureAwait(false);
                            return;

                        default:
                            current = AppendTransition(
                                current,
                                VideoJobState.Error,
                                error: new VideoJobError(
                                    VideoErrorCode.ExecutionFailed,
                                    $"Unknown provider submit outcome: {submitOutcome.GetType().Name}.",
                                    Retryable: false));
                            running.LatestRecord = current;
                            return;
                    }

                    current = AppendTransition(
                        current, VideoJobState.Polling,
                        providerHandle: handle);
                    running.LatestRecord = current;

                    ct.ThrowIfCancellationRequested();
                    // Polling loop
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var statusOutcome = await GetProviderStatusAsync(
                            running.Model,
                            handle,
                            ct, current.ConfiguredFalExecution?.Snapshot?.Binding).ConfigureAwait(false);

                        ct.ThrowIfCancellationRequested();
                        switch (statusOutcome)
                        {
                            case InFlightStatusOutcome:
                                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                                continue;

                            case ProviderCompleteStatusOutcome complete:
                                handle = complete.UpdatedHandle;
                                current = AppendTransition(
                                    current,
                                    VideoJobState.Downloading,
                                    providerHandle: handle);
                                running.LatestRecord = current;
                                break;

                            case FailedStatusOutcome failed:
                                current = AppendTransition(
                                    current,
                                    VideoJobState.Error,
                                    error: failed.Error);
                                running.LatestRecord = current;
                                return;

                            default:
                                current = AppendTransition(
                                    current,
                                    VideoJobState.Error,
                                    error: new VideoJobError(
                                        VideoErrorCode.ExecutionFailed,
                                        $"Unknown provider status outcome: {statusOutcome.GetType().Name}.",
                                        Retryable: false));
                                running.LatestRecord = current;
                                return;
                        }

                        break;
                    }

                    // Download
                    var fetch = await FetchProviderResultAsync(running.Model, handle, ct, current.ConfiguredFalExecution?.Snapshot?.Binding)
                        .ConfigureAwait(false);

                    ct.ThrowIfCancellationRequested();
                    if (fetch is FailedResultOutcome failedFetch)
                    {
                        current = AppendTransition(
                            current,
                            VideoJobState.Error,
                            error: failedFetch.Error);
                        running.LatestRecord = current;
                        return;
                    }

                    if (fetch is not SuccessResultOutcome successFetch)
                    {
                        current = AppendTransition(
                            current,
                            VideoJobState.Error,
                            error: new VideoJobError(
                                VideoErrorCode.ExecutionFailed,
                                $"Unknown provider result outcome: {fetch.GetType().Name}.",
                                Retryable: false));
                        running.LatestRecord = current;
                        return;
                    }

                    if (!TryFindVideoArtifact(successFetch.Envelope, out var videoArtifact))
                    {
                        current = AppendTransition(
                            current,
                            VideoJobState.Error,
                            error: MissingInlineVideoArtifactError());
                        running.LatestRecord = current;
                        return;
                    }

                    // Saving
                    current = AppendTransition(current, VideoJobState.Saving);
                    running.LatestRecord = current;

                    var materialized = await _materializer.MaterializeAsync(
                        videoArtifact,
                        ct).ConfigureAwait(false);
                    if (!materialized.Success)
                    {
                        if (IsCancellationMaterializationFailure(materialized, ct))
                            ct.ThrowIfCancellationRequested();

                        current = AppendTransition(
                            current,
                            VideoJobState.Error,
                            error: materialized.Error);
                        running.LatestRecord = current;
                        return;
                    }

                    current = await SaveGeneratedVideoAndCompleteAsync(
                        current,
                        running,
                        request,
                        materialized, successFetch.Envelope.EnvelopeMetadata).ConfigureAwait(false);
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
                    var cancelled = AppendTransition(
                        current, provider is ILocalMonitoringProvider || running.ConfiguredBudget != null ? VideoJobState.Interrupted : VideoJobState.Cancelled,
                        error: running.ConfiguredBudget != null ? ConfiguredStopError(running)
                            : provider is ILocalMonitoringProvider ? LocalStopError(running) : new VideoJobError(
                            Code: provider is ILocalMonitoringProvider ? VideoErrorCode.Interrupted : VideoErrorCode.Cancelled,
                            Message: provider is ILocalMonitoringProvider ? LocalStopOnlyOutcome.Message : "Job cancelled.",
                            Retryable: false));
                    running.LatestRecord = cancelled;
                }
            }
            catch (Exception ex)
            {
                if (!IsTerminal(current.State))
                {
                    var errored = AppendTransition(
                        current, VideoJobState.Error,
                        error: new VideoJobError(
                            Code: VideoErrorCode.ExecutionFailed,
                            Message: $"Unexpected error during job: {ex.Message}",
                            Retryable: false));
                    running.LatestRecord = errored;
                }
            }
            finally
            {
                running.ConfiguredMedia?.Dispose();
                running.ConfiguredBudget?.Dispose();
                running.MediaOwner?.Dispose();
                _runningJobs.TryRemove(jobId, out _);
                running.Cts.Dispose();
                running.Lease?.Dispose();
                AfterRunForTests?.Invoke(jobId);
            }
        }

        // ─── Helpers ──────────────────────────────────────────────────

        private VideoJobRecord AppendTransition(
            VideoJobRecord prior,
            VideoJobState newState,
            string? providerJobId = null,
            string? providerResultToken = null,
            Guid? resultArtifactId = null,
            GenerationError? error = null,
            ProviderJobHandle? providerHandle = null)
        {
            _runningJobs.TryGetValue(prior.JobId, out var running);
            lock (running?.TransitionGate ?? _ledger)
            {
                var durable = FindLedgerRecord(prior.JobId);
                if (durable?.ConfiguredFalExecution != null)
                {
                    // Stop and completion share this gate. A stale worker cannot publish after stop.
                    if (newState == VideoJobState.Complete && (running?.Cts.IsCancellationRequested == true
                        || running?.ConfiguredBudget?.TryAdmitCompletion() == false))
                    { newState = VideoJobState.Interrupted; error = ConfiguredStopError(running!); resultArtifactId = null; }
                    // Keep worker-produced sidecar evidence while replacing only execution
                    // authority with the latest durable snapshot under the transition gate.
                    var extensions = prior.Extensions ?? new JsonObject();
                    extensions[FalExecutionSnapshot.ExtensionKey] = durable.ConfiguredFalExecution.Json;
                    prior = prior with { Extensions = extensions };
                }
                if (durable is not null && IsTerminal(durable.State))
                {
                    // A submission admitted before stop can return its original operation afterward.
                    if (durable.State == VideoJobState.Interrupted && durable.ProviderHandle is null && providerHandle is not null)
                    {
                        durable = VideoJobRecordFactory.WithState(durable, VideoJobState.Interrupted, _clock.UtcNow(), providerHandle: providerHandle, error: durable.Error);
                        AppendCommittedSnapshot(durable);
                    }
                    return durable;
                }
                if (error?.Code == GenerationErrorCode.Interrupted) newState = VideoJobState.Interrupted;
                var next = VideoJobRecordFactory.WithState(prior, newState, _clock.UtcNow(), providerJobId: providerJobId,
                    providerResultToken: providerResultToken, resultArtifactId: resultArtifactId, error: error, providerHandle: providerHandle);
                AppendCommittedSnapshot(next);
                return next;
            }
        }

        private static GenerationError ConfiguredStopError(RunningJob running)
            => new(GenerationErrorCode.Interrupted,
                running.LatestRecord.ConfiguredFalExecution?.Snapshot?.OutcomeUnknown == true
                    ? "Configured video stopped after dispatch; remote submission outcome is unknown."
                    : running.ConfiguredBudget?.FirstStopReason == VideoStopReason.Deadline ? "Configured video execution deadline exceeded (20 minutes)." : "Configured video execution stopped.", false,
                ProviderErrorCode: running.LatestRecord.ConfiguredFalExecution?.Snapshot?.OutcomeUnknown == true ? "fal_submission_unknown" : null);

        private static GenerationError LocalStopError(RunningJob running)
        {
            lock(running.TransitionGate)
                return (running.SubmissionDispatched && !running.SubmissionSettled || running.SubmissionOutcomeUnknown)
                    && running.Model.Provider is ISubmissionDispatchAwareVideoProvider aware
                    ? aware.SubmissionInterruptedError
                    : new GenerationError(GenerationErrorCode.Interrupted,LocalStopOnlyOutcome.Message,false);
        }

        private async Task<bool> CanPublishAsync(VideoJobRecord current, RunningJob running, IReadOnlyDictionary<string, JsonNode> metadata)
        {
            if (running.Model.Provider is IGenerationPublicationGuard guard)
            {
                var error = await guard.ValidatePublicationAsync(metadata, running.Cts.Token).ConfigureAwait(false);
                if (error is not null)
                {
                    running.LatestRecord = AppendTransition(current, VideoJobState.Interrupted, error: error);
                    return false;
                }
                if (running.Cts.IsCancellationRequested) return false;
            }
            lock (running.TransitionGate)
            {
                var durable = FindLedgerRecord(current.JobId);
                if (current.ConfiguredFalExecution != null && running.Cts.IsCancellationRequested)
                {
                    running.LatestRecord = AppendTransition(durable ?? current, VideoJobState.Interrupted, error: ConfiguredStopError(running));
                    return false;
                }
                if (durable is not null && IsTerminal(durable.State))
                { running.LatestRecord = durable; return false; }
                return true;
            }
        }

        private static Task<ProviderStatusOutcome> GetProviderStatusAsync(
            ResolvedVideoModel model,
            ProviderJobHandle handle,
            CancellationToken ct, FalOperationBinding? binding = null)
        {
            if (binding != null && model.Provider is IConfiguredGenerationProvider configured) return configured.GetStatusConfiguredAsync(binding, handle, ct);
            return model.Provider is IModelAwareVideoProvider modelAwareProvider
                ? modelAwareProvider.GetStatusAsync(model.ModelId, handle, ct)
                : model.Provider.GetStatusAsync(handle, ct);
        }

        private static Task<ProviderResultOutcome> FetchProviderResultAsync(
            ResolvedVideoModel model,
            ProviderJobHandle handle,
            CancellationToken ct, FalOperationBinding? binding = null)
        {
            if (binding != null && model.Provider is IConfiguredGenerationProvider configured) return configured.FetchResultConfiguredAsync(binding, handle, ct);
            return model.Provider is IModelAwareVideoProvider modelAwareProvider
                ? modelAwareProvider.FetchResultAsync(model.ModelId, handle, ct)
                : model.Provider.FetchResultAsync(handle, ct);
        }

        private async Task CompleteSyncSubmitAsync(
            VideoJobRecord current,
            RunningJob running,
            VideoGenerationRequest request,
            ProviderResultOutcome result,
            CancellationToken ct)
        {
            if (result is FailedResultOutcome failed)
            {
                var errored = AppendTransition(
                    current,
                    VideoJobState.Error,
                    error: failed.Error);
                running.LatestRecord = errored;
                return;
            }

            if (result is not SuccessResultOutcome success)
            {
                var errored = AppendTransition(
                    current,
                    VideoJobState.Error,
                    error: new VideoJobError(
                        VideoErrorCode.ExecutionFailed,
                        $"Unknown provider result outcome: {result.GetType().Name}.",
                        Retryable: false));
                running.LatestRecord = errored;
                return;
            }

            if (!TryFindVideoArtifact(success.Envelope, out var videoArtifact))
            {
                var errored = AppendTransition(
                    current,
                    VideoJobState.Error,
                    error: MissingInlineVideoArtifactError());
                running.LatestRecord = errored;
                return;
            }

            current = AppendTransition(current, VideoJobState.Saving);
            running.LatestRecord = current;

            ct.ThrowIfCancellationRequested();
            var materialized = await _materializer.MaterializeAsync(
                videoArtifact,
                ct).ConfigureAwait(false);
            if (!materialized.Success)
            {
                if (IsCancellationMaterializationFailure(materialized, ct))
                    ct.ThrowIfCancellationRequested();

                var errored = AppendTransition(
                    current,
                    VideoJobState.Error,
                    error: materialized.Error);
                running.LatestRecord = errored;
                return;
            }

            await SaveGeneratedVideoAndCompleteAsync(
                current,
                running,
                request,
                materialized, success.Envelope.EnvelopeMetadata).ConfigureAwait(false);
        }

        private async Task<VideoJobRecord> SaveGeneratedVideoAndCompleteAsync(
            VideoJobRecord current,
            RunningJob running,
            VideoGenerationRequest request,
            VideoArtifactMaterializationResult materialized,
            IReadOnlyDictionary<string, JsonNode> metadata)
        {
            if (!await CanPublishAsync(current, running, metadata).ConfigureAwait(false)) return running.LatestRecord;
            var ext = ExtensionFromMime(materialized.MimeType!);
            var configuredArtifact = current.ConfiguredFalExecution?.Snapshot;
            var artifact = _artifactStore.Create(
                kind: "generated_video",
                blobs: new[] { new BlobInput(VideoMediaRoles.Video, materialized.Bytes!, ext) },
                parentIds: configuredArtifact == null ? CollectMediaParents(request)
                    : configuredArtifact.Request.Media.Select(m => m.Input.Source.ArtifactId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray(),
                metadata: configuredArtifact == null ? null : new Dictionary<string, JsonNode?>
                    { [FalExecutionSnapshot.ExtensionKey] = FalExecutionSnapshotCodec.SerializePublic(configuredArtifact) });

            try
            {
                VideoPosterSidecarResult? posterResult = null;
                VideoFrameSidecarResult? frameResult = null;

                try
                {
                    posterResult = await _posterProducer.TryPublishPosterAsync(
                        artifact.Id,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    posterResult = VideoPosterSidecarResult.From(
                        VideoPosterSidecarResultCode.CancelledAfterArtifactCreated,
                        artifact.Id,
                        "Poster sidecar generation was cancelled after video artifact creation.");
                }
                catch (Exception ex)
                {
                    posterResult = VideoPosterSidecarResult.From(
                        VideoPosterSidecarResultCode.FinalizerFailed,
                        artifact.Id,
                        ex.Message,
                        ex.ToString());
                }

                try
                {
                    frameResult = await _frameProducer.TryPublishFrameSidecarsAsync(
                        artifact.Id,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    frameResult = FrameFinalizerFailureResult(
                        artifact.Id,
                        VideoFrameSidecarRoleResultCode.CancelledAfterArtifactCreated,
                        "Frame sidecar generation was cancelled after video artifact creation.",
                        diagnostic: null);
                }
                catch (Exception ex)
                {
                    frameResult = FrameFinalizerFailureResult(
                        artifact.Id,
                        VideoFrameSidecarRoleResultCode.FinalizerFailed,
                        ex.Message,
                        ex.ToString());
                }

                if (!await CanPublishAsync(current, running, metadata).ConfigureAwait(false))
                {
                    _artifactStore.Delete(artifact.Id);
                    return running.LatestRecord;
                }
                current = current with
                {
                    Extensions = MergeSidecarEvidence(current.Extensions, posterResult, frameResult),
                };
                current = AppendTransition(
                    current,
                    VideoJobState.Complete,
                    resultArtifactId: artifact.Id);
                running.LatestRecord = current;
                if (current.State != VideoJobState.Complete || current.ResultArtifactId != artifact.Id) _artifactStore.Delete(artifact.Id);
                return current;
            }
            catch
            {
                _artifactStore.Delete(artifact.Id);
                throw;
            }
        }

        private static VideoFrameSidecarResult FrameFinalizerFailureResult(
            Guid artifactId,
            VideoFrameSidecarRoleResultCode code,
            string? message,
            string? diagnostic)
            => new(
                artifactId,
                new[]
                {
                    VideoFrameSidecarRoleResult.From(
                        VideoMediaRoles.StartFrame,
                        Rook.Services.Vision.Video.Extraction.VideoFrameSelector.First,
                        code,
                        message,
                        diagnostic),
                    VideoFrameSidecarRoleResult.From(
                        VideoMediaRoles.EndFrame,
                        Rook.Services.Vision.Video.Extraction.VideoFrameSelector.Last,
                        code,
                        message,
                        diagnostic),
                });

        private static JsonObject MergeSidecarEvidence(
            JsonObject? existing,
            VideoPosterSidecarResult? poster,
            VideoFrameSidecarResult? frames)
        {
            JsonObject? next = existing is null ? null : (JsonObject)existing.DeepClone();
            JsonObject? sidecars = null;
            if (next is not null && next["sidecars"] is JsonObject existingSidecars)
                sidecars = (JsonObject)existingSidecars.DeepClone();
            sidecars ??= new JsonObject();

            if (poster is not null)
            {
                sidecars["poster"] = new JsonObject
                {
                    ["code"] = poster.Code.ToString(),
                    ["success"] = poster.Success,
                    ["message"] = poster.Message,
                    ["diagnostic"] = poster.Diagnostic,
                };
            }

            if (frames is not null)
            {
                var roles = new JsonArray();
                foreach (var role in frames.RoleResults)
                {
                    roles.Add(new JsonObject
                    {
                        ["role"] = role.Role,
                        ["selector"] = SelectorLabel(role.Selector),
                        ["code"] = role.Code.ToString(),
                        ["success"] = role.Success,
                        ["message"] = role.Message,
                        ["diagnostic"] = role.Diagnostic,
                    });
                }

                sidecars["frames"] = new JsonObject
                {
                    ["roles"] = roles,
                    ["success"] = AllFrameRolesSucceeded(frames),
                };
            }

            next ??= new JsonObject();
            next["sidecars"] = sidecars;
            return next;
        }

        private static bool AllFrameRolesSucceeded(VideoFrameSidecarResult frames)
        {
            foreach (var role in frames.RoleResults)
            {
                if (!role.Success)
                    return false;
            }

            return true;
        }

        private static string SelectorLabel(Rook.Services.Vision.Video.Extraction.VideoFrameSelector selector)
            => selector.Kind == Rook.Services.Vision.Video.Extraction.VideoFrameSelectorKind.FrameIndex
                ? $"FrameIndex:{selector.FrameIndexValue.GetValueOrDefault()}"
                : selector.Kind.ToString();

        private static bool IsCancellationMaterializationFailure(
            VideoArtifactMaterializationResult materialized,
            CancellationToken ct)
        {
            if (!ct.IsCancellationRequested || materialized.Error is null)
                return false;

            return materialized.Error.Code == GenerationErrorCode.Cancelled
                || materialized.Error.Code == GenerationErrorCode.Interrupted;
        }

        private static bool TryFindVideoArtifact(
            ProviderResultEnvelope envelope,
            out ResultArtifact videoArtifact)
        {
            foreach (var artifact in envelope.Artifacts)
            {
                if (artifact.Role == VideoMediaRoles.Video)
                {
                    videoArtifact = artifact;
                    return true;
                }
            }

            videoArtifact = null!;
            return false;
        }

        private static VideoJobError MissingInlineVideoArtifactError() =>
            new(
                VideoErrorCode.ExecutionFailed,
                "Provider result envelope did not contain an inline video artifact.",
                Retryable: false);

        private Task<MediaResolutionResult> ResolveAllMediaAsync(
            VideoGenerationRequest request, CancellationToken ct)
        {
            if (_mediaResolver is ArtifactOnlyVideoMediaResolver artifacts)
                return artifacts.ResolveMediaAsync(request, ct);
            var mediaRefs = new List<MediaRef>();
            AddMediaRef(request.StartFrame, mediaRefs);
            AddMediaRef(request.EndFrame, mediaRefs);
            if (request.ReferenceFrames is { Count: > 0 } referenceFrames)
            {
                foreach (var r in referenceFrames)
                    AddMediaRef(r, mediaRefs);
            }

            return _mediaResolver.ResolveAllAsync(mediaRefs, ct);
        }

        private static void AddMediaRef(MediaRef? mediaRef, List<MediaRef> refs)
        {
            if (mediaRef is null) return;
            if (!refs.Contains(mediaRef))
                refs.Add(mediaRef);
        }

        private VideoJobRecord? FindLatestRecord(Guid jobId)
        {
            if (TryGetRoutedRecord(jobId, out var routedRecord)) return routedRecord;
            // Used by GetStatusAsync / FetchResultAsync where stale-by-one-
            // transition is acceptable (status is informational; fetch
            // checks state == Complete which is terminal so the in-memory
            // cache cannot be NEWER than the ledger for that path).
            if (_runningJobs.TryGetValue(jobId, out var running))
                return running.LatestRecord;

            return FindLedgerRecord(jobId);
        }

        private VideoJobRecord? FindLedgerRecord(Guid jobId)
        {
            // Forces a ledger read, bypassing the in-memory cache. Used by
            // CancelAsync for cost-correctness (M6): the background task
            // writes ledger.Append BEFORE assigning RunningJob.LatestRecord,
            // so the ledger view is the same-or-newer state with a memory
            // barrier. Reading from LatestRecord risks missing a remote
            // handle the background task just persisted.
            var read = _ledger.ReadAll();
            foreach (var r in read.Records)
                if (r.JobId == jobId) return r;
            return null;
        }

        private static JobStatusResult TranslateToStatus(VideoJobRecord record)
        {
            return record.State switch
            {
                VideoJobState.Complete when record.ResultArtifactId is { } id =>
                    JobStatusResult.Complete(id),

                VideoJobState.Error or VideoJobState.Cancelled or VideoJobState.Interrupted =>
                    JobStatusResult.Failed(
                        record.State,
                        ToVideoJobError(
                            record.Error,
                            new VideoJobError(
                                Code: VideoErrorCode.ExecutionFailed,
                                Message: $"Terminal state {record.State} without error record.",
                                Retryable: false))),

                _ => JobStatusResult.InFlight(
                    record.State,
                    progress: null),
            };
        }

        private static IReadOnlyList<Guid> CollectMediaParents(VideoGenerationRequest request)
        {
            var parents = new List<Guid>();
            if (request.StartFrame?.ArtifactId is { } sId) parents.Add(sId);
            if (request.EndFrame?.ArtifactId is { } eId) parents.Add(eId);
            if (request.ReferenceFrames is { Count: > 0 } refs)
                foreach (var r in refs)
                    if (r.ArtifactId is { } rId) parents.Add(rId);
            return parents;
        }

        private static bool IsTerminal(VideoJobState s) =>
            s is VideoJobState.Complete
              or VideoJobState.Error
              or VideoJobState.Cancelled
              or VideoJobState.Interrupted;

        private static string ExtensionFromMime(string mimeType) => mimeType.ToLowerInvariant() switch
        {
            "video/mp4" => "mp4",
            "video/webm" => "webm",
            _ => "bin",
        };

        private static VideoJobError ToVideoJobError(
            GenerationError? error,
            VideoJobError fallback) =>
            error is null
                ? fallback
                : VideoProviderOutcomeAdapters.ToVideoJobError(error);

        // Per-job runtime state. Mutable LatestRecord lets the manager's
        // public methods see freshest state without a ledger round-trip;
        // ledger remains the durable source of truth. Model snapshot is
        // captured at submit time so cancel/poll/fetch in this job's
        // lifecycle never re-resolve through the registry.
        private sealed class RunningJob
        {
            public readonly object TransitionGate = new();
            public bool SubmissionDispatched, SubmissionSettled, SubmissionOutcomeUnknown;
            public VideoJobRecord LatestRecord;
            public readonly CancellationTokenSource Cts;
            public readonly ResolvedVideoModel Model;
            public IDisposable? MediaOwner;
            public JobProcessLease? Lease;
            public FalMediaSnapshot? ConfiguredMedia;
            public FalQuote? ConfiguredQuote;
            public FalSubmitConfirmation? ConfiguredConfirmation;
            public VideoExecutionBudget? ConfiguredBudget;

            public RunningJob(VideoJobRecord initial, CancellationTokenSource cts, ResolvedVideoModel model)
            {
                LatestRecord = initial;
                Cts = cts;
                Model = model;
            }
        }
    }
}
