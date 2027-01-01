using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.UI.Chat
{
    public sealed class ConversationCloseRequest
    {
        public ConversationCloseRequest(Uri baseUri, string conversationId, string? sessionNonce)
        {
            BaseUri = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
            ConversationId = string.IsNullOrWhiteSpace(conversationId)
                ? throw new ArgumentException("Conversation ID is required.", nameof(conversationId))
                : conversationId;
            SessionNonce = sessionNonce;
        }

        public Uri BaseUri { get; }
        public string ConversationId { get; }
        public string? SessionNonce { get; }
    }

    /// <summary>
    /// Service-lifetime owner for bounded conversation-close delivery. A tab may
    /// disappear without cancelling the close request it already enqueued.
    /// </summary>
    public sealed class ConversationCloseCoordinator : IDisposable
    {
        private static readonly Lazy<ConversationCloseCoordinator> LazyInstance =
            new(() => new ConversationCloseCoordinator(DefaultCloseAsync));

        internal static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(45);
        private readonly object _gate = new();
        private readonly Dictionary<string, PendingClose> _pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<bool> _disposal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<Uri, string, string?, CancellationToken, Task> _closeAsync;
        private bool _disposed;

        private ConversationCloseCoordinator(
            Func<Uri, string, string?, CancellationToken, Task> closeAsync)
        {
            _closeAsync = closeAsync;
        }

        public static ConversationCloseCoordinator Instance => LazyInstance.Value;

        internal static ConversationCloseCoordinator ForTests(
            Func<Uri, string, string?, CancellationToken, Task> closeAsync)
            => new(closeAsync);

        public void Enqueue(ConversationCloseRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            lock (_gate)
            {
                if (_disposed) return;
                // One close is enough, unless the earlier one was queued while a tab was opening the
                // conversation: it can have reached the service before that tab opened it.
                if (_pending.TryGetValue(request.ConversationId, out var earlier) && !earlier.QueuedWhileReserved) return;
                var close = new PendingClose(_reservations.ContainsKey(request.ConversationId));
                close.Delivery = Task.Run(() => DeliverAsync(request, close, earlier?.Delivery));
                _pending[request.ConversationId] = close;
            }
        }

        /// <summary>
        /// Waits until no other tab is opening the conversation and no close of it is pending, then
        /// keeps others from opening it until the result is disposed. The close of a tab that opened
        /// under a reservation is therefore never taken for a duplicate of an earlier tab's close.
        /// </summary>
        internal async Task<IDisposable> ReserveAsync(string conversationId)
        {
            while (true)
            {
                Task blocker;
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(ConversationCloseCoordinator));
                    if (_reservations.TryGetValue(conversationId, out var held)) blocker = held.Released;
                    else if (_pending.TryGetValue(conversationId, out var close)) blocker = close.Delivery;
                    else
                    {
                        var reservation = new Reservation(this, conversationId);
                        _reservations.Add(conversationId, reservation);
                        return reservation;
                    }
                }
                await Task.WhenAny(blocker, _disposal.Task).ConfigureAwait(false);
            }
        }

        public async Task<bool> DrainAsync(TimeSpan deadline)
        {
            Task[] snapshot;
            lock (_gate) snapshot = _pending.Values.Select(close => close.Delivery).ToArray();
            if (snapshot.Length == 0) return true;
            var all = Task.WhenAll(snapshot);
            var timeout = Task.Delay(deadline);
            return ReferenceEquals(await Task.WhenAny(all, timeout).ConfigureAwait(false), all);
        }

        private async Task DeliverAsync(ConversationCloseRequest request, PendingClose close, Task? earlier)
        {
            if (earlier != null) await earlier.ConfigureAwait(false);
            try
            {
                using var cts = new CancellationTokenSource(CloseDeadline);
                await _closeAsync(request.BaseUri, request.ConversationId, request.SessionNonce, cts.Token);
            }
            catch
            {
                // The service reports clean versus unclean closure. Tab disposal has
                // no retry authority and cannot turn a failed close into success.
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_pending[request.ConversationId], close)) _pending.Remove(request.ConversationId);
                }
            }
        }

        private static async Task DefaultCloseAsync(
            Uri baseUri,
            string conversationId,
            string? sessionNonce,
            CancellationToken ct)
        {
            using var client = new AgentChatClient();
            client.SetSessionNonce(sessionNonce);
            await client.CloseAsync(baseUri, conversationId, ct);
        }

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            _disposal.TrySetResult(true);
        }

        private sealed class PendingClose
        {
            public PendingClose(bool queuedWhileReserved) => QueuedWhileReserved = queuedWhileReserved;
            public bool QueuedWhileReserved { get; }
            public Task Delivery { get; set; } = Task.CompletedTask;
        }

        private sealed class Reservation : IDisposable
        {
            private readonly ConversationCloseCoordinator _owner;
            private readonly string _conversationId;
            private readonly TaskCompletionSource<bool> _released =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Reservation(ConversationCloseCoordinator owner, string conversationId)
            {
                _owner = owner;
                _conversationId = conversationId;
            }

            public Task Released => _released.Task;

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    if (_released.Task.IsCompleted) return;
                    _owner._reservations.Remove(_conversationId);
                    _released.SetResult(true);
                }
            }
        }
    }
}
