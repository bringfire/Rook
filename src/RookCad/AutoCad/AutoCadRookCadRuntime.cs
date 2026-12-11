using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadRookCadRuntime : IRookCadRuntime
    {
        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;
        private readonly AutoCadStatusService statusService;
        private readonly AutoCadXrefService xrefService;
        private readonly AutoCadEntityQueryService entityQueryService;
        private readonly AutoCadCaptureService captureService;
        private readonly AutoCadUiSyncService uiSyncService;
        private readonly AutoCadDwgHealthService dwgHealthService;
        private readonly AutoCadDwgRecoveryService dwgRecoveryService;
        private readonly AutoCadXrefMutationService xrefMutationService;
        private readonly AutoCadDwgWriterService dwgWriterService;
        private readonly AutoCadDwgEditService dwgEditService;
        private readonly AutoCadDwgImportService dwgImportService;
        private readonly AutoCadDwgDiffService dwgDiffService;

        public AutoCadRookCadRuntime()
        {
            dispatcher = new AutoCadApiDispatcher();
            receiptStore = new CadOperationReceiptStore();
            statusService = new AutoCadStatusService(dispatcher);
            xrefService = new AutoCadXrefService(dispatcher);
            entityQueryService = new AutoCadEntityQueryService(dispatcher);
            captureService = new AutoCadCaptureService(dispatcher);
            uiSyncService = new AutoCadUiSyncService(dispatcher);
            dwgHealthService = new AutoCadDwgHealthService(dispatcher);
            dwgRecoveryService = new AutoCadDwgRecoveryService(dispatcher, receiptStore);
            xrefMutationService = new AutoCadXrefMutationService(dispatcher, receiptStore);
            dwgWriterService = new AutoCadDwgWriterService(dispatcher, receiptStore);
            dwgEditService = new AutoCadDwgEditService(dispatcher, receiptStore);
            dwgImportService = new AutoCadDwgImportService(dispatcher, receiptStore);
            dwgDiffService = new AutoCadDwgDiffService(dispatcher, receiptStore.HostSessionId);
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

        public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request) =>
            dwgHealthService.CheckHealth(request);

        public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request) =>
            receiptStore.Lookup(request?.OperationId);

        public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) =>
            dwgRecoveryService.Recover(request);

        public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request) =>
            xrefMutationService.ManageXref(request);

        public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request) =>
            dwgWriterService.WriteDwg(request);

        public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request) =>
            dwgEditService.EditDwg(request);

        public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request) =>
            dwgImportService.ImportToRhino(request);

        public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request) =>
            dwgDiffService.Diff(request);
    }
}
