using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Rook.Handlers;
using Rook.InternalBridge;
using Xunit;

namespace Rook.Tests.Handlers
{
    [Collection(GrasshopperHandlerReadinessCollection.CollectionName)]
    public sealed class GrasshopperTerminalMutationReceiptTests
    {
        private static readonly PropertyInfo ActiveCanvasProperty = CreateActiveCanvasProperty();

        [Fact]
        public void SetValue_FailureBeforeCommitRetainsClosedFailureAndTerminalReceipt()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid(), new MissingValueSlider());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);

            var response = handler.SetValue(JsonSerializer.Serialize(new
            {
                guid = slider.InstanceGuid,
                value = 5m,
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(
                new[] { "error", "message", "solve_relevant_mutation_committed", "solve_readiness_receipt" },
                data.EnumerateObject().Select(item => item.Name).ToArray());
            Assert.Equal("set_value_failed", data.GetProperty("error").GetString());
            Assert.False(data.GetProperty("solve_relevant_mutation_committed").GetBoolean());
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetValue_PreReservationExceptionKeepsLegacyFailureString()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider) { ThrowOnObjectsRead = true };
            var handler = CreateHandler(document);

            var response = handler.SetValue(JsonSerializer.Serialize(new
            {
                guid = slider.InstanceGuid,
                value = 5m,
            }));

            Assert.False(response.Success);
            Assert.IsType<string>(response.Data);
            Assert.StartsWith("SetValue failed: ", (string)response.Data!);
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetValue_ThrowingFirstMutatorMarksCommitUnknown()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            slider.TypedSlider!.ThrowOnValueSet = true;
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);

            var response = handler.SetValue(JsonSerializer.Serialize(new
            {
                guid = slider.InstanceGuid,
                value = 5m,
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("solve_relevant_mutation_committed").ValueKind);
            Assert.Equal(
                "mutation_commit_unknown",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetValue_ThrowingFirstRangeMutatorMarksCommitUnknown()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            slider.TypedSlider!.ThrowOnMinimumSet = true;
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);

            var response = handler.SetValue(JsonSerializer.Serialize(new
            {
                guid = slider.InstanceGuid,
                min = -10m,
                value = 5m,
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("solve_relevant_mutation_committed").ValueKind);
            Assert.Equal(
                "mutation_commit_unknown",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetValue_FailureAfterKnownCommitSchedulesOnceAndRetainsPendingReceipt()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            slider.TypedSlider!.ThrowOnValueSet = true;
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);

            var response = handler.SetValue(JsonSerializer.Serialize(new
            {
                guid = slider.InstanceGuid,
                min = -10m,
                value = 5m,
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.True(data.GetProperty("solve_relevant_mutation_committed").GetBoolean());
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(-10m, slider.TypedSlider.Minimum);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_SourceWriteReturnsManagedReceiptAlongsideCommitEvidence()
        {
            var component = new FakeScriptComponent(Guid.NewGuid());
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new
            {
                guid = component.InstanceGuid,
                script = "print('ready')",
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.True(data.GetProperty("solve_relevant_mutation_committed").GetBoolean());
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.False(data.GetProperty("solve_readiness_receipt").TryGetProperty("gh_document_id", out _));
            Assert.False(data.TryGetProperty("ghDocumentId", out _));
            Assert.Equal("print('ready')", component.Source);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_PanelDispatchProjectsCapturedDocumentIdentity()
        {
            var component = new FakeScriptComponent(Guid.NewGuid());
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = GrasshopperDispatchContext.Execute(
                new FixedDispatchSource(new FakeCanvas(document), document),
                GhManagedDispatchScope.Mutation,
                document.DocumentID.ToString("D"),
                () => handler.SetScript(JsonSerializer.Serialize(new
                {
                    guid = component.InstanceGuid,
                    script = "print('ready')",
                })));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(
                document.DocumentID.ToString("D"),
                data.GetProperty("solve_readiness_receipt").GetProperty("gh_document_id").GetString());
            Assert.Equal(document.DocumentID.ToString("D"), data.GetProperty("ghDocumentId").GetString());
            Assert.Equal("print('ready')", component.Source);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_PreReservationExceptionKeepsLegacyFailureString()
        {
            var component = new FakeScriptComponent(Guid.NewGuid());
            var document = new FakeDocument(component) { ThrowOnObjectsRead = true };
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new
            {
                guid = component.InstanceGuid,
                script = "print('not reached')",
            }));

            Assert.False(response.Success);
            Assert.IsType<string>(response.Data);
            Assert.StartsWith("SetScript failed: ", (string)response.Data!);
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_LaterFailurePreservesKnownCommitAndSchedulesOnce()
        {
            var component = new FakeScriptComponent(Guid.NewGuid()) { ThrowOnExpire = true };
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new
            {
                guid = component.InstanceGuid,
                script = "print('committed')",
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(
                new[] { "error", "message", "solve_relevant_mutation_committed", "solve_readiness_receipt" },
                data.EnumerateObject().Select(item => item.Name).ToArray());
            Assert.Equal("set_script_failed", data.GetProperty("error").GetString());
            Assert.True(data.GetProperty("solve_relevant_mutation_committed").GetBoolean());
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal("print('committed')", component.Source);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_NullLegacySourceAfterReservationIsKnownZeroCommit()
        {
            var component = new FakeLegacyScriptComponent(Guid.NewGuid());
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new
            {
                guid = component.InstanceGuid,
                script = "print('not written')",
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.False(data.GetProperty("solve_relevant_mutation_committed").GetBoolean());
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_ThrowingSourceMutatorAfterReservationIsUnknownCommit()
        {
            var component = new FakeScriptComponent(Guid.NewGuid()) { ThrowOnSetSource = true };
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new
            {
                guid = component.InstanceGuid,
                script = "print('unknown')",
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("solve_relevant_mutation_committed").ValueKind);
            Assert.Equal(
                "mutation_commit_unknown",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void SetScript_ReadRemainsObservationalAndReceiptFree()
        {
            var component = new FakeScriptComponent(Guid.NewGuid());
            component.SetSource("print('existing')");
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);

            var response = handler.SetScript(JsonSerializer.Serialize(new { guid = component.InstanceGuid }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal("get", data.GetProperty("Action").GetString());
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_GroupOnlyRequestDoesNotIssueReadyReceiptOrSchedule()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit("{\"epoch\":0,\"groups\":[{}]}");

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
            Assert.Equal(0, document.ScheduleCount);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("created").GetInt32());
        }

        [Fact]
        public void ApplyEdit_RequestedButZeroCommitReturnsTerminalNonreadyReceipt()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit("{\"epoch\":0,\"set_values\":[{\"id\":\"C999\",\"value\":1}]}");

            Assert.True(response.Success);
            var receipt = Element(response.Data).GetProperty("solve_readiness_receipt");
            Assert.Equal("unknown", receipt.GetProperty("status").GetString());
            Assert.Equal("no_solve_relevant_mutation_committed", receipt.GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_ValidatedSliderItemWithoutMutationFieldsIsZeroCommit()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1" } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("values_set").GetInt32());
            Assert.Contains(
                "no mutable fields",
                data.GetProperty("edit_summary").GetProperty("errors")[0].GetString());
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_RangeCommitBeforeThrowingValueRetainsCommitAndSchedulesOnce()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            slider.TypedSlider!.ThrowOnValueSet = true;
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", max = 20m, value = 7m } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(20m, slider.TypedSlider.Maximum);
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("values_set").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_FirstThrowingValueMutatorProducesUnknownCommitWithoutSchedule()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            slider.TypedSlider!.ThrowOnValueSet = true;
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 7m } },
            }));

            Assert.True(response.Success);
            var receipt = Element(response.Data).GetProperty("solve_readiness_receipt");
            Assert.Equal("unknown", receipt.GetProperty("status").GetString());
            Assert.Equal("mutation_commit_unknown", receipt.GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_RefusesAnotherOpenCopyOfTheSnapshottedFile()
        {
            // Two copies of one file: same DocumentID, same component ids, different documents.
            var documentId = Guid.NewGuid();
            var sliderId = Guid.NewGuid();
            var original = new FakeDocument(new GH_NumberSlider(sliderId)) { DocumentID = documentId };
            var copySlider = new GH_NumberSlider(sliderId);
            var copy = new FakeDocument(copySlider) { DocumentID = documentId };
            var handler = CreateHandler(original);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var canvas = new FakeCanvas(copy);
            ActiveCanvasProperty.SetValue(null, canvas);
            var response = GrasshopperDispatchContext.Execute(
                new FixedDispatchSource(canvas, copy),
                GhManagedDispatchScope.Mutation,
                documentId.ToString("D"),
                () => handler.ApplyEdit(JsonSerializer.Serialize(new
                {
                    epoch,
                    set_values = new[] { new { id = "C1", value = 9m } },
                })));

            Assert.Equal(0m, copySlider.TypedSlider!.Value);
            Assert.False(response.Success);
            Assert.Equal("gh_target_changed", Element(response.Data).GetProperty("error").GetString());
            Assert.Equal(0, copy.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_AcceptsTheCopyAfterItsOwnSnapshotWhichNamesIt()
        {
            var documentId = Guid.NewGuid();
            var sliderId = Guid.NewGuid();
            var original = new FakeDocument(new GH_NumberSlider(sliderId)) { DocumentID = documentId, RuntimeID = 7 };
            var copySlider = new GH_NumberSlider(sliderId);
            var copy = new FakeDocument(copySlider) { DocumentID = documentId, RuntimeID = 8 };
            var handler = CreateHandler(original);
            string? RuntimeId(JsonElement snapshot) =>
                snapshot.GetProperty("document").GetProperty("runtime_id").GetString();
            Assert.Equal("7", RuntimeId(Element(handler.TakeSnapshot(null).Data)));

            ActiveCanvasProperty.SetValue(null, new FakeCanvas(copy));
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            Assert.Equal("8", RuntimeId(snapshot));
            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch = snapshot.GetProperty("epoch").GetInt32(),
                set_values = new[] { new { id = "C1", value = 9m } },
            }));

            Assert.True(response.Success);
            Assert.Equal(9m, copySlider.TypedSlider!.Value);
        }

        [Fact]
        public void ApplyEdit_ReservationCapacityRefusalMutatesNothing()
        {
            var registry = new GhSolveReceiptRegistry();
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document, registry: registry);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();
            registry.ReplaceDocument(document);
            var capacityDocuments = new List<object>();
            for (var i = 0; i < 64; i++)
            {
                var capacityDocument = new object();
                capacityDocuments.Add(capacityDocument);
                Assert.True(registry.IssueMutation(capacityDocument).Issued);
            }

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 9m } },
            }));

            Assert.False(response.Success);
            Assert.Equal(0m, slider.TypedSlider!.Value);
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_DeleteCommitsOnceAndReturnsReceipt()
        {
            var component = new FakeDeletableComponent(Guid.NewGuid());
            var document = new FakeDocument(component);
            var handler = CreateHandler(document);
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            var epoch = snapshot.GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                delete = new[] { "C1" },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("deleted").GetInt32());
            Assert.Empty(document.Objects);
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_DeleteFalseReturnDoesNotManufactureCommit()
        {
            var component = new FakeDeletableComponent(Guid.NewGuid());
            var document = new FakeDocument(component) { RemoveResult = false };
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                delete = new[] { "C1" },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("deleted").GetInt32());
            Assert.Contains("returned false", data.GetProperty("edit_summary").GetProperty("errors")[0].GetString());
            Assert.Single(document.Objects);
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_ConnectAndDisconnectEachCountOnlyConfirmedMutatorReturn()
        {
            var source = CreateDynamicParam(Guid.NewGuid());
            var target = CreateDynamicParam(Guid.NewGuid());
            var document = new FakeDocument(source, target);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var connectedResponse = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                connect = new[] { "C1.O0>C2.I0" },
            }));

            Assert.True(connectedResponse.Success);
            var connectedData = Element(connectedResponse.Data);
            Assert.Equal(1, connectedData.GetProperty("edit_summary").GetProperty("connected").GetInt32());
            Assert.Equal(1, GetDynamicParamCount(target, "AddCalls"));
            Assert.Equal("pending", connectedData.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());

            epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();
            var disconnectedResponse = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                disconnect = new[] { "C1.O0>C2.I0" },
            }));

            Assert.True(disconnectedResponse.Success);
            var disconnectedData = Element(disconnectedResponse.Data);
            Assert.Equal(1, disconnectedData.GetProperty("edit_summary").GetProperty("disconnected").GetInt32());
            Assert.Equal(1, GetDynamicParamCount(target, "RemoveCalls"));
            Assert.Equal("pending", disconnectedData.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(2, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_MissingConnectMutatorIsZeroCommitInsteadOfPhantomCommit()
        {
            var source = new FakeSimpleParam(Guid.NewGuid());
            var target = new FakeSimpleParam(Guid.NewGuid());
            var document = new FakeDocument(source, target);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                connect = new[] { "C1.O0>C2.I0" },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("connected").GetInt32());
            Assert.Contains("AddSource mutator unavailable", data.GetProperty("edit_summary").GetProperty("errors")[0].GetString());
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_MissingDisconnectMutatorIsZeroCommitInsteadOfPhantomCommit()
        {
            var source = new FakeSimpleParam(Guid.NewGuid());
            var target = new FakeSimpleParam(Guid.NewGuid());
            var document = new FakeDocument(source, target);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                disconnect = new[] { "C1.O0>C2.I0" },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("disconnected").GetInt32());
            Assert.Contains("RemoveSource mutator unavailable", data.GetProperty("edit_summary").GetProperty("errors")[0].GetString());
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_MissingDeleteMutatorIsZeroCommitInsteadOfPhantomCommit()
        {
            var component = new FakeDeletableComponent(Guid.NewGuid());
            var document = new FakeDocumentWithoutRemove(component);
            var handler = CreateHandler(document);
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            var epoch = snapshot.GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                delete = new[] { "C1" },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("deleted").GetInt32());
            Assert.Contains("RemoveObject mutator unavailable", data.GetProperty("edit_summary").GetProperty("errors")[0].GetString());
            Assert.Single(document.Objects);
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_UnavailableCreatePrimitiveDoesNotManufactureCommit()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch = 0,
                create = new[] { new { temp_id = "T1", name = "Unavailable" } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("created").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Theory]
        [InlineData(
            "{\"epoch\":0,\"create\":[{\"temp_id\":\"TActorSetControl\",\"type\":\"slider\"}],\"connect\":[\"N1.O0>TActorSetControl.I0\"]}",
            "/connect/0",
            "invalid_component_reference",
            "N1")]
        [InlineData(
            "{\"epoch\":0,\"create\":[{\"temp_id\":\"T_CLEAN\",\"type\":\"slider\"},{\"temp_id\":\"T_CLEAN\",\"type\":\"panel\"}]}",
            "/create/1/temp_id",
            "duplicate_temp_id",
            "T_CLEAN")]
        [InlineData(
            "{\"epoch\":0,\"set_values\":[{\"id\":\"TABSENT\",\"value\":2}]}",
            "/set_values/0/id",
            "unresolved_temp_reference",
            "TABSENT")]
        [InlineData(
            "{\"epoch\":0,\"groups\":[{\"action\":\"create\",\"members\":[\"N2\"]}]}",
            "/groups/0/members/0",
            "invalid_component_reference",
            "N2")]
        [InlineData(
            "{\"epoch\":0,\"connect\":[\"C1.O\\u00A01>C2.I0\"]}",
            "/connect/0",
            "invalid_flow",
            "C1.O\u00A01>C2.I0")]
        [InlineData(
            "{\"epoch\":0,\"connect\":[\"C1.O\\u00851>C2.I0\"]}",
            "/connect/0",
            "invalid_flow",
            "C1.O\u00851>C2.I0")]
        public void ApplyEdit_InvalidReferencesRefuseBeforeGrasshopperAccessOrMutation(
            string body,
            string expectedPath,
            string expectedCode,
            string expectedValue)
        {
            var core = new ReadyCore();
            var document = new FakeDocument { ThrowOnObjectsRead = true };
            var handler = CreateHandler(document, bridgeCore: core);

            var response = handler.ApplyEdit(body);

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal(
                new[] { "error", "issues" },
                data.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.Equal("gh_edit_admission_failed", data.GetProperty("error").GetString());
            var issue = Assert.Single(data.GetProperty("issues").EnumerateArray());
            Assert.Equal(
                new[] { "path", "code", "value" },
                issue.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.Equal(expectedPath, issue.GetProperty("path").GetString());
            Assert.Equal(expectedCode, issue.GetProperty("code").GetString());
            Assert.Equal(expectedValue, issue.GetProperty("value").GetString());
            Assert.Equal(0, core.StatusCallCount);
            Assert.Equal(0, document.ObjectsReadCount);
            Assert.Equal(0, document.ScheduleCount);
            Assert.Empty(document.ObjectsWithoutObservation);
        }

        [Fact]
        public void ApplyEdit_AdmissionCollectsAllIssuesInClosedSemanticOrder()
        {
            const string body = "{\"epoch\":0,\"create\":[{\"temp_id\":\"T_OK\",\"type\":\"slider\"},{\"temp_id\":\"T_OK\",\"type\":\"panel\"},{\"temp_id\":\"N1\",\"type\":\"panel\"}],\"disconnect\":[\"TABSENT.O0>C1.I0\"],\"set_values\":[{\"id\":\"N3\",\"value\":2}],\"connect\":[\"bad\"],\"groups\":[{\"action\":\"create\",\"members\":[\"TABSENT\",\"N4\"]}]}";
            var core = new ReadyCore();
            var document = new FakeDocument { ThrowOnObjectsRead = true };
            var handler = CreateHandler(document, bridgeCore: core);

            var response = handler.ApplyEdit(body);

            Assert.False(response.Success);
            var issues = Element(response.Data).GetProperty("issues").EnumerateArray().ToArray();
            Assert.Equal(
                new[]
                {
                    ("/create/1/temp_id", "duplicate_temp_id", "T_OK"),
                    ("/create/2/temp_id", "invalid_temp_id", "N1"),
                    ("/disconnect/0", "unresolved_temp_reference", "TABSENT"),
                    ("/set_values/0/id", "invalid_component_reference", "N3"),
                    ("/connect/0", "invalid_flow", "bad"),
                    ("/groups/0/members/0", "unresolved_temp_reference", "TABSENT"),
                    ("/groups/0/members/1", "invalid_component_reference", "N4"),
                },
                issues.Select(issue => (
                    issue.GetProperty("path").GetString()!,
                    issue.GetProperty("code").GetString()!,
                    issue.GetProperty("value").GetString()!)).ToArray());
            Assert.Equal(0, core.StatusCallCount);
            Assert.Equal(0, document.ObjectsReadCount);
            Assert.Equal(0, document.ScheduleCount);
            Assert.Empty(document.ObjectsWithoutObservation);
        }

        [Fact]
        public void ApplyEdit_DescriptiveTempIdPreservesCorrelationAndReceipt()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch = 0,
                create = new[] { new { temp_id = "TActorSetControl", type = "slider" } },
                set_values = new[] { new { id = "TActorSetControl", value = 3m } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            var summary = data.GetProperty("edit_summary");
            Assert.Equal(1, summary.GetProperty("created").GetInt32());
            Assert.True(summary.GetProperty("temp_id_map").TryGetProperty("TActorSetControl", out _));
            Assert.True(summary.GetProperty("instance_guids").TryGetProperty("TActorSetControl", out _));
            var errors = summary.GetProperty("errors");
            if (errors.ValueKind == JsonValueKind.Array)
            {
                Assert.DoesNotContain(
                    errors.EnumerateArray().Select(error => error.GetString()),
                    error => error?.Contains("unknown ID") == true);
            }
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Single(document.Objects);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_SuccessfulCreateCountsConfirmedAddAndReturnsReceipt()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch = 0,
                create = new[] { new { temp_id = "T1", type = "slider" } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("created").GetInt32());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Single(document.Objects);
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_CreateFalseReturnDoesNotManufactureCommit()
        {
            var document = new FakeDocument { AddResult = false };
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch = 0,
                create = new[] { new { temp_id = "T1", type = "slider" } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(0, data.GetProperty("edit_summary").GetProperty("created").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Empty(document.Objects);
            Assert.Equal(
                "no_solve_relevant_mutation_committed",
                data.GetProperty("solve_readiness_receipt").GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_MutatingGroupDeleteOmitsReceipt()
        {
            var group = new GH_Group(Guid.NewGuid());
            var document = new FakeDocument(group);
            var handler = CreateHandler(document);
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            var epoch = snapshot.GetProperty("epoch").GetInt32();
            var groupId = snapshot.GetProperty("components")[0].GetProperty("id").GetString();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                groups = new[] { new { action = "delete", id = groupId } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Empty(document.Objects);
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_GroupOnlySnapshotFailureWrapperOmitsReceipt()
        {
            var group = new GH_Group(Guid.NewGuid());
            var document = new FakeDocument(group);
            var handler = CreateHandler(document);
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            var epoch = snapshot.GetProperty("epoch").GetInt32();
            var groupId = snapshot.GetProperty("components")[0].GetProperty("id").GetString();
            document.ThrowOnObjectsReadAt = document.ObjectsReadCount + 2;

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                groups = new[] { new { action = "delete", id = groupId } },
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Empty(document.ObjectsWithoutObservation);
            Assert.True(data.TryGetProperty("snapshot_failure", out _));
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
        }

        [Fact]
        public void ApplyEdit_GroupOnlyOuterFailureOmitsReceipt()
        {
            var group = new GH_Group(Guid.NewGuid());
            var document = new FakeDocument(group);
            var handler = CreateHandler(document);
            var snapshot = Element(handler.TakeSnapshot(null).Data);
            var epoch = snapshot.GetProperty("epoch").GetInt32();
            var groupId = snapshot.GetProperty("components")[0].GetProperty("id").GetString();
            ((FakeCanvas)ActiveCanvasProperty.GetValue(null)!).ThrowOnRefresh = true;

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                groups = new[] { new { action = "delete", id = groupId } },
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal("apply_edit_failed", data.GetProperty("error").GetString());
            Assert.Empty(document.ObjectsWithoutObservation);
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
        }

        [Fact]
        public void ApplyEdit_PartialCommittedBatchRetainsReceiptAndSchedulesOnce()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new object[]
                {
                    new { id = "C1", value = 7m },
                    new { id = "C999", value = 9m },
                },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(7m, slider.TypedSlider!.Value);
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("values_set").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_CommittedBatchReturnsPendingReceiptAndSchedulesOnce()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 3m } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            Assert.Equal(3m, slider.TypedSlider!.Value);
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("values_set").GetInt32());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("edit_summary").GetProperty("errors").ValueKind);
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_CommittedBatchWithLockedSolverReturnsNonreadyReceiptWithoutScheduling()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document, globalSolutionsEnabled: false);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 4m } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            var receipt = data.GetProperty("solve_readiness_receipt");
            Assert.Equal("solver_locked", receipt.GetProperty("status").GetString());
            Assert.Equal("solver_locked", receipt.GetProperty("reason").GetString());
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_CommittedBatchWithUnknownScheduleReturnsUnknownReceiptWithoutRetry()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid());
            var document = new FakeDocument(slider) { ThrowOnSchedule = true };
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 6m } },
            }));

            Assert.True(response.Success);
            var data = Element(response.Data);
            var receipt = data.GetProperty("solve_readiness_receipt");
            Assert.Equal("unknown", receipt.GetProperty("status").GetString());
            Assert.Equal("schedule_acceptance_unknown", receipt.GetProperty("reason").GetString());
            Assert.Equal(1, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_ExceptionAfterCommitRetainsCountsAndReceipt()
        {
            var slider = new GH_NumberSlider(Guid.NewGuid()) { ThrowOnExpire = true };
            var document = new FakeDocument(slider);
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(JsonSerializer.Serialize(new
            {
                epoch,
                set_values = new[] { new { id = "C1", value = 11m } },
            }));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal("apply_edit_failed", data.GetProperty("error").GetString());
            Assert.Equal(1, data.GetProperty("edit_summary").GetProperty("values_set").GetInt32());
            Assert.Equal("pending", data.GetProperty("solve_readiness_receipt").GetProperty("status").GetString());
            Assert.Equal(11m, slider.TypedSlider!.Value);
            Assert.Equal(1, document.ScheduleCount);
        }

        private static JsonElement[] RefusedRequirements(ApiResponse response, FakeDocument document, int objects)
        {
            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal("gh_edit_requirement_failed", data.GetProperty("error").GetString());
            Assert.EndsWith("Nothing was changed.", data.GetProperty("message").GetString());
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
            Assert.Equal(0, document.ScheduleCount);
            Assert.Equal(objects, document.ObjectsWithoutObservation.Count);
            return data.GetProperty("failed").EnumerateArray().ToArray();
        }

        private static string Failure(JsonElement failed) =>
            $"{failed.GetProperty("requirement").GetString()}|{failed.GetProperty("expected").GetRawText()}|{failed.GetProperty("actual").GetRawText()}";

        private static string EditBody(int epoch, string require) =>
            "{\"epoch\":" + epoch + ",\"require\":" + require + ",\"create\":[{\"temp_id\":\"T1\",\"type\":\"slider\"}]}";

        private const string AllRequirements =
            "{\"empty_document\":true,\"rhino_document_serial\":12,\"rhino_units\":\"Millimeters\"}";

        [Fact]
        public void ApplyEdit_RequireEmpty_RefusesDocumentWithObjects()
        {
            var document = new FakeDocument(new GH_NumberSlider(Guid.NewGuid()));
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(EditBody(epoch, "{\"empty_document\":true}"));

            Assert.Equal("empty_document|0|1", Failure(Assert.Single(RefusedRequirements(response, document, 1))));
        }

        [Fact]
        public void ApplyEdit_RequireEmpty_RefusesUnreadableDocument()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();
            document.ThrowOnObjectsRead = true;

            var response = handler.ApplyEdit(EditBody(epoch, "{\"empty_document\":true}"));

            Assert.Equal("empty_document|0|null", Failure(Assert.Single(RefusedRequirements(response, document, 0))));
        }

        [Fact]
        public void ApplyEdit_RequireRhino_RefusesOtherSerial()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document, activeRhinoDocument: () => (13u, "Millimeters"));

            var response = handler.ApplyEdit(EditBody(0, AllRequirements));

            Assert.Equal("rhino_document_serial|12|13", Failure(Assert.Single(RefusedRequirements(response, document, 0))));
        }

        [Fact]
        public void ApplyEdit_RequireRhino_RefusesOtherUnits()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document, activeRhinoDocument: () => (12u, "Inches"));

            var response = handler.ApplyEdit(EditBody(0, AllRequirements));

            Assert.Equal("rhino_units|\"Millimeters\"|\"Inches\"", Failure(Assert.Single(RefusedRequirements(response, document, 0))));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ApplyEdit_RequireRhino_RefusesWhenNoRhinoDocument(bool throws)
        {
            var document = new FakeDocument();
            var handler = CreateHandler(
                document,
                activeRhinoDocument: () => throws ? throw new InvalidOperationException("no Rhino") : null);

            var response = handler.ApplyEdit(EditBody(0, AllRequirements));

            Assert.Equal(
                new[] { "rhino_document_serial|12|null", "rhino_units|\"Millimeters\"|null" },
                RefusedRequirements(response, document, 0).Select(Failure).ToArray());
        }

        [Fact]
        public void ApplyEdit_Require_ReportsEveryFailure()
        {
            var document = new FakeDocument(new GH_NumberSlider(Guid.NewGuid()));
            var handler = CreateHandler(document, activeRhinoDocument: () => (13u, "Inches"));
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(EditBody(epoch, AllRequirements));

            Assert.Equal(
                new[] { "empty_document|0|1", "rhino_document_serial|12|13", "rhino_units|\"Millimeters\"|\"Inches\"" },
                RefusedRequirements(response, document, 1).Select(Failure).ToArray());
        }

        [Theory]
        [InlineData("{\"empty_doc\":true}", "/require/empty_doc", "unknown_requirement")]
        [InlineData("{\"empty_document\":\"yes\"}", "/require/empty_document", "invalid_requirement")]
        [InlineData("{\"empty_document\":false}", "/require/empty_document", "invalid_requirement")]
        [InlineData("{\"rhino_document_serial\":0}", "/require/rhino_document_serial", "invalid_requirement")]
        [InlineData("{\"rhino_document_serial\":4294967296}", "/require/rhino_document_serial", "invalid_requirement")]
        [InlineData("{\"rhino_document_serial\":1.5}", "/require/rhino_document_serial", "invalid_requirement")]
        [InlineData("{\"rhino_units\":\"mm\"}", "/require/rhino_units", "invalid_requirement")]
        [InlineData("{\"rhino_units\":\"millimeters\"}", "/require/rhino_units", "invalid_requirement")]
        [InlineData("{\"rhino_units\":\"2\"}", "/require/rhino_units", "invalid_requirement")]
        [InlineData("[]", "/require", "invalid_requirement")]
        [InlineData("null", "/require", "invalid_requirement")]
        [InlineData("{}", "/require", "invalid_requirement")]
        public void ApplyEdit_Require_RefusesAWrongRequest(string require, string path, string code)
        {
            var document = new FakeDocument { ThrowOnObjectsRead = true };
            var handler = CreateHandler(document);

            var response = handler.ApplyEdit(EditBody(0, require));

            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal("gh_edit_admission_failed", data.GetProperty("error").GetString());
            var issue = Assert.Single(data.GetProperty("issues").EnumerateArray());
            Assert.Equal(path, issue.GetProperty("path").GetString());
            Assert.Equal(code, issue.GetProperty("code").GetString());
            Assert.Equal(0, document.ObjectsReadCount);
            Assert.Equal(0, document.ScheduleCount);
        }

        [Theory]
        [InlineData("requires")]
        [InlineData("Require")]
        [InlineData("requirements")]
        public void ApplyEdit_MisspelledRequire_IsRefused(string field)
        {
            var document = new FakeDocument(new GH_NumberSlider(Guid.NewGuid()));
            var handler = CreateHandler(document);
            var epoch = Element(handler.TakeSnapshot(null).Data).GetProperty("epoch").GetInt32();

            var response = handler.ApplyEdit(
                EditBody(epoch, "{\"empty_document\":true}").Replace("\"require\"", $"\"{field}\""));

            Assert.False(response.Success);
            var issue = Assert.Single(Element(response.Data).GetProperty("issues").EnumerateArray());
            Assert.Equal($"/{field}", issue.GetProperty("path").GetString());
            Assert.Equal("unknown_field_use_require", issue.GetProperty("code").GetString());
            Assert.Single(document.ObjectsWithoutObservation);
        }

        [Fact]
        public void ApplyEdit_RequireMet_Proceeds()
        {
            var document = new FakeDocument();
            var handler = CreateHandler(document, activeRhinoDocument: () => (12u, "Millimeters"));

            var response = handler.ApplyEdit(EditBody(0, AllRequirements));

            Assert.True(response.Success);
            Assert.Equal(1, Element(response.Data).GetProperty("edit_summary").GetProperty("created").GetInt32());
            Assert.Single(document.ObjectsWithoutObservation);
        }

        [Theory]
        [InlineData("{\"rhino_document_serial\":12}")]
        [InlineData("{\"rhino_units\":\"Millimeters\"}")]
        [InlineData(AllRequirements)]
        public void ApplyEdit_RequireRhino_ForAClosedDocument_IsRefusedWithItsText(string require)
        {
            // The active document is as 'require' asks, but the request names another one, which is closed.
            var document = new FakeDocument();
            var handler = CreateHandler(
                document,
                activeRhinoDocument: () => (12u, "Millimeters"),
                namedRhinoDocument: () => DocumentContext.ResolveDocument<object>(
                    DocumentContext.TargetDocumentSerialNumber,
                    _ => null,
                    () => new object(),
                    serial => new ClosedDocumentException("closed " + serial)));
            var body = EditBody(0, require).Replace("{\"epoch\"", "{\"documentSerialNumber\":7,\"epoch\"");

            var (json, status) = NativeGhBridgeRegistrar.RunOnUiThread(
                body, handler.ApplyEdit, TimeSpan.FromSeconds(10), null, null, work => work());

            Assert.Equal(400, status);
            Assert.Equal("closed 7", JsonDocument.Parse(json).RootElement.GetProperty("data").GetString());
            Assert.Empty(document.ObjectsWithoutObservation);
            Assert.Equal(0, document.ScheduleCount);
        }

        [Fact]
        public void ApplyEdit_RequireRhino_LooksTheNamedDocumentUpInDocumentContext()
        {
            // No Rhino here, so the lookup itself fails; where it fails shows that it is the real one.
            var document = new FakeDocument();
            var handler = new GrasshopperHandler(
                bridgeCore: new ReadyCore(),
                runningAsRhinoInside: () => false,
                activeRhinoDocument: () => (12u, "Millimeters"));
            CreateHandler(document); // sets the canvas

            var failure = Assert.ThrowsAny<Exception>(() => DocumentContext.WithDocument(7u, () => handler.ApplyEdit(EditBody(0, AllRequirements))));

            Assert.Contains("Rook.DocumentContext.GetDocument(", failure.ToString());
            Assert.Empty(document.ObjectsWithoutObservation);
        }

        [Theory]
        [InlineData("{\"epoch\":0,\"create\":[{\"temp_id\":\"T1\",\"type\":\"slider\"}]}")]
        [InlineData("{\"epoch\":0,\"require\":{\"empty_document\":true},\"create\":[{\"temp_id\":\"T1\",\"type\":\"slider\"}]}")]
        public void ApplyEdit_WithoutRhinoRequirement_NeverReadsRhino(string body)
        {
            var reads = 0;
            var document = new FakeDocument();
            var handler = CreateHandler(
                document,
                activeRhinoDocument: () => { reads++; return (12u, "Millimeters"); },
                namedRhinoDocument: () => { reads++; return null; });

            var response = handler.ApplyEdit(body);

            Assert.True(response.Success);
            Assert.Single(document.ObjectsWithoutObservation);
            Assert.Equal(0, reads);
        }

        private sealed class NullObjectsDocument { public object? Objects => null; }
        private sealed class NumberObjectsDocument { public object? Objects => 3; }
        private sealed class ThrowingObjectsDocument { public object? Objects => throw new InvalidOperationException("unreadable"); }

        [Fact]
        public void TryCountObjects_FailsOnUnreadableState()
        {
            var unreadable = new object[]
            {
                new object(),
                new NullObjectsDocument(),
                new NumberObjectsDocument(),
                new ThrowingObjectsDocument(),
            };

            Assert.All(unreadable, item => Assert.False(GrasshopperHandler.TryCountObjects(item, out _)));
        }

        [Fact]
        public void TryCountObjects_CountsGroups()
        {
            Assert.True(GrasshopperHandler.TryCountObjects(new FakeDocument(new GH_Group(Guid.NewGuid())), out var count));
            Assert.Equal(1, count);
        }

        [Fact]
        public void TakeSnapshot_ListsGhEditOptions()
        {
            var data = Element(CreateHandler(new FakeDocument()).TakeSnapshot(null).Data);

            Assert.Contains("require", data.GetProperty("gh_edit_options").EnumerateArray().Select(item => item.GetString()));
        }

        private const string ExpressionEntry =
            "\"guid\":\"9df5e896-552d-4c8c-b9ca-4fc147ffa022\",\"expression\":\"d/2\",\"variables\":[\"d\"]";
        private const string SliderEntry =
            "\"type\":\"slider\",\"min\":10,\"max\":120.5,\"value\":80.000125,\"decimals\":6";

        private static string CreateBody(params string[] entries) =>
            "{\"epoch\":0,\"create\":[" +
            string.Join(",", entries.Select((entry, index) => $"{{\"temp_id\":\"T{index + 1}\",{entry}}}")) + "]}";

        private static void AssertRefusedUntouched(ApiResponse response, FakeDocument document, string path, string code)
        {
            Assert.False(response.Success);
            var data = Element(response.Data);
            Assert.Equal("gh_edit_admission_failed", data.GetProperty("error").GetString());
            var issue = Assert.Single(data.GetProperty("issues").EnumerateArray());
            Assert.Equal(path, issue.GetProperty("path").GetString());
            Assert.Equal(code, issue.GetProperty("code").GetString());
            Assert.NotEqual(JsonValueKind.Null, issue.GetProperty("value").ValueKind);
            Assert.False(data.TryGetProperty("solve_readiness_receipt", out _));
            Assert.Empty(document.ObjectsWithoutObservation);
            Assert.Equal(0, document.ScheduleCount);
            Assert.Equal(0, document.EnabledSetCount);
        }

        [Theory]
        [InlineData("throws")]
        [InlineData("null")]
        [InlineData("other component")]
        [InlineData("formula not kept")]
        public void ApplyEdit_SecondExpressionFails_ChangesNothing(string failure)
        {
            var document = new FakeDocument();
            var made = 0;
            var handler = CreateHandler(document, editObjectFactory: (_, _) => ++made == 1
                ? new GhEditCreateSettingsTests.FakeExpression()
                : failure switch
                {
                    "throws" => throw new InvalidOperationException("no component"),
                    "null" => null,
                    "other component" => new GhEditCreateSettingsTests.FakeExpression { ComponentGuid = Guid.NewGuid() },
                    _ => new GhEditCreateSettingsTests.FakeExpression { IgnoreFormula = true },
                });

            var response = handler.ApplyEdit(CreateBody(ExpressionEntry, ExpressionEntry));

            AssertRefusedUntouched(response, document, "/create/1/expression", "expression_setup_failed");
            Assert.Equal(2, made);
        }

        [Fact]
        public void ApplyEdit_SecondSliderFails_ChangesNothing()
        {
            var document = new FakeDocument();
            var made = 0;
            var handler = CreateHandler(document, editObjectFactory: (_, _) => new GH_NumberSlider(
                Guid.NewGuid(),
                new GhEditCreateSettingsTests.RoundingSlider { AlwaysThreeDecimals = ++made == 2 }));

            var response = handler.ApplyEdit(CreateBody(SliderEntry, SliderEntry));

            AssertRefusedUntouched(response, document, "/create/1/decimals", "slider_setup_failed");
        }

        [Theory]
        [InlineData("\"nick\":42", "nick", "invalid_nick")]
        [InlineData("\"pos\":[300,\"bad\"]", "pos", "invalid_pos")]
        [InlineData("\"pos\":[300]", "pos", "invalid_pos")]
        [InlineData("\"pos\":[1e60,0]", "pos", "invalid_pos")]
        [InlineData("\"pos\":\"left\"", "pos", "invalid_pos")]
        public void ApplyEdit_SecondEntryWithBadNickOrPosition_ChangesNothing(string extra, string field, string code)
        {
            foreach (var second in new[] { ExpressionEntry, SliderEntry })
            {
                var document = new FakeDocument();
                var handler = CreateHandler(document, editObjectFactory: MakeFake);

                var response = handler.ApplyEdit(CreateBody(SliderEntry, second + "," + extra));

                AssertRefusedUntouched(response, document, $"/create/1/{field}", code);
            }
        }

        [Fact]
        public void ApplyEdit_SecondEntryWithoutAttributes_ChangesNothing()
        {
            var document = new FakeDocument();
            var made = 0;
            var handler = CreateHandler(document, editObjectFactory: (_, _) =>
                new GhEditCreateSettingsTests.FakeExpression { ThrowOnCreateAttributes = ++made == 2 });

            var response = handler.ApplyEdit(CreateBody(ExpressionEntry, ExpressionEntry));

            AssertRefusedUntouched(response, document, "/create/1/expression", "expression_setup_failed");
        }

        [Fact]
        public void ApplyEdit_RefusedCreateSetting_IssuesNoReceipt()
        {
            var issued = 0;
            var registry = new GhSolveReceiptRegistry(idFactory: () => $"receipt-{++issued}");
            var handler = CreateHandler(new FakeDocument(), registry: registry, editObjectFactory: (_, _) => null);

            Assert.False(handler.ApplyEdit(CreateBody(ExpressionEntry)).Success);
            Assert.Equal(0, issued);

            // The same registry does count an edit that goes ahead.
            Assert.True(handler.ApplyEdit(CreateBody("\"type\":\"slider\"")).Success);
            Assert.NotEqual(0, issued);
        }

        private static object MakeFake(GrasshopperHandler.EditObjectKind kind, Assembly assembly) =>
            kind == GrasshopperHandler.EditObjectKind.Expression
                ? new GhEditCreateSettingsTests.FakeExpression()
                : new GH_NumberSlider(Guid.NewGuid(), new GhEditCreateSettingsTests.RoundingSlider());

        [Fact]
        public void ApplyEdit_InvalidCreateSetting_NeverMakesAnObject()
        {
            var document = new FakeDocument();
            var made = 0;
            var handler = CreateHandler(document, editObjectFactory: (_, _) => { made++; return null; });

            var response = handler.ApplyEdit(CreateBody(
                ExpressionEntry, "\"type\":\"slider\",\"min\":0,\"max\":10,\"value\":5,\"decimals\":7"));

            Assert.Equal(
                "/create/1/decimals",
                Assert.Single(Element(response.Data).GetProperty("issues").EnumerateArray()).GetProperty("path").GetString());
            Assert.Equal(0, made);
        }

        [Fact]
        public void ApplyEdit_AddsThePreparedObjects()
        {
            var document = new FakeDocument();
            var made = new List<object>();
            var handler = CreateHandler(document, editObjectFactory: (kind, _) =>
            {
                made.Add(kind == GrasshopperHandler.EditObjectKind.Expression
                    ? new GhEditCreateSettingsTests.FakeExpression()
                    : new GH_NumberSlider(Guid.NewGuid(), new GhEditCreateSettingsTests.RoundingSlider()));
                return made.Last();
            });

            var response = handler.ApplyEdit(CreateBody(
                ExpressionEntry + ",\"nick\":\"half\",\"pos\":[300,40]",
                SliderEntry + ",\"nick\":\"width\",\"pos\":[20,60]"));

            Assert.True(response.Success);
            var summary = Element(response.Data).GetProperty("edit_summary");
            Assert.Equal(2, summary.GetProperty("created").GetInt32());
            Assert.Equal(JsonValueKind.Null, summary.GetProperty("errors").ValueKind);
            foreach (var map in new[] { "temp_id_map", "instance_guids" })
                Assert.Equal(new[] { "T1", "T2" }, summary.GetProperty(map).EnumerateObject().Select(item => item.Name));
            Assert.Equal(2, made.Count);
            Assert.Equal(2, document.ObjectsWithoutObservation.Count);
            Assert.Same(made[0], document.ObjectsWithoutObservation[0]);
            Assert.Same(made[1], document.ObjectsWithoutObservation[1]);
            var expression = (GhEditCreateSettingsTests.FakeExpression)made[0];
            Assert.Equal(("half", 300f, 40f), (expression.NickName, expression.Attributes!.Pivot.X, expression.Attributes.Pivot.Y));
            var slider = (GH_NumberSlider)made[1];
            Assert.Equal(("width", 20f, 60f), (slider.NickName, slider.Attributes!.Pivot.X, slider.Attributes.Pivot.Y));
            Assert.Equal(80.000125m, ((GhEditCreateSettingsTests.RoundingSlider)slider.Slider).Value);
        }

        [Fact]
        public void ApplyEdit_PlainEntries_TakeTodaysPath()
        {
            var document = new FakeDocument();
            var made = 0;
            var handler = CreateHandler(document, editObjectFactory: (_, _) => { made++; return null; });

            var response = handler.ApplyEdit(CreateBody(
                "\"guid\":\"9df5e896-552d-4c8c-b9ca-4fc147ffa022\"",
                "\"type\":\"slider\",\"value\":5"));

            var summary = Element(response.Data).GetProperty("edit_summary");
            Assert.Equal(1, summary.GetProperty("created").GetInt32());
            Assert.Single(summary.GetProperty("errors").EnumerateArray());
            Assert.Equal(0, made);
        }

        [Fact]
        public void ApplyEdit_SliderWithoutTheNewFields_IsSetUpAsBefore()
        {
            var slider = new GhEditCreateSettingsTests.RoundingSlider();
            GhEditCreateSettingsTests.SliderOfNewObjects = slider;
            try
            {
                var response = CreateHandler(new FakeDocument()).ApplyEdit(CreateBody(
                    "\"type\":\"slider\",\"nick\":\"w\",\"min\":10,\"max\":100,\"value\":80.1254"));

                Assert.True(response.Success);
            }
            finally
            {
                GhEditCreateSettingsTests.SliderOfNewObjects = null;
            }

            // Rounded by the slider to its own three decimals, not refused.
            Assert.Equal((10m, 100m, 80.125m, 3), (slider.Minimum, slider.Maximum, slider.Value, slider.DecimalPlaces));
        }

        [Fact]
        public void TakeSnapshot_ListsTheCreateSettings()
        {
            var data = Element(CreateHandler(new FakeDocument()).TakeSnapshot(null).Data);

            Assert.Equal(
                new[] { "require", "expression", "variables", "decimals", "whole" },
                data.GetProperty("gh_edit_options").EnumerateArray().Select(item => item.GetString()));
        }

        private static GrasshopperHandler CreateHandler(
            object document,
            bool globalSolutionsEnabled = true,
            GhSolveReceiptRegistry? registry = null,
            bool throwOnRefresh = false,
            ReadyCore? bridgeCore = null,
            Func<(uint Serial, string Units)?>? activeRhinoDocument = null,
            Func<object?>? namedRhinoDocument = null,
            Func<GrasshopperHandler.EditObjectKind, Assembly, object?>? editObjectFactory = null)
        {
            FakeDocument.EnableSolutions = globalSolutionsEnabled;
            ActiveCanvasProperty.SetValue(null, new FakeCanvas(document) { ThrowOnRefresh = throwOnRefresh });
            return new GrasshopperHandler(
                bridgeCore: bridgeCore ?? new ReadyCore(),
                runningAsRhinoInside: () => false,
                solveReceiptRegistry: registry ?? new GhSolveReceiptRegistry(),
                solutionLifecycleAdapter: new GhSolutionLifecycleAdapter(),
                canvasDocumentLifecycleAdapter: new GhCanvasDocumentLifecycleAdapter(),
                activeRhinoDocument: activeRhinoDocument,
                namedRhinoDocument: namedRhinoDocument ?? (() => null),
                editObjectFactory: editObjectFactory);
        }

        private static JsonElement Element(object? value) => JsonSerializer.SerializeToElement(value);

        private static PropertyInfo CreateActiveCanvasProperty()
        {
            var existing = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(assembly => assembly.GetName().Name == "Grasshopper")
                ?.GetType("Grasshopper.Instances")
                ?.GetProperty("ActiveCanvas", BindingFlags.Public | BindingFlags.Static);
            if (existing != null)
            {
                var grasshopperAssembly = existing.DeclaringType!.Assembly;
                var existingModule = (grasshopperAssembly as AssemblyBuilder)?.GetDynamicModule("Grasshopper");
                if (existingModule != null)
                {
                    var paramInterface = grasshopperAssembly.GetType("Grasshopper.Kernel.IGH_Param");
                    if (paramInterface is null)
                    {
                        DefineGrasshopperParamTypes(existingModule);
                    }
                    else if (grasshopperAssembly.GetType("Grasshopper.Tests.ReceiptParam") is null)
                    {
                        DefineGrasshopperReceiptParam(existingModule, paramInterface);
                    }
                    if (grasshopperAssembly.GetType("Grasshopper.Kernel.Special.GH_NumberSlider") is null)
                    {
                        DefineGrasshopperNumberSlider(existingModule);
                    }
                }
                return existing;
            }

            var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(
                new AssemblyName("Grasshopper"),
                AssemblyBuilderAccess.Run);
            var module = assembly.DefineDynamicModule("Grasshopper");
            DefineGrasshopperParamTypes(module);
            var type = module.DefineType(
                "Grasshopper.Instances",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var field = type.DefineField("_activeCanvas", typeof(object), FieldAttributes.Private | FieldAttributes.Static);
            var property = type.DefineProperty("ActiveCanvas", PropertyAttributes.None, typeof(object), Type.EmptyTypes);
            var getter = type.DefineMethod(
                "get_ActiveCanvas",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(object),
                Type.EmptyTypes);
            var getterIl = getter.GetILGenerator();
            getterIl.Emit(OpCodes.Ldsfld, field);
            getterIl.Emit(OpCodes.Ret);
            var setter = type.DefineMethod(
                "set_ActiveCanvas",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                null,
                new[] { typeof(object) });
            var setterIl = setter.GetILGenerator();
            setterIl.Emit(OpCodes.Ldarg_0);
            setterIl.Emit(OpCodes.Stsfld, field);
            setterIl.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
            property.SetSetMethod(setter);
            return type.CreateType()!.GetProperty("ActiveCanvas", BindingFlags.Public | BindingFlags.Static)!;
        }

        private static void DefineGrasshopperParamTypes(ModuleBuilder module)
        {
            var paramInterface = module.DefineType(
                "Grasshopper.Kernel.IGH_Param",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract)
                .CreateType()!;
            DefineGrasshopperReceiptParam(module, paramInterface);
            DefineGrasshopperNumberSlider(module);
        }

        private static Type DefineGrasshopperNumberSlider(ModuleBuilder module)
        {
            var type = module.DefineType(
                "Grasshopper.Kernel.Special.GH_NumberSlider",
                TypeAttributes.Public | TypeAttributes.Class);
            var guidField = type.DefineField("_instanceGuid", typeof(Guid), FieldAttributes.Private);
            var nickField = type.DefineField("_nickName", typeof(string), FieldAttributes.Private);
            var constructor = type.DefineConstructor(
                MethodAttributes.Public,
                CallingConventions.Standard,
                Type.EmptyTypes);
            var constructorIl = constructor.GetILGenerator();
            constructorIl.Emit(OpCodes.Ldarg_0);
            constructorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            constructorIl.Emit(OpCodes.Ldarg_0);
            constructorIl.Emit(OpCodes.Call, typeof(Guid).GetMethod(nameof(Guid.NewGuid), BindingFlags.Public | BindingFlags.Static)!);
            constructorIl.Emit(OpCodes.Stfld, guidField);
            constructorIl.Emit(OpCodes.Ret);
            DefineReadOnlyProperty(type, "InstanceGuid", typeof(Guid), guidField);
            DefineReadWriteProperty(type, "NickName", typeof(string), nickField);
            GhEditCreateSettingsTests.DefineSliderProperty(type);
            var expire = type.DefineMethod("ExpireSolution", MethodAttributes.Public, typeof(void), new[] { typeof(bool) });
            expire.GetILGenerator().Emit(OpCodes.Ret);
            return type.CreateType()!;
        }

        private static Type DefineGrasshopperReceiptParam(ModuleBuilder module, Type paramInterface)
        {
            var type = module.DefineType(
                "Grasshopper.Tests.ReceiptParam",
                TypeAttributes.Public | TypeAttributes.Class);
            type.AddInterfaceImplementation(paramInterface);

            var guidField = type.DefineField("_instanceGuid", typeof(Guid), FieldAttributes.Private);
            var addCallsField = type.DefineField("_addCalls", typeof(int), FieldAttributes.Private);
            var removeCallsField = type.DefineField("_removeCalls", typeof(int), FieldAttributes.Private);
            var constructor = type.DefineConstructor(
                MethodAttributes.Public,
                CallingConventions.Standard,
                new[] { typeof(Guid) });
            var constructorIl = constructor.GetILGenerator();
            constructorIl.Emit(OpCodes.Ldarg_0);
            constructorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            constructorIl.Emit(OpCodes.Ldarg_0);
            constructorIl.Emit(OpCodes.Ldarg_1);
            constructorIl.Emit(OpCodes.Stfld, guidField);
            constructorIl.Emit(OpCodes.Ret);

            DefineReadOnlyProperty(type, "InstanceGuid", typeof(Guid), guidField);
            DefineReadOnlyProperty(type, "AddCalls", typeof(int), addCallsField);
            DefineReadOnlyProperty(type, "RemoveCalls", typeof(int), removeCallsField);
            DefineNullProperty(type, "Sources");
            DefineNullProperty(type, "Recipients");
            DefineCountingMethod(type, "AddSource", paramInterface, addCallsField);
            DefineCountingMethod(type, "RemoveSource", paramInterface, removeCallsField);
            var expire = type.DefineMethod("ExpireSolution", MethodAttributes.Public, typeof(void), new[] { typeof(bool) });
            var expireIl = expire.GetILGenerator();
            expireIl.Emit(OpCodes.Ret);
            return type.CreateType()!;
        }

        private static void DefineReadOnlyProperty(
            TypeBuilder type,
            string name,
            Type propertyType,
            FieldBuilder field)
        {
            var property = type.DefineProperty(name, PropertyAttributes.None, propertyType, Type.EmptyTypes);
            var getter = type.DefineMethod(
                $"get_{name}",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                propertyType,
                Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
        }

        private static void DefineNullProperty(TypeBuilder type, string name)
        {
            var property = type.DefineProperty(name, PropertyAttributes.None, typeof(object), Type.EmptyTypes);
            var getter = type.DefineMethod(
                $"get_{name}",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(object),
                Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
        }

        private static void DefineReadWriteProperty(
            TypeBuilder type,
            string name,
            Type propertyType,
            FieldBuilder field)
        {
            var property = type.DefineProperty(name, PropertyAttributes.None, propertyType, Type.EmptyTypes);
            var getter = type.DefineMethod(
                $"get_{name}",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                propertyType,
                Type.EmptyTypes);
            var getterIl = getter.GetILGenerator();
            getterIl.Emit(OpCodes.Ldarg_0);
            getterIl.Emit(OpCodes.Ldfld, field);
            getterIl.Emit(OpCodes.Ret);
            var setter = type.DefineMethod(
                $"set_{name}",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(void),
                new[] { propertyType });
            var setterIl = setter.GetILGenerator();
            setterIl.Emit(OpCodes.Ldarg_0);
            setterIl.Emit(OpCodes.Ldarg_1);
            setterIl.Emit(OpCodes.Stfld, field);
            setterIl.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
            property.SetSetMethod(setter);
        }

        private static void DefineCountingMethod(
            TypeBuilder type,
            string name,
            Type paramInterface,
            FieldBuilder counter)
        {
            var method = type.DefineMethod(name, MethodAttributes.Public, typeof(void), new[] { paramInterface });
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, counter);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, counter);
            il.Emit(OpCodes.Ret);
        }

        private static object CreateDynamicParam(Guid guid)
        {
            var grasshopperAssembly = AppDomain.CurrentDomain.GetAssemblies()
                .Single(assembly => assembly.GetName().Name == "Grasshopper");
            var type = grasshopperAssembly.GetType("Grasshopper.Tests.ReceiptParam");
            if (type is null)
            {
                var paramInterface = grasshopperAssembly.GetType("Grasshopper.Kernel.IGH_Param")
                    ?? throw new InvalidOperationException("Grasshopper.Kernel.IGH_Param test type is unavailable");
                var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(
                    new AssemblyName($"Rook.Tests.ReceiptParam.{Guid.NewGuid():N}"),
                    AssemblyBuilderAccess.Run);
                type = DefineGrasshopperReceiptParam(
                    assembly.DefineDynamicModule("ReceiptParam"),
                    paramInterface);
            }
            return Activator.CreateInstance(type, guid)!;
        }

        private static int GetDynamicParamCount(object param, string propertyName) =>
            (int)param.GetType().GetProperty(propertyName)!.GetValue(param)!;

        private sealed class ReadyCore : IGrasshopperCore
        {
            public int StatusCallCount { get; private set; }

            public BridgeResult<GrasshopperStatusDto> GetStatus()
            {
                StatusCallCount++;
                return BridgeResult<GrasshopperStatusDto>.Ok(new GrasshopperStatusDto
                {
                    Available = true,
                    HasActiveCanvas = true,
                    HasActiveDocument = true,
                    CanvasVisible = true,
                    ReadyForEdit = true,
                });
            }

            public BridgeResult<GrasshopperDocumentInfoDto> GetDocumentInfo() =>
                BridgeResult<GrasshopperDocumentInfoDto>.Ok(new GrasshopperDocumentInfoDto());

            public BridgeResult<GrasshopperQueryDto> QueryDocument() =>
                BridgeResult<GrasshopperQueryDto>.Ok(new GrasshopperQueryDto());

            public BridgeResult<GrasshopperSelectionDto> GetSelection() =>
                BridgeResult<GrasshopperSelectionDto>.Ok(new GrasshopperSelectionDto());
        }

        public sealed class FakeCanvasDocumentChangedEventArgs : EventArgs
        {
            public FakeCanvasDocumentChangedEventArgs(object? oldDocument, object? newDocument)
            {
                OldDocument = oldDocument;
                NewDocument = newDocument;
            }

            public object? OldDocument { get; }
            public object? NewDocument { get; }
        }

        public sealed class FakeCanvas
        {
            public FakeCanvas(object document) => Document = document;

            public object? Document { get; private set; }
            public bool ThrowOnRefresh { get; set; }
            public event EventHandler<FakeCanvasDocumentChangedEventArgs>? DocumentChanged;

            public void Refresh()
            {
                if (ThrowOnRefresh)
                    throw new InvalidOperationException("refresh failed after group mutation");
            }
        }

        private sealed class FixedDispatchSource : IGrasshopperDispatchSource
        {
            private readonly object _canvas;
            private readonly object _document;

            internal FixedDispatchSource(object canvas, object document)
            {
                _canvas = canvas;
                _document = document;
            }

            public GrasshopperDispatchCapture Capture() =>
                GrasshopperDispatchCapture.Available(
                    typeof(FixedDispatchSource).Assembly,
                    _canvas,
                    _document);
        }

        public sealed class FakeSolutionEventArgs : EventArgs
        {
            public FakeSolutionEventArgs(object document) => Document = document;
            public object Document { get; }
        }

        public sealed class FakeDocument
        {
            private readonly List<object> _objects;

            public FakeDocument(params object[] objects) => _objects = objects.ToList();

            public static bool EnableSolutions { get; set; } = true;
            public Guid DocumentID { get; set; } = Guid.NewGuid();
            public ulong RuntimeID { get; set; }
            private bool _enabled = true;
            public int EnabledSetCount { get; private set; }
            public bool Enabled { get => _enabled; set { _enabled = value; EnabledSetCount++; } }
            public bool ThrowOnObjectsRead { get; set; }
            public int? ThrowOnObjectsReadAt { get; set; }
            public int ObjectsReadCount { get; private set; }
            public IReadOnlyList<object> Objects
            {
                get
                {
                    ObjectsReadCount++;
                    if (ThrowOnObjectsRead)
                    {
                        throw new InvalidOperationException("objects unavailable before reservation");
                    }
                    if (ThrowOnObjectsReadAt == ObjectsReadCount)
                    {
                        throw new InvalidOperationException("objects unavailable during structural snapshot");
                    }

                    return _objects;
                }
            }
            public IReadOnlyList<object> ObjectsWithoutObservation => _objects;
            public int ScheduleCount { get; private set; }
            public bool ThrowOnSchedule { get; set; }
            public bool AddResult { get; set; } = true;
            public bool RemoveResult { get; set; } = true;
            public FakeUndoUtil UndoUtil { get; } = new();
            public event EventHandler<FakeSolutionEventArgs>? SolutionStart;
            public event EventHandler<FakeSolutionEventArgs>? SolutionEnd;

            public void ScheduleSolution(int delayMs)
            {
                ScheduleCount++;
                if (ThrowOnSchedule)
                {
                    throw new InvalidOperationException("schedule acceptance unknown");
                }
            }

            public bool RemoveObject(FakeAttributes attributes, bool update)
            {
                if (RemoveResult)
                    _objects.Remove(attributes.Owner);
                return RemoveResult;
            }

            public bool AddObject(object component, bool update)
            {
                if (AddResult)
                    _objects.Add(component);
                return AddResult;
            }
        }

        public sealed class FakeDocumentWithoutRemove
        {
            public FakeDocumentWithoutRemove(params object[] objects) => Objects = objects.ToList();
            public bool Enabled { get; set; } = true;
            public IReadOnlyList<object> Objects { get; }
            public int ScheduleCount { get; private set; }
            public FakeUndoUtil UndoUtil { get; } = new();
            public event EventHandler<FakeSolutionEventArgs>? SolutionStart;
            public event EventHandler<FakeSolutionEventArgs>? SolutionEnd;
            public void ScheduleSolution(int delayMs) => ScheduleCount++;
        }

        public sealed class FakeUndoUtil
        {
            public void RecordGenericObjectEvent(string name, object documentObject) { }
        }

        public sealed class GH_NumberSlider
        {
            public GH_NumberSlider(Guid instanceGuid, object? slider = null)
            {
                InstanceGuid = instanceGuid;
                Slider = slider ?? new FakeSlider();
                TypedSlider = Slider as FakeSlider;
            }

            public Guid InstanceGuid { get; }
            public object Slider { get; }
            public FakeSlider? TypedSlider { get; }
            public bool ThrowOnExpire { get; set; }
            public string NickName { get; set; } = "";
            public GhEditCreateSettingsTests.FakeAttributes? Attributes { get; private set; }
            public void CreateAttributes() => Attributes = new GhEditCreateSettingsTests.FakeAttributes();

            public void ExpireSolution(bool recompute)
            {
                if (ThrowOnExpire)
                {
                    throw new InvalidOperationException("expire failed after commit");
                }
            }
        }

        public sealed class FakeAttributes
        {
            public FakeAttributes(object owner) => Owner = owner;
            public object Owner { get; }
        }

        public sealed class FakeDeletableComponent
        {
            public FakeDeletableComponent(Guid instanceGuid)
            {
                InstanceGuid = instanceGuid;
                Attributes = new FakeAttributes(this);
            }

            public Guid InstanceGuid { get; }
            public FakeAttributes Attributes { get; }
            public void ExpireSolution(bool recompute) { }
        }

        public sealed class FakeSimpleParam
        {
            public FakeSimpleParam(Guid instanceGuid) => InstanceGuid = instanceGuid;
            public Guid InstanceGuid { get; }
            public object? Sources => null;
            public object? Recipients => null;
            public void ExpireSolution(bool recompute) { }
        }

        public sealed class GH_Group
        {
            public GH_Group(Guid instanceGuid)
            {
                InstanceGuid = instanceGuid;
                Attributes = new FakeAttributes(this);
            }

            public Guid InstanceGuid { get; }
            public string NickName { get; set; } = "Group";
            public string Description { get; set; } = string.Empty;
            public FakeAttributes Attributes { get; }
            public IEnumerable<Guid> ObjectIDs() => Array.Empty<Guid>();
        }

        public sealed class MissingValueSlider
        {
            public decimal Minimum { get; set; }
            public decimal Maximum { get; set; } = 100m;
        }

        public sealed class FakeSlider
        {
            private decimal _value;
            private decimal _minimum;

            public bool ThrowOnMinimumSet { get; set; }
            public decimal Minimum
            {
                get => _minimum;
                set
                {
                    if (ThrowOnMinimumSet)
                    {
                        throw new InvalidOperationException("minimum mutation failed");
                    }

                    _minimum = value;
                }
            }
            public decimal Maximum { get; set; } = 100m;
            public bool ThrowOnValueSet { get; set; }
            public decimal Value
            {
                get => _value;
                set
                {
                    if (ThrowOnValueSet)
                    {
                        throw new InvalidOperationException("value mutation failed");
                    }

                    _value = value;
                }
            }
        }

        public sealed class FakeScriptComponent
        {
            public FakeScriptComponent(Guid instanceGuid) => InstanceGuid = instanceGuid;

            public Guid InstanceGuid { get; }
            public string Source { get; private set; } = string.Empty;
            public bool ThrowOnExpire { get; set; }
            public bool ThrowOnSetSource { get; set; }

            public void SetSource(string source)
            {
                if (ThrowOnSetSource)
                {
                    throw new InvalidOperationException("source mutation failed");
                }

                Source = source;
            }

            public bool TryGetSource(out string source)
            {
                source = Source;
                return true;
            }

            public void ExpireSolution(bool recompute)
            {
                if (ThrowOnExpire)
                {
                    throw new InvalidOperationException("expire failed after script commit");
                }
            }
        }

        public sealed class FakeLegacyScriptComponent
        {
            public FakeLegacyScriptComponent(Guid instanceGuid) => InstanceGuid = instanceGuid;
            public Guid InstanceGuid { get; }
            public object? ScriptSource => null;
        }
    }
}
