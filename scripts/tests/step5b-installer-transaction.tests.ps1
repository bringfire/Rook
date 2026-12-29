$ErrorActionPreference = 'Stop'

$TestDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent (Split-Path -Parent $TestDir)
$IssPath = Join-Path $RepoRoot 'installer\RookSetup.iss'
$HarnessIssPath = Join-Path $RepoRoot 'installer\tests\RookSetupTestHarness.iss'

function Resolve-IsccExe {
    $candidates = @(
        'C:\Program Files\Inno Setup 7\ISCC.exe',
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            return $cand
        }
    }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'ISCC.exe not found. Install Inno Setup 6 or 7 to run Step 5B installer transaction tests.'
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function New-FileWithContent {
    param([string]$Path, [string]$Content = 'ok')
    $dir = Split-Path -Parent $Path
    if ($dir) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
    [IO.File]::WriteAllText($Path, $Content, [System.Text.UTF8Encoding]::new($false))
}

function New-VersionedStubExe {
    param(
        [string]$OutExe,
        [string]$FileVersion,
        [string]$ProductVersion = $FileVersion
    )
    $csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
        throw "csc.exe missing at $csc"
    }
    $dir = Split-Path -Parent $OutExe
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $csPath = [IO.Path]::ChangeExtension($OutExe, '.cs')
    $code = @"
using System.Reflection;
[assembly: AssemblyVersion("$ProductVersion")]
[assembly: AssemblyFileVersion("$FileVersion")]
[assembly: AssemblyInformationalVersion("$ProductVersion")]
public static class Stub { public static void Main() {} }
"@
    [IO.File]::WriteAllText($csPath, $code, [System.Text.UTF8Encoding]::new($false))
    $out = & $csc /nologo /target:exe "/out:$OutExe" $csPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe failed for ${OutExe}: $($out -join "`n")"
    }
    Remove-Item -LiteralPath $csPath -Force -ErrorAction SilentlyContinue
}

function New-PostInstallProbeExe {
    param([string]$OutExe)
    $csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
        throw "csc.exe missing at $csc"
    }
    $dir = Split-Path -Parent $OutExe
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $csPath = [IO.Path]::ChangeExtension($OutExe, '.cs')
    $code = @'
using System;
using System.IO;
using System.Text;

public static class PostInstallProbe {
    private static void WriteChatManifests(string dir) {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        string payload = "{\"module\":\"rook.agent.chat.service_main\",\"pythonPath\":\"test\"}";
        File.WriteAllText(Path.Combine(dir, "RookChatService.json"), payload, new UTF8Encoding(false));
        foreach (string rt in new[] { "net8.0", "net7.0", "net48" }) {
            string child = Path.Combine(dir, rt);
            if (Directory.Exists(child)) {
                File.WriteAllText(Path.Combine(child, "RookChatService.json"), payload, new UTF8Encoding(false));
            }
        }
    }

    public static int Main(string[] args) {
        string logPath = Environment.GetEnvironmentVariable("ROOK_TEST_PYTHON_PROBE_LOG");
        if (!string.IsNullOrEmpty(logPath)) {
            File.AppendAllText(logPath, Environment.CommandLine + Environment.NewLine, new UTF8Encoding(false));
        }
        for (int i = 0; i < args.Length - 1; i++) {
            if (args[i] == "--rhino8-candidate-dir" || args[i] == "--rhino9-candidate-dir") {
                WriteChatManifests(args[i + 1]);
            }
        }
        return 0;
    }
}
'@
    [IO.File]::WriteAllText($csPath, $code, [System.Text.UTF8Encoding]::new($false))
    $out = & $csc /nologo /target:exe "/out:$OutExe" $csPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe failed for ${OutExe}: $($out -join "`n")"
    }
    Remove-Item -LiteralPath $csPath -Force -ErrorAction SilentlyContinue
}

function New-Step5BFixtureTree {
    param([string]$Root)

    # Rhino 8 fixture files
    $r8 = Join-Path $Root 'r8'
    New-FileWithContent (Join-Path $r8 'RookNative.rhp') 'r8-native-new'
    foreach ($dll in @('concrt140.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','mfc140.dll','mfc140u.dll',
        'TKernel.dll','TKMath.dll','TKG2d.dll','TKG3d.dll','TKGeomBase.dll','TKGeomAlgo.dll','TKBRep.dll','TKTopAlgo.dll','TKPrim.dll','TKBO.dll','TKShHealing.dll')) {
        New-FileWithContent (Join-Path $r8 $dll) 'dll'
    }
    foreach ($ff in @('ffmpeg.exe','ffmpeg-provenance.json','LICENSE.FFmpeg.txt','LICENSE.zlib.txt','NOTICE.FFmpeg.txt','SOURCE.FFmpeg.txt','README.md')) {
        New-FileWithContent (Join-Path $r8 "ffmpeg\$ff") 'ff'
    }
    foreach ($nt in @('notices\occt\LICENSE_LGPL_21.txt','notices\occt\OCCT_LGPL_EXCEPTION.txt','notices\occt\NOTICE.OCCT.txt','notices\occt\SOURCE.OCCT.txt',
        'notices\cpp-httplib\LICENSE','notices\nlohmann-json\LICENSE.MIT',
        'notices\fonts\OFL-Archivo.txt','notices\fonts\OFL-CormorantGaramond.txt','notices\fonts\OFL-EBGaramond.txt','notices\fonts\OFL-JetBrainsMono.txt','notices\fonts\SOURCES.md')) {
        New-FileWithContent (Join-Path $r8 $nt) 'notice'
    }
    foreach ($rt in @('net8.0','net7.0')) {
        New-FileWithContent (Join-Path $r8 "$rt\Rook.rhp") "r8-$rt-new"
        New-FileWithContent (Join-Path $r8 "$rt\Rook.deps.json") '{}'
        New-FileWithContent (Join-Path $r8 "$rt\Rook.runtimeconfig.json") '{"runtimeOptions":{"tfm":"net8.0"}}'
    }
    foreach ($f in @('RookCad.dll','RookBim.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','Microsoft.Web.WebView2.Wpf.dll',
        'System.Drawing.Common.dll','System.Security.Cryptography.ProtectedData.dll','runtimes\win-x64\native\WebView2Loader.dll','vision-models\fal\catalog.json')) {
        New-FileWithContent (Join-Path $r8 "net8.0\$f") 'net8'
    }
    New-FileWithContent (Join-Path $r8 'net48\Rook.rhp') 'r8-net48-new'
    New-FileWithContent (Join-Path $r8 'net48\RookBim.dll') 'bim'

    # Rhino 9 fixture files
    $r9 = Join-Path $Root 'r9'
    New-FileWithContent (Join-Path $r9 'RookNative.rhp') 'r9-native-new'
    foreach ($dll in @('concrt140.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','mfc140.dll','mfc140u.dll',
        'TKernel.dll','TKMath.dll','TKG2d.dll','TKG3d.dll','TKGeomBase.dll','TKGeomAlgo.dll','TKBRep.dll','TKTopAlgo.dll','TKPrim.dll','TKBO.dll','TKShHealing.dll')) {
        New-FileWithContent (Join-Path $r9 $dll) 'dll'
    }
    foreach ($ff in @('ffmpeg.exe','ffmpeg-provenance.json','LICENSE.FFmpeg.txt','LICENSE.zlib.txt','NOTICE.FFmpeg.txt','SOURCE.FFmpeg.txt','README.md')) {
        New-FileWithContent (Join-Path $r9 "ffmpeg\$ff") 'ff'
    }
    foreach ($nt in @('notices\occt\LICENSE_LGPL_21.txt','notices\occt\OCCT_LGPL_EXCEPTION.txt','notices\occt\NOTICE.OCCT.txt','notices\occt\SOURCE.OCCT.txt',
        'notices\cpp-httplib\LICENSE','notices\nlohmann-json\LICENSE.MIT',
        'notices\fonts\OFL-Archivo.txt','notices\fonts\OFL-CormorantGaramond.txt','notices\fonts\OFL-EBGaramond.txt','notices\fonts\OFL-JetBrainsMono.txt','notices\fonts\SOURCES.md')) {
        New-FileWithContent (Join-Path $r9 $nt) 'notice'
    }
    foreach ($f in @('Rook.rhp','Rook.deps.json','Rook.runtimeconfig.json','RookCad.dll','RookBim.dll',
        'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','Microsoft.Web.WebView2.Wpf.dll',
        'System.Drawing.Common.dll','System.Security.Cryptography.ProtectedData.dll',
        'runtimes\win-x64\native\WebView2Loader.dll','vision-models\fal\catalog.json',
        'Rook.Gh2.dll','Rook.Gh2.deps.json','Rook.Gh2.Reader.dll','Rook.Gh2.Support.dll','Rook.Gh2.GraphRoots.dll',
        'gh2-contracts\examined-types-table.json','gh2-contracts\limits.json','gh2-contracts\refusal-codes.json')) {
        New-FileWithContent (Join-Path $r9 "net8.0\$f") 'net8'
    }

    # GhMedia fixture
    New-FileWithContent (Join-Path $Root 'ghmedia\Rook.GhMedia.gha') 'gha-new'
    New-FileWithContent (Join-Path $Root 'ghmedia\Rook.GhMedia.deps.json') '{}'

    # Knowledge, app_base, mcp_server, wheelhouse, chirp, prime, python, codex-skills, local_docs
    New-FileWithContent (Join-Path $Root 'knowledge\commands\cmd.json') '{}'
    New-FileWithContent (Join-Path $Root 'knowledge\gh\gh.json') '{}'
    New-FileWithContent (Join-Path $Root 'knowledge\gh2\manifest.json') '{"schemaVersion":1}'
    foreach ($f in @('LICENSE','THIRD_PARTY_NOTICES.txt','QUICK_START.md','AGENT_SETUP.md','rook-icon.ico',
        'python_runtime_install.py','rook_client_config.py','rook_dpapi.py','process_rebuild_guard.py','requirements-bootstrap-lock.txt',
        'requirements-installer-tools-lock.txt','requirements-rook-lock.txt','requirements-chirp-lock.txt',
        'requirements-prime-kernel-lock.txt','python-runtime-manifest.json')) {
        New-FileWithContent (Join-Path $Root "app_base\$f") 'new'
    }
    New-FileWithContent (Join-Path $Root 'mcp_server\pyproject.toml') 'name="rook"'
    New-FileWithContent (Join-Path $Root 'mcp_server\README.md') 'new-mcp'
    New-FileWithContent (Join-Path $Root 'mcp_server\src\rook\__init__.py') '__version__="1.9.0"'
    New-FileWithContent (Join-Path $Root 'wheelhouse\stub.whl') 'whl'
    New-FileWithContent (Join-Path $Root 'kernel-wheelhouse\stub.whl') 'kwhl'
    New-FileWithContent (Join-Path $Root 'chirp\pyproject.toml') 'name="chirp"'
    New-FileWithContent (Join-Path $Root 'chirp\src\chirp\__init__.py') 'ver="1.9.0"'
    New-FileWithContent (Join-Path $Root 'prime\runtime-manifest.json') '{"schemaVersion":2}'
    New-PostInstallProbeExe -OutExe (Join-Path $Root 'python\python.exe')
    New-FileWithContent (Join-Path $Root 'codex-skills\design-grasshopper\SKILL.md') 'skill'
    New-FileWithContent (Join-Path $Root 'codex-skills\new-step5b-skill\SKILL.md') 'new-added-skill'
    New-FileWithContent (Join-Path $Root 'local_docs\CLAUDE.md') 'new-claude'
    New-FileWithContent (Join-Path $Root 'local_docs\ROOK_CLAUDE_POST_INSTALL.md') 'new'
    New-FileWithContent (Join-Path $Root 'local_docs\ROOK_CODEX_POST_INSTALL.md') 'new'
    New-FileWithContent (Join-Path $Root 'local_docs\ROOK_ANTIGRAVITY_POST_INSTALL.md') 'new'
    New-FileWithContent (Join-Path $Root 'local_docs\AGENTS.md') 'new-agents'
    New-FileWithContent (Join-Path $Root 'local_docs\docs\ONBOARDING_NEW_CLAUDE.md') 'doc'
}

$script:HarnessRunSeq = 0

function Invoke-HarnessRun {
    param(
        [string]$ExePath,
        [string[]]$SetupArgs,
        [hashtable]$EnvVars
    )
    $script:HarnessRunSeq += 1
    $logPath = Join-Path $TempRoot ("run-$($script:HarnessRunSeq).log")
    $SetupArgs = @("/LOG=`"$logPath`"") + $SetupArgs
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $ExePath
    $psi.Arguments = ($SetupArgs -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    foreach ($k in $EnvVars.Keys) {
        $psi.EnvironmentVariables[$k] = [string]$EnvVars[$k]
    }
    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdout
        StdErr   = $stderr
        LogPath  = $logPath
    }
}

function New-Sandbox {
    param(
        [string]$BaseTemp,
        [string]$Name,
        [string]$OverrideAppData = '',
        [string]$OverrideAppDir = ''
    )
    $root = Join-Path $BaseTemp $Name
    $local = Join-Path $root 'LocalAppData'
    $roaming = if ($OverrideAppData) { $OverrideAppData } else { Join-Path $root 'AppData' }
    $pf64 = Join-Path $root 'ProgramFiles64'
    $profile = Join-Path $root 'UserProfile'
    $appDir = if ($OverrideAppDir) { $OverrideAppDir } else { Join-Path $local 'Rook\app' }
    $regKeySuffix = "$Name-$([guid]::NewGuid().ToString('N').Substring(0,8))"
    $regBase = "Software\RookInstallerTest\$regKeySuffix"

    [IO.Directory]::CreateDirectory($local) | Out-Null
    [IO.Directory]::CreateDirectory($roaming) | Out-Null
    [IO.Directory]::CreateDirectory($pf64) | Out-Null
    [IO.Directory]::CreateDirectory($profile) | Out-Null

    return [pscustomobject]@{
        Name          = $Name
        Root          = $root
        LocalAppData  = $local
        AppData       = $roaming
        Pf64          = $pf64
        UserProfile   = $profile
        AppDir        = $appDir
        RegBase       = $regBase
        HkcuRhinoRoot = "$regBase\RhinoHKCU"
        HklmRhinoRoot = "$regBase\RhinoHKLM"
        HkcuUninsRoot = "$regBase\Uninstall"
    }
}

function New-SandboxEnv {
    param(
        [object]$Sandbox,
        [hashtable]$Extra = @{}
    )
    $envMap = @{
        'ROOK_TEST_APPDATA'             = $Sandbox.AppData
        'ROOK_TEST_LOCALAPPDATA'        = $Sandbox.LocalAppData
        'ROOK_TEST_PF64'                = $Sandbox.Pf64
        'ROOK_TEST_USERPROFILE'         = $Sandbox.UserProfile
        'ROOK_TEST_APP_DIR'             = $Sandbox.AppDir
        'ROOK_TEST_HKCU_RHINO_ROOT'     = $Sandbox.HkcuRhinoRoot
        'ROOK_TEST_HKLM_RHINO_ROOT'     = $Sandbox.HklmRhinoRoot
        'ROOK_TEST_HKLM_USE_HKCU'       = '1'
        'ROOK_TEST_HKCU_UNINSTALL_ROOT' = $Sandbox.HkcuUninsRoot
        'ROOK_TEST_SKIP_PYTHON'         = '1'
        'ROOK_TEST_IGNORE_REAL_PROCS'   = '1'
        'ROOK_TEST_FAULT'               = ''
        'ROOK_TEST_RUNNING_PROCESSES'   = ''
        'ROOK_TEST_SIMULATE_PRIME_PROMOTE' = '0'
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '0'
    }
    foreach ($k in $Extra.Keys) {
        $envMap[$k] = [string]$Extra[$k]
    }
    return $envMap
}

function Set-TestRhinoHostReg {
    param(
        [object]$Sandbox,
        [string]$RegVer,
        [string]$PathVal = '',
        [string]$InstallPathVal = ''
    )
    $keyPath = "HKCU:\$($Sandbox.HklmRhinoRoot)\$RegVer\Install"
    New-Item -Path $keyPath -Force | Out-Null
    if ($PathVal) { Set-ItemProperty -Path $keyPath -Name 'Path' -Value $PathVal -Type String }
    if ($InstallPathVal) { Set-ItemProperty -Path $keyPath -Name 'InstallPath' -Value $InstallPathVal -Type String }
}

function Seed-Legacy180Install {
    param(
        [object]$Sandbox,
        [bool]$WithPriorPrime = $true
    )
    $app = $Sandbox.AppDir
    [IO.Directory]::CreateDirectory($app) | Out-Null
    New-FileWithContent (Join-Path $app 'unins000.exe') 'legacy-180-unins-exe'
    New-FileWithContent (Join-Path $app 'unins000.dat') 'legacy-180-unins-dat'
    New-FileWithContent (Join-Path $app 'mcp_server\README.md') '1.8.0-mcp'
    New-FileWithContent (Join-Path $app 'mcp_server\.env') 'SECRET_KEY=keep-me'
    New-FileWithContent (Join-Path $app 'chirp\traces\trace1.json') '{"keep":true}'
    if ($WithPriorPrime) {
        New-FileWithContent (Join-Path $app 'prime\current.json') '{"runtimeId":"prime-180"}'
    }
    $localRook = Join-Path $Sandbox.LocalAppData 'Rook'
    New-FileWithContent (Join-Path $localRook 'venv\Scripts\python.exe') '1.8.0-venv'
    New-FileWithContent (Join-Path $localRook 'data\install-state.json') '{"schema_version":1,"rook":{"v":"1.8.0"}}'
    New-FileWithContent (Join-Path $Sandbox.UserProfile '.claude.json') '{"mcpServers":{"rook":{"command":"1.8.0"}}}'

    $r8Live = Join-Path $Sandbox.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
    New-FileWithContent (Join-Path $r8Live 'RookNative.rhp') 'r8-180-native'
    New-FileWithContent (Join-Path $r8Live 'net8.0\Rook.rhp') 'r8-180-comp'

    $nKey = "HKCU:\$($Sandbox.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906"
    $cKey = "HKCU:\$($Sandbox.HkcuRhinoRoot)\8.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B"
    New-Item -Path "$nKey\PlugIn" -Force | Out-Null
    New-Item -Path "$cKey\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "$nKey\PlugIn" -Name 'FileName' -Value (Join-Path $r8Live 'RookNative.rhp')
    Set-ItemProperty -Path "$cKey\PlugIn" -Name 'FileName' -Value (Join-Path $r8Live 'net8.0\Rook.rhp')

    $legacyArp = "HKCU:\$($Sandbox.HkcuUninsRoot)\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1"
    New-Item -Path $legacyArp -Force | Out-Null
    Set-ItemProperty -Path $legacyArp -Name 'UninstallString' -Value "`"$(Join-Path $app 'unins000.exe')`""
}

$Iscc = Resolve-IsccExe
Write-Host "Using ISCC: $Iscc"

$TempRoot = Join-Path $env:TEMP ("rook-step5b-" + [guid]::NewGuid().ToString('N').Substring(0, 10))
$tempDriveRoot = [IO.Path]::GetPathRoot($TempRoot)
$secondaryDrive = [IO.DriveInfo]::GetDrives() |
    Where-Object {
        $_.IsReady -and $_.DriveType -eq [IO.DriveType]::Fixed -and
        -not $_.Name.Equals($tempDriveRoot, [StringComparison]::OrdinalIgnoreCase)
    } |
    Select-Object -First 1
$CrossVolRoot = if ($secondaryDrive) {
    Join-Path $secondaryDrive.Name ("rook-step5b-" + [guid]::NewGuid().ToString('N').Substring(0, 10))
} else {
    $null
}
[IO.Directory]::CreateDirectory($TempRoot) | Out-Null

try {
    $FixtureRoot = Join-Path $TempRoot 'fixture'
    New-Step5BFixtureTree -Root $FixtureRoot

    # -----------------------------------------------------------------------
    # 1. Production RookSetup.iss compile (Schema 2 & Schema 1) + preprocess check
    # -----------------------------------------------------------------------
    Write-Host '1. Testing production RookSetup.iss compilation (Schema 2 & 1) and preprocess hygiene...'
    $prodStub = Join-Path $TempRoot 'prod-stubs'
    New-FileWithContent (Join-Path $prodStub 'py\python.exe') 'stub'
    New-FileWithContent (Join-Path $prodStub 'wh\stub.whl') 'stub'
    New-FileWithContent (Join-Path $prodStub 'kwh\stub.whl') 'stub'
    New-FileWithContent (Join-Path $prodStub 'prime\runtime-manifest.json') '{}'
    New-FileWithContent (Join-Path $prodStub 'manifest.json') '{}'
    New-FileWithContent (Join-Path $prodStub 'boot.txt') ''
    New-FileWithContent (Join-Path $prodStub 'tools.txt') ''
    New-FileWithContent (Join-Path $prodStub 'rook.txt') ''
    New-FileWithContent (Join-Path $prodStub 'chirp.txt') ''
    New-FileWithContent (Join-Path $prodStub 'k.txt') ''

    foreach ($schema in @('2', '1')) {
        $out = & $Iscc -o- `
            "/DPrimeRuntimeSchemaVersion=$schema" `
            "/DPythonRuntimeDir=$prodStub\py" `
            "/DPythonWheelhouseDir=$prodStub\wh" `
            "/DPrimeKernelWheelhouseDir=$prodStub\kwh" `
            "/DPrimeRuntimePayload=$prodStub\prime" `
            "/DPythonRuntimeManifest=$prodStub\manifest.json" `
            "/DBootstrapLockfile=$prodStub\boot.txt" `
            "/DInstallerToolsLockfile=$prodStub\tools.txt" `
            "/DRookLockfile=$prodStub\rook.txt" `
            "/DChirpLockfile=$prodStub\chirp.txt" `
            "/DPrimeKernelLockfile=$prodStub\k.txt" `
            $IssPath 2>&1
        Assert-True ($LASTEXITCODE -eq 0) "Production RookSetup.iss compile failed for PrimeRuntimeSchemaVersion=${schema}: $($out -join "`n")"
    }

    $preproc = (& $Iscc -e `
        "/DPythonRuntimeDir=$prodStub\py" `
        "/DPythonWheelhouseDir=$prodStub\wh" `
        "/DPrimeKernelWheelhouseDir=$prodStub\kwh" `
        "/DPrimeRuntimePayload=$prodStub\prime" `
        "/DPythonRuntimeManifest=$prodStub\manifest.json" `
        "/DBootstrapLockfile=$prodStub\boot.txt" `
        "/DInstallerToolsLockfile=$prodStub\tools.txt" `
        "/DRookLockfile=$prodStub\rook.txt" `
        "/DChirpLockfile=$prodStub\chirp.txt" `
        "/DPrimeKernelLockfile=$prodStub\k.txt" `
        $IssPath 2>&1) -join "`n"
    Assert-True ($LASTEXITCODE -eq 0) "ISCC --preprocess failed on RookSetup.iss"
    Assert-True (-not $preproc.Contains('ROOK_TEST_HARNESS') -and -not $preproc.Contains('ROOK_TEST_FAULT')) 'Production RookSetup.iss preprocessed output must contain ZERO ROOK_TEST_HARNESS symbols.'

    # -----------------------------------------------------------------------
    # 2. Compile Sandboxed Test Harness
    # -----------------------------------------------------------------------
    Write-Host '2. Compiling RookSetupTestHarness.iss...'
    $HarnessOutDir = Join-Path $TempRoot 'harness-bin'
    [IO.Directory]::CreateDirectory($HarnessOutDir) | Out-Null
    $harnessCompile = & $Iscc "--output-dir=$HarnessOutDir" "--no-compression" "/DFixtureRoot=$FixtureRoot" $HarnessIssPath 2>&1
    Assert-True ($LASTEXITCODE -eq 0) "RookSetupTestHarness.iss failed to compile: $($harnessCompile -join "`n")"
    $HarnessExe = Join-Path $HarnessOutDir 'RookTestHarness-1.9.0.exe'
    Assert-True (Test-Path -LiteralPath $HarnessExe -PathType Leaf) "Compiled harness exe missing: $HarnessExe"

    # Build Win32 versioned Rhino.exe stubs once
    $StubsDir = Join-Path $TempRoot 'rhino-exes'
    $R8Exe = Join-Path $StubsDir 'r8\System\Rhino.exe'
    $R8MismatchExe = Join-Path $StubsDir 'r8-prod9\System\Rhino.exe'
    $R9Exe = Join-Path $StubsDir 'r9\System\Rhino.exe'
    New-VersionedStubExe -OutExe $R8Exe -FileVersion '8.39.26342.14001' -ProductVersion '8.39.26342.14001'
    New-VersionedStubExe -OutExe $R8MismatchExe -FileVersion '8.39.26342.14001' -ProductVersion '9.1.0.0'
    New-VersionedStubExe -OutExe $R9Exe -FileVersion '9.1.26315.13001' -ProductVersion '9.1.26315.13001'

    # -----------------------------------------------------------------------
    # 3. Scenario Matrix
    # -----------------------------------------------------------------------

    # Scenario A: Fresh dual-host silent install + FileVersion detection (7.0 ignored, Path vs InstallPath, FileMajor=8/ProductMajor=9)
    Write-Host '3A. Fresh dual-host silent install + FileVersion detection...'
    $sbA = New-Sandbox -BaseTemp $TempRoot -Name 'scA'
    Set-TestRhinoHostReg -Sandbox $sbA -RegVer '7.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbA -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8-prod9\System\')
    Set-TestRhinoHostReg -Sandbox $sbA -RegVer '9.0' -InstallPathVal (Join-Path $StubsDir 'r9')
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbA.AppDir)`"") -EnvVars (New-SandboxEnv $sbA)
    if ($res.ExitCode -ne 0) {
        $logTail = if (Test-Path $res.LogPath) { (Get-Content $res.LogPath -Tail 40) -join "`n" } else { '(no log)' }
        throw "Scenario A failed with exit $($res.ExitCode):`n$logTail"
    }
    $ownA = Get-Content -LiteralPath (Join-Path $sbA.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownA.schemaVersion -eq 2 -and $ownA.targets.rhino8.installed -and $ownA.targets.rhino9.installed -and $ownA.targets.ghmedia.installed) 'Scenario A ownership mismatch'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbA.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt') -Raw).Trim() -eq '1.9.0') 'Scenario A manifest.txt mismatch'
    $r9CompLp = (Get-ItemProperty -Path "HKCU:\$($sbA.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B").LoadProtection
    Assert-True ($r9CompLp -eq 1) 'Scenario A Rhino 9 Companion LoadProtection must be 1'
    Assert-True (Test-Path -LiteralPath (Join-Path $sbA.AppDir 'knowledge\gh2\manifest.json')) 'Scenario A knowledge\gh2 missing'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbA.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage'))) 'Scenario A left R8 .rook-stage'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbA.AppData 'McNeel\Rhinoceros\packages\9.0\.rook-stage'))) 'Scenario A left R9 .rook-stage'

    # Scenario B: Win32 FileVersion negative (7.0-only or misdirected 9.0 -> 8.* must NOT detect Rhino 9)
    Write-Host '3B. Win32 FileVersion negative (7.0-only + misdirected 9.0 -> 8.*)...'
    $sbB = New-Sandbox -BaseTemp $TempRoot -Name 'scB'
    Set-TestRhinoHostReg -Sandbox $sbB -RegVer '7.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbB -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins', "/DIR=`"$($sbB.AppDir)`"") -EnvVars (New-SandboxEnv $sbB)
    Assert-True ($res.ExitCode -eq 0) "Scenario B bare /COMPONENTS=plugins failed: $($res.ExitCode)"
    $ownB = Get-Content -LiteralPath (Join-Path $sbB.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownB.targets.rhino8.installed -and $ownB.targets.rhino9.installed) 'Zero-host bare /COMPONENTS=plugins must expand to both rhino8 and rhino9'
    # Verify neither was auto-selected by default when /COMPONENTS omitted:
    $sbB2 = New-Sandbox -BaseTemp $TempRoot -Name 'scB2'
    Set-TestRhinoHostReg -Sandbox $sbB2 -RegVer '7.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbB2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    $res2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbB2.AppDir)`"") -EnvVars (New-SandboxEnv $sbB2)
    Assert-True ($res2.ExitCode -eq 0) "Scenario B2 exit $($res2.ExitCode)"
    $ownB2 = Get-Content -LiteralPath (Join-Path $sbB2.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ((-not $ownB2.targets.rhino8.installed) -and (-not $ownB2.targets.rhino9.installed)) '7.0-only & misdirected 9.0->8.* must NOT install rhino8/rhino9 plugins by default'

    # Scenario C: Interrupted extraction rollback (fail-extract) leaves 1.8.0 + prior R9 manifest.txt intact
    Write-Host '3C. Interrupted extraction rollback (1.8.0 + R9 manifest -> fail-extract)...'
    $sbC = New-Sandbox -BaseTemp $TempRoot -Name 'scC'
    Set-TestRhinoHostReg -Sandbox $sbC -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbC -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    Seed-Legacy180Install -Sandbox $sbC -WithPriorPrime $true
    New-FileWithContent (Join-Path $sbC.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt') "1.8.9`n"
    New-FileWithContent (Join-Path $sbC.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.8.9\RookNative.rhp') 'r9-189-native'
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbC.AppDir)`"") -EnvVars (New-SandboxEnv $sbC @{ 'ROOK_TEST_FAULT' = 'fail-extract' })
    Assert-True ($res.ExitCode -eq 1) "Scenario C expected exit 1, got $($res.ExitCode)"
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\RookNative.rhp') -Raw) -eq 'r8-180-native') 'Scenario C R8 plugin mutated'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt') -Raw).Trim() -eq '1.8.9') 'Scenario C R9 manifest.txt lost'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.8.9\RookNative.rhp') -Raw) -eq 'r9-189-native') 'Scenario C R9 1.8.9 payload lost'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppDir 'mcp_server\README.md') -Raw) -eq '1.8.0-mcp') 'Scenario C 1.8.0 mcp_server lost'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppDir 'mcp_server\.env') -Raw) -eq 'SECRET_KEY=keep-me') 'Scenario C .env lost'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbC.AppDir 'chirp\traces\trace1.json') -Raw) -eq '{"keep":true}') 'Scenario C chirp traces lost'
    Assert-True (Test-Path -LiteralPath (Join-Path $sbC.AppDir 'unins000.exe')) 'Scenario C 1.8.0 unins000.exe missing'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbC.AppDir 'unins001.exe'))) 'Scenario C leaked v2 unins001.exe'
    Assert-True (Test-Path -LiteralPath "HKCU:\$($sbC.HkcuUninsRoot)\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1") 'Scenario C 1.8.0 ARP key removed'
    Assert-True (-not (Test-Path -LiteralPath "HKCU:\$($sbC.HkcuUninsRoot)\{D4F7B8E2-9C1A-4E6B-8D3F-2A5C7E9B1D4F}_is1")) 'Scenario C leaked v2 ARP key'

    # Scenario D: Forced verification failure rollback (fail-verify & fail-doctor) + state/venv/client/skills/subkeys rollback
    Write-Host '3D. Forced verification failure rollback (1.8.0 -> fail-verify & fail-doctor)...'
    $sbD = New-Sandbox -BaseTemp $TempRoot -Name 'scD'
    Set-TestRhinoHostReg -Sandbox $sbD -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbD -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    Seed-Legacy180Install -Sandbox $sbD -WithPriorPrime $true
    $priorSettings = Join-Path $sbD.LocalAppData 'Rook\data\client-settings\claude_user.bin'
    New-FileWithContent $priorSettings 'saved-overrides'
    New-FileWithContent (Join-Path $sbD.AppDir 'chirp\.venv\Scripts\python.exe') '1.8.0-chirp-venv'
    New-FileWithContent (Join-Path $sbD.UserProfile '.codex\skills\design-grasshopper\SKILL.md') 'old-skill'
    New-Item -Path "HKCU:\$($sbD.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\Settings" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbD.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\Settings" -Name 'CustomSetting' -Value 'keep-me'
    New-Item -Path "HKCU:\$($sbD.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\EmptySubKey" -Force | Out-Null
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbD.AppDir)`"") -EnvVars (New-SandboxEnv $sbD @{
        'ROOK_TEST_FAULT' = 'fail-verify'
        'ROOK_TEST_SIMULATE_PRIME_PROMOTE' = '1'
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
    })
    Assert-True ($res.ExitCode -eq 1) "Scenario D expected exit 1, got $($res.ExitCode)"
    Assert-True ([IO.File]::ReadAllText($priorSettings) -ceq 'saved-overrides') 'Scenario D lost one-time settings on rollback'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\RookNative.rhp') -Raw) -eq 'r8-180-native') 'Scenario D R8 plugin not restored'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbD.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\Settings").CustomSetting -eq 'keep-me') 'Scenario D R8 Plug-In Settings subkey lost on rollback'
    Assert-True (Test-Path -LiteralPath "HKCU:\$($sbD.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\EmptySubKey") 'Scenario D R8 empty subkey lost on rollback'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbD.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt'))) 'Scenario D R9 manifest.txt not removed'
    Assert-True (-not (Test-Path -LiteralPath "HKCU:\$($sbD.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906")) 'Scenario D R9 HKCU key not removed'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.AppDir 'prime\current.json') -Raw) -eq '{"runtimeId":"prime-180"}') 'Scenario D prime/current.json not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.LocalAppData 'Rook\venv\Scripts\python.exe') -Raw) -eq '1.8.0-venv') 'Scenario D venv not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.AppDir 'chirp\.venv\Scripts\python.exe') -Raw) -eq '1.8.0-chirp-venv') 'Scenario D chirp .venv not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.LocalAppData 'Rook\data\install-state.json') -Raw) -eq '{"schema_version":1,"rook":{"v":"1.8.0"}}') 'Scenario D install-state.json not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.UserProfile '.claude.json') -Raw) -eq '{"mcpServers":{"rook":{"command":"1.8.0"}}}') 'Scenario D .claude.json not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD.UserProfile '.codex\skills\design-grasshopper\SKILL.md') -Raw) -eq 'old-skill') 'Scenario D existing Codex skill not restored'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbD.UserProfile '.codex\skills\new-step5b-skill'))) 'Scenario D newly added Codex skill leaked after rollback'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbD.AppDir 'unins001.exe'))) 'Scenario D v2 unins001.exe leaked'
    Assert-True (Test-Path -LiteralPath "HKCU:\$($sbD.HkcuUninsRoot)\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1") 'Scenario D 1.8.0 ARP missing'

    # Scenario D2: fail-doctor steady-state doctor verification failure rollback
    $sbD2 = New-Sandbox -BaseTemp $TempRoot -Name 'scD2'
    Set-TestRhinoHostReg -Sandbox $sbD2 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Seed-Legacy180Install -Sandbox $sbD2 -WithPriorPrime $true
    $resD2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbD2.AppDir)`"") -EnvVars (New-SandboxEnv $sbD2 @{
        'ROOK_TEST_FAULT' = 'fail-doctor'
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
    })
    Assert-True ($resD2.ExitCode -eq 1) "Scenario D2 fail-doctor expected exit 1, got $($resD2.ExitCode)"
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD2.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\RookNative.rhp') -Raw) -eq 'r8-180-native') 'Scenario D2 fail-doctor R8 plugin not restored'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbD2.LocalAppData 'Rook\venv\Scripts\python.exe') -Raw) -eq '1.8.0-venv') 'Scenario D2 fail-doctor venv not restored'

    # Scenario E: First-time Prime promotion rollback (HadPriorPrimePointer=False) & Failed ownership persistence rollback
    Write-Host '3E. First-time Prime promotion rollback & failed ownership persistence rollback...'
    $sbE = New-Sandbox -BaseTemp $TempRoot -Name 'scE'
    Set-TestRhinoHostReg -Sandbox $sbE -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbE.AppDir)`"") -EnvVars (New-SandboxEnv $sbE @{
        'ROOK_TEST_FAULT' = 'fail-ownership'
        'ROOK_TEST_SIMULATE_PRIME_PROMOTE' = '1'
    })
    Assert-True ($res.ExitCode -eq 1) "Scenario E expected exit 1, got $($res.ExitCode)"
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbE.AppDir 'prime\current.json'))) 'Scenario E first-time prime/current.json must be deleted on rollback'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbE.AppDir 'install-ownership.json'))) 'Scenario E install-ownership.json must not exist'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbE.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0'))) 'Scenario E R9 live dir must be rolled back'

    # Scenario F: 1.8.0 -> Step 5B commit -> retire 1.8.0 -> reassign GUID to rook2 -> uninstall preserves rook2
    Write-Host '3F. 1.8.0 -> Step 5B commit -> retire 1.8.0 -> rook2 reassign -> uninstall preserves rook2...'
    $sbF = New-Sandbox -BaseTemp $TempRoot -Name 'scF'
    Set-TestRhinoHostReg -Sandbox $sbF -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbF -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    Seed-Legacy180Install -Sandbox $sbF -WithPriorPrime $true
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbF.AppDir)`"") -EnvVars (New-SandboxEnv $sbF)
    Assert-True ($res.ExitCode -eq 0) "Scenario F install failed: $($res.ExitCode)"
    Assert-True (-not (Test-Path -LiteralPath "HKCU:\$($sbF.HkcuUninsRoot)\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1")) 'Scenario F legacy 1.8.0 ARP not retired'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbF.AppDir 'unins000.exe'))) 'Scenario F legacy unins000.exe not deleted'
    Assert-True (Test-Path -LiteralPath (Join-Path $sbF.AppDir 'unins001.exe')) 'Scenario F v2 unins001.exe missing'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sbF.AppDir 'mcp_server\.env') -Raw) -eq 'SECRET_KEY=keep-me') 'Scenario F .env lost across upgrade'
    # Reassign Rhino 9 Native GUID to a custom/rook2 path inside packages\9.0\Rook\2.0.0-custom
    $rook2Dir = Join-Path $sbF.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\2.0.0-custom'
    New-FileWithContent (Join-Path $rook2Dir 'RookNative.rhp') 'rook2-custom'
    Set-ItemProperty -Path "HKCU:\$($sbF.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Name 'FileName' -Value (Join-Path $rook2Dir 'RookNative.rhp')
    $uninsRes = Invoke-HarnessRun -ExePath (Join-Path $sbF.AppDir 'unins001.exe') -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -EnvVars (New-SandboxEnv $sbF)
    Assert-True ($uninsRes.ExitCode -eq 0) "Scenario F uninstall failed: $($uninsRes.ExitCode)"
    Assert-True (Test-Path -LiteralPath (Join-Path $rook2Dir 'RookNative.rhp')) 'Scenario F rook2 custom binary was deleted!'
    Assert-True (Test-Path -LiteralPath "HKCU:\$($sbF.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn") 'Scenario F rook2 HKCU key was deleted!'
    Assert-True (-not (Test-Path -LiteralPath "HKCU:\$($sbF.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B")) 'Scenario F owned R9 companion key remained'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbF.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'))) 'Scenario F owned R8 folder remained'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbF.AppData 'Grasshopper\Libraries\Rook.GhMedia'))) 'Scenario F owned GhMedia remained'

    # Scenario G: 1.8.0 partial upgrade (MCP-only without R8) carries over R8 ownership; separate-{app} 1.8.0 is NOT retired
    Write-Host '3G. 1.8.0 partial upgrade carryover + separate-{app} non-interference...'
    $sbG = New-Sandbox -BaseTemp $TempRoot -Name 'scG'
    Set-TestRhinoHostReg -Sandbox $sbG -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Seed-Legacy180Install -Sandbox $sbG -WithPriorPrime $true
    $res = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=mcp', "/DIR=`"$($sbG.AppDir)`"") -EnvVars (New-SandboxEnv $sbG)
    Assert-True ($res.ExitCode -eq 0) "Scenario G install failed: $($res.ExitCode)"
    $ownG = Get-Content -LiteralPath (Join-Path $sbG.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownG.targets.rhino8.installed -and $ownG.targets.rhino8.activeVersion -eq '1.8.0' -and (-not $ownG.targets.rhino8.declinedByUser)) 'Scenario G must carry over 1.8.0 R8 ownership with declinedByUser=false'
    $uninsG = Invoke-HarnessRun -ExePath (Join-Path $sbG.AppDir 'unins001.exe') -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -EnvVars (New-SandboxEnv $sbG)
    Assert-True ($uninsG.ExitCode -eq 0) "Scenario G uninstall failed"
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbG.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'))) 'Scenario G carried-over R8 plugins were orphaned on uninstall'

    $sbG2 = New-Sandbox -BaseTemp $TempRoot -Name 'scG2' -OverrideAppDir (Join-Path $TempRoot 'scG2\CustomNewApp')
    $oldApp = Join-Path $TempRoot 'scG2\Old180App'
    New-FileWithContent (Join-Path $oldApp 'unins000.exe') 'old-exe'
    $legacyArp2 = "HKCU:\$($sbG2.HkcuUninsRoot)\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1"
    New-Item -Path $legacyArp2 -Force | Out-Null
    Set-ItemProperty -Path $legacyArp2 -Name 'UninstallString' -Value "`"$(Join-Path $oldApp 'unins000.exe')`""
    New-FileWithContent (Join-Path $sbG2.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\RookNative.rhp') 'old-r8'
    $resG2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=mcp', "/DIR=`"$($sbG2.AppDir)`"") -EnvVars (New-SandboxEnv $sbG2)
    if ($resG2.ExitCode -ne 0) {
        $logTail = if (Test-Path $resG2.LogPath) { (Get-Content $resG2.LogPath -Tail 50) -join "`n" } else { '(no log)' }
        throw "Scenario G2 failed with exit $($resG2.ExitCode):`n$logTail"
    }
    Assert-True (Test-Path -LiteralPath $legacyArp2) 'Separate-{app} 1.8.0 ARP key must NOT be retired'
    Assert-True (Test-Path -LiteralPath (Join-Path $oldApp 'unins000.exe')) 'Separate-{app} 1.8.0 unins000.exe must NOT be deleted'

    # Scenario H: Foreign/rook2 GUID preflight (blocks selected host on repair/fresh, ignores unselected host)
    Write-Host '3H. Foreign/rook2 GUID preflight scoping...'
    $sbH = New-Sandbox -BaseTemp $TempRoot -Name 'scH'
    Set-TestRhinoHostReg -Sandbox $sbH -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbH -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    # Reassign Rhino 9 to rook2, repair Rhino 8 only -> MUST SUCCEED
    New-Item -Path "HKCU:\$($sbH.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbH.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Name 'FileName' -Value 'C:\rook2\RookNative.rhp'
    $resH1 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino8,mcp', "/DIR=`"$($sbH.AppDir)`"") -EnvVars (New-SandboxEnv $sbH)
    Assert-True ($resH1.ExitCode -eq 0) "Scenario H1 (R9 rook2 with R8 selected) should pass; got $($resH1.ExitCode)"
    # Now reassign Rhino 8 to rook2 and run ordinary R8 repair -> MUST FAIL before mutation
    Set-ItemProperty -Path "HKCU:\$($sbH.HkcuRhinoRoot)\8.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn" -Name 'FileName' -Value 'C:\rook2\Rook.rhp'
    $resH2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino8', "/DIR=`"$($sbH.AppDir)`"") -EnvVars (New-SandboxEnv $sbH)
    Assert-True ($resH2.ExitCode -ne 0) 'Scenario H2 (R8 rook2 with R8 selected) must refuse before install'

    if ($CrossVolRoot) {
        # Scenario I: Cross-volume staging/destination (LocalAppData on system drive vs AppData on secondary fixed drive)
        Write-Host "3I. Cross-volume staging/destination ($tempDriveRoot vs $([IO.Path]::GetPathRoot($CrossVolRoot)))..."
        $sbI = New-Sandbox -BaseTemp $TempRoot -Name 'scI' -OverrideAppData (Join-Path $CrossVolRoot 'AppData')
        Set-TestRhinoHostReg -Sandbox $sbI -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
        Set-TestRhinoHostReg -Sandbox $sbI -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
        $resI = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbI.AppDir)`"") -EnvVars (New-SandboxEnv $sbI)
        Assert-True ($resI.ExitCode -eq 0) "Scenario I cross-volume failed: $($resI.ExitCode)"
        Assert-True (Test-Path -LiteralPath (Join-Path $sbI.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0\RookNative.rhp')) 'Scenario I cross-volume R9 missing'

        # Scenario I2: Cross-volume rollback restores prior Rhino 9 manifest.txt cleanly (same-volume backup on AppData)
        $sbI2 = New-Sandbox -BaseTemp $TempRoot -Name 'scI2' -OverrideAppData (Join-Path $CrossVolRoot 'AppDataI2')
        Set-TestRhinoHostReg -Sandbox $sbI2 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
        Set-TestRhinoHostReg -Sandbox $sbI2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
        New-FileWithContent (Join-Path $sbI2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt') "1.8.9`n"
        New-FileWithContent (Join-Path $sbI2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.8.9\RookNative.rhp') 'r9-189-crossvol'
        $resI2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbI2.AppDir)`"") -EnvVars (New-SandboxEnv $sbI2 @{ 'ROOK_TEST_FAULT' = 'fail-verify' })
        Assert-True ($resI2.ExitCode -eq 1) "Scenario I2 cross-volume rollback expected exit 1, got $($resI2.ExitCode)"
        Assert-True ((Get-Content -LiteralPath (Join-Path $sbI2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt') -Raw).Trim() -eq '1.8.9') 'Scenario I2 cross-volume rollback did not restore Rhino 9 manifest.txt'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbI2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0'))) 'Scenario I2 failed cross-volume R9 1.9.0 cleanup'
    } else {
        Write-Host '3I. Cross-volume staging/destination skipped (single fixed drive)...'
    }

    # Scenario J: Silent zero-host MCP-only + pluginsonly install & uninstall without Python
    Write-Host '3J. Silent zero-host MCP-only + pluginsonly without Python...'
    $sbJ = New-Sandbox -BaseTemp $TempRoot -Name 'scJ'
    $resJ = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=mcp', "/DIR=`"$($sbJ.AppDir)`"") -EnvVars (New-SandboxEnv $sbJ)
    Assert-True ($resJ.ExitCode -eq 0) "Scenario J zero-host MCP-only failed: $($resJ.ExitCode)"
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbJ.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'))) 'Scenario J wrote R8 unexpectedly'
    Assert-True (Test-Path -LiteralPath (Join-Path $sbJ.AppDir 'python_path.txt')) 'Scenario J mcp install missing python_path.txt'
    Set-TestRhinoHostReg -Sandbox $sbJ -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resJRep = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/TYPE=pluginsonly', "/DIR=`"$($sbJ.AppDir)`"") -EnvVars (New-SandboxEnv $sbJ @{ 'ROOK_TEST_SKIP_PYTHON' = '0' })
    Assert-True ($resJRep.ExitCode -eq 0) "Scenario J pluginsonly repair after mcp failed: $($resJRep.ExitCode)"
    Assert-True (Test-Path -LiteralPath (Join-Path $sbJ.AppDir 'python_path.txt')) 'Scenario J pluginsonly repair must preserve prior python_path.txt'

    $sbJ2 = New-Sandbox -BaseTemp $TempRoot -Name 'scJ2'
    Set-TestRhinoHostReg -Sandbox $sbJ2 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbJ2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resJ2Pre = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino9,ghmedia', "/DIR=`"$($sbJ2.AppDir)`"") -EnvVars (New-SandboxEnv $sbJ2 @{ 'ROOK_TEST_SKIP_PYTHON' = '0' })
    Assert-True ($resJ2Pre.ExitCode -eq 0) "Scenario J2Pre explicit plugins\rhino9 failed: $($resJ2Pre.ExitCode)"
    # Saved work must survive repair, uninstall and a fresh install under the same profile.
    $artifactId = [guid]::NewGuid().ToString('D')
    $artifactDir = Join-Path $sbJ2.AppData "Rook\artifacts\2026-12-12\$artifactId"
    $savedWork = @(
        (Join-Path $artifactDir 'video.mp4'),
        (Join-Path $artifactDir 'manifest.json'),
        (Join-Path $sbJ2.AppData 'Rook\video\job-ledger.jsonl'),
        (Join-Path $sbJ2.AppData 'Rook\image\job-ledger.jsonl'),
        (Join-Path $sbJ2.LocalAppData 'Rook\gh-media-cache.json'),
        (Join-Path $sbJ2.LocalAppData 'Rook\gh2\committed-executions.jsonl')
    )
    foreach ($path in $savedWork) {
        New-FileWithContent $path "$artifactId|$([IO.Path]::GetFileName($path))"
    }

    # Now repair with /TYPE=pluginsonly (install-ownership.json v2 already present -> retains R9 + installs R8 without Python)
    $pluginsOnlyArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/TYPE=pluginsonly', "/DIR=`"$($sbJ2.AppDir)`"")
    $resJ2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs $pluginsOnlyArgs -EnvVars (New-SandboxEnv $sbJ2 @{ 'ROOK_TEST_SKIP_PYTHON' = '0' })
    Assert-True ($resJ2.ExitCode -eq 0) "Scenario J2 pluginsonly failed: $($resJ2.ExitCode)"
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbJ2.AppDir 'python_path.txt'))) 'Scenario J2 pluginsonly must not write python_path.txt'
    $ownJ2 = Get-Content -LiteralPath (Join-Path $sbJ2.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownJ2.targets.rhino8.installed -and $ownJ2.targets.rhino9.installed -and $ownJ2.targets.ghmedia.installed) 'Scenario J2 pluginsonly repair mismatch'
    $uninsJ2 = Invoke-HarnessRun -ExePath (Join-Path $sbJ2.AppDir 'unins000.exe') -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -EnvVars (New-SandboxEnv $sbJ2 @{ 'ROOK_TEST_SKIP_PYTHON' = '0' })
    Assert-True ($uninsJ2.ExitCode -eq 0) 'Scenario J2 pluginsonly uninstall failed'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbJ2.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'))) 'Scenario J2 pluginsonly uninstall left R8 dir'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbJ2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0'))) 'Scenario J2 pluginsonly uninstall left R9 dir'

    $reinstall = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs $pluginsOnlyArgs -EnvVars (New-SandboxEnv $sbJ2 @{ 'ROOK_TEST_SKIP_PYTHON' = '0' })
    Assert-True ($reinstall.ExitCode -eq 0) "Scenario J2 reinstall failed: $($reinstall.ExitCode)"
    foreach ($path in $savedWork) {
        Assert-True ([IO.File]::ReadAllText($path) -ceq "$artifactId|$([IO.Path]::GetFileName($path))") "Scenario J2 changed saved work at $path"
    }

    # Scenario K: Bare /COMPONENTS=plugins expansion + declinedByUser + partial repair retention + Revit.exe scoping
    Write-Host '3K. Bare /COMPONENTS=plugins, declinedByUser, partial repair & Revit.exe scoping...'
    $sbK = New-Sandbox -BaseTemp $TempRoot -Name 'scK'
    Set-TestRhinoHostReg -Sandbox $sbK -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resK = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins', "/DIR=`"$($sbK.AppDir)`"") -EnvVars (New-SandboxEnv $sbK)
    Assert-True ($resK.ExitCode -eq 0) 'Scenario K bare /COMPONENTS=plugins failed'
    $ownK = Get-Content -LiteralPath (Join-Path $sbK.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ((-not $ownK.targets.rhino8.installed) -and $ownK.targets.rhino9.installed) 'Bare /COMPONENTS=plugins with only R9 detected should select only R9'

    $sbKR8 = New-Sandbox -BaseTemp $TempRoot -Name 'scKR8'
    Set-TestRhinoHostReg -Sandbox $sbKR8 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    $resKR8 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins', "/DIR=`"$($sbKR8.AppDir)`"") -EnvVars (New-SandboxEnv $sbKR8)
    Assert-True ($resKR8.ExitCode -eq 0) 'Scenario KR8 bare /COMPONENTS=plugins failed'
    $ownKR8 = Get-Content -LiteralPath (Join-Path $sbKR8.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownKR8.targets.rhino8.installed -and (-not $ownKR8.targets.rhino9.installed)) 'Bare /COMPONENTS=plugins with only R8 detected should select only R8'

    $sbKDual = New-Sandbox -BaseTemp $TempRoot -Name 'scKDual'
    Set-TestRhinoHostReg -Sandbox $sbKDual -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbKDual -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resKDual = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins', "/DIR=`"$($sbKDual.AppDir)`"") -EnvVars (New-SandboxEnv $sbKDual)
    Assert-True ($resKDual.ExitCode -eq 0) 'Scenario KDual bare /COMPONENTS=plugins failed'
    $ownKDual = Get-Content -LiteralPath (Join-Path $sbKDual.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownKDual.targets.rhino8.installed -and $ownKDual.targets.rhino9.installed) 'Bare /COMPONENTS=plugins with dual hosts should select both'

    # Repair adding Rhino 8 later? First install R8-only while R9 is installed -> marks R9 declinedByUser=true
    $sbK2 = New-Sandbox -BaseTemp $TempRoot -Name 'scK2'
    Set-TestRhinoHostReg -Sandbox $sbK2 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbK2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resK2a = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino8,mcp', "/DIR=`"$($sbK2.AppDir)`"") -EnvVars (New-SandboxEnv $sbK2)
    Assert-True ($resK2a.ExitCode -eq 0) 'Scenario K2a failed'
    $ownK2a = Get-Content -LiteralPath (Join-Path $sbK2.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownK2a.targets.rhino8.installed -and (-not $ownK2a.targets.rhino9.installed) -and $ownK2a.targets.rhino9.declinedByUser) 'Scenario K2a must record rhino9.declinedByUser=true'
    # Subsequent default repair (no /COMPONENTS) must keep R9 unchecked (declinedByUser) while retaining R8!
    $resK2b = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbK2.AppDir)`"") -EnvVars (New-SandboxEnv $sbK2)
    Assert-True ($resK2b.ExitCode -eq 0) 'Scenario K2b failed'
    $ownK2b = Get-Content -LiteralPath (Join-Path $sbK2.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownK2b.targets.rhino8.installed -and (-not $ownK2b.targets.rhino9.installed) -and $ownK2b.targets.rhino9.declinedByUser) 'Scenario K2b must honor rhino9.declinedByUser=true'
    # Partial MCP-only repair must retain rhino8 ownership on disk!
    $resK2c = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=mcp', "/DIR=`"$($sbK2.AppDir)`"") -EnvVars (New-SandboxEnv $sbK2)
    Assert-True ($resK2c.ExitCode -eq 0) 'Scenario K2c failed'
    $ownK2c = Get-Content -LiteralPath (Join-Path $sbK2.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownK2c.targets.rhino8.installed -and (-not $ownK2c.targets.rhino8.selected)) 'Scenario K2c partial repair must retain rhino8.installed=true with selected=false'

    # Revit.exe scoping: R9-only passes while Revit.exe running; R8 or ghmedia blocks!
    $sbK3 = New-Sandbox -BaseTemp $TempRoot -Name 'scK3'
    Set-TestRhinoHostReg -Sandbox $sbK3 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $resRevitR9 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino9', "/DIR=`"$($sbK3.AppDir)`"") -EnvVars (New-SandboxEnv $sbK3 @{ 'ROOK_TEST_RUNNING_PROCESSES' = 'Revit.exe' })
    Assert-True ($resRevitR9.ExitCode -eq 0) "Rhino 9-only should succeed while Revit.exe is running; got $($resRevitR9.ExitCode)"
    $resRevitR8 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino8', "/DIR=`"$($sbK3.AppDir)`"") -EnvVars (New-SandboxEnv $sbK3 @{ 'ROOK_TEST_RUNNING_PROCESSES' = 'Revit.exe' })
    Assert-True ($resRevitR8.ExitCode -ne 0) 'Rhino 8 install must block while Revit.exe is running'
    $resRevitGhM = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=ghmedia', "/DIR=`"$($sbK3.AppDir)`"") -EnvVars (New-SandboxEnv $sbK3 @{ 'ROOK_TEST_RUNNING_PROCESSES' = 'Revit.exe' })
    Assert-True ($resRevitGhM.ExitCode -ne 0) 'GhMedia install must block while Revit.exe is running'

    # Scenario L: Live Inno Exec(PythonExe, Args) CLI bridge (ROOK_TEST_SKIP_PYTHON='0')
    Write-Host '3L. Live Inno -> Python Exec CLI argument handoff...'
    $sbL = New-Sandbox -BaseTemp $TempRoot -Name 'scL'
    Set-TestRhinoHostReg -Sandbox $sbL -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbL -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $probeLog = Join-Path $TempRoot 'scL-python-probe.log'
    $resL = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbL.AppDir)`"") -EnvVars (New-SandboxEnv $sbL @{
        'ROOK_TEST_SKIP_PYTHON' = '0'
        'ROOK_TEST_PYTHON_PROBE_LOG' = $probeLog
    })
    if ($resL.ExitCode -ne 0) {
        $logTail = if (Test-Path $resL.LogPath) { (Get-Content $resL.LogPath -Tail 50) -join "`n" } else { '(no log)' }
        throw "Scenario L live Exec bridge failed with exit $($resL.ExitCode):`n$logTail"
    }
    Assert-True (Test-Path -LiteralPath $probeLog) 'Scenario L python probe log was not created'
    $probeLines = @(Get-Content -LiteralPath $probeLog)
    Assert-True ($probeLines.Count -eq 3) "Scenario L expected 3 Exec invocations (pre-swap + verify-only + post-commit prebuild), got $($probeLines.Count)"
    $preSwapLine = $probeLines[0]
    $verifyLine = $probeLines[1]
    $prebuildLine = $probeLines[2]
    foreach ($tok in @('post_install.py', '--tx-backup-id', '--skip-validation', '--prime-incoming-dir', '--rhino8-candidate-dir', '--rhino9-candidate-dir', '--rhino9-candidate-version', '1.9.0', '--ghmedia-candidate-dir', '--rhino8', '--rhino9', '--ghmedia', '--knowledge', '--claude', '--codex', '--antigravity')) {
        Assert-True ($preSwapLine.Contains($tok)) "Scenario L pre-swap args missing $tok"
    }
    foreach ($tok in @('post_install.py', '--verify-only', '--rhino8', '--rhino9', '--ghmedia', '--knowledge', '--check-chat-manifests', '--claude', '--codex', '--antigravity')) {
        Assert-True ($verifyLine.Contains($tok)) "Scenario L verify-only args missing $tok"
    }
    Assert-True (-not $verifyLine.Contains('.rook-stage')) 'Scenario L verify-only args must not reference .rook-stage'
    foreach ($tok in @('post_install.py', '--install-dir', '--runtime-root', '--prebuild-gh2-index')) {
        Assert-True ($prebuildLine.Contains($tok)) "Scenario L post-commit prebuild args missing $tok"
    }
    Assert-True (-not $prebuildLine.Contains('.rook-stage')) 'Scenario L post-commit prebuild args must not reference .rook-stage'

    # Scenario L2: Failed transaction rollback (fail-ownership after verify-only) must NOT invoke --prebuild-gh2-index
    $sbL2 = New-Sandbox -BaseTemp $TempRoot -Name 'scL2'
    Set-TestRhinoHostReg -Sandbox $sbL2 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbL2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $probeLogL2 = Join-Path $TempRoot 'scL2-python-probe.log'
    $resL2 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbL2.AppDir)`"") -EnvVars (New-SandboxEnv $sbL2 @{
        'ROOK_TEST_SKIP_PYTHON' = '0'
        'ROOK_TEST_FAULT' = 'fail-ownership'
        'ROOK_TEST_PYTHON_PROBE_LOG' = $probeLogL2
    })
    Assert-True ($resL2.ExitCode -eq 1) "Scenario L2 fail-ownership expected exit 1, got $($resL2.ExitCode)"
    Assert-True (Test-Path -LiteralPath $probeLogL2) 'Scenario L2 python probe log was not created'
    $probeLinesL2 = @(Get-Content -LiteralPath $probeLogL2)
    Assert-True ($probeLinesL2.Count -eq 2) "Scenario L2 rollback must only run pre-swap + verify-only (got $($probeLinesL2.Count))"
    Assert-True (-not (($probeLinesL2 -join "`n").Contains('--prebuild-gh2-index'))) 'Scenario L2 rollback must NOT run --prebuild-gh2-index'

    # Scenario M: Antigravity-only install + rollback (codex deselected)
    Write-Host '3M. Antigravity-only install + rollback leaves Codex untouched...'
    $sbM = New-Sandbox -BaseTemp $TempRoot -Name 'scM'
    $codexSkillSentinel = Join-Path $sbM.UserProfile '.codex\skills\design-grasshopper\SKILL.md'
    New-FileWithContent $codexSkillSentinel 'user-codex-skill'
    $resM = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbM.AppDir)`"") -EnvVars (New-SandboxEnv $sbM @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resM.ExitCode -ne 0) 'Scenario M expected non-zero exit on fail-postinstall rollback'
    Assert-True (-not (Test-Path (Join-Path $sbM.UserProfile '.gemini'))) 'Scenario M rollback must remove newly created .gemini directories'
    Assert-True (-not (Test-Path (Join-Path $sbM.AppDir '.agents\skills'))) 'Scenario M rollback must remove .agents\skills'
    Assert-True (-not (Test-Path (Join-Path $sbM.LocalAppData 'Rook\AGENTS.md'))) 'Scenario M rollback must remove AGENTS.md when absent prior'
    Assert-True ((Get-Content -LiteralPath $codexSkillSentinel -Raw) -eq 'user-codex-skill') 'Scenario M must not touch Codex skills when codex is deselected'

    # Scenario N: Unmanaged plugins\rook (missing .rook-managed.json) preserved across install and rollback
    Write-Host '3N. Unmanaged Antigravity plugin preserved untouched...'
    $sbN = New-Sandbox -BaseTemp $TempRoot -Name 'scN'
    $unmanagedManifest = Join-Path $sbN.UserProfile '.gemini\config\plugins\rook\plugin.json'
    New-FileWithContent $unmanagedManifest '{"name":"rook","version":"0.0.1-user"}'
    $resN = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbN.AppDir)`"") -EnvVars (New-SandboxEnv $sbN @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resN.ExitCode -ne 0) 'Scenario N expected non-zero exit on fail-postinstall rollback'
    Assert-True (Test-Path -LiteralPath $unmanagedManifest) 'Scenario N must preserve unmanaged plugin.json across rollback'
    Assert-True ((Get-Content -LiteralPath $unmanagedManifest -Raw) -eq '{"name":"rook","version":"0.0.1-user"}') 'Scenario N unmanaged plugin.json content altered'

    # Scenario O: Checked snapshot preflight failure aborts before InstallStarted without wiping venv
    Write-Host '3O. Checked preflight snapshot failure aborts cleanly before InstallStarted...'
    $sbO = New-Sandbox -BaseTemp $TempRoot -Name 'scO'
    $priorVenvPy = Join-Path $sbO.LocalAppData 'Rook\venv\Scripts\python.exe'
    $priorClaude = Join-Path $sbO.UserProfile '.claude.json'
    $priorCodex = Join-Path $sbO.UserProfile '.codex\config.toml'
    New-FileWithContent $priorVenvPy 'prior-venv'
    New-FileWithContent $priorClaude '{"mcpServers":{"rook":{"command":"prior"}}}'
    New-FileWithContent $priorCodex '[mcp_servers.rook]'
    $resO = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,claude,codex"', "/DIR=`"$($sbO.AppDir)`"") -EnvVars (New-SandboxEnv $sbO @{
        'ROOK_TEST_FAULT' = 'fail-snapshot'
    })
    Assert-True ($resO.ExitCode -ne 0) 'Scenario O expected non-zero exit on fail-snapshot preflight'
    Assert-True ((Get-Content -LiteralPath $priorVenvPy -Raw) -eq 'prior-venv') 'Scenario O preflight abort must preserve existing venv'
    Assert-True ((Get-Content -LiteralPath $priorClaude -Raw) -eq '{"mcpServers":{"rook":{"command":"prior"}}}') 'Scenario O preflight abort must preserve .claude.json'
    $leftoverScratch = @(Get-ChildItem -LiteralPath $sbO.UserProfile -Filter '.rook-tx-backup-*' -Force -ErrorAction SilentlyContinue)
    Assert-True ($leftoverScratch.Count -eq 0) 'Scenario O preflight abort must clean up scratch snapshot files'

    # Scenario P: Early custody abort (locked app file) preserves pre-existing python runtime and managed plugins\rook
    Write-Host '3P. Early move abort preserves pre-existing python runtime and managed plugins\rook...'
    $sbP = New-Sandbox -BaseTemp $TempRoot -Name 'scP'
    $priorPyExe = Join-Path $sbP.LocalAppData 'Rook\python\cpython-3.11.9\python.exe'
    $priorAgMarker = Join-Path $sbP.UserProfile '.gemini\config\plugins\rook\.rook-managed.json'
    $priorAgManifest = Join-Path $sbP.UserProfile '.gemini\config\plugins\rook\plugin.json'
    $lockedAppFile = Join-Path $sbP.AppDir 'post_install.py'
    New-FileWithContent $priorPyExe 'prior-python-bytes'
    New-FileWithContent $priorAgMarker '{"schema_version":1}'
    New-FileWithContent $priorAgManifest '{"name":"rook","version":"prior"}'
    New-FileWithContent $lockedAppFile 'locked'
    $lockHandle = [IO.File]::Open($lockedAppFile, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $resP = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbP.AppDir)`"") -EnvVars (New-SandboxEnv $sbP)
    } finally {
        $lockHandle.Dispose()
    }
    Assert-True ($resP.ExitCode -ne 0) 'Scenario P expected non-zero exit when app file backup move fails'
    Assert-True ((Get-Content -LiteralPath $priorPyExe -Raw) -eq 'prior-python-bytes') 'Scenario P abort before python custody must preserve pre-existing python runtime'
    Assert-True ((Get-Content -LiteralPath $priorAgManifest -Raw) -eq '{"name":"rook","version":"prior"}') 'Scenario P abort before plugin custody must preserve pre-existing managed plugin'

    # Scenario Q: Codex-only rollback does not clobber external Antigravity config
    Write-Host '3Q. Codex-only rollback leaves unselected Antigravity config untouched...'
    $sbQ = New-Sandbox -BaseTemp $TempRoot -Name 'scQ'
    $unselectedAg = Join-Path $sbQ.UserProfile '.gemini\config\mcp_config.json'
    New-FileWithContent $unselectedAg '{"mcpServers":{"user":"v2"}}'
    $resQ = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,codex"', "/DIR=`"$($sbQ.AppDir)`"") -EnvVars (New-SandboxEnv $sbQ @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resQ.ExitCode -ne 0) 'Scenario Q expected non-zero exit on fail-postinstall'
    Assert-True ((Get-Content -LiteralPath $unselectedAg -Raw) -eq '{"mcpServers":{"user":"v2"}}') 'Scenario Q must not overwrite unselected client config'

    # Scenario R: Antigravity-only rollback restores retired Codex skill removed during post-install
    Write-Host '3R. Antigravity-only rollback restores retired Codex skill design-road...'
    $sbR = New-Sandbox -BaseTemp $TempRoot -Name 'scR'
    $retiredRoadSkill = Join-Path $sbR.UserProfile '.codex\skills\design-road\SKILL.md'
    New-FileWithContent $retiredRoadSkill 'prior-retired-road-skill'
    $resR = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbR.AppDir)`"") -EnvVars (New-SandboxEnv $sbR @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resR.ExitCode -ne 0) 'Scenario R expected non-zero exit on fail-postinstall rollback'
    Assert-True ((Get-Content -LiteralPath $retiredRoadSkill -Raw) -eq 'prior-retired-road-skill') 'Scenario R rollback must restore retired Codex skill even when Codex was deselected'

    # Scenario S: Retired Codex skill junction preserved on rollback + Claude Desktop .json.bak preserved
    Write-Host '3S. NTFS junction skill rollback & Claude Desktop .json.bak restoration...'
    $sbS = New-Sandbox -BaseTemp $TempRoot -Name 'scS'
    $junctionTarget = Join-Path $TempRoot 'scS-junction-target'
    New-FileWithContent (Join-Path $junctionTarget 'keep.txt') 'target-intact'
    $codexRootS = Join-Path $sbS.UserProfile '.codex\skills'
    New-Item -ItemType Directory -Path $codexRootS -Force | Out-Null
    $roadJunction = Join-Path $codexRootS 'design-road'
    cmd /c "mklink /J `"$roadJunction`" `"$junctionTarget`"" | Out-Null
    Assert-True ((Get-Item -LiteralPath $roadJunction -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) 'Scenario S setup failed to create NTFS junction'
    $desktopCfgS = Join-Path $sbS.AppData 'Claude\claude_desktop_config.json'
    $desktopBakS = Join-Path $sbS.AppData 'Claude\claude_desktop_config.json.bak'
    New-FileWithContent $desktopCfgS '{"mcpServers":{"rook":{"command":"prior-desktop"}}}'
    New-FileWithContent $desktopBakS '{"mcpServers":{"rook":{"command":"prior-desktop-bak"}}}'
    $resS = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,claude"', "/DIR=`"$($sbS.AppDir)`"") -EnvVars (New-SandboxEnv $sbS @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resS.ExitCode -ne 0) 'Scenario S expected non-zero exit on fail-postinstall rollback'
    $restoredItem = Get-Item -LiteralPath $roadJunction -Force
    Assert-True ($restoredItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) 'Scenario S rollback must restore design-road as an NTFS junction'
    Assert-True ((Get-Content -LiteralPath (Join-Path $junctionTarget 'keep.txt') -Raw) -eq 'target-intact') 'Scenario S junction target contents must stay untouched'
    Assert-True ((Get-Content -LiteralPath $desktopCfgS -Raw) -eq '{"mcpServers":{"rook":{"command":"prior-desktop"}}}') 'Scenario S rollback must restore claude_desktop_config.json'
    Assert-True ((Get-Content -LiteralPath $desktopBakS -Raw) -eq '{"mcpServers":{"rook":{"command":"prior-desktop-bak"}}}') 'Scenario S rollback must restore pre-existing claude_desktop_config.json.bak'

    # Scenario T: Rollback keeps suppressed Antigravity plugin mcp_config.json removed when suppression flag is set
    Write-Host '3T. Rollback keeps suppressed Antigravity plugin mcp_config.json removed...'
    $sbT = New-Sandbox -BaseTemp $TempRoot -Name 'scT'
    $agPluginDirT = Join-Path $sbT.UserProfile '.gemini\config\plugins\rook'
    New-FileWithContent (Join-Path $agPluginDirT '.rook-managed.json') '{"schema_version":1,"managed_by":"rook-installer"}'
    New-FileWithContent (Join-Path $agPluginDirT 'plugin.json') '{"name":"rook","version":"prior-ag"}'
    New-FileWithContent (Join-Path $agPluginDirT 'mcp_config.json') '{"mcpServers":{"rook":{"command":"stale-write"}}}'
    New-FileWithContent (Join-Path $sbT.UserProfile '.gemini\config\mcp_config.json') '{"mcpServers":{"rook":{"command":"custom"}}}'
    $resT = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbT.AppDir)`"") -EnvVars (New-SandboxEnv $sbT @{
        'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
        'ROOK_TEST_SIMULATE_AG_SUPPRESSION' = '1'
        'ROOK_TEST_FAULT' = 'fail-postinstall'
    })
    Assert-True ($resT.ExitCode -ne 0) 'Scenario T expected non-zero exit on fail-postinstall rollback'
    Assert-True ((Get-Content -LiteralPath (Join-Path $agPluginDirT 'plugin.json') -Raw) -eq '{"name":"rook","version":"prior-ag"}') 'Scenario T rollback must restore prior plugin.json'
    Assert-True (-not (Test-Path (Join-Path $agPluginDirT 'mcp_config.json'))) 'Scenario T rollback must keep suppressed plugin mcp_config.json removed'
    Assert-True (-not (Test-Path (Join-Path $sbT.LocalAppData 'Rook\logs\ag_mcp_suppressed.flag'))) 'Scenario T rollback must clean up ag_mcp_suppressed.flag'

    # Scenario V: The user's own files in a Rook-managed Antigravity plugin survive an upgrade and a rolled-back upgrade
    Write-Host '3V. User files in the managed Antigravity plugin survive upgrade and rollback...'
    foreach ($fault in @('', 'fail-postinstall')) {
        $label = if ($fault) { 'Scenario V rollback' } else { 'Scenario V upgrade' }
        $sbV = New-Sandbox -BaseTemp $TempRoot -Name $(if ($fault) { 'scVr' } else { 'scVu' })
        $agV = Join-Path $sbV.UserProfile '.gemini\config\plugins\rook'
        New-FileWithContent (Join-Path $agV '.rook-managed.json') '{"schema_version":1,"managed_by":"rook-installer"}'
        New-FileWithContent (Join-Path $agV 'plugin.json') '{"name":"rook","version":"prior-ag"}'
        New-FileWithContent (Join-Path $agV 'mcp_config.json') '{"mcpServers":{"rook":{"command":"prior"}}}'
        New-FileWithContent (Join-Path $agV 'skills\design-grasshopper\SKILL.md') 'prior-ag-skill'
        $mineV = @('notes.txt', 'skills\my-skill\SKILL.md', 'skills\design-grasshopper\my-notes.txt')
        foreach ($rel in $mineV) { New-FileWithContent (Join-Path $agV $rel) "mine:$rel" }
        # A linked folder must stay a link, and what it points to must stay untouched.
        $linkTargetV = Join-Path $sbV.Root 'my-linked-files'
        New-FileWithContent (Join-Path $linkTargetV 'keep.txt') 'target-intact'
        $linksV = @('skills\my-linked-skill', 'skills\design-grasshopper\my-link')
        foreach ($rel in $linksV) { cmd /c "mklink /J `"$(Join-Path $agV $rel)`" `"$linkTargetV`"" | Out-Null }

        # Setup has no business reading the user's files, so one that is locked must not matter.
        $lockV = [IO.File]::Open((Join-Path $agV 'skills\design-grasshopper\my-notes.txt'), [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        try {
            $resV = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS="mcp,antigravity"', "/DIR=`"$($sbV.AppDir)`"") -EnvVars (New-SandboxEnv $sbV @{
                'ROOK_TEST_SIMULATE_STATE_MUTATION' = '1'
                'ROOK_TEST_FAULT' = $fault
            })
        } finally {
            $lockV.Dispose()
        }
        Assert-True (($resV.ExitCode -ne 0) -eq [bool]$fault) "$label unexpected exit code $($resV.ExitCode)"
        foreach ($rel in $mineV) {
            $pathV = Join-Path $agV $rel
            Assert-True ((Test-Path -LiteralPath $pathV) -and ((Get-Content -LiteralPath $pathV -Raw) -eq "mine:$rel")) "$label must keep the user's $rel"
        }
        foreach ($rel in $linksV) {
            $itemV = Get-Item -LiteralPath (Join-Path $agV $rel) -Force -ErrorAction SilentlyContinue
            Assert-True ($itemV -and $itemV.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) "$label must keep the link $rel"
        }
        Assert-True ((Get-Content -LiteralPath (Join-Path $linkTargetV 'keep.txt') -Raw) -eq 'target-intact') "$label must not touch linked files"

        $expectedV = if ($fault) { @('prior-ag', 'prior', 'prior-ag-skill') } else { @('9.9.9-sim', 'new', 'new-ag-skill') }
        Assert-True ((Get-Content -LiteralPath (Join-Path $agV 'plugin.json') -Raw).Contains("`"version`":`"$($expectedV[0])`"")) "$label left the wrong plugin.json"
        Assert-True ((Get-Content -LiteralPath (Join-Path $agV 'mcp_config.json') -Raw).Contains("`"command`":`"$($expectedV[1])`"")) "$label left the wrong mcp_config.json"
        Assert-True ((Get-Content -LiteralPath (Join-Path $agV 'skills\design-grasshopper\SKILL.md') -Raw).Trim() -eq $expectedV[2]) "$label left the wrong Rook skill"
        Assert-True ((Test-Path -LiteralPath (Join-Path $agV 'skills\new-step5b-skill')) -eq (-not $fault)) "$label must add the new Rook skill only when it succeeds"
        $leftV = @(Get-ChildItem -LiteralPath (Split-Path -Parent $agV) -Recurse -Force | Where-Object { $_.Name -like '*rook-tx-backup*' -or $_.Name -like '*rook-rollback-tmp*' })
        Assert-True ($leftV.Count -eq 0) "$label left backup files behind: $($leftV.FullName -join ', ')"
    }

    # Scenario U: Rhino 9 takeover of migrated R8 / legacy R9 Rook registrations + foreign boundary rejections
    Write-Host '3U. Rhino 9 takeover of migrated R8 / legacy R9 Rook paths & foreign boundaries...'
    # U1: Rhino 8 Rook install + Rhino 9 migrated R8 registry entries (packages\9.0\Rook absent)
    $sbU1 = New-Sandbox -BaseTemp $TempRoot -Name 'scU1'
    Set-TestRhinoHostReg -Sandbox $sbU1 -RegVer '8.0' -PathVal (Join-Path $StubsDir 'r8\System\')
    Set-TestRhinoHostReg -Sandbox $sbU1 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    Seed-Legacy180Install -Sandbox $sbU1 -WithPriorPrime $true
    $r8NatPathU1 = Join-Path $sbU1.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\RookNative.rhp'
    $r8CompPathU1 = Join-Path $sbU1.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\net8.0\Rook.rhp'
    New-Item -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Name 'FileName' -Value $r8NatPathU1
    New-Item -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn" -Name 'FileName' -Value $r8CompPathU1
    Set-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B" -Name 'RuiFile' -Value 'C:\old\8.0\Plug-ins\RookNative\net8.0\Rook.rui'
    $resU1 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', "/DIR=`"$($sbU1.AppDir)`"") -EnvVars (New-SandboxEnv $sbU1)
    if ($resU1.ExitCode -ne 0) {
        $logTail = if (Test-Path $resU1.LogPath) { (Get-Content $resU1.LogPath -Tail 50) -join "`n" } else { '(no log)' }
        throw "Scenario U1 failed with exit $($resU1.ExitCode):`n$logTail"
    }
    $ownU1 = Get-Content -LiteralPath (Join-Path $sbU1.AppDir 'install-ownership.json') -Raw | ConvertFrom-Json
    Assert-True ($ownU1.targets.rhino8.installed -and $ownU1.targets.rhino9.installed) 'Scenario U1 must install both rhino8 and rhino9'
    $expectedR9NatU1 = Join-Path $sbU1.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0\RookNative.rhp'
    $expectedR9CompU1 = Join-Path $sbU1.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0\net8.0\Rook.rhp'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn").FileName -eq $expectedR9NatU1) 'Scenario U1 R9 native FileName mismatch'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn").FileName -eq $expectedR9CompU1) 'Scenario U1 R9 companion FileName mismatch'
    Assert-True ($null -eq (Get-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B" -Name 'RuiFile' -ErrorAction SilentlyContinue)) 'Scenario U1 must delete obsolete R9 RuiFile'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU1.HkcuRhinoRoot)\8.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn").FileName -eq $r8NatPathU1) 'Scenario U1 R8 native FileName mismatch'

    # U2: Legacy 9.0\Plug-ins\RookNative takeover + rollback preservation
    $sbU2 = New-Sandbox -BaseTemp $TempRoot -Name 'scU2'
    Set-TestRhinoHostReg -Sandbox $sbU2 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    $legacyR9NatU2 = Join-Path $sbU2.AppData 'McNeel\Rhinoceros\9.0\Plug-ins\RookNative\RookNative.rhp'
    $legacyR9CompU2 = Join-Path $sbU2.AppData 'McNeel\Rhinoceros\9.0\Plug-ins\RookNative\net8.0\Rook.rhp'
    New-Item -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Name 'FileName' -Value $legacyR9NatU2
    New-Item -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn" -Force | Out-Null
    Set-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn" -Name 'FileName' -Value $legacyR9CompU2
    Set-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B" -Name 'RuiFile' -Value 'C:\old\8.0\Plug-ins\RookNative\net8.0\Rook.rui'
    $resU2Fail = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino9', "/DIR=`"$($sbU2.AppDir)`"") -EnvVars (New-SandboxEnv $sbU2 @{ 'ROOK_TEST_FAULT' = 'fail-verify' })
    Assert-True ($resU2Fail.ExitCode -eq 1) "Scenario U2 fail-verify expected exit 1, got $($resU2Fail.ExitCode)"
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn").FileName -eq $legacyR9NatU2) 'Scenario U2 rollback did not preserve legacy R9 native FileName'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn").FileName -eq $legacyR9CompU2) 'Scenario U2 rollback did not preserve legacy R9 companion FileName'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B" -Name 'RuiFile').RuiFile -eq 'C:\old\8.0\Plug-ins\RookNative\net8.0\Rook.rui') 'Scenario U2 rollback did not preserve prior R9 RuiFile'
    $resU2Ok = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino9', "/DIR=`"$($sbU2.AppDir)`"") -EnvVars (New-SandboxEnv $sbU2)
    Assert-True ($resU2Ok.ExitCode -eq 0) "Scenario U2 takeover install failed: $($resU2Ok.ExitCode)"
    $expectedR9NatU2 = Join-Path $sbU2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0\RookNative.rhp'
    $expectedR9CompU2 = Join-Path $sbU2.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.9.0\net8.0\Rook.rhp'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn").FileName -eq $expectedR9NatU2) 'Scenario U2 R9 native FileName not updated to packages\9.0\Rook\1.9.0'
    Assert-True ((Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B\PlugIn").FileName -eq $expectedR9CompU2) 'Scenario U2 R9 companion FileName not updated to packages\9.0\Rook\1.9.0'
    Assert-True ($null -eq (Get-ItemProperty -Path "HKCU:\$($sbU2.HkcuRhinoRoot)\9.0\Plug-Ins\B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B" -Name 'RuiFile' -ErrorAction SilentlyContinue)) 'Scenario U2 must delete obsolete R9 RuiFile'

    # U3: Negative boundary checks — foreign builds still blocked for Rhino 9
    $sbU3 = New-Sandbox -BaseTemp $TempRoot -Name 'scU3'
    Set-TestRhinoHostReg -Sandbox $sbU3 -RegVer '9.0' -PathVal (Join-Path $StubsDir 'r9\System\')
    New-Item -Path "HKCU:\$($sbU3.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Force | Out-Null
    foreach ($foreignPath in @(
        (Join-Path $sbU3.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative2\RookNative.rhp'),
        (Join-Path $sbU3.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\2.0.0-custom\RookNative.rhp'),
        (Join-Path $sbU3.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative\OtherPlugin.rhp')
    )) {
        Set-ItemProperty -Path "HKCU:\$($sbU3.HkcuRhinoRoot)\9.0\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906\PlugIn" -Name 'FileName' -Value $foreignPath
        $resU3 = Invoke-HarnessRun -ExePath $HarnessExe -SetupArgs @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/COMPONENTS=plugins\rhino9', "/DIR=`"$($sbU3.AppDir)`"") -EnvVars (New-SandboxEnv $sbU3)
        Assert-True ($resU3.ExitCode -ne 0) "Scenario U3 must block foreign Rhino 9 path: $foreignPath"
    }

    Write-Host 'All Step 5B installer transaction tests passed.'
}
finally {
    Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    if ($CrossVolRoot) {
        Remove-Item -LiteralPath $CrossVolRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -Path 'HKCU:\Software\RookInstallerTest' -Recurse -Force -ErrorAction SilentlyContinue
}
