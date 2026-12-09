# RookCAD Slice 0 — Baseline & Build Proof

Date: 2026-12-07
Status: **Local build proof complete; waiting on Jack's RiA 1.3.13 baseline capture**

## 1. Clean-Cache `AutoCAD.NET` Restore & Compile Proof

Tested in an isolated scratch project (`net8.0-windows`, `x64`, `Nullable=enable`) with `--no-cache` and isolated package caches (`--packages`):

### Test A — Locked single pin (`AutoCAD.NET` `25.0.0`)
- **Result:** **FAILED** at `dotnet restore` (`exit 1`)
- **Error:**
  ```text
  error NU1102: Unable to find package AutoCAD.NET.Core with version (= 25.0.0-V058)
    - Found 18 version(s) in nuget.org [ Nearest version: 25.0.0 ]
  ```
- **Decision:** Do **not** use `AutoCAD.NET` `25.0.0`; `25.0.0` carries a broken internal dependency pin (`25.0.0-V058`) on nuget.org.

### Test B — RiA 1.3.13 reference pin (`AutoCAD.NET` `25.0.1` + `AutoCAD.NET.Core` `25.0.0` + `AutoCAD.NET.Model` `25.0.0`)
- Initial compile without `System.Drawing.Common` hit:
  ```text
  error CS0012: The type 'Bitmap' is defined in an assembly that is not referenced. You must add a reference to assembly 'System.Drawing.Common, Version=8.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51'.
  ```
  (Triggered by `DocumentExtension.CapturePreviewImage(Document, uint, uint)`.)
- Adding `<PackageReference Include="System.Drawing.Common" Version="8.0.0" ExcludeAssets="runtime" PrivateAssets="all" />` (matching `Rook.csproj`'s `net8.0` `System.Drawing.Common` `8.0.0` dependency, with runtime assets excluded in `RookCad` so only `Rook.csproj` stages it):
  - **Restore:** **PASSED** (`exit 0`, 717 ms, clean cache)
  - **Release Build:** **PASSED** (`exit 0`, **0 Warning(s), 0 Error(s)**)

### Resolved NuGet Dependency Graph (`net8.0-windows7.0`)
- `AutoCAD.NET/25.0.1` (compile: `AcCui.dll`, `AcDx.dll`, `AcMgd.dll`, `AcMr.dll`, `AcSeamless.dll`, `AcTcMgd.dll`, `AcWindows.dll`, `AdUIMgd.dll`, `AdUiPalettes.dll`, `AdWindows.dll`; runtime: `_._`)
- `AutoCAD.NET.Core/25.0.0` (compile: `AcCoreMgd.dll`; runtime: `_._`)
- `AutoCAD.NET.Model/25.0.0` (compile: `AcDbMgd.dll`, `acdbmgdbrep.dll`; runtime: `_._`)
- `System.Drawing.Common/8.0.0` (compile: `System.Drawing.Common.dll`; runtime: `_._`)
- `Microsoft.Win32.SystemEvents/8.0.0` (compile: `Microsoft.Win32.SystemEvents.dll`; runtime: `_._`)

## 2. Clean-Staging & Assembly Reference Audit

- **`bin\Release\net8.0-windows\` contents** (3 files total):
  - `RookCadProof.deps.json` (2,694 bytes)
  - `RookCadProof.dll` (8,704 bytes)
  - `RookCadProof.pdb` (12,036 bytes)
- **Zero Autodesk/AutoCAD runtime DLLs emitted** (no `AcCoreMgd.dll`, `AcDbMgd.dll`, `AcMgd.dll`, `AdWindows.dll`, etc.).
- **`RookCadProof.deps.json` runtime targets**: Only `RookCadProof.dll` appears under `runtime`; all `AutoCAD.NET*`, `System.Drawing.Common`, and `Microsoft.Win32.SystemEvents` entries have no `runtime` section.
- **Compiled `RookCadProof.dll` assembly references** (via `System.Reflection.Metadata.PEReader`):
  - `System.Runtime 8.0.0.0`
  - `accoremgd 25.0.0.0`
  - `System.Drawing.Common 8.0.0.0`
  - `Acdbmgd 25.0.0.0`
  - `acmgd 25.0.0.0`
  - `System.Runtime.CompilerServices.VisualC 8.0.0.0` (emitted for C++/CLI `modopt(IsLong)` signatures on `CapturePreviewImage`, `Audit`, `GetHostDwgXrefGraph`)

## 3. Compile-Time API Surface Verified (`ApiSurfaceProof.cs`)

The following APIs compiled cleanly against `AutoCAD.NET 25.0.1` + `Core/Model 25.0.0`:
- `Application.DocumentManager.MdiActiveDocument`, `Document.LockDocument()`, `DocumentCollection.ExecuteInApplicationContext(...)`
- `DocumentExtension.CapturePreviewImage(doc, width, height)` (requires `System.Drawing.Common` `8.0.0`)
- `DatabaseExtension.Audit(db, fixErrors, echo)` (returns `void`)
- `Editor.SetImpliedSelection(ObjectId[])`
- `Database(false, true)`, `ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, "")`, `CloseInput(true)`, `NeedsRecovery`, `OriginalFileVersion`, `Database(true, true)`, `SaveAs(path, DwgVersion.Current)`
- `GetHostDwgXrefGraph(true)`, `XrefGraph`, `XrefGraphNode`, `AttachXref`, `ReloadXrefs`, `UnloadXrefs`
- `Transaction`, `BlockTable`, `BlockTableRecord`, `BlockReference`, `AttributeReference`, `LayerTable`, `LayerTableRecord`, `TextStyleTable`, `TextStyleTableRecord`, `RegAppTable`, `RegAppTableRecord`, `DrawOrderTable`
- `Polyline`, `MText`, `Hatch` (`Associative`, `AppendLoop(HatchLoopTypes.Outermost, ...)`, `EvaluateHatch(true)`), `ResultBuffer` / `TypedValue` / `DxfCode`, `ProxyEntity.OriginalClassName`
- `LayoutManager.Current.CreateLayout(...)`, `Layout`, `Viewport`, `PlotSettings`, `PlotSettingsValidator.Current` (`SetPlotConfigurationName`, `SetPlotCentered`), `PlotInfo`, `PlotInfoValidator`, `PlotFactory.ProcessPlotState`, `PlotFactory.CreatePublishEngine()`

## 4. RiA 1.3.13 Baseline Diagnostic Collector

- Script: `docs/rook_docs/rookcad-verify/collect_ria_baseline.ps1`
- Usage guide: `docs/rook_docs/rookcad-verify/README.md`
- Local verification:
  - PowerShell 5.1 parser check: `0` parse errors
  - Local dry-run (`-Phase local_dryrun`): `exit 0`, emitted valid JSON (`schemaVersion=1`) and `.zip` bundle

### Open Empirical Questions (Pending Jack's Baseline Run)
1. Which stage stops `gh_status` and `viewport.capture` in RiA 1.3.13 (`RookNative` `LoadPlugIn`, Rhino `Scheme*` registry visibility, managed `StartupGate`, or MCP profile)?
2. Which exact Rhino scheme, `.NET` runtime (`net8.0` vs `net10.0`), and `RhinoInside.AutoCAD*` assembly versions are loaded in `acad.exe` on Jack's AutoCAD 2025 + RiA 1.3.13 host?
3. What do `GET /capabilities`, `GET /gh/status`, `POST /viewport` (`{}` and `tier3`), and `companion-load-{PID}.log` report across `hidden`, `rhino_shown`, and `gh_open`?

## 5. Live AutoCAD 2025 + RiA 1.3.13 Baseline Capture (PID `10684`, Port `52037`)

Captured on local machine with unmodified `RookNative.rhp` (`1.8.0.0`) + `net8.0\Rook.rhp` (`1.8.0.0`) under `AutoCAD 2025` (`25.0.189.0.0`) + `Rhino.Inside.AutoCAD 1.3.13`:

- **Runtime matrix loaded in `acad.exe`:**
  - CLR: `.NET 10.0.14` (`hostfxr.dll` / `coreclr.dll` rolling forward `net8.0` payloads)
  - RiA: `1.3.13` (`Win64\NET8\Rhino.Inside.AutoCAD.*.dll`)
  - Rhino / Grasshopper: `8.38.26323.17001` (`RhinoCommon.dll`, `Grasshopper.dll`)
  - Rhino Registry Scheme: `Scheme: Inside-AutoCAD-2025`
- **Observed 3-phase behavior (`hidden`, `rhino_shown`, `gh_open`):**
  - `RookNative.rhp` started HTTP on `127.0.0.1:52037` (`GET /ping` → `200 pong`), and `CMainThreadDispatcher` drained native routes cleanly (`GET /layers` → `200`, `GET /objects` → `200`).
  - `RookNative` successfully loaded `net8.0\Rook.rhp` (`companion-load-10684.log`: `managed companion LoadPlugIn succeeded`).
  - `Rook.rhp` ran `constructor` + `OnLoad minimal` and attached `RhinoApp.Idle += OnStartupGateIdle`, writing `companion-10684.json` (`startupGateAttached: true`, `startupComplete: false`, `bridgeRegistered: false`).
  - **`RhinoApp.Idle` fired `0` times across all 3 phases** (`hidden`, `rhino_shown`, and `gh_open` with an active GH document) — `companion-startup.log` never advanced past `OnLoad minimal`.
  - Consequently, `GET /gh/status` and `POST /viewport` (`{"captureBackend":"tier3"}`) returned `503` in all 3 phases; `POST /viewport` (legacy `{}`) timed out while Rhino was hidden and returned `200` PNG once Rhino + GH were shown.
- **Conclusion:** Native loading and Rhino scheme visibility are healthy; the sole blocker preventing managed callback registration in RiA 1.3.13 is `RhinoApp.Idle` starvation in `acad.exe`'s message loop.

