namespace Rook.Cad
{
    public interface IRookCadRuntime
    {
        CadStatusResponse Status(CadDiagnosticContext diagnostics);

        CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics);

        CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request);

        CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request);

        CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request);

        CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request);

        CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request);

        CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request);

        CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request);

        CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request);

        CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request);

        CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request);

        CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request);

        CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request);

        CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request);

        CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request);

        CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request);
    }
}
