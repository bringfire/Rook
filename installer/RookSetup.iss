; -- RookSetup.iss --
; Rook Installer — AI Bridge for Rhino 3D & Grasshopper
;
; Installs:
;   1. RookNative.rhp (C++ plugin) + Rook.rhp (C# companion) -> Rhino 8 / Rhino 9 staged targets
;   2. Rook.Gh2 + gh2-contracts -> Rhino 9 net8.0 package payload
;   3. Rook.GhMedia.gha -> Grasshopper Libraries staged target
;   4. Python MCP server payload + knowledge stores (commands, gh, gh2)
;   5. Chirp adapter service from bundled private Python runtime
;   6. Claude Code / Claude Desktop / Codex user-scope MCP configuration + curated skills
;
; Build with: "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" RookSetup.iss
; Or Inno Setup 7: "C:\Program Files\Inno Setup 7\ISCC.exe" RookSetup.iss

#define MyAppName "Rook"
#ifndef MyAppVersion
#define MyAppVersion "1.9.2"
#endif
#define MyAppPublisher "Bringfire"
#define MyAppURL "https://github.com/bringfire/rook-release"

; Paths relative to this .iss file — adjust if your build layout differs.
; These assume a Release build has been run before packaging.
#define RepoRoot ".."
#define NativePlugin RepoRoot + "\src\RookNative\bin\Release\x64\RookNative.rhp"
#define NativePdb    RepoRoot + "\src\RookNative\bin\Release\x64\RookNative.pdb"
#define CompanionNet8Dir RepoRoot + "\src\Rook\bin\Release\net8.0"
#define CompanionNet7Dir RepoRoot + "\src\Rook\bin\Release\net7.0"
#define CompanionNet48Dir RepoRoot + "\src\Rook\bin\Release\net48"
#define CompanionGh2Dir RepoRoot + "\src\Rook.Gh2\bin\Release\net8.0-windows"
#define GhMediaDir RepoRoot + "\src\Rook.GhMedia\bin\Release\net8.0-windows"
#define McpServerDir RepoRoot + "\mcp_server"
#define KnowledgeDir RepoRoot + "\knowledge"
#define ScriptsDir   RepoRoot + "\scripts"
#define FfmpegDir   RepoRoot + "\third_party\ffmpeg"
#define CodexCuratedSkillsDir RepoRoot + "\installer\agent-assets\codex-skills"
#ifndef ChirpDir
#define ChirpDir     RepoRoot + "\..\Chirp"
#endif
#ifndef PythonRuntimeDir
#define PythonRuntimeDir RepoRoot + "\installer\runtime\python\cpython-3.11.9"
#endif
#ifndef PrimeRuntimeSchemaVersion
#define PrimeRuntimeSchemaVersion "2"
#endif
#ifndef PythonWheelhouseDir
#define PythonWheelhouseDir RepoRoot + "\installer\runtime\python-wheelhouse"
#endif
#ifndef PythonRuntimeManifest
#define PythonRuntimeManifest RepoRoot + "\installer\runtime\python-runtime-manifest.json"
#endif
#ifndef BootstrapLockfile
#define BootstrapLockfile RepoRoot + "\installer\runtime\requirements-bootstrap-lock.txt"
#endif
#ifndef InstallerToolsLockfile
#define InstallerToolsLockfile RepoRoot + "\installer\runtime\requirements-installer-tools-lock.txt"
#endif
#ifndef RookLockfile
#define RookLockfile RepoRoot + "\installer\runtime\requirements-rook-lock.txt"
#endif
#ifndef ChirpLockfile
#define ChirpLockfile RepoRoot + "\installer\runtime\requirements-chirp-lock.txt"
#endif
#if PrimeRuntimeSchemaVersion == "2"
#ifndef PrimeKernelWheelhouseDir
#define PrimeKernelWheelhouseDir RepoRoot + "\installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse"
#endif
#ifndef PrimeKernelLockfile
#define PrimeKernelLockfile RepoRoot + "\installer\python-runtime\requirements-prime-kernel-lock.txt"
#endif
#endif
#ifndef PrimeRuntimePayload
  #error PrimeRuntimePayload must identify the complete verified Prime runtime payload
#endif
#ifndef VcRedistRoot
#define VcRedistRoot "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Redist\MSVC\14.44.35112\x64"
#endif
#define VcRedistCrtDir VcRedistRoot + "\Microsoft.VC143.CRT"
#define VcRedistMfcDir VcRedistRoot + "\Microsoft.VC143.MFC"
#ifndef OcctRuntimeRoot
#define OcctRuntimeRoot RepoRoot + "\..\OCCT\build-rook\win64\vc14\bin"
#endif

[Setup]
; v2 AppId prevents appending into legacy 1.8.0 unins000.dat; 1.8.0 is retired post-commit.
AppId={{D4F7B8E2-9C1A-4E6B-8D3F-2A5C7E9B1D4F}
; Older logs include recursive deletion of Temp\rook. Keep the same AppId, but
; retire those instructions on upgrade. Plugin cleanup follows install-ownership.json.
UninstallLogMode=overwrite
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
DefaultDirName={localappdata}\Rook\app
DisableDirPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputBaseFilename=Rook-Setup-{#MyAppVersion}
OutputDir=output
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
SetupIconFile=rook-icon.ico
UninstallDisplayIcon={app}\rook-icon.ico
InfoBeforeFile={#RepoRoot}\installer\pre-install-readme.txt
CloseApplications=no
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Types]
Name: "full"; Description: "Full installation (Rhino plugins + MCP + Chirp + knowledge)"
Name: "pluginsonly"; Description: "Rhino plugins only (no Python/MCP server)"
Name: "custom"; Description: "Custom installation"; Flags: iscustom

[Components]
Name: "plugins"; Description: "Rhino Plugins (RookNative + Companion)"; Types: full pluginsonly custom
Name: "plugins\rhino8"; Description: "Rhino 8 Plugins (RookNative + net8.0/net7.0/net48 Companion + RookCAD + RookBIM)"; Types: full pluginsonly custom
Name: "plugins\rhino9"; Description: "Rhino 9 Plugins & Grasshopper 2 (packages\9.0 + net8.0 Companion + RookCAD + RookBIM + Rook.Gh2)"; Types: full pluginsonly custom
Name: "ghmedia"; Description: "Grasshopper Generative Media Nodes (Rook.GhMedia.gha)"; Types: full pluginsonly custom
Name: "mcp"; Description: "Python MCP Server (bundled private runtime)"; Types: full custom
Name: "chirp"; Description: "Chirp — LLM-powered Grasshopper components (bundled private runtime)"; Types: full custom
Name: "knowledge"; Description: "Knowledge Stores (commands + Grasshopper + Grasshopper 2)"; Types: full custom
Name: "claude"; Description: "Claude Code / Claude Desktop MCP configuration (requires MCP)"; Types: full custom
Name: "codex"; Description: "OpenAI Codex CLI MCP configuration + curated skills (requires MCP)"; Types: full custom
Name: "antigravity"; Description: "Antigravity plugin + MCP configuration + curated skills (requires MCP)"; Types: full custom

; ---------------------------------------------------------------------------
; Upgrade cleanup — clean stale stage dirs and non-plugin agent assets only.
; Zero live Rhino/GhMedia plugin paths or HKCU keys are deleted here.
; ---------------------------------------------------------------------------

[InstallDelete]
; Historical prime/runtimes and persistent data/rookchat/acp/v1 are never repair targets.
; Remove stale agent payload from older installs (pre-curated-payload versions)
Type: filesandordirs; Name: "{app}\.claude-plugin"
Type: filesandordirs; Name: "{app}\.claude"
Type: filesandordirs; Name: "{app}\hooks"
Type: files; Name: "{app}\scripts\session-start.sh"
Type: filesandordirs; Name: "{app}\.agents\skills"; Components: codex antigravity
Type: filesandordirs; Name: "{app}\Skills"
Type: filesandordirs; Name: "{app}\.codex"
Type: files; Name: "{app}\.mcp.json"
Type: files; Name: "{app}\BUILDING.md"
; Replace the installer-owned sealed wheelhouse instead of overlaying stale wheels.
Type: filesandordirs; Name: "{app}\python-wheelhouse"; Components: mcp chirp
Type: filesandordirs; Name: "{app}\kernel-wheelhouse"; Components: mcp
; Clean only destination-volume .rook-stage directories before extracting fresh candidates.
Type: filesandordirs; Name: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage"; Components: plugins\rhino8
Type: filesandordirs; Name: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage"; Components: plugins\rhino9
Type: filesandordirs; Name: "{userappdata}\Grasshopper\Libraries\.rook-stage"; Components: ghmedia

; ---------------------------------------------------------------------------
; Files — Rhino 8, Rhino 9, and GhMedia extract to destination-volume .rook-stage
; with uninsneveruninstall; ssPostInstall commits atomically and owns custody.
; ---------------------------------------------------------------------------

[Files]
; --- Rhino 8 Plugins (staged on {userappdata} volume) ---
Source: "{#NativePlugin}"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#NativePdb}"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion skipifsourcedoesntexist uninsneveruninstall
Source: "{#VcRedistCrtDir}\concrt140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\msvcp140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\vcruntime140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\vcruntime140_1.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistMfcDir}\mfc140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistMfcDir}\mfc140u.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKernel.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKMath.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKG2d.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKG3d.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKGeomBase.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKGeomAlgo.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKBRep.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKTopAlgo.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKPrim.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKBO.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKShHealing.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall

Source: "{#CompanionNet8Dir}\Rook.rhp"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\Rook.deps.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\Rook.runtimeconfig.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\*.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0"; Components: plugins\rhino8; Excludes: "RevitAPI.dll,RevitAPIUI.dll,RevitAPIIFC.dll,RevitAPISteel.dll,RevitAPIMacros.dll,RevitAddInUtility.dll,RhinoInside.Revit.dll,RhinoInside.Revit.AddIn.dll,RhinoInside.Revit.External.dll,RhinoInside.Revit.Native.dll,UIFramework.dll,adwindows.dll"; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\runtimes\*"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0\runtimes"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#CompanionNet8Dir}\vision-models\fal\*.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net8.0\vision-models\fal"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

Source: "{#CompanionNet7Dir}\Rook.rhp"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet7Dir}\Rook.deps.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet7Dir}\Rook.runtimeconfig.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet7Dir}\*.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet7Dir}\runtimes\*"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0\runtimes"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#CompanionNet7Dir}\vision-models\fal\*.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net7.0\vision-models\fal"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

Source: "{#CompanionNet48Dir}\Rook.rhp"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net48"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet48Dir}\*.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net48"; Components: plugins\rhino8; Excludes: "RevitAPI.dll,RevitAPIUI.dll,RevitAPIIFC.dll,RevitAPISteel.dll,RevitAPIMacros.dll,RevitAddInUtility.dll,RhinoInside.Revit.dll,RhinoInside.Revit.AddIn.dll,RhinoInside.Revit.External.dll,RhinoInside.Revit.Native.dll,UIFramework.dll,adwindows.dll"; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet48Dir}\runtimes\*"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net48\runtimes"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#CompanionNet48Dir}\vision-models\fal\*.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\net48\vision-models\fal"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

Source: "{#FfmpegDir}\ffmpeg.exe"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\ffmpeg-provenance.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\LICENSE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\LICENSE.zlib.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\NOTICE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\SOURCE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\README.md"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall

Source: "{#RepoRoot}\third_party\occt\LICENSE_LGPL_21.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\occt"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\OCCT_LGPL_EXCEPTION.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\occt"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\NOTICE.OCCT.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\occt"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\SOURCE.OCCT.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\occt"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\RookNative\vendor\httplib\LICENSE"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\cpp-httplib"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\RookNative\vendor\nlohmann\LICENSE.MIT"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\nlohmann-json"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-Archivo.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\fonts"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-CormorantGaramond.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\fonts"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-EBGaramond.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\fonts"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-JetBrainsMono.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\fonts"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\SOURCES.md"; DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\notices\fonts"; Components: plugins\rhino8; Flags: ignoreversion uninsneveruninstall

; --- Rhino 9 Plugins + Grasshopper 2 (staged on {userappdata} volume) ---
Source: "{#NativePlugin}"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#NativePdb}"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion skipifsourcedoesntexist uninsneveruninstall
Source: "{#VcRedistCrtDir}\concrt140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\msvcp140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\vcruntime140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistCrtDir}\vcruntime140_1.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistMfcDir}\mfc140.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#VcRedistMfcDir}\mfc140u.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKernel.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKMath.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKG2d.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKG3d.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKGeomBase.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKGeomAlgo.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKBRep.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKTopAlgo.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKPrim.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKBO.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#OcctRuntimeRoot}\TKShHealing.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall

Source: "{#CompanionNet8Dir}\Rook.rhp"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\Rook.deps.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\Rook.runtimeconfig.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\*.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Excludes: "RevitAPI.dll,RevitAPIUI.dll,RevitAPIIFC.dll,RevitAPISteel.dll,RevitAPIMacros.dll,RevitAddInUtility.dll,RhinoInside.Revit.dll,RhinoInside.Revit.AddIn.dll,RhinoInside.Revit.External.dll,RhinoInside.Revit.Native.dll,UIFramework.dll,accoremgd.dll,acdbmgd.dll,acdbmgdbrep.dll,acmgd.dll,accui.dll,acdx.dll,acmr.dll,acseamless.dll,actcmgd.dll,acwindows.dll,aduimgd.dll,aduipalettes.dll,adwindows.dll"; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionNet8Dir}\runtimes\*"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0\runtimes"; Components: plugins\rhino9; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#CompanionNet8Dir}\vision-models\fal\*.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0\vision-models\fal"; Components: plugins\rhino9; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

Source: "{#CompanionGh2Dir}\Rook.Gh2.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\Rook.Gh2.deps.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\Rook.Gh2.Reader.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\Rook.Gh2.Support.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\Rook.Gh2.GraphRoots.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\Rook.Gh2*.pdb"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"; Components: plugins\rhino9; Flags: ignoreversion skipifsourcedoesntexist uninsneveruninstall
Source: "{#CompanionGh2Dir}\gh2-contracts\examined-types-table.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0\gh2-contracts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\gh2-contracts\limits.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0\gh2-contracts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#CompanionGh2Dir}\gh2-contracts\refusal-codes.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0\gh2-contracts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall

Source: "{#FfmpegDir}\ffmpeg.exe"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\ffmpeg-provenance.json"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\LICENSE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\LICENSE.zlib.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\NOTICE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\SOURCE.FFmpeg.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#FfmpegDir}\README.md"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall

Source: "{#RepoRoot}\third_party\occt\LICENSE_LGPL_21.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\occt"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\OCCT_LGPL_EXCEPTION.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\occt"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\NOTICE.OCCT.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\occt"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\third_party\occt\SOURCE.OCCT.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\occt"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\RookNative\vendor\httplib\LICENSE"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\cpp-httplib"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\RookNative\vendor\nlohmann\LICENSE.MIT"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\nlohmann-json"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-Archivo.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\fonts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-CormorantGaramond.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\fonts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-EBGaramond.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\fonts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-JetBrainsMono.txt"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\fonts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall
Source: "{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\SOURCES.md"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\notices\fonts"; Components: plugins\rhino9; Flags: ignoreversion uninsneveruninstall

; --- Rook.GhMedia (staged on {userappdata} volume) ---
Source: "{#GhMediaDir}\Rook.GhMedia.gha"; DestDir: "{userappdata}\Grasshopper\Libraries\.rook-stage\Rook.GhMedia"; Components: ghmedia; Flags: ignoreversion uninsneveruninstall
Source: "{#GhMediaDir}\Rook.GhMedia.deps.json"; DestDir: "{userappdata}\Grasshopper\Libraries\.rook-stage\Rook.GhMedia"; Components: ghmedia; Flags: ignoreversion uninsneveruninstall
Source: "{#GhMediaDir}\Rook.GhMedia.pdb"; DestDir: "{userappdata}\Grasshopper\Libraries\.rook-stage\Rook.GhMedia"; Components: ghmedia; Flags: ignoreversion skipifsourcedoesntexist uninsneveruninstall

; --- Licence and third-party notices (#598) ---
Source: "{#RepoRoot}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\installer\THIRD_PARTY_NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

; --- Python MCP Server ---
Source: "{#McpServerDir}\pyproject.toml"; DestDir: "{app}\mcp_server"; Components: mcp; Flags: ignoreversion
Source: "{#McpServerDir}\README.md"; DestDir: "{app}\mcp_server"; Components: mcp; Flags: ignoreversion
Source: "{#McpServerDir}\src\rook\*"; DestDir: "{app}\mcp_server\src\rook"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PythonRuntimeDir}\*"; DestDir: "{localappdata}\Rook\python\cpython-3.11.9"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
; Wheels are already zip-compressed: only wheelhouses may be marked nocompression (#595).
Source: "{#PythonWheelhouseDir}\*"; DestDir: "{app}\python-wheelhouse"; Components: mcp chirp; Flags: ignoreversion nocompression
Source: "{#PythonRuntimeManifest}"; DestDir: "{app}"; Components: mcp; Flags: ignoreversion
Source: "{#BootstrapLockfile}"; DestDir: "{app}"; Components: mcp chirp; Flags: ignoreversion
Source: "{#InstallerToolsLockfile}"; DestDir: "{app}"; Components: mcp chirp; Flags: ignoreversion
Source: "{#RookLockfile}"; DestDir: "{app}"; Components: mcp; Flags: ignoreversion
Source: "{#ChirpLockfile}"; DestDir: "{app}"; Components: chirp; Flags: ignoreversion
#if PrimeRuntimeSchemaVersion == "2"
Source: "{#PrimeKernelWheelhouseDir}\*"; DestDir: "{app}\kernel-wheelhouse"; Components: mcp; Flags: ignoreversion nocompression
Source: "{#PrimeKernelLockfile}"; DestDir: "{app}"; Components: mcp; Flags: ignoreversion
#endif

; --- Chirp Adapter Service ---
Source: "{#ChirpDir}\pyproject.toml"; DestDir: "{app}\chirp"; Components: chirp; Flags: ignoreversion
Source: "{#ChirpDir}\src\chirp\*"; DestDir: "{app}\chirp\src\chirp"; Components: chirp; Flags: ignoreversion recursesubdirs createallsubdirs

; --- Knowledge Stores ---
Source: "{#KnowledgeDir}\commands\*"; DestDir: "{app}\knowledge\commands"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#KnowledgeDir}\gh\*"; DestDir: "{app}\knowledge\gh"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "sessions"
Source: "{#KnowledgeDir}\gh2\*"; DestDir: "{app}\knowledge\gh2"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "sessions"

; --- Durable Script Library ---
Source: "{#ScriptsDir}\rook-library\*"; DestDir: "{app}\scripts\rook-library"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs

; --- Curated Codex skill payload + post-install prompts ---
Source: "{#CodexCuratedSkillsDir}\*"; DestDir: "{app}\.agents\skills"; Components: codex antigravity; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#RepoRoot}\installer\agent-assets\ROOK_CLAUDE_POST_INSTALL.md"; DestDir: "{localappdata}\Rook"; Flags: ignoreversion
Source: "{#RepoRoot}\installer\agent-assets\ROOK_CODEX_POST_INSTALL.md"; DestDir: "{localappdata}\Rook"; Flags: ignoreversion
Source: "{#RepoRoot}\installer\agent-assets\ROOK_ANTIGRAVITY_POST_INSTALL.md"; DestDir: "{localappdata}\Rook"; Flags: ignoreversion

; --- Post-install setup script (always included, launched from Pascal script) ---
Source: "{#McpServerDir}\src\rook\rook_client_config.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#McpServerDir}\src\rook\rook_dpapi.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "post_install.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PrimeRuntimePayload}\*"; DestDir: "{code:GetPrimeIncomingDir}"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "python_runtime_install.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "rook_process_preflight.ps1"; Flags: dontcopy
Source: "process_rebuild_guard.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "rook-icon.ico"; DestDir: "{app}"; Flags: ignoreversion

; --- Docs ---
Source: "{#RepoRoot}\QUICK_START.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\AGENT_SETUP.md"; DestDir: "{app}"; Flags: ignoreversion

; --- Agent-facing documentation (referenced by CLAUDE.md) ---
Source: "{#RepoRoot}\docs\ONBOARDING_NEW_CLAUDE.md"; DestDir: "{localappdata}\Rook\docs"; Flags: ignoreversion
Source: "{#RepoRoot}\docs\CURRENT_ARCHITECTURE.md"; DestDir: "{localappdata}\Rook\docs"; Flags: ignoreversion
Source: "{#RepoRoot}\docs\AGENT_ARCHITECTURE.md"; DestDir: "{localappdata}\Rook\docs"; Flags: ignoreversion
Source: "{#RepoRoot}\docs\TROUBLESHOOTING.md"; DestDir: "{localappdata}\Rook\docs"; Flags: ignoreversion

; --- Agent instruction files ---
Source: "CLAUDE.md"; DestDir: "{localappdata}\Rook"; Flags: ignoreversion
Source: "AGENTS.md"; DestDir: "{localappdata}\Rook"; Components: codex antigravity; Flags: ignoreversion

; ---------------------------------------------------------------------------
; Zero [Registry] plugin rows — HKCU plugin registration is committed atomically
; in ssPostInstall and guarded by install-ownership.json custody on uninstall.
; ---------------------------------------------------------------------------

; ---------------------------------------------------------------------------
; Uninstall cleanup (Python/App disposable paths only — plugin & GhMedia
; custody is handled exclusively by CurUninstallStepChanged in Pascal Script).
; ---------------------------------------------------------------------------

[UninstallDelete]
; Preserve user data and RookVision artifact stores. Do not delete:
;   {userappdata}\Rook\artifacts
;   {localappdata}\Rook\rookvision_director
;   {localappdata}\Rook\data
; Keep user .env files in place, including when Python cleanup cannot run.
; Inno removes its own [Files] entries. Also clean generated or carried-over payloads.
Type: filesandordirs; Name: "{app}\mcp_server\src\rook"
Type: filesandordirs; Name: "{app}\chirp\src\chirp"
Type: filesandordirs; Name: "{app}\chirp\.venv"
Type: filesandordirs; Name: "{app}\prime"
Type: filesandordirs; Name: "{app}\python-wheelhouse"
Type: filesandordirs; Name: "{app}\kernel-wheelhouse"
Type: filesandordirs; Name: "{app}\__pycache__"
Type: filesandordirs; Name: "{app}\knowledge"
Type: files; Name: "{app}\mcp_server\.env.example"
Type: files; Name: "{app}\chirp\.env.example"
Type: dirifempty; Name: "{app}\mcp_server\src"
Type: dirifempty; Name: "{app}\chirp\src"
Type: dirifempty; Name: "{app}\mcp_server"
Type: dirifempty; Name: "{app}\chirp"
Type: filesandordirs; Name: "{localappdata}\Rook\python"
Type: filesandordirs; Name: "{localappdata}\Rook\venv"
Type: filesandordirs; Name: "{localappdata}\Rook\installer-cache"
Type: filesandordirs; Name: "{localappdata}\Rook\logs"
Type: filesandordirs; Name: "{localappdata}\Rook\discovery"
; Legacy TEMP storage can also hold registry databases, GH Media recipes and captures.
Type: files; Name: "{localappdata}\Temp\rook\chat_service.log"
Type: files; Name: "{localappdata}\Temp\rook\webview-focus.log"
Type: dirifempty; Name: "{localappdata}\Temp\rook"
Type: files; Name: "{localappdata}\Rook\CLAUDE.md"
Type: files; Name: "{localappdata}\Rook\ROOK_CLAUDE_POST_INSTALL.md"
Type: files; Name: "{localappdata}\Rook\ROOK_CODEX_POST_INSTALL.md"
Type: files; Name: "{localappdata}\Rook\ROOK_ANTIGRAVITY_POST_INSTALL.md"
Type: filesandordirs; Name: "{localappdata}\Rook\docs"

; ---------------------------------------------------------------------------
; Pascal Script — Host detection, atomic transaction, rollback & custody
; ---------------------------------------------------------------------------

[Code]
#include "RookSetupCode.inc"
