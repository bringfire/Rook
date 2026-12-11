using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rook.Cad
{
    public sealed class RookCadUnavailableRuntime : IRookCadRuntime
    {
        private readonly string reasonCode;
        private readonly string statusMessage;
        private readonly string moduleSource;
        private readonly string moduleState;
        private readonly bool? rhinoInsideOverride;

        public RookCadUnavailableRuntime(
            string reasonCode,
            string statusMessage,
            string moduleSource = "core",
            string moduleState = "missing_module",
            bool? rhinoInside = null)
        {
            this.reasonCode = reasonCode;
            this.statusMessage = statusMessage;
            this.moduleSource = moduleSource;
            this.moduleState = moduleState;
            rhinoInsideOverride = rhinoInside;
        }

        public CadStatusResponse Status(CadDiagnosticContext diagnostics)
        {
            string processName;
            try
            {
                processName = Process.GetCurrentProcess().ProcessName;
            }
            catch
            {
                processName = "unknown";
            }

            return new CadStatusResponse
            {
                Available = false,
                ModuleState = moduleState,
                ModuleSource = moduleSource,
                HostProcess = processName,
                ClrVersion = RuntimeInformation.FrameworkDescription,
                RhinoInside = diagnostics?.ObservedRhinoInside ?? rhinoInsideOverride ?? TryDetectRhinoInside(),
                WritePolicy = CadWritePolicy.EffectiveMode(CadWritePolicy.IsHostWriteAllowed()),
                Degraded = false,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                ReasonCode = reasonCode,
                Message = statusMessage
            };
        }

        public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) => FailUnavailable();

        public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request) => FailUnavailable();

        public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) =>
            FailUnavailable();

        public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request) =>
            FailUnavailable();

        public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) => FailUnavailable();

        public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) =>
            FailUnavailable();

        public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) =>
            FailUnavailable();

        public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) => FailUnavailable();

        public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request) =>
            FailUnavailable();

        public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request) =>
            FailUnavailable();

        public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) =>
            FailUnavailable();

        public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request) =>
            FailUnavailable();

        public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request) =>
            FailUnavailable();

        public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request) =>
            FailUnavailable();

        public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request) =>
            FailUnavailable();

        public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request) =>
            FailUnavailable();

        private CadApiResponse FailUnavailable()
        {
            var errorCode = string.Equals(reasonCode, "not_rhino_inside_autocad", StringComparison.Ordinal)
                ? CadErrorCode.NotRhinoInsideAutoCad
                : CadErrorCode.RookCadUnavailable;
            return CadApiResponse.Fail(errorCode, statusMessage, 503);
        }

        private static bool TryDetectRhinoInside()
        {
            try
            {
                return Rhino.Runtime.HostUtils.RunningAsRhinoInside;
            }
            catch
            {
                return false;
            }
        }
    }
}
