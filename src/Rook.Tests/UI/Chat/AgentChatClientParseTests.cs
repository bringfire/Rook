using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Rook.UI.Chat;
using Rook.UI.Web;
using Xunit;

namespace Rook.Tests.UI.Chat
{
    [Xunit.Collection(Rook.Tests.UI.EtoUiCollection.Name)]
    public sealed class AgentChatClientParseTests
    {
        private static readonly Uri BaseUri = new("http://127.0.0.1:8765");

        [Theory]
        [InlineData("C:\\work")]
        [InlineData(null)]
        public async Task Reopen_sends_only_the_document_of_the_panel(string? savedDirectory)
        {
            var handler = RecordingHandler.Json("{\"conversationId\":\"c1\",\"durable\":true,\"targetAvailable\":true}");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            await client.ReopenAsync("c1", PanelDocumentFixture(savedDirectory), CancellationToken.None);

            Assert.Equal(HttpMethod.Post, handler.LastMethod);
            Assert.Equal("/agent/chat/conversations/c1/reopen", handler.LastPath);
            using var payload = JsonDocument.Parse(handler.LastBody!);
            var root = payload.RootElement;
            Assert.Equal(4, CountProperties(root));
            Assert.Equal("11111111-1111-1111-1111-111111111111", root.GetProperty("hostGenerationId").GetString());
            Assert.Equal(41u, root.GetProperty("documentSerialNumber").GetUInt32());
            Assert.Equal(123, root.GetProperty("routeProcessId").GetInt32());
            Assert.Equal(savedDirectory, root.GetProperty("savedDocumentDirectory").GetString());
            foreach (var key in new[] { "model", "reasoning", "profile" })
                Assert.DoesNotContain(key, handler.LastBody!, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(",\"documentChanged\":true", true)]
        [InlineData(",\"documentChanged\":false", false)]
        [InlineData("", false)]
        public async Task Reopen_reports_whether_the_document_changed(string field, bool expected)
        {
            var handler = RecordingHandler.Json(
                "{\"conversationId\":\"c1\",\"durable\":true,\"targetAvailable\":true" + field + "}");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var view = await client.ReopenAsync("c1", PanelDocumentFixture(), CancellationToken.None);

            Assert.Equal(expected, view.DocumentChanged);
        }

        [Fact]
        public void Reopened_message_names_the_document_only_when_it_changed()
        {
            Assert.Equal("Conversation reopened.", AgentChatTab.ReopenedMessage(false, "part.3dm"));
            Assert.Equal(
                "This conversation was last used in another document, or before this one was closed and reopened. It now works on 'part.3dm'. " +
                "If it has an unfinished goal, your next message continues that goal here. To drop the goal, send /goal clear first.",
                AgentChatTab.ReopenedMessage(true, "part.3dm"));
        }

        [Fact]
        public async Task Create_sends_only_the_approved_creation_contract()
        {
            var handler = RecordingHandler.Json("{\"conversationId\":\"c1\",\"durable\":false,\"targetAvailable\":true}", HttpStatusCode.Created);
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var request = new CreateConversationRequest
            {
                HostGenerationId = "11111111-1111-1111-1111-111111111111",
                DocumentSerialNumber = 41,
                RouteProcessId = 123,
                SavedDocumentDirectory = "C:\\work",
                Model = "anthropic/claude-sonnet-4-6",
                Reasoning = "high",
            };

            var view = await client.CreateAsync(request, CancellationToken.None);

            Assert.Equal("c1", view.ConversationId);
            Assert.False(view.Durable);
            Assert.Equal("/agent/chat/conversations", handler.LastPath);
            using var payload = JsonDocument.Parse(handler.LastBody!);
            var root = payload.RootElement;
            Assert.Equal(7, CountProperties(root));
            Assert.Equal("full", root.GetProperty("profile").GetString());
            Assert.Equal(request.HostGenerationId, root.GetProperty("hostGenerationId").GetString());
            Assert.Equal(41u, root.GetProperty("documentSerialNumber").GetUInt32());
            Assert.Equal(123, root.GetProperty("routeProcessId").GetInt32());
            Assert.Equal("C:\\work", root.GetProperty("savedDocumentDirectory").GetString());
            Assert.Equal(request.Model, root.GetProperty("model").GetString());
            Assert.Equal("high", root.GetProperty("reasoning").GetString());
        }

        [Fact]
        public async Task Reopen_history_is_presentation_only_and_keeps_image_metadata()
        {
            var json = "{\"available\":true,\"earlierHistoryOmitted\":true," +
                       "\"message\":\"Earlier presentation history was omitted. Prime retains the authoritative conversation state.\"," +
                       "\"turns\":[{\"sequence\":2,\"userText\":\"look\",\"assistantText\":\"seen\"," +
                       "\"stopReason\":\"end_turn\",\"images\":[{\"fileName\":\"paste.png\",\"mimeType\":\"image/png\"," +
                       "\"width\":1,\"height\":1,\"binaryBytes\":68," +
                       "\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"," +
                       "\"previewAvailable\":false}]}]}";
            var handler = RecordingHandler.Json(json);
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var history = await client.GetHistoryAsync("c1", CancellationToken.None);

            Assert.True(history.Available);
            Assert.True(history.EarlierHistoryOmitted);
            Assert.Single(history.Turns);
            Assert.Equal("look", history.Turns[0].UserText);
            Assert.Single(history.Turns[0].Images);
            var image = history.Turns[0].Images[0];
            Assert.Equal("paste.png", image.FileName);
            Assert.Equal("image/png", image.MimeType);
            Assert.Equal(1, image.Width);
            Assert.Equal(1, image.Height);
            Assert.Equal(68, image.BinaryByteCount);
            Assert.Equal(new string('a', 64), image.Sha256);
            Assert.Null(image.Base64Data);
        }

        [Theory]
        [InlineData("settled", "end_turn")]
        [InlineData("cancelled", "cancelled")]
        [InlineData("incomplete", "max_tokens")]
        [InlineData("incomplete", "max_turn_requests")]
        [InlineData("refused", "refusal")]
        public async Task Prompt_parser_preserves_every_closed_terminal_outcome(string outcome, string stopReason)
        {
            var rows = "{\"type\":\"text_delta\",\"sourceOrdinal\":1,\"messageId\":\"m1\",\"text\":\"hi\"}\n" +
                       "{\"type\":\"terminal\",\"outcome\":\"" + outcome +
                       "\",\"stopReason\":\"" + stopReason +
                       "\",\"presentationOutcome\":\"stream_failed\",\"cachePublished\":true}\n";
            var handler = RecordingHandler.Ndjson(rows);
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            await client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None);

            Assert.Equal(2, events.Count);
            Assert.Equal("hi", events[0].Text);
            Assert.Equal(outcome, events[1].Outcome);
            Assert.Equal("stream_failed", events[1].PresentationOutcome);
            Assert.True(events[1].CachePublished);
        }

        [Fact]
        public async Task Prompt_parser_accepts_the_closed_transport_error_terminal()
        {
            var handler = RecordingHandler.Ndjson(
                "{\"type\":\"terminal\",\"outcome\":\"error\",\"errorCode\":\"protocol_failed\"}\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            await client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None);

            var terminal = Assert.Single(events);
            Assert.Equal("error", terminal.Outcome);
            Assert.Equal("protocol_failed", terminal.ErrorCode);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("end_turn")]
        public async Task Prompt_parser_accepts_the_closed_product_error_terminal(string? stopReason)
        {
            var encodedStopReason = stopReason == null ? "null" : "\"" + stopReason + "\"";
            var handler = RecordingHandler.Ndjson(
                "{\"type\":\"terminal\",\"outcome\":\"error\",\"stopReason\":" + encodedStopReason +
                ",\"presentationOutcome\":\"delivered\",\"cachePublished\":false}\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            await client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None);

            var terminal = Assert.Single(events);
            Assert.Equal("error", terminal.Outcome);
            Assert.Equal(stopReason, terminal.StopReason);
        }

        [Theory]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"mystery\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"mystery\",\"cachePublished\":true}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"cancelled\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":null,\"stopReason\":null,\"presentationOutcome\":\"delivered\",\"cachePublished\":true}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"error\",\"stopReason\":\"provider_error\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\"}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"error\",\"errorCode\":\"protocol_failed\",\"cachePublished\":false}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"error\",\"errorCode\":\"\"}")]
        [InlineData("{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true,\"extra\":1}")]
        public async Task Prompt_parser_rejects_terminal_rows_outside_the_closed_schema(string terminalRow)
        {
            var handler = RecordingHandler.Ndjson(terminalRow + "\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), _ => { }, CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
        }

        [Fact]
        public async Task Prompt_parser_keeps_tool_cards_as_presentation_only()
        {
            var rows = "{\"type\":\"tool_update\",\"sourceOrdinal\":7,\"kind\":\"tool_call_update\"," +
                       "\"messageId\":\"t1\",\"text\":\"Inspect\",\"payload\":{\"status\":\"completed\"}}\n" +
                       "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n";
            var handler = RecordingHandler.Ndjson(rows);
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            await client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None);

            Assert.Equal("tool_update", events[0].Type);
            Assert.Equal("tool_call_update", events[0].Kind);
            Assert.Equal("completed", events[0].Payload!.Value.GetProperty("status").GetString());
            Assert.False(events[0].CertifiesMutation);
        }

        [Fact]
        public async Task Prompt_sends_the_closed_text_and_image_wire_shape()
        {
            var handler = RecordingHandler.Ndjson(
                "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            await client.PromptAsync(
                "c1",
                "inspect",
                new[] { new ChatImageInput("paste.png", "image/png", "AQID") },
                _ => { },
                CancellationToken.None);

            using var body = JsonDocument.Parse(handler.LastBody!);
            Assert.Equal(2, CountProperties(body.RootElement));
            Assert.Equal("inspect", body.RootElement.GetProperty("text").GetString());
            var image = body.RootElement.GetProperty("images")[0];
            Assert.Equal(3, CountProperties(image));
            Assert.Equal("paste.png", image.GetProperty("fileName").GetString());
            Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
            Assert.Equal("AQID", image.GetProperty("base64Data").GetString());
        }

        [Fact]
        public async Task Slice_C_panel_prompt_owner_preserves_frozen_authenticated_image_wire()
        {
            var root = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !System.IO.File.Exists(System.IO.Path.Combine(root.FullName,
                "scripts", "qualification", "fixtures", "slice-c-http-request.json"))) root = root.Parent;
            Assert.NotNull(root);
            using var fixture = JsonDocument.Parse(System.IO.File.ReadAllBytes(System.IO.Path.Combine(root!.FullName,
                "scripts", "qualification", "fixtures", "slice-c-http-request.json")));
            var input = fixture.RootElement;
            var image = input.GetProperty("images")[0];
            var handler = RecordingHandler.Ndjson(
                "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            client.SetSessionNonce("slice-c-fixture-nonce");
            await AgentChatTab.RunOwnedPromptAsync(client, BaseUri, "cccccccccccc4ccc8ccccccccccccccc",
                input.GetProperty("text").GetString()!,
                new[] { new ChatImageInput(image.GetProperty("fileName").GetString()!,
                    image.GetProperty("mimeType").GetString()!, image.GetProperty("base64Data").GetString()!) },
                _ => { }, CancellationToken.None);
            Assert.Equal("slice-c-fixture-nonce", handler.LastNonce);
            Assert.Equal("/agent/chat/conversations/cccccccccccc4ccc8ccccccccccccccc/prompt", handler.LastPath);
            Assert.Single(handler.Requests);
            using var actual = JsonDocument.Parse(handler.LastBody!);
            Assert.Equal(2, CountProperties(actual.RootElement));
            Assert.Equal(input.GetProperty("text").GetString(), actual.RootElement.GetProperty("text").GetString());
            Assert.Equal(1, actual.RootElement.GetProperty("images").GetArrayLength());
            var sent = actual.RootElement.GetProperty("images")[0];
            Assert.Equal(3, CountProperties(sent));
            foreach (var key in new[] { "fileName", "mimeType", "base64Data" })
                Assert.Equal(image.GetProperty(key).GetString(), sent.GetProperty(key).GetString());
        }

        [Fact]
        public async Task Error_body_is_bounded_and_classified()
        {
            var body = "{\"error\":{\"code\":\"target_unavailable\",\"message\":\"" +
                       new string('x', 40_000) + "\"}}";
            var handler = RecordingHandler.Json(body, HttpStatusCode.Conflict);
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => client.ReopenAsync("c1", PanelDocumentFixture(), CancellationToken.None));

            Assert.Equal("target_unavailable", error.Code);
            Assert.True(Encoding.UTF8.GetByteCount(error.Message) <= AgentChatClient.MaxErrorMessageUtf8Bytes);
        }

        [Fact]
        public async Task Prompt_parser_rejects_a_malformed_intermediate_row()
        {
            var rows = "{\"type\":\"text_delta\",\"sourceOrdinal\":1,\"text\":\"kept\"}\n" +
                       "{not-json}\n" +
                       "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n";
            var handler = RecordingHandler.Ndjson(rows);
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
            Assert.Single(events);
            Assert.Equal("kept", events[0].Text);
        }

        [Fact]
        public async Task Agent_tab_prompt_owner_requests_cancel_once_when_stream_is_invalid()
        {
            var handler = RecordingHandler.Sequence(
                RecordingHandler.NdjsonResponse("{not-json}\n"),
                RecordingHandler.Response("{\"accepted\":true}"));
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => AgentChatTab.RunOwnedPromptAsync(
                    client,
                    BaseUri,
                    "c1",
                    "hello",
                    Array.Empty<ChatImageInput>(),
                    _ => { },
                    CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
            Assert.Equal(2, handler.Requests.Count);
            Assert.StartsWith("POST /agent/chat/conversations/c1/prompt ", handler.Requests[0]);
            Assert.Equal("POST /agent/chat/conversations/c1/cancel {}", handler.Requests[1]);
        }

        [Fact]
        public async Task Agent_tab_prompt_owner_cancels_after_malformed_utf8_stream_bytes()
        {
            var handler = RecordingHandler.Sequence(
                RecordingHandler.NdjsonBytesResponse(0xc3, 0x28, 0x0a),
                RecordingHandler.Response("{\"accepted\":true}"));
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => AgentChatTab.RunOwnedPromptAsync(
                    client,
                    BaseUri,
                    "c1",
                    "hello",
                    Array.Empty<ChatImageInput>(),
                    _ => { },
                    CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal("POST /agent/chat/conversations/c1/cancel {}", handler.Requests[1]);
        }

        [Fact]
        public async Task Invalid_stream_cancel_deadline_preserves_the_original_stream_error()
        {
            var handler = new SlowCancelHandler();
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var elapsed = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => AgentChatTab.RunOwnedPromptAsync(
                    client,
                    BaseUri,
                    "c1",
                    "hello",
                    Array.Empty<ChatImageInput>(),
                    _ => { },
                    CancellationToken.None));

            elapsed.Stop();
            Assert.Equal("invalid_stream", error.Code);
            Assert.Equal(2, handler.RequestCount);
            Assert.True(handler.CancelRequestWasCancelled);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2.5), $"Cancellation took {elapsed.Elapsed}.");
        }

        [Fact]
        public async Task Reopen_rejects_a_different_returned_conversation_identity()
        {
            var handler = RecordingHandler.Json(
                "{\"conversationId\":\"different\",\"durable\":true,\"targetAvailable\":true}");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<ReopenIdentityMismatchException>(
                () => client.ReopenAsync("authoritative", PanelDocumentFixture(), CancellationToken.None));

            Assert.Equal("invalid_response", error.Code);
        }

        [Fact]
        public async Task Prompt_parser_requires_exactly_one_terminal_row()
        {
            var handler = RecordingHandler.Ndjson(
                "{\"type\":\"text_delta\",\"sourceOrdinal\":1,\"text\":\"partial\"}\n");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), _ => { }, CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
        }

        [Fact]
        public async Task Prompt_parser_rejects_rows_after_terminal_settlement()
        {
            var rows = "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n" +
                       "{\"type\":\"text_delta\",\"sourceOrdinal\":2,\"text\":\"late\"}\n";
            var handler = RecordingHandler.Ndjson(rows);
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var events = new List<ChatEvent>();

            var error = await Assert.ThrowsAsync<AgentChatHttpException>(
                () => client.PromptAsync("c1", "hello", Array.Empty<ChatImageInput>(), events.Add, CancellationToken.None));

            Assert.Equal("invalid_stream", error.Code);
            Assert.Empty(events);
        }

        [Fact]
        public async Task Cancel_close_and_delete_use_closed_routes_and_empty_bodies()
        {
            var handler = RecordingHandler.Sequence(
                RecordingHandler.Response("{\"accepted\":true}"),
                RecordingHandler.Response("{\"outcome\":\"clean\",\"childExitObserved\":true}"),
                RecordingHandler.Response("{\"associationRemoved\":true,\"artifactsRemoved\":false}"));
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            Assert.True((await client.CancelAsync("c1", CancellationToken.None)).Accepted);
            Assert.Equal("clean", (await client.CloseAsync("c1", CancellationToken.None)).Outcome);
            Assert.True((await client.DeleteAsync("c1", CancellationToken.None)).AssociationRemoved);

            Assert.Equal(new[]
            {
                "POST /agent/chat/conversations/c1/cancel {}",
                "POST /agent/chat/conversations/c1/close {}",
                "DELETE /agent/chat/conversations/c1 "
            }, handler.Requests);
        }

        [Fact]
        public async Task Closing_during_create_defers_client_disposal_until_identity_can_be_handed_off()
        {
            var handler = new DelayedResponseHandler(
                "{\"conversationId\":\"created-after-close\",\"durable\":false,\"targetAvailable\":true}");
            using var client = AgentChatClient.ForTests(handler, BaseUri);
            var custody = new InitializationRequestCustody();
            Assert.True(custody.TryBegin());
            var create = client.CreateAsync(new CreateConversationRequest
            {
                HostGenerationId = "11111111-1111-1111-1111-111111111111",
                DocumentSerialNumber = 41,
                RouteProcessId = 123,
            });

            await handler.RequestStarted.Task;
            Assert.False(custody.Detach());
            handler.ReleaseResponse.SetResult(true);
            var view = await create;
            var handoff = custody.CompleteWithIdentity();

            Assert.False(custody.IsAttached);
            Assert.Equal("created-after-close", view.ConversationId);
            Assert.False(handoff.PublishToTab);
            Assert.True(handoff.QueueClose);
            Assert.True(handoff.DisposeClient);
            Assert.False(handler.RequestWasCancelled);
        }

        [Fact]
        public void Agent_tab_close_during_create_hands_the_returned_identity_to_close_delivery()
        {
            RunOnSta(() =>
            {
                EnsureEtoApplication();
                var handler = new DelayedResponseHandler(
                    "{\"conversationId\":\"created-after-close\",\"durable\":false,\"targetAvailable\":true}");
                using var client = AgentChatClient.ForTests(handler, BaseUri, HealthyService());
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var coordinator = ConversationCloseCoordinator.ForTests((_, conversationId, _, _) =>
                {
                    closed.TrySetResult(conversationId);
                    return Task.CompletedTask;
                });
                using var tab = new AgentChatTab(new CreateConversationRequest
                {
                    HostGenerationId = "11111111-1111-1111-1111-111111111111",
                    DocumentSerialNumber = 41,
                    RouteProcessId = 123,
                }, client, coordinator, initializePresentation: false);

                var initialize = tab.InitializeAsync();
                handler.RequestStarted.Task.GetAwaiter().GetResult();
                tab.OnTabClosed();
                handler.ReleaseResponse.TrySetResult(true);

                initialize.GetAwaiter().GetResult();
                Assert.Equal("created-after-close", closed.Task.GetAwaiter().GetResult());
                Assert.False(handler.RequestWasCancelled);
            });
        }

        [Fact]
        public void Agent_tab_close_during_reopen_hands_the_returned_identity_to_close_delivery()
        {
            RunOnSta(() =>
            {
                EnsureEtoApplication();
                var handler = new DelayedResponseHandler(
                    "{\"conversationId\":\"existing-conversation\",\"durable\":true,\"targetAvailable\":true}");
                using var client = AgentChatClient.ForTests(handler, BaseUri, HealthyService());
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var coordinator = ConversationCloseCoordinator.ForTests((_, conversationId, _, _) =>
                {
                    closed.TrySetResult(conversationId);
                    return Task.CompletedTask;
                });
                using var tab = new AgentChatTab(new ConversationSummary
                {
                    ConversationId = "existing-conversation",
                }, PanelDocumentFixture(), client, coordinator, initializePresentation: false);

                var initialize = tab.InitializeAsync();
                handler.RequestStarted.Task.GetAwaiter().GetResult();
                tab.OnTabClosed();
                handler.ReleaseResponse.TrySetResult(true);

                initialize.GetAwaiter().GetResult();
                Assert.Equal("existing-conversation", closed.Task.GetAwaiter().GetResult());
                Assert.False(handler.RequestWasCancelled);
            });
        }

        [Fact]
        public void Agent_tab_mismatched_reopen_queues_only_the_authoritative_identity()
        {
            RunOnSta(() =>
            {
                EnsureEtoApplication();
                var handler = new DelayedResponseHandler(
                    "{\"conversationId\":\"different-conversation\",\"durable\":true,\"targetAvailable\":true}");
                using var client = AgentChatClient.ForTests(handler, BaseUri, HealthyService());
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var coordinator = ConversationCloseCoordinator.ForTests((_, conversationId, _, _) =>
                {
                    closed.TrySetResult(conversationId);
                    return Task.CompletedTask;
                });
                using var tab = new AgentChatTab(new ConversationSummary
                {
                    ConversationId = "authoritative-conversation",
                }, PanelDocumentFixture(), client, coordinator, initializePresentation: false);

                var initialize = tab.InitializeAsync();
                handler.RequestStarted.Task.GetAwaiter().GetResult();
                tab.OnTabClosed();
                handler.ReleaseResponse.TrySetResult(true);

                initialize.GetAwaiter().GetResult();
                Assert.Equal("authoritative-conversation", closed.Task.GetAwaiter().GetResult());
                Assert.False(handler.RequestWasCancelled);
            });
        }

        [Fact]
        public async Task Provisional_delete_is_a_successful_delete_without_a_durable_record()
        {
            var handler = RecordingHandler.Json(
                "{\"associationRemoved\":false,\"artifactsRemoved\":true}");
            using var client = AgentChatClient.ForTests(handler, BaseUri);

            var result = await client.DeleteAsync("provisional", CancellationToken.None);

            Assert.False(result.AssociationRemoved);
            Assert.True(result.ArtifactsRemoved);
        }

        // ─── Reopening: order of closing and opening ──────────────────

        [Fact]
        public void Reopen_waits_for_a_pending_close_and_the_new_tab_still_gets_its_own_close()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                var earlierClose = http.Hold("close");
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                using var h = ReopeningTab(http, coordinator);
                coordinator.Enqueue(new ConversationCloseRequest(BaseUri, "c1", null));
                Wait(http.Seen("close 1"));

                var initialize = h.Tab.InitializeAsync();
                // Without the wait the request is sent inside the call above.
                Assert.Equal(new[] { "close 1" }, http.Entries);
                earlierClose.SetResult(RecordingHandler.Response("{}"));
                Wait(initialize);
                Assert.Equal(
                    new[] { "close 1", "close 1 done", "reopen 1", "reopen 1 done", "history 1", "history 1 done" },
                    http.Entries);

                h.Tab.OnTabClosed();
                Wait(http.Seen("close 2 done"));
            });
        }

        [Fact]
        public void Reopening_again_waits_for_the_closed_tab_that_is_still_opening_and_for_its_close()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                var firstReopen = http.Hold("reopen");
                var firstClose = http.Hold("close");
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                using var first = ReopeningTab(http, coordinator);
                using var second = ReopeningTab(http, coordinator);

                var opening = first.Tab.InitializeAsync();
                Wait(http.Seen("reopen 1"));
                first.Tab.OnTabClosed();
                var reopening = second.Tab.InitializeAsync();
                Assert.Equal(new[] { "reopen 1" }, http.Entries);

                firstReopen.SetResult(RecordingHandler.Response(ReopenedView()));
                Wait(opening);
                Wait(http.Seen("close 1"));
                Assert.Equal(new[] { "reopen 1", "reopen 1 done", "close 1" }, http.Entries);

                firstClose.SetResult(RecordingHandler.Response("{}"));
                Wait(reopening);
                Assert.Equal(
                    new[] { "reopen 1", "reopen 1 done", "close 1", "close 1 done", "reopen 2" },
                    http.Entries.Take(5));
                second.Tab.OnTabClosed();
                Wait(http.Seen("close 2 done"));
            });
        }

        [Fact]
        public void A_tab_closed_while_it_waits_never_sends_its_reopen_request()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                var earlierClose = http.Hold("close");
                using var h = ReopeningTab(http, coordinator);
                coordinator.Enqueue(new ConversationCloseRequest(BaseUri, "c1", null));
                Wait(http.Seen("close 1"));

                var initialize = h.Tab.InitializeAsync();
                h.Tab.OnTabClosed();
                earlierClose.SetResult(RecordingHandler.Response("{}"));
                Wait(initialize);

                Assert.Equal(new[] { "close 1", "close 1 done" }, http.Entries);
                AssertFree(coordinator);
            });
        }

        [Fact]
        public void After_the_wait_the_tab_continues_on_the_UI_thread()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                var earlierClose = http.Hold("close");
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                using var h = ReopeningTab(http, coordinator);
                coordinator.Enqueue(new ConversationCloseRequest(BaseUri, "c1", null));
                Wait(http.Seen("close 1"));

                var ui = new QueuedContext();
                SynchronizationContext.SetSynchronizationContext(ui);
                try
                {
                    var initialize = h.Tab.InitializeAsync();
                    earlierClose.SetResult(RecordingHandler.Response("{}"));
                    Assert.True(ui.Posted.Wait(TimeSpan.FromSeconds(5)), "Nothing came back to the UI context.");
                    Assert.DoesNotContain("reopen 1", http.Entries);
                    ui.RunUntil(initialize);
                    Assert.Contains("history 1 done", http.Entries);
                }
                finally { SynchronizationContext.SetSynchronizationContext(null); }
            });
        }

        [Theory]
        [InlineData("refused", "service says no")]
        [InlineData("mismatch", "Chat service returned a different conversation identity during reopen.")]
        [InlineData("connection", "synthetic lost connection")]
        public void A_failed_reopen_frees_the_conversation_and_ends_the_opening(string failure, string message)
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                if (failure == "refused")
                    http.Answer("reopen", Error("session_recovery_required", message), HttpStatusCode.Conflict);
                else if (failure == "mismatch")
                    http.Answer("reopen", ReopenedView().Replace("c1", "other"));
                else
                    http.Hold("reopen").SetException(new HttpRequestException(message));
                using var h = ReopeningTab(http, coordinator);

                Wait(h.Tab.InitializeAsync());

                // Only the mismatch left a conversation open in the service.
                if (failure == "mismatch") Wait(http.Seen("close 1 done"));
                Assert.True(coordinator.DrainAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                Assert.Equal(failure == "mismatch" ? 1 : 0, http.Entries.Count(e => e.StartsWith("close") && e.EndsWith("done")));
                AssertFree(coordinator);

                // Clear drops queued content; the reason of the failure must not be lost with it.
                ClickClear(h);
                h.Pump();
                Assert.Contains(AddMessage("error", message), h.Scripts);
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation unavailable", h.StatusText);
            });
        }

        [Fact]
        public async Task A_close_queued_while_another_tab_opens_does_not_swallow_the_close_of_that_tab()
        {
            var http = new RoutedHandler();
            using var coordinator = http.Coordinator();
            var foreignClose = http.Hold("close");
            var request = new ConversationCloseRequest(BaseUri, "c1", null);

            var reservation = await coordinator.ReserveAsync("c1");
            coordinator.Enqueue(request);
            await http.Seen("close 1");
            reservation.Dispose();
            coordinator.Enqueue(request);
            var next = coordinator.ReserveAsync("c1");
            Assert.False(next.IsCompleted);
            foreignClose.SetResult(RecordingHandler.Response("{}"));

            (await next).Dispose();
            Assert.Equal(new[] { "close 1", "close 1 done", "close 2", "close 2 done" }, http.Entries);
        }

        [Fact]
        public async Task Reservations_of_one_conversation_follow_each_other_and_others_are_independent()
        {
            var http = new RoutedHandler();
            using var coordinator = http.Coordinator();
            var first = await coordinator.ReserveAsync("c1");
            var second = coordinator.ReserveAsync("c1");
            Assert.False(second.IsCompleted);
            (await coordinator.ReserveAsync("c2")).Dispose();

            first.Dispose();
            var held = await second;
            first.Dispose(); // a second release must not free what the next one holds
            var third = coordinator.ReserveAsync("c1");
            Assert.False(third.IsCompleted);
            held.Dispose();
            (await third).Dispose();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Disposing_the_coordinator_ends_the_wait_without_a_reservation(bool waitForClose)
        {
            var http = new RoutedHandler();
            var coordinator = http.Coordinator();
            var close = http.Hold("close");
            var reservation = waitForClose ? null : await coordinator.ReserveAsync("c1");
            if (waitForClose) coordinator.Enqueue(new ConversationCloseRequest(BaseUri, "c1", null));
            var waiting = coordinator.ReserveAsync("c1");
            Assert.False(waiting.IsCompleted);

            coordinator.Dispose();

            // No later close would be delivered, so nothing may be opened any more.
            Assert.Same(waiting, await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5))));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
            reservation?.Dispose();
            close.SetResult(RecordingHandler.Response("{}"));
        }

        // ─── Reopening: what the tab shows, and when it takes a prompt ─

        [Fact]
        public void The_tab_takes_no_prompt_until_the_reopened_message_was_shown()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView(documentChanged: true));
                var history = http.Hold("history");
                using var h = ReopeningTab(http, coordinator);

                var initialize = h.Tab.InitializeAsync();
                Wait(http.Seen("history 1"));
                h.Pump();
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                Assert.False(h.SubmitWithoutPumping().GetAwaiter().GetResult());

                history.SetResult(RecordingHandler.Response(History()));
                Wait(initialize);
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                h.Pump();
                Assert.Contains(AddMessage("system", AgentChatTab.ReopenedMessage(true, "part.3dm")), h.Scripts);
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation connected", h.StatusText);
            });
        }

        [Fact]
        public void A_long_history_and_the_message_come_before_the_composer_is_enabled()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History(turns: 200));
                using var h = ReopeningTab(http, coordinator);
                h.Pump();
                h.HoldScripts = true;

                Wait(h.Tab.InitializeAsync());
                h.Pump(); // parked behind the scripts that the page has not finished
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                h.ReleaseAll();

                var last = h.Scripts.IndexOf(AddMessage("user", "question 200"));
                var message = h.Scripts.IndexOf(AddMessage("system", "Conversation reopened."));
                var enabled = h.Scripts.IndexOf("window.chatAPI.setComposerEnabled(true, true)");
                Assert.True(last >= 0 && message > last && enabled > message, $"history {last}, message {message}, composer {enabled}");
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Clear_does_not_remove_the_reopened_message_before_it_was_shown(bool whileHistoryLoads)
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                var history = http.Hold("history");
                using var h = ReopeningTab(http, coordinator);

                var initialize = h.Tab.InitializeAsync();
                Wait(http.Seen("history 1"));
                if (whileHistoryLoads) ClickClear(h);
                history.SetResult(RecordingHandler.Response(History(turns: 1)));
                Wait(initialize);
                if (!whileHistoryLoads) ClickClear(h);
                h.Pump();

                var clear = h.Scripts.IndexOf("window.chatAPI.clearMessages()");
                var message = h.Scripts.IndexOf(AddMessage("system", "Conversation reopened."));
                var enabled = h.Scripts.IndexOf("window.chatAPI.setComposerEnabled(true, true)");
                Assert.True(clear >= 0 && message > clear && enabled > message, $"clear {clear}, message {message}, composer {enabled}");
                Assert.Single(h.Scripts, AddMessage("system", "Conversation reopened."));
                Assert.Equal(whileHistoryLoads, h.Scripts.Contains(AddMessage("user", "question 1")));
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation connected", h.StatusText);

            });
        }

        [Fact]
        public void Clear_shows_the_reopened_message_again_until_a_prompt_was_submitted()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView(documentChanged: true));
                http.Answer("history", Error("internal_error", "cache unreadable"), HttpStatusCode.InternalServerError);
                http.Answer("prompt", SettledTerminal);
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();
                var shown = new[]
                {
                    AddMessage("system", AgentChatTab.ReopenedMessage(true, "part.3dm")),
                    AddMessage("system", "Earlier messages could not be loaded: cache unreadable"),
                };

                for (var clears = 1; clears <= 2; clears++)
                {
                    ClickClear(h);
                    h.Pump();
                    Assert.Equal("Chat cleared", h.StatusText);
                    LoadPage(h); // must not double it
                    h.Pump();
                    var cleared = h.Scripts.LastIndexOf("window.chatAPI.clearMessages()");
                    Assert.Equal(shown, h.Scripts.Skip(cleared).Where(s => s.Contains("addMessage(")));
                    Assert.Null(BlockReason(h.Tab));
                }

                h.Submit();
                ClickClear(h);
                h.Pump();
                Assert.DoesNotContain(
                    h.Scripts.Skip(h.Scripts.LastIndexOf("window.chatAPI.clearMessages()")), s => s.Contains("addMessage("));
                Assert.Equal("Chat cleared", h.StatusText);
            });
        }

        [Fact]
        public void Clear_shows_the_reopened_message_that_the_page_had_not_taken_yet()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History(turns: 3));
                using var h = ReopeningTab(http, coordinator);
                h.Pump();
                var message = AddMessage("system", "Conversation reopened.");
                // All but one of the scripts that the page may run at a time do not finish.
                h.HoldScripts = true;
                var setProcessing = typeof(ChatTab).GetMethod("SetProcessingUi", BindingFlags.Instance | BindingFlags.NonPublic)!;
                for (var i = 1; i < RookWebSurface.MaxInFlightScripts; i++) setProcessing.Invoke(h.Tab, new object[] { false });
                h.Pump();
                // The result is applied in one go, however slow this machine is.
                typeof(PresentationQueue).GetField("_drainBudget", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(h.Presentation, TimeSpan.FromMinutes(1));

                Wait(h.Tab.InitializeAsync());
                h.Pump();
                Assert.Null(BlockReason(h.Tab)); // the message was handed over ...
                Assert.Contains(AddMessage("user", "question 1"), h.Scripts);
                Assert.DoesNotContain(message, h.Scripts); // ... and waits behind the unfinished scripts

                ClickClear(h);
                h.Pump();
                h.ReleaseAll();
                Assert.Single(h.Scripts, message);
                Assert.True(h.Scripts.IndexOf(message) > h.Scripts.IndexOf("window.chatAPI.clearMessages()"));
            });
        }

        [Fact]
        public void Clear_shows_the_reopened_message_on_a_page_that_was_loaded_again_after_its_process_ended()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();
                h.Scripts.Clear(); // the page that showed them is gone

                typeof(RookWebSurface).GetField("_webViewReady", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(h.Surface, false);
                ClickClear(h);
                h.Pump();
                Assert.Empty(h.Scripts);
                LoadPage(h);
                h.Pump();

                Assert.Single(h.Scripts, AddMessage("system", "Conversation reopened."));
                Assert.Null(BlockReason(h.Tab));
            });
        }

        [Fact]
        public void The_message_shown_again_does_not_end_the_prompt_that_follows_the_Clear()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                var prompt = http.Hold("prompt");
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();

                ClickClear(h); // its content is still queued when the prompt is submitted
                var submitted = h.SubmitWithoutPumping();
                h.Pump();
                Assert.True(h.IsProcessing);
                Assert.Equal(2, h.Scripts.Count(s => s == AddMessage("system", "Conversation reopened.")));

                prompt.SetResult(RecordingHandler.Response(SettledTerminal));
                h.WaitForCompletion(submitted);
                h.Pump();
                Assert.False(h.IsProcessing);
            });
        }

        [Fact]
        public void Clear_shows_the_error_of_a_failed_reopen_every_time()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", Error("session_recovery_required", "service says no"), HttpStatusCode.Conflict);
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();
                ClickClear(h);
                h.Pump();
                h.Submit(); // nothing was sent, because no conversation is open
                ClickClear(h);
                h.Pump();

                Assert.Equal(3, h.Scripts.Count(s => s == AddMessage("error", "service says no")));
            });
        }

        [Fact]
        public void History_that_cannot_be_loaded_is_reported_and_the_tab_takes_prompts()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", Error("internal_error", "cache unreadable"), HttpStatusCode.InternalServerError);
                http.Answer("prompt", SettledTerminal);
                using var h = ReopeningTab(http, coordinator);

                Wait(h.Tab.InitializeAsync());
                h.Pump();
                var message = h.Scripts.IndexOf(AddMessage("system", "Conversation reopened."));
                var reason = h.Scripts.IndexOf(AddMessage("system", "Earlier messages could not be loaded: cache unreadable"));
                Assert.True(message >= 0 && reason > message, $"message {message}, reason {reason}");

                h.Submit();
                Assert.Contains("prompt 1 done", http.Entries);
                Assert.Equal("Ready", h.StatusText);
            });
        }

        [Fact]
        public void A_prompt_refused_because_the_document_change_was_not_saved_can_be_sent_again()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView(documentChanged: true));
                http.Answer("history", History());
                http.Answer("prompt", Error("document_change_not_saved", "marker not written"), HttpStatusCode.Conflict);
                http.Answer("prompt", SettledTerminal);
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();

                h.Submit();
                Assert.Contains(AddMessage("error", "marker not written"), h.Scripts);
                Assert.Null(BlockReason(h.Tab));
                h.Submit();
                Assert.Contains("prompt 2 done", http.Entries);
                Assert.Equal("Ready", h.StatusText);
            });
        }

        [Fact]
        public void A_command_refused_before_the_document_notice_is_explained_and_the_next_prompt_is_taken()
        {
            const string refusal = "This conversation now works in another document. Send a normal message first, " +
                "so that Prime is told; then repeat the command.";
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView(documentChanged: true));
                http.Answer("history", History());
                http.Answer("prompt", Error("invalid_prompt", refusal), HttpStatusCode.BadRequest);
                http.Answer("prompt", SettledTerminal);
                using var h = ReopeningTab(http, coordinator);
                Wait(h.Tab.InitializeAsync());
                h.Pump();

                h.Submit();
                Assert.Contains(AddMessage("error", refusal), h.Scripts);
                Assert.Null(BlockReason(h.Tab));
                h.Submit();
                Assert.Contains("prompt 2 done", http.Entries);
                Assert.Equal("Ready", h.StatusText);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_page_that_is_still_loading_keeps_the_block_and_the_message(bool clearWhileLoading)
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView(documentChanged: true));
                http.Answer("history", History(turns: 1));
                using var h = ReopeningTab(http, coordinator, pageReady: false);

                Wait(h.Tab.InitializeAsync());
                h.Pump();
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                h.Submit(native: true);
                Assert.DoesNotContain("prompt 1", http.Entries);
                if (clearWhileLoading)
                {
                    ClickClear(h);
                    h.Pump();
                    Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                }
                Assert.Empty(h.Scripts);

                LoadPage(h);
                Assert.Equal("The conversation is still opening.", h.StatusText);
                h.Pump();

                var message = AddMessage("system", AgentChatTab.ReopenedMessage(true, "part.3dm"));
                var before = h.Scripts.IndexOf(clearWhileLoading ? "window.chatAPI.clearMessages()" : AddMessage("user", "question 1"));
                var shown = h.Scripts.IndexOf(message);
                var enabled = h.Scripts.IndexOf("window.chatAPI.setComposerEnabled(true, true)");
                Assert.True(before >= 0 && shown > before && enabled > shown, $"before {before}, message {shown}, composer {enabled}");
                Assert.Single(h.Scripts, message);
                Assert.Equal(!clearWhileLoading, h.Scripts.Contains(AddMessage("user", "question 1")));
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation connected", h.StatusText);
            });
        }

        [Fact]
        public void A_reopen_that_fails_while_the_page_loads_shows_its_error_on_the_page()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", Error("session_recovery_required", "service says no"), HttpStatusCode.Conflict);
                using var h = ReopeningTab(http, coordinator, pageReady: false);

                Wait(h.Tab.InitializeAsync());
                h.Pump();
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                ClickClear(h);
                h.Pump();
                LoadPage(h);
                h.Pump();

                Assert.Single(h.Scripts, AddMessage("error", "service says no"));
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation unavailable", h.StatusText);
            });
        }

        [Fact]
        public void A_page_that_is_ready_before_the_result_shows_the_message_once_even_if_it_loads_again()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                var history = http.Hold("history");
                using var h = ReopeningTab(http, coordinator, pageReady: false);

                var initialize = h.Tab.InitializeAsync();
                Wait(http.Seen("history 1"));
                LoadPage(h);
                h.Pump();
                Assert.Equal("The conversation is still opening.", BlockReason(h.Tab));
                Assert.Equal("The conversation is still opening.", h.StatusText);

                history.SetResult(RecordingHandler.Response(History()));
                Wait(initialize);
                LoadPage(h); // while the message is still queued
                h.Pump();
                Assert.Single(h.Scripts, AddMessage("system", "Conversation reopened."));
                Assert.Null(BlockReason(h.Tab));
                Assert.Equal("Conversation connected", h.StatusText);
            });
        }

        [Fact]
        public void Without_a_page_the_plain_text_chat_shows_the_message_and_the_tab_takes_prompts()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Answer("history", History());
                using var h = ReopeningTab(http, coordinator, pageReady: false);
                var chat = new Eto.Forms.TextArea();
                typeof(ChatTab).GetField("_fallbackChat", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(h.Tab, chat);

                Wait(h.Tab.InitializeAsync());
                h.Pump();

                Assert.Contains("Conversation reopened.", chat.Text);
                Assert.Null(BlockReason(h.Tab));
            });
        }

        [Fact]
        public void History_that_does_not_answer_in_time_is_reported_and_the_tab_takes_prompts()
        {
            RunOnSta(() =>
            {
                var http = new RoutedHandler();
                using var coordinator = http.Coordinator();
                http.Answer("reopen", ReopenedView());
                http.Hold("history");
                http.Answer("prompt", SettledTerminal);
                using var h = ReopeningTab(http, coordinator);
                Assert.Equal(TimeSpan.FromSeconds(30), h.Tab.HistoryDeadline);
                h.Tab.HistoryDeadline = TimeSpan.FromMilliseconds(50);

                Wait(h.Tab.InitializeAsync());
                h.Pump();

                var message = h.Scripts.IndexOf(AddMessage("system", "Conversation reopened."));
                var reason = h.Scripts.IndexOf(AddMessage(
                    "system", "Earlier messages could not be loaded: The chat service did not answer in time."));
                Assert.True(message >= 0 && reason > message, $"message {message}, reason {reason}");
                h.Submit();
                Assert.Contains("prompt 1 done", http.Entries);
            });
        }

        private const string SettledTerminal =
            "{\"type\":\"terminal\",\"outcome\":\"settled\",\"stopReason\":\"end_turn\",\"presentationOutcome\":\"delivered\",\"cachePublished\":true}\n";

        private static PanelDocument PanelDocumentFixture(string? savedDirectory = "C:\\work")
            => new()
            {
                HostGenerationId = "11111111-1111-1111-1111-111111111111",
                DocumentSerialNumber = 41,
                RouteProcessId = 123,
                SavedDocumentDirectory = savedDirectory,
                DisplayName = "part.3dm",
            };

        private static string ReopenedView(bool documentChanged = false)
            => JsonSerializer.Serialize(new { conversationId = "c1", durable = true, targetAvailable = true, documentChanged });

        private static string History(int turns = 0)
            => JsonSerializer.Serialize(new
            {
                available = true,
                turns = Enumerable.Range(1, turns).Select(n => new { sequence = n, userText = "question " + n, stopReason = "end_turn" }),
            });

        private static string Error(string code, string message)
            => JsonSerializer.Serialize(new { error = new { code, message } });

        private static string AddMessage(string role, string text)
            => $"window.chatAPI.addMessage('{role}', '{RookWebSurface.EscapeForJavaScript(text)}')";

        private static string? BlockReason(AgentChatTab tab)
            => (string?)typeof(AgentChatTab).GetProperty("SubmissionBlockReason", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab);

        private static void ClickClear(AgentChatProgressTests.Harness h)
            => typeof(ChatTab).GetMethod("OnClearClicked", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(h.Tab, new object?[] { null, EventArgs.Empty });

        private static void Wait(Task task)
        {
            Assert.True(Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult() == task, "Timed out.");
            task.GetAwaiter().GetResult();
        }

        private static void AssertFree(ConversationCloseCoordinator coordinator)
        {
            var reservation = coordinator.ReserveAsync("c1");
            Assert.True(reservation.IsCompleted, "The conversation is still reserved.");
            reservation.GetAwaiter().GetResult().Dispose();
        }

        /// <summary>The page reports that it was loaded. The layout is not built offline, so the row that gets visible is set here.</summary>
        private static void LoadPage(AgentChatProgressTests.Harness h)
        {
            typeof(ChatTab).GetField("_actionButtonLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(h.Tab, new Eto.Forms.TableLayout());
            typeof(RookWebSurface).GetMethod("OnDocumentLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(h.Surface, new object?[] { null, new Eto.Forms.WebViewLoadedEventArgs(new Uri("https://app.rook.invalid/chat.html")) });
        }

        /// <summary>A tab that is about to reopen c1, with the recording script executor.</summary>
        private static AgentChatProgressTests.Harness ReopeningTab(
            RoutedHandler http, ConversationCloseCoordinator coordinator, bool pageReady = true)
        {
            EnsureEtoApplication();
            var client = AgentChatClient.ForTests(http, BaseUri, HealthyService());
            var tab = new AgentChatTab(
                new ConversationSummary { ConversationId = "c1" }, PanelDocumentFixture(), client, coordinator, initializePresentation: false);
            var harness = AgentChatProgressTests.Harness.Create(client, new List<string>(), tab);
            typeof(RookWebSurface).GetField("_webViewReady", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(harness.Surface, pageReady);
            typeof(ChatTab).GetMethod("EnableWebComposer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tab, null);
            return harness;
        }

        private sealed class QueuedContext : SynchronizationContext
        {
            private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
            public ManualResetEventSlim Posted { get; } = new();
            public override void Post(SendOrPostCallback d, object? state)
            {
                _queue.Add(() => d(state));
                Posted.Set();
            }
            public void RunUntil(Task task)
            {
                task.ContinueWith(_ => _queue.Add(() => { }), TaskScheduler.Default);
                while (!task.IsCompleted)
                {
                    Assert.True(_queue.TryTake(out var action, TimeSpan.FromSeconds(5)), "Timed out.");
                    action!();
                }
                task.GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Answers by route, in the order given; a held answer comes when the test sets it. Records when a
        /// request starts and ends, as "reopen 1" and "reopen 1 done". The closes of
        /// <see cref="Coordinator"/> go through the same record; one without an answer succeeds at once.
        /// </summary>
        private sealed class RoutedHandler : HttpMessageHandler
        {
            private readonly object _gate = new();
            private readonly List<string> _entries = new();
            private readonly Dictionary<string, int> _counts = new();
            private readonly Dictionary<string, Queue<Task<HttpResponseMessage>>> _answers = new();
            private readonly Dictionary<string, TaskCompletionSource<bool>> _seen = new();

            public string[] Entries { get { lock (_gate) return _entries.ToArray(); } }

            public ConversationCloseCoordinator Coordinator()
                => ConversationCloseCoordinator.ForTests((_, _, _, _) => RunAsync("close"));

            public void Answer(string route, string body, HttpStatusCode status = HttpStatusCode.OK)
                => Hold(route).SetResult(RecordingHandler.Response(body, status));

            public TaskCompletionSource<HttpResponseMessage> Hold(string route)
            {
                var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                {
                    if (!_answers.TryGetValue(route, out var queue)) _answers[route] = queue = new();
                    queue.Enqueue(answer.Task);
                }
                return answer;
            }

            public Task Seen(string entry)
            {
                lock (_gate) return Signal(entry).Task;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => RunAsync(request.RequestUri!.Segments.Last(), ct);

            private async Task<HttpResponseMessage> RunAsync(string route, CancellationToken ct = default)
            {
                string entry;
                Task<HttpResponseMessage> answer;
                lock (_gate)
                {
                    _counts.TryGetValue(route, out var count);
                    _counts[route] = ++count;
                    entry = route + " " + count;
                    Record(entry);
                    if (_answers.TryGetValue(route, out var queue) && queue.Count > 0) answer = queue.Dequeue();
                    else if (route == "close") answer = Task.FromResult(RecordingHandler.Response("{}"));
                    else throw new InvalidOperationException("No answer for " + entry);
                }
                // Like the real handler, a request ends when it is cancelled.
                if (await Task.WhenAny(answer, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false) != answer)
                    throw new TaskCanceledException();
                var response = await answer.ConfigureAwait(false);
                lock (_gate) Record(entry + " done");
                return response;
            }

            private void Record(string entry)
            {
                _entries.Add(entry);
                Signal(entry).TrySetResult(true);
            }

            private TaskCompletionSource<bool> Signal(string entry)
            {
                if (!_seen.TryGetValue(entry, out var signal))
                    _seen[entry] = signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return signal;
            }
        }

        private static int CountProperties(JsonElement element)
        {
            var count = 0;
            foreach (var _ in element.EnumerateObject()) count++;
            return count;
        }

        private static ChatServiceHealth HealthyService()
            => new()
            {
                ServiceAvailable = true,
                RuntimeAvailable = true,
                BaseUri = BaseUri,
            };

        private static void EnsureEtoApplication()
        {
            Rook.Tests.UI.EtoTestPlatform.Ensure();
            SynchronizationContext.SetSynchronizationContext(null);
        }

        private static void RunOnSta(Action action)
        {
            Exception? failure = null;
            using var finished = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    finished.Set();
                }
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(10)), "STA integration test timed out.");
            if (failure != null) throw new AggregateException(failure);
        }

        private sealed class RecordingHandler : HttpMessageHandler
        {
            private readonly Queue<HttpResponseMessage> _responses;

            private RecordingHandler(IEnumerable<HttpResponseMessage> responses)
            {
                _responses = new Queue<HttpResponseMessage>(responses);
            }

            public HttpMethod? LastMethod { get; private set; }
            public string? LastPath { get; private set; }
            public string? LastBody { get; private set; }
            public string? LastNonce { get; private set; }
            public List<string> Requests { get; } = new();

            public static RecordingHandler Json(string body, HttpStatusCode status = HttpStatusCode.OK)
                => Sequence(Response(body, status));

            public static RecordingHandler Ndjson(string body)
                => Sequence(NdjsonResponse(body));

            public static HttpResponseMessage NdjsonResponse(string body)
                => new(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson"),
                };

            public static HttpResponseMessage NdjsonBytesResponse(params byte[] body)
            {
                var content = new ByteArrayContent(body);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                    "application/x-ndjson");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            public static RecordingHandler Sequence(params HttpResponseMessage[] responses)
                => new(responses);

            public static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK)
                => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                LastMethod = request.Method;
                LastPath = request.RequestUri!.AbsolutePath;
                LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                LastNonce = request.Headers.TryGetValues("X-Rook-Session", out var nonces)
                    ? string.Join("", nonces) : null;
                Requests.Add($"{request.Method.Method} {LastPath} {LastBody}");
                return _responses.Dequeue();
            }
        }

        private sealed class DelayedResponseHandler : HttpMessageHandler
        {
            private readonly string _body;

            public DelayedResponseHandler(string body)
            {
                _body = body;
            }

            public TaskCompletionSource<bool> RequestStarted { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ReleaseResponse { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool RequestWasCancelled { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                using var cancellation = cancellationToken.Register(() => RequestWasCancelled = true);
                RequestStarted.TrySetResult(true);
                await ReleaseResponse.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return RecordingHandler.Response(_body, HttpStatusCode.Created);
            }
        }

        private sealed class SlowCancelHandler : HttpMessageHandler
        {
            public int RequestCount { get; private set; }
            public bool CancelRequestWasCancelled { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                RequestCount++;
                if (RequestCount == 1)
                    return RecordingHandler.NdjsonResponse("{not-json}\n");
                using var registration = cancellationToken.Register(() => CancelRequestWasCancelled = true);
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                return RecordingHandler.Response("{\"accepted\":true}");
            }
        }
    }
}
