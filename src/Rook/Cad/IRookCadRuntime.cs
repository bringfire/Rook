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
    }
}
