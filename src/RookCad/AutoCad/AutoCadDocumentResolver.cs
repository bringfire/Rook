using System;
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal static class AutoCadDocumentResolver
    {
        public static bool TryResolveTargetDocument(
            string? requestedDocumentKey,
            out Document? document,
            out CadOpenDocumentSummary? summary,
            out CadApiResponse? error,
            bool requireActive = false,
            CadErrorCode nonActiveErrorCode = CadErrorCode.DocumentMismatch)
        {
            document = null;
            summary = null;
            error = null;

            var docs = Application.DocumentManager;
            var activeDoc = docs?.MdiActiveDocument;

            if (docs == null || docs.Count == 0 || activeDoc == null)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.NoActiveDocument,
                    "No active AutoCAD document is open.",
                    404);
                return false;
            }

            if (string.IsNullOrWhiteSpace(requestedDocumentKey))
            {
                document = activeDoc;
                summary = AutoCadStatusService.BuildOpenDocumentSummary(activeDoc, isActive: true);
                return true;
            }

            var targetKey = requestedDocumentKey!.Trim();
            foreach (Document candidate in docs)
            {
                if (candidate == null)
                {
                    continue;
                }

                var isActive = ReferenceEquals(candidate, activeDoc);
                var candidateSummary = AutoCadStatusService.BuildOpenDocumentSummary(
                    candidate,
                    isActive: isActive);
                if (string.Equals(candidateSummary.DocumentKey, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (requireActive && !isActive)
                    {
                        error = CadApiResponse.Fail(
                            nonActiveErrorCode,
                            $"Target AutoCAD drawing '{candidateSummary.Name}' is open but not active; this operation requires the active drawing and does not switch tabs.",
                            409);
                        return false;
                    }

                    document = candidate;
                    summary = candidateSummary;
                    return true;
                }
            }

            var boundedKey = targetKey.Length > 128
                ? targetKey.Substring(0, 128) + "..."
                : targetKey;

            error = CadApiResponse.Fail(
                CadErrorCode.DocumentMismatch,
                $"No open AutoCAD drawing matched documentKey '{boundedKey}'. Call /cad/status to inspect open documents.",
                409);
            return false;
        }

        public static bool TryParseHexHandle(string? rawHandle, out long value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(rawHandle))
            {
                return false;
            }

            var span = rawHandle!.Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span.Substring(2);
            }

            return !string.IsNullOrEmpty(span) &&
                   long.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) &&
                   value > 0;
        }

        public static string FormatHandle(Handle handle)
        {
            return handle.Value.ToString("X", CultureInfo.InvariantCulture);
        }

        public static bool TryResolveHostEntityId(Database db, string hexHandle, out ObjectId objectId)
        {
            objectId = ObjectId.Null;
            if (db == null || !TryParseHexHandle(hexHandle, out var numericHandle))
            {
                return false;
            }

            if (!db.TryGetObjectId(new Handle(numericHandle), out objectId))
            {
                objectId = ObjectId.Null;
                return false;
            }

            return !objectId.IsNull && !objectId.IsErased;
        }

        public static bool EnsureAutoCadIdle(out CadApiResponse? busyError)
        {
            return EvaluateAutoCadIdle(Application.GetSystemVariable, out busyError);
        }

        internal static bool EvaluateAutoCadIdle(
            Func<string, object?> getSystemVariable,
            out CadApiResponse? busyError)
        {
            if (getSystemVariable == null)
            {
                throw new ArgumentNullException(nameof(getSystemVariable));
            }

            busyError = null;
            int cmdActive;
            try
            {
                var rawCmdActive = getSystemVariable("CMDACTIVE");
                if (rawCmdActive == null)
                {
                    throw new InvalidOperationException("CMDACTIVE returned null.");
                }

                cmdActive = Convert.ToInt32(rawCmdActive, CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                busyError = CadApiResponse.Fail(
                    CadErrorCode.AutoCadNotIdle,
                    $"Could not verify AutoCAD idle state (CMDACTIVE unavailable: {ex.Message}); refusing UI sync.",
                    409);
                return false;
            }

            if (cmdActive == 0)
            {
                return true;
            }

            var cmdNames = string.Empty;
            try
            {
                cmdNames = Convert.ToString(getSystemVariable("CMDNAMES"), CultureInfo.InvariantCulture) ?? string.Empty;
            }
            catch
            {
                cmdNames = string.Empty;
            }

            var suffix = string.IsNullOrWhiteSpace(cmdNames) ? string.Empty : $" ({cmdNames})";
            busyError = CadApiResponse.Fail(
                CadErrorCode.AutoCadNotIdle,
                $"AutoCAD command is currently active{suffix}; finish or cancel it before syncing UI state.",
                409);
            return false;
        }
    }
}
