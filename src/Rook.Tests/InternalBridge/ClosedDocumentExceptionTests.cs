using System;
using System.Text.Json;
using Rook.Handlers;
using Rook.InternalBridge;
using Xunit;

namespace Rook.Tests.InternalBridge
{
    public sealed class ClosedDocumentExceptionTests
    {
        // Written out on purpose: the C++ side (Handlers/ScriptDocument.h) must say
        // the same, character by character.
        private const string SavedActive =
            "The document that this call names (documentSerialNumber 7) is not open: it was closed or " +
            "replaced, or the number is wrong. No open document was changed. The active document is " +
            "'part.3dm' (documentSerialNumber 9). In a RookChat conversation, ask the user to reopen " +
            "the conversation with the + button in that document's Rook panel. Otherwise read that " +
            "document with rhino_document first, then repeat the call with documentSerialNumber 9.";

        private const string UnsavedActive =
            "The document that this call names (documentSerialNumber 7) is not open: it was closed or " +
            "replaced, or the number is wrong. No open document was changed. The active document is " +
            "a new, unsaved one (documentSerialNumber 9). In a RookChat conversation, ask the user to " +
            "reopen the conversation with the + button in that document's Rook panel. Otherwise read " +
            "that document with rhino_document first, then repeat the call with documentSerialNumber 9.";

        private const string NoneActive =
            "The document that this call names (documentSerialNumber 7) is not open: it was closed or " +
            "replaced, or the number is wrong. No open document was changed. No document is active. " +
            "Ask the user to open one.";

        [Fact]
        public void Describe_SavedActiveDocument_IsNamed()
        {
            Assert.Equal(
                SavedActive,
                ClosedDocumentException.Describe(7, 9, "part.3dm", @"C:\work\part.3dm"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Describe_NeverSavedActiveDocument_IsCalledNewAndUnsaved(string? path)
        {
            Assert.Equal(UnsavedActive, ClosedDocumentException.Describe(7, 9, "Untitled", path));
        }

        [Fact]
        public void Describe_NoActiveDocument_AsksForOne()
        {
            Assert.Equal(NoneActive, ClosedDocumentException.Describe(7, null, null, null));
        }

        [Fact]
        public void Bridge_OperationThatAsksForNoDocument_RunsThoughTheNamedOneIsClosed()
        {
            var (json, status) = Run(_ => new ApiResponse { Success = true, Data = "done" });

            Assert.Equal(200, status);
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("done", doc.RootElement.GetProperty("data").GetString());
        }

        [Fact]
        public void Bridge_OperationThatAsksForTheClosedDocument_AnswersWithTheWholeText()
        {
            var (json, status) = Run(_ =>
            {
                DocumentContext.ResolveDocument<object>(
                    DocumentContext.TargetDocumentSerialNumber,
                    serial => null,
                    () => new object(),
                    serial => new ClosedDocumentException(
                        ClosedDocumentException.Describe(serial, 9, "part.3dm", @"C:\work\part.3dm")));
                return new ApiResponse { Success = true };
            });

            Assert.Equal(400, status);
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(SavedActive, doc.RootElement.GetProperty("data").GetString());
        }

        private static (string Json, int StatusCode) Run(Func<string, ApiResponse> operation) =>
            NativeGhBridgeRegistrar.RunOnUiThread(
                "{\"documentSerialNumber\":7}",
                operation,
                TimeSpan.FromSeconds(10),
                null,
                null,
                work => work());
    }
}
