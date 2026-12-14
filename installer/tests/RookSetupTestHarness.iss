; -- RookSetupTestHarness.iss --
; Test-only sandboxed Inno Setup harness sharing installer\RookSetupCode.inc.
; NEVER ships to users; uses CreateUninstallRegKey=no and {code:...} sandbox paths
; so automated transaction/rollback/custody tests never touch real AppData or HKCU ARP.

#define ROOK_TEST_HARNESS
#ifndef MyAppVersion
#define MyAppVersion "1.9.0"
#endif
#ifndef FixtureRoot
  #error FixtureRoot must point to the temporary Step 5B test payload directory
#endif
#define InstallerRoot ".."

[Setup]
AppId={{F1E2D3C4-B5A6-4789-90AB-CDEF12345678}
AppName=RookTestHarness
AppVersion={#MyAppVersion}
AppPublisher=Bringfire
DefaultDirName={code:GetDefaultAppDirParam}
DisableDirPage=no
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=yes
OutputBaseFilename=RookTestHarness-{#MyAppVersion}
Compression=none
PrivilegesRequired=lowest
CreateUninstallRegKey=no
Uninstallable=yes
UninstallLogMode=overwrite
CloseApplications=no
RestartApplications=no
SetupLogging=yes
InfoBeforeFile={#InstallerRoot}\pre-install-readme.txt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Types]
Name: "full"; Description: "Full installation"
Name: "pluginsonly"; Description: "Rhino plugins only"
Name: "custom"; Description: "Custom installation"; Flags: iscustom

[Components]
Name: "plugins"; Description: "Rhino Plugins"; Types: full pluginsonly custom
Name: "plugins\rhino8"; Description: "Rhino 8 Plugins"; Types: full pluginsonly custom
Name: "plugins\rhino9"; Description: "Rhino 9 Plugins & GH2"; Types: full pluginsonly custom
Name: "ghmedia"; Description: "Rook.GhMedia.gha"; Types: full pluginsonly custom
Name: "mcp"; Description: "Python MCP Server"; Types: full custom
Name: "chirp"; Description: "Chirp"; Types: full custom
Name: "knowledge"; Description: "Knowledge Stores"; Types: full custom
Name: "claude"; Description: "Claude Config"; Types: full custom
Name: "codex"; Description: "Codex Config"; Types: full custom
Name: "antigravity"; Description: "Antigravity plugin + MCP configuration + curated skills (requires MCP)"; Types: full custom

[InstallDelete]
Type: filesandordirs; Name: "{app}\.agents\skills"; Components: codex antigravity
Type: filesandordirs; Name: "{app}\python-wheelhouse"; Components: mcp chirp
Type: filesandordirs; Name: "{app}\kernel-wheelhouse"; Components: mcp

[Files]
; Rhino 8 candidate payload -> sandboxed destination-volume .rook-stage
Source: "{#FixtureRoot}\r8\*"; DestDir: "{code:GetR8StageDirParam}"; Components: plugins\rhino8; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

; Rhino 9 candidate payload -> sandboxed destination-volume .rook-stage
Source: "{#FixtureRoot}\r9\*"; DestDir: "{code:GetR9StageDirParam}"; Components: plugins\rhino9; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

; GhMedia candidate payload -> sandboxed destination-volume .rook-stage
Source: "{#FixtureRoot}\ghmedia\*"; DestDir: "{code:GetGhMStageDirParam}"; Components: ghmedia; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

; Knowledge stores (including gh2)
Source: "{#FixtureRoot}\knowledge\commands\*"; DestDir: "{app}\knowledge\commands"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\knowledge\gh\*"; DestDir: "{app}\knowledge\gh"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "sessions"
Source: "{#FixtureRoot}\knowledge\gh2\*"; DestDir: "{app}\knowledge\gh2"; Components: knowledge; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "sessions"

; App / Python / Chirp / Agent payloads
Source: "{#InstallerRoot}\post_install.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#InstallerRoot}\python_runtime_install.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#InstallerRoot}\process_rebuild_guard.py"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#InstallerRoot}\rook_process_preflight.ps1"; Flags: dontcopy
Source: "{#FixtureRoot}\app_base\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\mcp_server\*"; DestDir: "{app}\mcp_server"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\wheelhouse\*"; DestDir: "{app}\python-wheelhouse"; Components: mcp chirp; Flags: ignoreversion
Source: "{#FixtureRoot}\kernel-wheelhouse\*"; DestDir: "{app}\kernel-wheelhouse"; Components: mcp; Flags: ignoreversion
Source: "{#FixtureRoot}\chirp\*"; DestDir: "{app}\chirp"; Components: chirp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\prime\*"; DestDir: "{code:GetPrimeIncomingDir}"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\python\*"; DestDir: "{code:GetLocalRookRootParam}\python\cpython-3.11.9"; Components: mcp; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\codex-skills\*"; DestDir: "{app}\.agents\skills"; Components: codex antigravity; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FixtureRoot}\local_docs\*"; DestDir: "{code:GetLocalRookRootParam}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Code]
#include "..\RookSetupCode.inc"
