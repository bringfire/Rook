using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadRookCadRuntime : IRookCadRuntime
    {
        private readonly AutoCadApiDispatcher dispatcher;
        private readonly AutoCadStatusService statusService;
        private readonly AutoCadXrefService xrefService;
        private readonly AutoCadEntityQueryService entityQueryService;
        private readonly AutoCadCaptureService captureService;
        private readonly AutoCadUiSyncService uiSyncService;

        public AutoCadRookCadRuntime()
        {
            dispatcher = new AutoCadApiDispatcher();
            statusService = new AutoCadStatusService(dispatcher);
            xrefService = new AutoCadXrefService(dispatcher);
            entityQueryService = new AutoCadEntityQueryService(dispatcher);
            captureService = new AutoCadCaptureService(dispatcher);
            uiSyncService = new AutoCadUiSyncService(dispatcher);
        }

        public CadStatusResponse Status(CadDiagnosticContext diagnostics) =>
            statusService.GetStatus();

        public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) =>
            statusService.GetActiveDocument();

        public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request) =>
            xrefService.GetXrefs(request);

        public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) =>
            entityQueryService.QueryEntities(request);

        public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request) =>
            entityQueryService.EntityInfo(request);

        public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) =>
            captureService.Capture(request);

        public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) =>
            uiSyncService.SelectEntities(request);

        public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) =>
            uiSyncService.ClearSelection(request);

        public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) =>
            uiSyncService.Zoom(request);
    }
}
