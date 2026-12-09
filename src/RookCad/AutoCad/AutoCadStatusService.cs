using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Rhino;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadStatusService
    {
        private static readonly TimeSpan UiTimeout = TimeSpan.FromMilliseconds(3000);
        private readonly AutoCadApiDispatcher dispatcher;
        private readonly Func<LiveSnapshot> snapshotCapture;
        private readonly Func<IntPtr, bool, CadModalState> modalSnapshot;
        private readonly object cacheLock = new object();
        private IReadOnlyList<CadOpenDocumentSummary> lastObservedDocuments =
            Array.Empty<CadOpenDocumentSummary>();
        private string? lastAutoCadVersion;
        private string? lastObservedUtc;
        private IntPtr lastMainWindowHandle;
        private long nextCaptureSequence;
        private long lastCaptureSequence;

        public AutoCadStatusService(AutoCadApiDispatcher dispatcher)
            : this(dispatcher, null, null)
        {
        }

        internal AutoCadStatusService(
            AutoCadApiDispatcher dispatcher,
            Func<LiveSnapshot>? snapshotCapture = null,
            Func<IntPtr, bool, CadModalState>? modalSnapshot = null)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.snapshotCapture = snapshotCapture ?? (() => CaptureLiveSnapshotCore(AssignCaptureSequence()));
            this.modalSnapshot = modalSnapshot ?? ((hwnd, allowTitleProbe) =>
                AutoCadModalWatchdog.SnapshotOwnedModals(hwnd, allowTitleProbe));
        }

        internal long AssignCaptureSequence() => Interlocked.Increment(ref nextCaptureSequence);

        internal void UpdateCache(LiveSnapshot snapshot)
        {
            lock (cacheLock)
            {
                if (snapshot.CaptureSequence <= lastCaptureSequence)
                {
                    return;
                }

                lastCaptureSequence = snapshot.CaptureSequence;
                lastObservedDocuments = snapshot.OpenDocuments;
                lastAutoCadVersion = snapshot.AutoCadVersion;
                lastObservedUtc = snapshot.ObservedUtc;
                lastMainWindowHandle = snapshot.MainWindowHandle;
            }
        }

        internal string? CachedObservedUtc
        {
            get
            {
                lock (cacheLock)
                {
                    return lastObservedUtc;
                }
            }
        }

        public CadStatusResponse GetStatus()
        {
            var riaVersion = ReadAssemblyVersion("Rhino.Inside.AutoCAD.Applications")
                ?? ReadAssemblyVersion("Rhino.Inside.AutoCAD.Core")
                ?? ReadAssemblyVersion("Rhino.Inside.AutoCAD");
            var rhinoVersion = ReadRhinoVersion();
            var hostProcess = ReadProcessName();
            var writePolicy = CadWritePolicy.EffectiveMode(CadWritePolicy.IsHostWriteAllowed());

            try
            {
                var snapshot = dispatcher.InvokeOnApplicationContextAsync(
                    snapshotCapture,
                    UiTimeout).GetAwaiter().GetResult();

                UpdateCache(snapshot);

                var modalState = modalSnapshot(snapshot.MainWindowHandle, true);
                return new CadStatusResponse
                {
                    Available = true,
                    ModuleState = "ready",
                    ModuleSource = "RookCad.dll",
                    HostProcess = hostProcess,
                    ClrVersion = RuntimeInformation.FrameworkDescription,
                    RhinoInside = true,
                    AutoCadVersion = snapshot.AutoCadVersion,
                    RhinoInsideAutoCadVersion = riaVersion,
                    RhinoVersion = rhinoVersion,
                    WritePolicy = writePolicy,
                    Degraded = modalState.ModalDetected,
                    DegradedReason = modalState.ModalDetected ? "modal_dialog_detected" : null,
                    ObservedUtc = snapshot.ObservedUtc,
                    OpenDocuments = snapshot.OpenDocuments,
                    ActiveDocument = snapshot.ActiveDocument,
                    CommandState = snapshot.CommandState,
                    ModalState = modalState,
                    ReasonCode = modalState.ModalDetected ? "modal_dialog_blocking" : null,
                    Message = modalState.ModalDetected
                        ? "AutoCAD is ready, but a modal dialog is currently open."
                        : "RookCAD is connected to AutoCAD.",
                };
            }
            catch (TimeoutException ex)
            {
                IReadOnlyList<CadOpenDocumentSummary> cachedDocs;
                string? cachedAcadVer;
                string? cachedObservedUtc;
                IntPtr cachedHwnd;
                lock (cacheLock)
                {
                    cachedDocs = lastObservedDocuments;
                    cachedAcadVer = lastAutoCadVersion;
                    cachedObservedUtc = lastObservedUtc;
                    cachedHwnd = lastMainWindowHandle;
                }

                // Do not send WM_GETTEXT to a UI thread that just timed out.
                var modalState = modalSnapshot(cachedHwnd, false);
                return new CadStatusResponse
                {
                    Available = true,
                    ModuleState = "ready",
                    ModuleSource = "RookCad.dll",
                    HostProcess = hostProcess,
                    ClrVersion = RuntimeInformation.FrameworkDescription,
                    RhinoInside = true,
                    AutoCadVersion = cachedAcadVer,
                    RhinoInsideAutoCadVersion = riaVersion,
                    RhinoVersion = rhinoVersion,
                    WritePolicy = writePolicy,
                    Degraded = true,
                    DegradedReason = modalState.ModalDetected
                        ? "autocad_ui_blocked_by_modal_dialog"
                        : "autocad_ui_dispatch_timeout",
                    ObservedUtc = cachedObservedUtc,
                    OpenDocuments = cachedDocs,
                    ActiveDocument = cachedDocs.FirstOrDefault(d => d.Active),
                    CommandState = new CadCommandState
                    {
                        Available = false,
                        CmdActive = null,
                        CmdNames = null,
                    },
                    ModalState = modalState,
                    ReasonCode = modalState.ModalDetected
                        ? "modal_dialog_blocking"
                        : "autocad_operation_timeout",
                    Message = $"Partial CAD status returned (UI dispatch timed out: {ex.Message}).",
                };
            }
        }

        public CadApiResponse GetActiveDocument()
        {
            var writePolicy = CadWritePolicy.EffectiveMode(CadWritePolicy.IsHostWriteAllowed());

            try
            {
                var snapshot = dispatcher.InvokeOnApplicationContextAsync(
                    snapshotCapture,
                    UiTimeout).GetAwaiter().GetResult();

                UpdateCache(snapshot);

                if (snapshot.ActiveDocument == null)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.NoActiveDocument,
                        "No active AutoCAD document is open.",
                        404);
                }

                return CadApiResponse.Ok(new CadActiveDocumentResponse
                {
                    Document = snapshot.ActiveDocument,
                    OpenDocumentCount = snapshot.OpenDocuments.Count,
                    WritePolicy = writePolicy,
                    ObservedUtc = snapshot.ObservedUtc,
                });
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out waiting for AutoCAD active document: {ex.Message}",
                    503);
            }
        }

        private static LiveSnapshot CaptureLiveSnapshotCore(long captureSequence)
        {
            var docs = Application.DocumentManager;
            var activeDoc = docs?.MdiActiveDocument;
            var summaries = new List<CadOpenDocumentSummary>();
            CadOpenDocumentSummary? activeSummary = null;

            if (docs != null)
            {
                foreach (Document doc in docs)
                {
                    if (doc == null)
                    {
                        continue;
                    }

                    var fullPath = doc.Name ?? string.Empty;
                    var isActive = ReferenceEquals(doc, activeDoc);
                    var summary = BuildOpenDocumentSummary(doc, isActive);

                    summaries.Add(summary);
                    if (isActive)
                    {
                        activeSummary = summary;
                    }
                }
            }

            var commandStateAvailable = false;
            var cmdActive = 0;
            var cmdNames = string.Empty;
            try
            {
                cmdActive = Convert.ToInt32(Application.GetSystemVariable("CMDACTIVE"));
                cmdNames = Convert.ToString(Application.GetSystemVariable("CMDNAMES")) ?? string.Empty;
                commandStateAvailable = true;
            }
            catch
            {
                commandStateAvailable = false;
            }

            IntPtr mainHwnd = IntPtr.Zero;
            try
            {
                mainHwnd = Application.MainWindow?.Handle ?? IntPtr.Zero;
            }
            catch
            {
                mainHwnd = IntPtr.Zero;
            }

            string? acadVer = null;
            try
            {
                acadVer = Application.Version?.ToString();
            }
            catch
            {
                acadVer = null;
            }

            return new LiveSnapshot(
                captureSequence,
                DateTimeOffset.UtcNow.ToString("O"),
                acadVer,
                mainHwnd,
                summaries,
                activeSummary,
                new CadCommandState
                {
                    Available = commandStateAvailable,
                    CmdActive = commandStateAvailable ? cmdActive : null,
                    CmdNames = commandStateAvailable ? cmdNames : null,
                });
        }

        internal static CadOpenDocumentSummary BuildOpenDocumentSummary(Document doc, bool isActive)
        {
            var fullPath = doc.Name ?? string.Empty;
            var isNamedDrawing = doc.IsNamedDrawing && !string.IsNullOrWhiteSpace(fullPath);
            var neverSaved = !isNamedDrawing;
            var docName = ExtractFileNameWithoutIo(fullPath);

            bool? modified = null;
            if (isActive)
            {
                try
                {
                    var dbMod = Convert.ToInt32(Application.GetSystemVariable("DBMOD"));
                    modified = dbMod != 0;
                }
                catch
                {
                    modified = null;
                }
            }

            return new CadOpenDocumentSummary
            {
                DocumentKey = ComputeDocumentKey(
                    fullPath,
                    isNamedDrawing,
                    RuntimeHelpers.GetHashCode(doc)),
                Path = fullPath,
                Name = docName,
                Active = isActive,
                Modified = modified,
                NeverSaved = neverSaved,
                ReadOnly = doc.IsReadOnly,
            };
        }

        internal static string ComputeDocumentKey(
            string fullPath,
            bool isNamedDrawing,
            int fallbackIdentityHash)
        {
            var identitySource = isNamedDrawing && !string.IsNullOrWhiteSpace(fullPath)
                ? "path:" + NormalizePathWithoutIo(fullPath)
                : $"unsaved:{fallbackIdentityHash}:{fullPath}";
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identitySource));
            return BitConverter.ToString(hash).Replace("-", string.Empty).Substring(0, 16).ToLowerInvariant();
        }

        internal static string NormalizePathWithoutIo(string fullPath)
        {
            var normalized = fullPath.Trim().Replace('/', '\\');
            while (normalized.Length > 3 && normalized.EndsWith("\\", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(0, normalized.Length - 1);
            }

            return normalized.ToUpperInvariant();
        }

        private static string ExtractFileNameWithoutIo(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return "(unnamed)";
            }

            var trimmed = fullPath.Trim().TrimEnd('\\', '/');
            if (trimmed.Length == 0)
            {
                return fullPath;
            }

            var sep = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            return sep >= 0 && sep + 1 < trimmed.Length
                ? trimmed.Substring(sep + 1)
                : trimmed;
        }

        private static string? ReadAssemblyVersion(string assemblyName)
        {
            try
            {
                var asm = AppDomain.CurrentDomain
                    .GetAssemblies()
                    .FirstOrDefault(a => string.Equals(
                        a.GetName().Name,
                        assemblyName,
                        StringComparison.OrdinalIgnoreCase));
                return asm?.GetName().Version?.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static string? ReadRhinoVersion()
        {
            try
            {
                return RhinoApp.Version.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static string ReadProcessName()
        {
            try
            {
                return Process.GetCurrentProcess().ProcessName;
            }
            catch
            {
                return "unknown";
            }
        }

        internal sealed record LiveSnapshot(
            long CaptureSequence,
            string ObservedUtc,
            string? AutoCadVersion,
            IntPtr MainWindowHandle,
            IReadOnlyList<CadOpenDocumentSummary> OpenDocuments,
            CadOpenDocumentSummary? ActiveDocument,
            CadCommandState CommandState);
    }
}
