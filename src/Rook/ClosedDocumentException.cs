using System;

namespace Rook
{
    /// <summary>
    /// A request names a Rhino document that is not open. It is an
    /// <see cref="InvalidOperationException"/> so that handlers which answer those
    /// with their message keep it.
    /// </summary>
    internal sealed class ClosedDocumentException : InvalidOperationException
    {
        internal ClosedDocumentException(string message)
            : base(message)
        {
        }

        // The same text as ClosedDocumentText in RookNative/Handlers/ScriptDocument.h.
        internal static string Describe(
            uint requested,
            uint? activeSerial,
            string? activeName,
            string? activePath)
        {
            var fact = $"The document that this call names (documentSerialNumber {requested}) is not open: " +
                "it was closed or replaced, or the number is wrong. No open document was changed. ";
            if (activeSerial == null)
                return fact + "No document is active. Ask the user to open one.";

            var name = string.IsNullOrEmpty(activePath) ? "a new, unsaved one" : $"'{activeName}'";
            // RookChat comes first: its conversations are locked to their document,
            // so a call with another number is refused there.
            return fact + $"The active document is {name} (documentSerialNumber {activeSerial}). " +
                "In a RookChat conversation, ask the user to reopen the conversation with the + button " +
                "in that document's Rook panel. Otherwise read that document with rhino_document first, " +
                $"then repeat the call with documentSerialNumber {activeSerial}.";
        }
    }
}
