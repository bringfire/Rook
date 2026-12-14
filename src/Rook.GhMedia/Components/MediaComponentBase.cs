using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    /// <summary>
    /// Shared base class for all Rook.GhMedia Grasshopper components:
    /// wires custom MediaComponentAttributes, recipe-hash caching, positional Freeze replay,
    /// GH Relay-aware upstream cascade execution, identity-safe cancellation,
    /// and safe UI-thread ExpireSolution / preview resolution.
    /// </summary>
    public abstract class MediaComponentBase : GH_Component, IRookExecutableNode, IMediaCanvasNode
    {
        private static readonly HashSet<string> AllowedViewerExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".png", ".jpg", ".jpeg", ".webp", ".mp4", ".mov", ".webm",
            };

        private static readonly HashSet<string> AllowedImageExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".png", ".jpg", ".jpeg", ".webp",
            };

        private readonly object _execLock = new();
        private readonly SemaphoreSlim _nodeExecutionGate = new(1, 1);
        private CascadeCancellationHandle? _ownedCascadeHandle;
        private CascadeCancellationHandle? _executingCascadeHandle;
        private readonly List<CascadeCancellationHandle> _attachedHandles = new();
        private Guid? _activeJobId;
        private bool _previousRunInput;
        private bool _runPinHighThisSolve;
        private bool _hasCompletedInitialSolve;
        private volatile bool _disposed;

        private bool _isFrozenByButton;
        private bool _isFrozenByPin;
        protected readonly List<MediaToken?> FrozenTokens = new();

        protected internal string? LastFailedSignature { get; private set; }
        protected internal string? LastErrorMessage { get; private set; }

        protected MediaComponentBase(string name, string nickname, string description, string subCategory = "Media")
            : base(name, nickname, description, "Rook", subCategory)
        {
        }

        internal Action? TestExpireSolutionHook { get; set; }
        internal Action<Action>? TestUiDispatcherOverride { get; set; }
        internal RecipeCacheStore? TestCacheStoreOverride { get; set; }
        internal IRookMediaClient? TestMediaClientOverride { get; set; }
        protected virtual IRookMediaClient MediaClient => TestMediaClientOverride ?? SharedMediaServices.Client;
        protected virtual RecipeCacheStore CacheStore => TestCacheStoreOverride ?? RecipeCacheStore.Shared;
        protected Action<Action> UiDispatcher => TestUiDispatcherOverride ?? (action => RhinoApp.InvokeOnUiThread(action));

        internal void RunTestSolvePass(IEnumerable<IGH_DataAccess> iterations)
        {
            BeforeSolveInstance();
            foreach (var da in iterations)
                SolveInstance(da);
            AfterSolveInstance();
        }

        public MediaNodeRuntimeState RuntimeState { get; } = new();
        public virtual bool SupportsRunAndFreeze => true;

        public Guid NodeId => InstanceGuid;
        public string DisplayName => NickName;
        public bool IsFrozen => _isFrozenByButton || _isFrozenByPin;
        public bool IsDisposed => _disposed;
        public virtual bool HasValidationError { get; protected set; }

        public virtual bool HasValidationErrorForOutputs(IReadOnlySet<string>? requiredOutputKeys)
        {
            if (!HasValidationError)
                return false;
            if (requiredOutputKeys == null)
                return true;
            if (requiredOutputKeys.Count == 0)
                return false;

            var pending = PendingOutputRecipeHashes;
            if (pending.Count == 0)
                return true;

            var pendingSet = pending as HashSet<string> ?? new HashSet<string>(pending, StringComparer.Ordinal);
            foreach (var key in requiredOutputKeys)
            {
                if (!pendingSet.Contains(key))
                    return true;
            }
            return false;
        }
        public virtual bool HasStaleOrUncachedWork { get; protected set; }
        public virtual int PendingUncachedItemCount { get; protected set; }
        public virtual decimal? EstimatedPendingCostUsd => RuntimeState.EstimatedCostUsd;
        public virtual int UnknownCostItemCount => 0;
        public virtual bool IsPaidGenerationNode => false;
        public virtual IReadOnlyCollection<string> PendingOutputRecipeHashes => Array.Empty<string>();
        protected virtual IReadOnlyCollection<string>? ConsumedUpstreamRecipeHashes => null;
        public virtual IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null)
            => ConsumedUpstreamRecipeHashes;
        public string? CaptureFailureSignature() => GetCurrentFailureSignature();

        public override void CreateAttributes()
        {
            m_attributes = new MediaComponentAttributes(this);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _disposed = true;
            CancelActiveExecution(cancelRemote: true, cancelAllAttached: true);
            RuntimeState.Dispose();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            // Only permanent Close disposes the component; Unloaded happens when switching GH tabs.
            if (context == GH_DocumentContext.Close)
            {
                _disposed = true;
                CancelActiveExecution(cancelRemote: true, cancelAllAttached: true);
            }
            base.DocumentContextChanged(document, context);
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetBoolean("RookMedia_IsFrozenButton", _isFrozenByButton);
            var safeFrozen = FrozenTokens.Select(StripTokenPathsKeepRoleKeys).ToList();
            writer.SetString("RookMedia_FrozenTokensJson", JsonSerializer.Serialize(safeFrozen));
            if (m_attributes is MediaComponentAttributes attrs)
            {
                writer.SetDouble("RookMedia_CardW", attrs.CardWidth);
                writer.SetDouble("RookMedia_CardH", attrs.CardHeight);
            }
            return base.Write(writer);
        }

        internal bool IsFrozenByButton => _isFrozenByButton;

        internal (bool IsFrozenButton, IReadOnlyList<MediaToken?> FrozenTokensSnapshot, float? CardW, float? CardH) CaptureBaseUpgradeState()
        {
            float? cardW = null;
            float? cardH = null;
            if (m_attributes is MediaComponentAttributes attrs)
            {
                cardW = attrs.CardWidth;
                cardH = attrs.CardHeight;
            }
            return (_isFrozenByButton, FrozenTokens.Select(StripTokenPathsKeepRoleKeys).ToList(), cardW, cardH);
        }

        internal void RestoreUpgradeBaseState(bool isFrozenButton, IReadOnlyList<MediaToken?> frozenTokens, float? cardW, float? cardH)
        {
            _isFrozenByButton = isFrozenButton;
            RuntimeState.IsFrozen = IsFrozen;
            FrozenTokens.Clear();
            foreach (var tok in frozenTokens)
                FrozenTokens.Add(StripTokenPathsKeepRoleKeys(tok));
            if (m_attributes is MediaComponentAttributes attrs)
            {
                if (cardW.HasValue && cardW.Value > 0) attrs.CardWidth = cardW.Value;
                if (cardH.HasValue && cardH.Value > 0) attrs.CardHeight = cardH.Value;
            }
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("RookMedia_IsFrozenButton"))
                _isFrozenByButton = reader.GetBoolean("RookMedia_IsFrozenButton");
            else if (reader.ItemExists("RookMedia_IsFrozen"))
                _isFrozenByButton = reader.GetBoolean("RookMedia_IsFrozen");

            RuntimeState.IsFrozen = IsFrozen;

            if (reader.ItemExists("RookMedia_FrozenTokensJson"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<MediaToken?>>(reader.GetString("RookMedia_FrozenTokensJson"));
                    FrozenTokens.Clear();
                    if (parsed != null)
                    {
                        foreach (var tok in parsed)
                            FrozenTokens.Add(StripTokenPathsKeepRoleKeys(tok));
                    }
                }
                catch
                {
                }
            }

            if (m_attributes is MediaComponentAttributes attrs)
            {
                if (reader.ItemExists("RookMedia_CardW"))
                    attrs.CardWidth = (float)reader.GetDouble("RookMedia_CardW");
                if (reader.ItemExists("RookMedia_CardH"))
                    attrs.CardHeight = (float)reader.GetDouble("RookMedia_CardH");
            }
            return base.Read(reader);
        }

        protected static MediaToken? StripTokenPathsKeepRoleKeys(MediaToken? token)
        {
            if (token == null) return null;
            Dictionary<string, string>? strippedRoles = null;
            if (token.RolePaths != null)
            {
                strippedRoles = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var k in token.RolePaths.Keys)
                    strippedRoles[k] = string.Empty;
            }
            bool redactSummary = (token.ArtifactId == null && string.Equals(token.ArtifactKind, "imported_video", StringComparison.OrdinalIgnoreCase))
                || (!token.IsMaterialized && string.IsNullOrWhiteSpace(token.ContentSha256) && !string.IsNullOrWhiteSpace(token.FilePath));

            return token with
            {
                FilePath = null,
                PreviewImagePath = null,
                RolePaths = strippedRoles,
                Summary = redactSummary ? null : token.Summary,
            };
        }

        protected void SetFrozenFromPin(bool pinFrozen)
        {
            _isFrozenByPin = pinFrozen;
            RuntimeState.IsFrozen = IsFrozen;
        }

        protected void RecordPositionalTokensForFreeze(IReadOnlyList<MediaToken?> positionalTokens)
        {
            if (IsFrozen) return;
            FrozenTokens.Clear();
            foreach (var t in positionalTokens)
            {
                FrozenTokens.Add(t is { IsMaterialized: true } ? t : null);
            }
        }

        protected void ResetRunPinCollection()
        {
            _runPinHighThisSolve = false;
        }

        protected void RecordRunPinInSolve(bool runInput)
        {
            _runPinHighThisSolve |= runInput;
        }

        protected void FinalizeRunPinAfterSolve()
        {
            bool risingEdge = _hasCompletedInitialSolve && _runPinHighThisSolve && !_previousRunInput;
            _previousRunInput = _runPinHighThisSolve;
            _runPinHighThisSolve = false;
            _hasCompletedInitialSolve = true;

            if (risingEdge)
            {
                if (HasValidationError)
                {
                    TryHandleRetryableRun();
                    return;
                }

                if (!IsFrozen)
                {
                    ClearNodeError();
                    OnDirectRunRequested();
                    TriggerCascadeAndExecute();
                }
            }
        }

        public IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies()
        {
            var deps = new List<IRookExecutableNode>();
            var seenNodes = new HashSet<Guid>();
            var visitedParams = new HashSet<Guid>();
            var queue = new Queue<IGH_Param>();

            foreach (var input in Params.Input)
                queue.Enqueue(input);

            while (queue.Count > 0)
            {
                var param = queue.Dequeue();
                foreach (var src in param.Sources)
                {
                    if (src == null || !visitedParams.Add(src.InstanceGuid))
                        continue;

                    var top = src.Attributes?.GetTopLevel?.DocObject;
                    if (top is IRookExecutableNode execNode && execNode.NodeId != NodeId)
                    {
                        if (execNode.SupportsRunAndFreeze)
                        {
                            if (seenNodes.Add(execNode.NodeId))
                                deps.Add(execNode);
                        }
                        else if (top is IGH_Component passthroughComp && passthroughComp.InstanceGuid != InstanceGuid)
                        {
                            // Walk through passthrough UI nodes (e.g., MediaPreview) to reach executable producers.
                            foreach (var compInput in passthroughComp.Params.Input)
                            {
                                if (compInput != null && visitedParams.Add(compInput.InstanceGuid))
                                    queue.Enqueue(compInput);
                            }
                        }
                    }
                    else if (top is IGH_Component upstreamComp && upstreamComp.InstanceGuid != InstanceGuid)
                    {
                        // Walk through ordinary GH components (e.g., List Item, Merge, Stream Filter) to upstream producers.
                        foreach (var compInput in upstreamComp.Params.Input)
                        {
                            if (compInput != null && visitedParams.Add(compInput.InstanceGuid))
                                queue.Enqueue(compInput);
                        }
                    }
                    else
                    {
                        queue.Enqueue(src);
                    }
                }
            }

            return UpstreamCascadePlanner.FilterDependenciesByConsumedHashes(deps, ConsumedUpstreamRecipeHashes);
        }

        public void AttachCascadeHandle(CascadeCancellationHandle handle)
        {
            lock (_execLock)
            {
                if (!_attachedHandles.Contains(handle))
                    _attachedHandles.Add(handle);
            }
        }

        public void DetachCascadeHandle(CascadeCancellationHandle handle)
        {
            lock (_execLock)
            {
                _attachedHandles.Remove(handle);
            }
        }

        protected virtual string CancellationStatus => "Cancelled";

        public void OnRunOrCancelClicked()
        {
            if (!SupportsRunAndFreeze) return;

            if (CancelActiveExecution(cancelRemote: true))
            {
                RuntimeState.Phase = MediaNodePhase.Stale;
                RuntimeState.StatusText = CancellationStatus;
                SafeExpireSolution();
                return;
            }

            if (HasValidationError)
            {
                TryHandleRetryableRun();
                return;
            }

            ClearNodeError();
            OnDirectRunRequested();
            TriggerCascadeAndExecute();
        }

        protected virtual bool TryHandleRetryableRun() => false;

        protected virtual void OnDirectRunRequested() { }

        protected void SetActiveJobId(Guid? jobId)
        {
            CascadeCancellationHandle? activeHandle;
            lock (_execLock)
            {
                _activeJobId = jobId;
                activeHandle = _executingCascadeHandle;
            }

            if (jobId is { } jid && jid != Guid.Empty)
            {
                bool alreadyCancelled = activeHandle?.SetActiveJobAndCheckCancelled(this, jid) == true || _disposed;
                if (alreadyCancelled)
                {
                    lock (_execLock)
                    {
                        if (_activeJobId == jid)
                            _activeJobId = null;
                    }
                    _ = Task.Run(async () =>
                    {
                        using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        try { await CancelRemoteJobByIdAsync(jid, cancelCts.Token).ConfigureAwait(false); }
                        catch { }
                    });
                    throw new OperationCanceledException("Job was cancelled during submission.");
                }
            }
            else
            {
                _ = activeHandle?.SetActiveJobAndCheckCancelled(this, null);
            }
        }

        public Guid? GetActiveJobIdSnapshot()
        {
            lock (_execLock)
            {
                return _activeJobId;
            }
        }

        public Task CancelRemoteJobByIdAsync(Guid jobId, CancellationToken ct)
            => jobId != Guid.Empty ? CancelServerJobAsync(jobId, ct) : Task.CompletedTask;

        protected virtual Task CancelServerJobAsync(Guid jobId, CancellationToken ct) => Task.CompletedTask;

        public virtual void OnFreezeToggled()
        {
            if (!SupportsRunAndFreeze) return;
            _isFrozenByButton = !_isFrozenByButton;
            RuntimeState.IsFrozen = IsFrozen;
            SafeExpireSolution();
        }

        public virtual void OnStudioHandOffRequested()
        {
            var token = RuntimeState.SelectedToken;
            try
            {
                RhinoApp.InvokeOnUiThread(() => RhinoApp.RunScript("_ShowRookVision", false));
            }
            catch
            {
            }

            if (token?.ArtifactId is { } artifactId && artifactId != Guid.Empty)
            {
                var requestedRole = token.Role;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var env = await MediaClient.GetArtifactAsync(artifactId, cts.Token).ConfigureAwait(false);
                        string? verifiedPath = null;
                        if (!string.IsNullOrWhiteSpace(requestedRole))
                            env.RolePaths.TryGetValue(requestedRole, out verifiedPath);
                        else
                            verifiedPath = env.FilePath;

                        if (!string.IsNullOrWhiteSpace(verifiedPath)
                            && File.Exists(verifiedPath)
                            && AllowedViewerExtensions.Contains(Path.GetExtension(verifiedPath)))
                        {
                            Process.Start(new ProcessStartInfo(verifiedPath) { UseShellExecute = true });
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        protected void TriggerCascadeAndExecute()
        {
            if (IsFrozen)
            {
                RuntimeState.Phase = MediaNodePhase.Frozen;
                RuntimeState.StatusText = "Frozen";
                SafeExpireSolution();
                return;
            }

            if (HasValidationError)
                return;

            CascadeCancellationHandle handle;
            lock (_execLock)
            {
                if (_ownedCascadeHandle != null || _attachedHandles.Count > 0)
                    return;
                handle = new CascadeCancellationHandle();
                _ownedCascadeHandle = handle;
            }

            CascadePlan plan;
            string? capturedFailureSig;
            try
            {
                plan = UpstreamCascadePlanner.BuildPlan(this);
                string? targetStepFailureSig = null;
                for (int i = plan.Steps.Count - 1; i >= 0; i--)
                {
                    if (plan.Steps[i].Node.NodeId == NodeId)
                    {
                        targetStepFailureSig = plan.Steps[i].FailureSignature;
                        break;
                    }
                }
                capturedFailureSig = targetStepFailureSig ?? GetCurrentFailureSignature();
            }
            catch (Exception ex)
            {
                lock (_execLock)
                {
                    _ownedCascadeHandle?.Dispose();
                    _ownedCascadeHandle = null;
                }
                SetNodeError(null, ShortError(ex.Message));
                SafeExpireSolution();
                return;
            }

            if (plan.Steps.Count == 0)
            {
                lock (_execLock)
                {
                    _ownedCascadeHandle?.Dispose();
                    _ownedCascadeHandle = null;
                }
                RuntimeState.Phase = HasValidationError ? MediaNodePhase.Error : MediaNodePhase.Cached;
                if (!HasValidationError) RuntimeState.StatusText = "Cached";
                SafeExpireSolution();
                return;
            }

            RuntimeState.Phase = MediaNodePhase.Queued;
            RuntimeState.StatusText = "Queued...";

            // Schedule with CancellationToken.None so immediate cancellation before start still runs finally cleanup.
            _ = Task.Run(async () =>
            {
                try
                {
                    await UpstreamCascadePlanner.ExecutePlanAsync(
                        plan,
                        confirmBatch: ConfirmLargeBatchOnUiThread,
                        cascadeHandle: handle,
                        ct: handle.Token).ConfigureAwait(false);

                    ClearNodeError();
                    SafeExpireSolution();
                }
                catch (OperationCanceledException)
                {
                    RuntimeState.Phase = MediaNodePhase.Stale;
                    RuntimeState.StatusText = CancellationStatus;
                    SafeExpireSolution();
                }
                catch (Exception ex)
                {
                    SetNodeError(capturedFailureSig, ShortError(ex.Message));
                    SafeExpireSolution();
                }
                finally
                {
                    lock (_execLock)
                    {
                        _ownedCascadeHandle?.Dispose();
                        _ownedCascadeHandle = null;
                    }
                }
            }, CancellationToken.None);
        }

        public virtual Func<CancellationToken, Task> CaptureExecutionSnapshot() => ExecuteNodeAsync;

        public virtual NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
            => new(
                CaptureExecutionSnapshot(),
                Math.Max(0, PendingUncachedItemCount),
                EstimatedPendingCostUsd is > 0m ? EstimatedPendingCostUsd.Value : 0m,
                Math.Max(0, UnknownCostItemCount),
                CaptureFailureSignature());

        public async Task ExecuteStepAsync(
            CascadeCancellationHandle? cascadeHandle,
            Func<CancellationToken, Task> executeSnapshotAsync,
            string? capturedFailureSignature,
            CancellationToken ct)
        {
            await _nodeExecutionGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed)
                    throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");

                lock (_execLock)
                {
                    _executingCascadeHandle = cascadeHandle;
                    _activeJobId = null;
                }
                cascadeHandle?.SetActiveStep(this);
                try
                {
                    await executeSnapshotAsync(ct).ConfigureAwait(false);
                    NotifyCascadeStepCompleted();
                }
                catch (OperationCanceledException)
                {
                    NotifyCascadeStepCancelled();
                    throw;
                }
                catch (Exception ex)
                {
                    NotifyCascadeStepFailed(capturedFailureSignature, ex.Message);
                    throw;
                }
            }
            finally
            {
                lock (_execLock)
                {
                    _activeJobId = null;
                    _executingCascadeHandle = null;
                }
                cascadeHandle?.SetActiveStep(null);
                _nodeExecutionGate.Release();
            }
        }

        public virtual void NotifyCascadeStepCompleted()
        {
            ClearNodeError();
            SafeExpireSolution();
        }

        public virtual void NotifyCascadeStepFailed(string? failureSignature, string errorMessage)
        {
            SetNodeError(failureSignature, ShortError(errorMessage));
            SafeExpireSolution();
        }

        public virtual void NotifyCascadeStepCancelled()
        {
            RuntimeState.Phase = MediaNodePhase.Stale;
            RuntimeState.StatusText = CancellationStatus;
            SafeExpireSolution();
        }

        protected virtual string? GetCurrentFailureSignature() => null;

        protected void SetNodeError(string? signature, string message)
        {
            LastFailedSignature = signature;
            LastErrorMessage = message;
            RuntimeState.Phase = MediaNodePhase.Error;
            RuntimeState.StatusText = message;
        }

        protected void ClearNodeError()
        {
            LastFailedSignature = null;
            LastErrorMessage = null;
        }

        private bool ConfirmLargeBatchOnUiThread(CascadePlan plan)
        {
            bool approved = false;
            var done = new ManualResetEventSlim(false);
            RhinoApp.InvokeOnUiThread(() =>
            {
                try
                {
                    var costParts = new List<string>();
                    if (plan.TotalEstimatedCostUsd > 0m)
                        costParts.Add($"~${plan.TotalEstimatedCostUsd:0.00}");
                    if (plan.TotalUnknownCostItems > 0)
                        costParts.Add($"{plan.TotalUnknownCostItems} unestimated item(s)");

                    var costSummary = costParts.Count > 0
                        ? $" (estimated {string.Join(" + ", costParts)})"
                        : string.Empty;

                    var res = Eto.Forms.MessageBox.Show(
                        $"Execute {plan.TotalUncachedItems} uncached Rook media items across {plan.Steps.Count} node(s){costSummary}?",
                        "Rook Media Batch Guard",
                        Eto.Forms.MessageBoxButtons.YesNo,
                        Eto.Forms.MessageBoxType.Question);
                    approved = res == Eto.Forms.DialogResult.Yes;
                }
                catch
                {
                    approved = false;
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait();
            return approved;
        }

        public abstract Task ExecuteNodeAsync(CancellationToken ct);

        protected virtual (int MaxBytes, int MaxEdge)? StrictPreviewHeaderLimits => null;

        protected void UpdatePreviewFromTokens(IReadOnlyList<MediaToken> tokens)
        {
            RuntimeState.OutputTokens = tokens;
            RefreshSelectedThumbnailForUi();
        }

        protected void RefreshSelectedThumbnailForUi()
        {
            var selected = RuntimeState.SelectedToken;
            if (selected == null)
            {
                ClearThumbnail();
                return;
            }

            var previewIdentity = $"{selected.RecipeHash}|{selected.ArtifactId:D}";
            var limits = StrictPreviewHeaderLimits;

            if (!string.IsNullOrWhiteSpace(selected.PreviewImagePath))
            {
                RuntimeState.EnsureThumbnailLoadedAsync(
                    selected.PreviewImagePath,
                    UiDispatcher,
                    () =>
                    {
                        if (!_disposed)
                            OnDisplayExpired(false);
                    },
                    contentIdentity: previewIdentity,
                    strictMaxBytes: limits?.MaxBytes,
                    strictMaxHeaderEdge: limits?.MaxEdge);
                return;
            }

            if (selected.ArtifactId is { } artifactId && artifactId != Guid.Empty)
            {
                var targetRole = selected.Kind == MediaKind.Video
                    ? "poster"
                    : (string.IsNullOrWhiteSpace(selected.Role) ? "image" : selected.Role);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var env = await MediaClient.GetArtifactAsync(artifactId, cts.Token).ConfigureAwait(false);
                        if (_disposed || RuntimeState.SelectedToken?.ArtifactId != artifactId)
                            return;

                        string? resolvedPath = null;
                        if (env.RolePaths.TryGetValue(targetRole, out var rp))
                            resolvedPath = rp;
                        else if (selected.Kind == MediaKind.Video && env.RolePaths.TryGetValue("start_frame", out var sf))
                            resolvedPath = sf;
                        else if (selected.Kind != MediaKind.Video)
                            resolvedPath = env.FilePath;

                        if (!string.IsNullOrWhiteSpace(resolvedPath)
                            && AllowedImageExtensions.Contains(Path.GetExtension(resolvedPath)))
                        {
                            RuntimeState.EnsureThumbnailLoadedAsync(
                                resolvedPath,
                                UiDispatcher,
                                () =>
                                {
                                    if (!_disposed)
                                        OnDisplayExpired(false);
                                },
                                contentIdentity: previewIdentity,
                                strictMaxBytes: limits?.MaxBytes,
                                strictMaxHeaderEdge: limits?.MaxEdge);
                        }
                        else
                        {
                            ClearThumbnail();
                        }
                    }
                    catch
                    {
                    }
                });
                return;
            }

            // Planned/unmaterialized token (e.g. after editing prompt): clear any stale prior bitmap immediately.
            ClearThumbnail();
        }

        private void ClearThumbnail()
        {
            RuntimeState.EnsureThumbnailLoadedAsync(
                null,
                UiDispatcher,
                () =>
                {
                    if (!_disposed)
                        OnDisplayExpired(false);
                });
        }

        protected void SafeExpireSolution()
        {
            if (_disposed) return;
            if (TestExpireSolutionHook != null)
            {
                TestExpireSolutionHook();
                return;
            }

            try
            {
                RhinoApp.InvokeOnUiThread(() =>
                {
                    if (_disposed || OnPingDocument() == null)
                        return;
                    ExpireSolution(true);
                });
            }
            catch
            {
            }
        }

        protected void DispatchOnUiThreadOrInline(Action action)
        {
            if (action == null || _disposed) return;
            try
            {
                if (OnPingDocument() != null)
                {
                    RhinoApp.InvokeOnUiThread(() =>
                    {
                        if (!_disposed && OnPingDocument() != null)
                            action();
                    });
                    return;
                }
            }
            catch
            {
            }

            if (!_disposed)
                action();
        }

        private bool CancelActiveExecution(bool cancelRemote, bool cancelAllAttached = false)
        {
            CascadeCancellationHandle? owned;
            CascadeCancellationHandle? executing;
            CascadeCancellationHandle[] attached;
            Guid? directJobId;
            lock (_execLock)
            {
                owned = _ownedCascadeHandle;
                executing = _executingCascadeHandle;
                attached = cancelAllAttached ? _attachedHandles.ToArray() : Array.Empty<CascadeCancellationHandle>();
                directJobId = _activeJobId;
            }

            if (owned == null && executing == null && attached.Length == 0 && directJobId == null)
                return false;

            var remoteTargets = new List<(IRookExecutableNode Node, Guid JobId)>();
            if (owned == null && executing == null && attached.Length == 0 && directJobId is { } dj && dj != Guid.Empty)
                remoteTargets.Add((this, dj));

            if (owned != null)
            {
                var (node, jid) = owned.CancelAndSnapshot();
                if (node != null && jid is { } oj && oj != Guid.Empty)
                    remoteTargets.Add((node, oj));
            }

            if (executing != null && !ReferenceEquals(executing, owned))
            {
                var (node, jid) = executing.CancelAndSnapshot();
                if (node != null && jid is { } ej && ej != Guid.Empty)
                    remoteTargets.Add((node, ej));
            }

            foreach (var h in attached)
            {
                if (ReferenceEquals(h, owned) || ReferenceEquals(h, executing))
                    continue;
                var (node, jid) = h.CancelAndSnapshot();
                if (node != null && jid is { } aj && aj != Guid.Empty)
                    remoteTargets.Add((node, aj));
            }

            if (cancelRemote && remoteTargets.Count > 0)
            {
                var dedup = remoteTargets.GroupBy(x => x.JobId).Select(g => g.First()).ToList();
                _ = Task.Run(async () =>
                {
                    using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    foreach (var (node, jid) in dedup)
                    {
                        try { await node.CancelRemoteJobByIdAsync(jid, cancelCts.Token).ConfigureAwait(false); }
                        catch { }
                    }
                });
            }

            return true;
        }

        public virtual void OnPageChanged(int clampedPage)
        {
            RefreshSelectedThumbnailForUi();
        }

        protected static (Guid? ArtifactId, string RolePart, bool IsMaterialized) ComputeCanonicalParentPart(
            MediaToken? tok,
            RecipeCacheStore cache)
        {
            if (tok == null)
                return (null, "null", true);

            var baseRole = string.IsNullOrWhiteSpace(tok.Role) ? "image" : tok.Role;
            if (tok.ArtifactId is { } explicitId && explicitId != Guid.Empty)
                return (explicitId, baseRole, true);

            if (cache.TryGet(tok.GetPlannedCacheLookupKey(), out var cached) && cached != null)
            {
                if (cached.Token.ArtifactId is { } cachedId && cachedId != Guid.Empty)
                    return (cachedId, baseRole, true);

                if (!string.IsNullOrWhiteSpace(cached.Token.ContentSha256))
                    return (null, $"{baseRole}|sha256:{cached.Token.ContentSha256}", true);
            }

            if (!string.IsNullOrWhiteSpace(tok.ContentSha256))
                return (null, $"{baseRole}|sha256:{tok.ContentSha256}", true);

            return (null, $"{baseRole}|planned:{tok.ExpectedCacheKey ?? tok.RecipeHash}", false);
        }

        protected (string ParentSignature, bool AllMaterialized) ResolveInputParentSignature(IEnumerable<MediaToken?> tokens)
        {
            var parts = new List<(Guid? ArtifactId, string? Role)>();
            bool allMaterialized = true;
            foreach (var tok in tokens)
            {
                var (effectiveId, partRole, isMat) = ComputeCanonicalParentPart(tok, CacheStore);
                if (!isMat)
                    allMaterialized = false;
                parts.Add((effectiveId, partRole));
            }
            return (RecipeHasher.ComputeParentSignature(parts), allMaterialized);
        }

        protected bool TryGetValidatedCachedEntry(
            string plannedRecipeHash,
            string materializedCacheKey,
            string expectedParentSig,
            bool allowLegacyUnparentedHit,
            out CachedMediaEntry? entry,
            string? legacyV1RecipeHash = null)
        {
            if (CacheStore.TryGet(materializedCacheKey, out entry) && entry != null)
                return true;

            if (CacheStore.TryGet(plannedRecipeHash, out entry) && entry != null)
            {
                if (string.Equals(entry.ParentSignature, expectedParentSig, StringComparison.Ordinal))
                    return true;
                if (allowLegacyUnparentedHit && string.IsNullOrEmpty(entry.ParentSignature))
                    return true;
            }

            if (allowLegacyUnparentedHit
                && !string.IsNullOrWhiteSpace(legacyV1RecipeHash)
                && CacheStore.TryGet(legacyV1RecipeHash!, out var legacyEntry)
                && legacyEntry != null
                && string.IsNullOrEmpty(legacyEntry.ParentSignature)
                && legacyEntry.Token.IsMaterialized)
            {
                var migratedToken = legacyEntry.Token with
                {
                    RecipeHash = plannedRecipeHash,
                    ExpectedCacheKey = null,
                };
                CacheStore.Put(materializedCacheKey, migratedToken, expectedParentSig);
                CacheStore.Put(plannedRecipeHash, migratedToken, expectedParentSig);
                CacheStore.TryGet(materializedCacheKey, out entry);
                entry ??= new CachedMediaEntry(materializedCacheKey, migratedToken, DateTimeOffset.UtcNow, expectedParentSig);
                return true;
            }

            entry = null;
            return false;
        }

        protected static string ShortError(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return "Failed";
            var oneLine = msg.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return oneLine.Length > 48 ? oneLine[..45] + "..." : oneLine;
        }

        protected static bool TryExtractMediaToken(IGH_Goo? goo, out MediaToken? token)
        {
            token = null;
            if (goo is MediaTokenGoo mtg && mtg.Value != null)
            {
                token = mtg.Value;
                return true;
            }
            if (goo != null && goo.CastTo(out MediaToken direct))
            {
                token = direct;
                return true;
            }
            return false;
        }
    }

    internal static class SharedMediaServices
    {
        private static readonly Lazy<RookMediaHttpClient> _client =
            new(() => new RookMediaHttpClient());

        public static IRookMediaClient Client => _client.Value;
    }
}
