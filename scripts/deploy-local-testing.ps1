# deploy-local-testing.ps1
#
# Fast local deploy for testing the installed Rook runtime without compiling a
# full installer. This updates the per-user Rhino plugin folder and the bundled
# AppData Rook runtime, while preserving mutable runtime data and local secrets.

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$VCToolsVersion = '14.44.35207',

    [string]$RevitInstallDir = '',
    [string]$RevitNet8InstallDir = '',

    [switch]$NativeOnly,
    [switch]$ManagedOnly,
    [switch]$PayloadOnly,
    [switch]$AllowRunning,
    [switch]$SkipBuild,
    [switch]$SkipChirpInstall,
    [switch]$UseRepoVenv,
    [string]$DevPythonRuntime = '',
    [string]$PrimeRuntimePayload = '',
    [string]$PythonBuildRoot = '',
    [ValidateSet('Auto', 'All', '8', '9')]
    [string]$RhinoTarget = 'Auto',
    [string]$Rhino9PackageVersion = '',
    [switch]$SkipGhMedia,
    [switch]$LiveSmoke,
    [switch]$ManifestSmokeOnly
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $PSCommandPath
$RepoRoot = Split-Path -Parent $ScriptDir

function Resolve-ChirpSourceRoot {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $directSibling = Join-Path (Split-Path -Parent $RepoRoot) 'Chirp'
    if (Test-Path (Join-Path $directSibling 'pyproject.toml')) {
        return $directSibling
    }

    try {
        $commonDir = ((& git -C $RepoRoot rev-parse --git-common-dir 2>$null) -join '').Trim()
        if ($LASTEXITCODE -eq 0 -and $commonDir) {
            if (-not [System.IO.Path]::IsPathRooted($commonDir)) {
                $commonDir = Join-Path $RepoRoot $commonDir
            }
            $resolvedCommon = (Resolve-Path $commonDir).Path
            $commonLeaf = Split-Path -Leaf $resolvedCommon
            $canonicalRepoRoot = if ($commonLeaf -eq '.git') {
                Split-Path -Parent $resolvedCommon
            } else {
                Split-Path -Parent $resolvedCommon
            }
            $gitSibling = Join-Path (Split-Path -Parent $canonicalRepoRoot) 'Chirp'
            if (Test-Path (Join-Path $gitSibling 'pyproject.toml')) {
                return $gitSibling
            }
        }
    } catch { }

    return $directSibling
}

$AppDataRoot = if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_APPDATA_OVERRIDE)) {
    $env:ROOK_DEPLOY_APPDATA_OVERRIDE
} else {
    [Environment]::GetFolderPath('ApplicationData')
}
$LocalAppDataRoot = if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_LOCALAPPDATA_OVERRIDE)) {
    $env:ROOK_DEPLOY_LOCALAPPDATA_OVERRIDE
} else {
    [Environment]::GetFolderPath('LocalApplicationData')
}
$UserHomeRoot = if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_USERPROFILE_OVERRIDE)) {
    $env:ROOK_DEPLOY_USERPROFILE_OVERRIDE
} else {
    $HOME
}
$RookRegistryRoot = if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_REGISTRY_ROOT)) {
    $env:ROOK_DEPLOY_REGISTRY_ROOT
} else {
    'HKCU:\Software\McNeel\Rhinoceros'
}

$ChirpSourceRoot = Resolve-ChirpSourceRoot -RepoRoot $RepoRoot
$InstallRoot = Join-Path $LocalAppDataRoot 'Rook\app'
$RuntimeRoot = Join-Path $LocalAppDataRoot 'Rook'
$DataRoot = Join-Path $RuntimeRoot 'data'
$LogsRoot = Join-Path $RuntimeRoot 'logs'
$VenvPython = Join-Path $RuntimeRoot 'venv\Scripts\python.exe'
$PluginDir = Join-Path $AppDataRoot 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
$Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
$GhMediaDir = Join-Path $AppDataRoot 'Grasshopper\Libraries\Rook.GhMedia'
$ChirpInstallRoot = Join-Path $InstallRoot 'chirp'
$ManagedCompanionRuntimes = @('net8.0', 'net7.0', 'net48')
$OcctRuntimeDlls = @(
    'TKernel.dll',
    'TKMath.dll',
    'TKG2d.dll',
    'TKG3d.dll',
    'TKGeomBase.dll',
    'TKGeomAlgo.dll',
    'TKBRep.dll',
    'TKTopAlgo.dll',
    'TKPrim.dll',
    'TKBO.dll',
    'TKShHealing.dll'
)

function Write-Step {
    param([string]$Message)
    Write-Host ""
    Write-Host "== $Message =="
}

function Get-RunningRhinoProcesses {
    return Get-Process | Where-Object { $_.ProcessName -match '^(Rhino|Rhinoceros)$' }
}

function Get-RunningAutoCadProcesses {
    return Get-Process -Name 'acad' -ErrorAction SilentlyContinue
}

function Get-RunningRevitProcesses {
    return Get-Process -Name 'Revit' -ErrorAction SilentlyContinue
}

function Assert-NoRunningAutoCad {
    $acad = Get-RunningAutoCadProcesses
    if ($acad) {
        $acad | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        throw "Refusing plugin deploy while AutoCAD (acad.exe) is running. Close AutoCAD first."
    }
}

function Assert-NoRunningRevit {
    $revit = Get-RunningRevitProcesses
    if ($revit) {
        $revit | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        throw "Refusing plugin deploy while Revit (Revit.exe) is running. Close Revit first."
    }
}

function Get-RookDefaultPackageVersion {
    $rookCsproj = Join-Path $RepoRoot 'src\Rook\Rook.csproj'
    if (Test-Path -LiteralPath $rookCsproj -PathType Leaf) {
        $raw = Get-Content -LiteralPath $rookCsproj -Raw -Encoding UTF8
        if ($raw -match '<Version>([^<]+)</Version>') {
            return $Matches[1].Trim()
        }
    }
    return '1.8.0'
}

function Assert-ValidRhino9PackageVersion {
    param(
        [Parameter(Mandatory = $true)][string]$Version,
        [string]$ContainerRoot = $Rhino9PkgBase
    )

    if ([string]::IsNullOrEmpty($Version) -or $Version.EndsWith('.') -or $Version.EndsWith(' ')) {
        throw "Invalid Rhino 9 package version '$Version': empty or trailing dot/space is disallowed."
    }
    if ($Version -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
        throw "Invalid Rhino 9 package version '$Version': disallowed characters or length."
    }
    $low = $Version.ToLowerInvariant()
    $head = ($low -split '\.', 2)[0]
    $reserved = @('con', 'prn', 'aux', 'nul', 'com1', 'com2', 'com3', 'com4', 'com5', 'com6', 'com7', 'com8', 'com9', 'lpt1', 'lpt2', 'lpt3', 'lpt4', 'lpt5', 'lpt6', 'lpt7', 'lpt8', 'lpt9')
    if (@('manifest', 'manifest.txt', 'manifest.yml') -contains $low -or $reserved -contains $head) {
        throw "Invalid Rhino 9 package version '$Version': reserved filename."
    }

    $baseFull = [System.IO.Path]::GetFullPath($ContainerRoot).TrimEnd('\', '/')
    $targetFull = [System.IO.Path]::GetFullPath((Join-Path $baseFull $Version)).TrimEnd('\', '/')
    $parentFull = [System.IO.Path]::GetFullPath((Split-Path -Parent $targetFull)).TrimEnd('\', '/')
    if (-not [string]::Equals($parentFull, $baseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Invalid Rhino 9 package version '$Version': escapes container root '$baseFull'."
    }
    return $Version
}

function Get-ExeFileVersionMajor {
    param([Parameter(Mandatory = $true)][string]$ExePath)
    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) { return $null }
    try {
        return [int][System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath).FileMajorPart
    } catch {
        return $null
    }
}

function Get-InstalledRhinoHosts {
    param(
        [scriptblock]$RegistryInstallReader = $null,
        [scriptblock]$ExeMajorReader = $null,
        [scriptblock]$PathExistsChecker = $null,
        [string]$ProgramFilesRoot = ''
    )

    $pf = if (-not [string]::IsNullOrWhiteSpace($ProgramFilesRoot)) {
        $ProgramFilesRoot
    } elseif (-not [string]::IsNullOrWhiteSpace($env:ProgramW6432)) {
        $env:ProgramW6432
    } elseif (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $env:ProgramFiles
    } else {
        'C:\Program Files'
    }

    $hosts = [ordered]@{}
    foreach ($spec in @(
        @{ Key = '8'; RegVersion = '8.0'; ExpectedMajor = 8 },
        @{ Key = '9'; RegVersion = '9.0'; ExpectedMajor = 9 }
    )) {
        $regVals = if ($RegistryInstallReader) {
            & $RegistryInstallReader $spec.RegVersion
        } else {
            $baseKey = $null
            $subKey = $null
            try {
                $baseKey = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
                    [Microsoft.Win32.RegistryHive]::LocalMachine,
                    [Microsoft.Win32.RegistryView]::Registry64)
                $subKey = $baseKey.OpenSubKey("SOFTWARE\McNeel\Rhinoceros\$($spec.RegVersion)\Install")
                if ($null -eq $subKey) {
                    $null
                } else {
                    @{
                        Path = [string]$subKey.GetValue('Path', '')
                        InstallPath = [string]$subKey.GetValue('InstallPath', '')
                    }
                }
            } finally {
                if ($subKey) { $subKey.Dispose() }
                if ($baseKey) { $baseKey.Dispose() }
            }
        }
        if ($null -eq $regVals) { continue }

        $candidates = New-Object System.Collections.Generic.List[string]
        $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        $pVal = ([string]$regVals['Path']).Trim().TrimEnd('\', '/')
        if (-not [string]::IsNullOrWhiteSpace($pVal)) {
            $c1 = Join-Path $pVal 'Rhino.exe'
            if ($seen.Add($c1)) { $candidates.Add($c1) }
        }
        $ipVal = ([string]$regVals['InstallPath']).Trim().TrimEnd('\', '/')
        if (-not [string]::IsNullOrWhiteSpace($ipVal)) {
            $c2 = Join-Path (Join-Path $ipVal 'System') 'Rhino.exe'
            if ($seen.Add($c2)) { $candidates.Add($c2) }
        }
        $c3 = Join-Path (Join-Path (Join-Path $pf "Rhino $($spec.ExpectedMajor)") 'System') 'Rhino.exe'
        if ($seen.Add($c3)) { $candidates.Add($c3) }

        foreach ($cand in $candidates) {
            $exists = if ($PathExistsChecker) { & $PathExistsChecker $cand } else { Test-Path -LiteralPath $cand -PathType Leaf }
            if (-not $exists) { continue }
            $major = if ($ExeMajorReader) { & $ExeMajorReader $cand } else { Get-ExeFileVersionMajor -ExePath $cand }
            if ($major -eq $spec.ExpectedMajor) {
                $sysDir = Split-Path -Parent $cand
                $instRoot = Split-Path -Parent $sysDir
                $hosts[$spec.Key] = [pscustomobject]@{
                    Major = $spec.ExpectedMajor
                    RegVersion = $spec.RegVersion
                    ExePath = $cand
                    SystemDir = $sysDir
                    InstallRoot = $instRoot
                }
                break
            }
        }
    }
    return $hosts
}

function Resolve-TargetRhinoHosts {
    param(
        [hashtable]$DetectedHosts,
        [string]$RequestedTarget = $RhinoTarget,
        [switch]$IsPayloadOnly
    )

    $targets = @()
    if ($IsPayloadOnly) {
        switch ($RequestedTarget) {
            '8' { $targets = @('8') }
            '9' { $targets = @('9') }
            default {
                if (Test-Path -LiteralPath $PluginDir -PathType Container) {
                    $targets += '8'
                }
                if (Test-Path -LiteralPath (Join-Path $Rhino9PkgBase 'manifest.txt') -PathType Leaf) {
                    $targets += '9'
                }
                if ($targets.Count -eq 0) {
                    foreach ($k in @('8', '9')) {
                        if ($DetectedHosts.Contains($k)) { $targets += $k }
                    }
                }
                if ($targets.Count -eq 0) {
                    $targets = @('8')
                }
            }
        }
        return $targets
    }

    switch ($RequestedTarget) {
        'Auto' {
            foreach ($k in @('8', '9')) {
                if ($DetectedHosts.Contains($k)) { $targets += $k }
            }
            if ($targets.Count -eq 0) {
                throw "No Rhino 8 or Rhino 9 installation detected via 64-bit HKLM + FileVersion check."
            }
        }
        'All' {
            foreach ($k in @('8', '9')) {
                if ($DetectedHosts.Contains($k)) { $targets += $k }
            }
            if ($targets.Count -eq 0) {
                throw "No Rhino 8 or Rhino 9 installation detected for -RhinoTarget All."
            }
            if ($targets.Count -lt 2) {
                Write-Warning "Only Rhino $($targets -join ', ') detected on this machine; skipping missing host for -RhinoTarget All."
            }
        }
        '8' {
            if (-not $DetectedHosts.Contains('8')) {
                throw "Rhino 8 was requested (-RhinoTarget 8) but was not detected via 64-bit HKLM + FileVersion check."
            }
            $targets = @('8')
        }
        '9' {
            if (-not $DetectedHosts.Contains('9')) {
                throw "Rhino 9 was requested (-RhinoTarget 9) but was not detected via 64-bit HKLM + FileVersion check."
            }
            $targets = @('9')
        }
    }
    return $targets
}

function Get-RunningRookMcpProcesses {
    return Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" |
        Where-Object { $_.CommandLine -match '(^|\s)-m\s+rook(\s|$)' }
}

function Assert-NoRunningRhino {
    $rhino = Get-RunningRhinoProcesses
    if ($rhino) {
        $rhino | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        throw "Refusing plugin deploy while Rhino is running. Close Rhino first."
    }
    Assert-NoRunningRevit
    Assert-NoRunningAutoCad
}

function Assert-DeployMode {
    if ($ManagedOnly -and ($NativeOnly -or $PayloadOnly -or $AllowRunning -or $LiveSmoke -or
        $UseRepoVenv -or $ManifestSmokeOnly -or $SkipChirpInstall -or $DevPythonRuntime -or
        $PrimeRuntimePayload -or $PythonBuildRoot -or $RevitInstallDir -or $RevitNet8InstallDir)) {
        throw "-ManagedOnly accepts only -Configuration, -SkipBuild, -RhinoTarget, and -Rhino9PackageVersion; it does not deploy other payloads or run live checks."
    }

    if ($NativeOnly -and $PayloadOnly) {
        throw "-NativeOnly cannot be combined with -PayloadOnly."
    }

    if ($NativeOnly -and $LiveSmoke) {
        throw "-LiveSmoke cannot be combined with -NativeOnly. Run live smoke after restarting Rhino with the deployed native plugin."
    }

    if ($AllowRunning -and -not $PayloadOnly) {
        throw "-AllowRunning is only permitted with -PayloadOnly. Full plugin deploy requires Rhino and rook MCP processes to be stopped."
    }

    if ($LiveSmoke -and -not ($PayloadOnly -and $AllowRunning)) {
        throw "-LiveSmoke requires -PayloadOnly -AllowRunning. Run the full deploy first, restart Rhino/Grasshopper, then run payload-only live smoke."
    }

    if ($UseRepoVenv -and -not [string]::IsNullOrWhiteSpace($DevPythonRuntime)) {
        throw "-UseRepoVenv cannot be combined with -DevPythonRuntime. Pick one explicit dev runtime source."
    }

    $hasDevRuntime = $UseRepoVenv -or -not [string]::IsNullOrWhiteSpace($DevPythonRuntime)
    if ($NativeOnly -and $hasDevRuntime) {
        throw "-NativeOnly cannot be combined with -UseRepoVenv or -DevPythonRuntime. Native-only deploy does not use Python, MCP, or chat manifests."
    }

    if ($ManifestSmokeOnly -and -not $hasDevRuntime) {
        throw "-ManifestSmokeOnly is only useful with -UseRepoVenv or -DevPythonRuntime."
    }
}

function Assert-NoRunningFullDeployBlockers {
    $rhino = Get-Process | Where-Object { $_.ProcessName -match '^(Rhino|Rhinoceros)$' }
    $revit = Get-RunningRevitProcesses
    $acad = Get-RunningAutoCadProcesses
    $rookPython = Get-RunningRookMcpProcesses

    if (($rhino -or $revit -or $acad -or $rookPython) -and -not $AllowRunning) {
        if ($rhino) {
            $rhino | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        }
        if ($revit) {
            $revit | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        }
        if ($acad) {
            $acad | Select-Object ProcessName, Id, Path | Format-Table | Out-String | Write-Host
        }
        if ($rookPython) {
            $rookPython | Select-Object ProcessId, CommandLine | Format-Table -Wrap | Out-String | Write-Host
        }
        throw "Refusing deploy while Rhino, Revit, AutoCAD, or python -m rook is running. Close them first, or use -PayloadOnly -AllowRunning for payload-only sync."
    }
}

function Resolve-RookBimRevitInstallDir {
    if (-not [string]::IsNullOrWhiteSpace($RevitInstallDir)) {
        return $RevitInstallDir
    }

    if (-not [string]::IsNullOrWhiteSpace($env:RevitInstallDir)) {
        return $env:RevitInstallDir
    }

    return (Join-Path $env:ProgramFiles 'Autodesk\Revit 2024')
}

function Resolve-RookBimNet8RevitInstallDir {
    if (-not [string]::IsNullOrWhiteSpace($RevitNet8InstallDir)) {
        return $RevitNet8InstallDir
    }

    if (-not [string]::IsNullOrWhiteSpace($env:RevitNet8InstallDir)) {
        return $env:RevitNet8InstallDir
    }

    return ''
}

function Assert-RookBimBuildPrerequisites {
    param([switch]$RequireNet48 = $true)

    $resolvedNet48Path = ''
    if ($RequireNet48) {
        $resolvedRevitInstallDir = Resolve-RookBimRevitInstallDir
        $requiredFiles = @(
            (Join-Path $resolvedRevitInstallDir 'RevitAPI.dll'),
            (Join-Path $resolvedRevitInstallDir 'RevitAPIUI.dll')
        )
        $missingFiles = @($requiredFiles | Where-Object { -not (Test-Path $_) })

        if ($missingFiles.Count -gt 0) {
            $missingText = $missingFiles -join ', '
            throw "Full local deploy builds RookBIM and requires Revit API assemblies. Missing: $missingText. Install Revit, pass -RevitInstallDir <path>, run -NativeOnly for native-only iteration, run -PayloadOnly -AllowRunning after a successful build, or run -SkipBuild to deploy existing build outputs."
        }

        $resolvedNet48Path = (Resolve-Path $resolvedRevitInstallDir).Path
    }

    $resolvedNet8Path = ''
    $explicitNet8Dir = Resolve-RookBimNet8RevitInstallDir
    if (-not [string]::IsNullOrWhiteSpace($explicitNet8Dir)) {
        $requiredNet8Files = @(
            (Join-Path $explicitNet8Dir 'RevitAPI.dll'),
            (Join-Path $explicitNet8Dir 'RevitAPIUI.dll')
        )
        $missingNet8 = @($requiredNet8Files | Where-Object { -not (Test-Path $_) })
        if ($missingNet8.Count -gt 0) {
            $missingNet8Text = $missingNet8 -join ', '
            throw "Specified RevitNet8InstallDir is missing Revit .NET 8 API assemblies: $missingNet8Text. Omit -RevitNet8InstallDir to use pinned Revit 2025.4.60 compile-time NuGet packages."
        }
        $resolvedNet8Path = (Resolve-Path $explicitNet8Dir).Path
    }

    return [pscustomobject]@{
        Net48RevitInstallDir = $resolvedNet48Path
        Net8RevitInstallDir  = $resolvedNet8Path
    }
}

function Resolve-BootstrapPython {
    # post_install.py recreates the rook release venv (shutil.rmtree in
    # _create_venv) whenever the runtime payload/lock changes. It must NOT be
    # bootstrapped with that same venv's interpreter, or it deletes the running
    # process mid-run -> silent exit 1, no traceback. Exclude $VenvPython by
    # normalized, resolved, case-insensitive path. Prefer system/bundled Python.
    $venvNormalized = $null
    if (Test-Path $VenvPython) {
        $venvNormalized = (Resolve-Path $VenvPython).Path.Replace('\', '/').ToLowerInvariant()
    }

    $candidates = @()

    # Bundled Rook runtime Python: the base interpreter that created the release
    # venv. It is always present after install, version-matched, and is NOT the
    # venv that post_install recreates, so it is the most portable bootstrap on a
    # machine that lacks a system Python (the other dev box). Discover by glob so
    # a runtime version bump (cpython-3.11.x -> ...) does not break this.
    $bundledPythonRoot = Join-Path $RuntimeRoot 'python'
    if (Test-Path $bundledPythonRoot) {
        Get-ChildItem -Path $bundledPythonRoot -Directory -Filter 'cpython-*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object {
                $bundledPython = Join-Path $_.FullName 'python.exe'
                if (Test-Path $bundledPython) {
                    $candidates += $bundledPython
                }
            }
    }

    $pythonCommand = Get-Command python -ErrorAction SilentlyContinue
    if ($pythonCommand -and $pythonCommand.Source -notlike '*WindowsApps*') {
        $candidates += $pythonCommand.Source
    }

    try {
        $pyOutput = & py -3 -c "import sys; print(sys.executable)" 2>$null
        if ($LASTEXITCODE -eq 0 -and $pyOutput -and (Test-Path $pyOutput.Trim())) {
            $candidates += $pyOutput.Trim()
        }
    } catch { }

    $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
    foreach ($minor in 14, 13, 12, 11, 10) {
        $candidate = Join-Path $localAppData "Programs\Python\Python3$minor\python.exe"
        if (Test-Path $candidate) {
            $candidates += $candidate
        }
    }

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            $resolved = (Resolve-Path $candidate).Path
            if ($venvNormalized -and ($resolved.Replace('\', '/').ToLowerInvariant() -eq $venvNormalized)) {
                continue  # never bootstrap with the venv post_install recreates
            }
            return $resolved
        }
    }

    throw "Python 3.10+ was not found for the post_install bootstrap (the release venv at $VenvPython is intentionally excluded because post_install recreates it; install a system Python 3.10+ or ensure 'py -3' resolves)."
}

function Resolve-DevPythonRuntime {
    if ($UseRepoVenv) {
        $candidate = Join-Path $RepoRoot 'mcp_server\.venv\Scripts\python.exe'
    } else {
        $candidate = $DevPythonRuntime
    }

    if ([string]::IsNullOrWhiteSpace($candidate)) {
        return $null
    }

    if (-not (Test-Path $candidate)) {
        throw "Dev Python runtime not found: $candidate"
    }

    return (Resolve-Path $candidate).Path
}

function New-DeployRuntimeEnvironment {
    param(
        [Parameter(Mandatory = $true)][string]$Mode,
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [Parameter(Mandatory = $true)][string]$DataRoot,
        # AllowEmptyCollection: release passes @() (empty PYTHONPATH); a mandatory
        # [string[]] otherwise rejects an empty array at binding time.
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$PythonPathEntries,
        [string]$ProjectRoot = ''
    )

    $environment = [ordered]@{
        ROOK_MODE = $Mode
        ROOK_INSTALL_ROOT = $InstallRoot.Replace('\', '/')
        ROOK_DATA_DIR = $DataRoot.Replace('\', '/')
        CHIRP_HOME = $ChirpInstallRoot.Replace('\', '/')
        PYTHONPATH = ($PythonPathEntries -join [IO.Path]::PathSeparator)
    }

    if (-not [string]::IsNullOrWhiteSpace($ProjectRoot)) {
        $environment.ROOK_PROJECT_ROOT = $ProjectRoot.Replace('\', '/')
    }

    return [pscustomobject]$environment
}

function Resolve-DeployRuntimeContract {
    $devPython = Resolve-DevPythonRuntime
    if ($devPython) {
        $devMcpServerDir = Join-Path $RepoRoot 'mcp_server'
        $devSrcDir = Join-Path $devMcpServerDir 'src'
        if (-not (Test-Path $devMcpServerDir)) {
            throw "Dev MCP server directory not found: $devMcpServerDir"
        }
        if (-not (Test-Path $devSrcDir)) {
            throw "Dev MCP source directory not found: $devSrcDir"
        }

        $devWorkingDirectory = (Resolve-Path $devMcpServerDir).Path
        $devPythonPathEntries = @((Resolve-Path $devSrcDir).Path)
        # Source imports come from the checkout; Prime and bundled resources
        # remain under the existing installed app, not a second repo payload.
        $devInstallRoot = $InstallRoot
        $devProjectRoot = (Resolve-Path $RepoRoot).Path

        return [pscustomobject]@{
            Mode = 'dev'
            IsDev = $true
            PythonPath = $devPython
            WorkingDirectory = $devWorkingDirectory
            PythonPathEntries = $devPythonPathEntries
            InstallRoot = $devInstallRoot
            DataRoot = $DataRoot
            ProjectRoot = $devProjectRoot
            Environment = New-DeployRuntimeEnvironment `
                -Mode 'dev' `
                -InstallRoot $devInstallRoot `
                -DataRoot $DataRoot `
                -PythonPathEntries $devPythonPathEntries `
                -ProjectRoot $devProjectRoot
        }
    }

    $releaseWorkingDirectory = Join-Path $InstallRoot 'mcp_server'
    # Release imports rook from site-packages (Install-ReleaseSourceIntoVenv keeps
    # it current). Empty PYTHONPATH matches the written MCP config
    # (build_release_mcp_env sets PYTHONPATH="") and removes the source-tree
    # shadow that previously masked stale-wheel drift during verification.
    $releasePythonPathEntries = @()

    return [pscustomobject]@{
        Mode = 'release'
        IsDev = $false
        PythonPath = $VenvPython
        WorkingDirectory = $releaseWorkingDirectory
        PythonPathEntries = $releasePythonPathEntries
        InstallRoot = $InstallRoot
        DataRoot = $DataRoot
        ProjectRoot = ''
        Environment = New-DeployRuntimeEnvironment `
            -Mode 'release' `
            -InstallRoot $InstallRoot `
            -DataRoot $DataRoot `
            -PythonPathEntries $releasePythonPathEntries
    }
}

function Invoke-NativeBuild {
    $project = Join-Path $RepoRoot 'src\RookNative\RookNative.vcxproj'
    $buildBat = Join-Path $env:TEMP 'rook_local_testing_native_build.bat'
    $vcvarsVersion = (($VCToolsVersion -split '\.')[0..1] -join '.')
    @"
@echo off
set "VSCMD_START_DIR=%CD%"
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvarsall.bat" x64 -vcvars_ver=$vcvarsVersion
set VCToolsVersion=$VCToolsVersion
msbuild "%~1" /p:Configuration=$Configuration /p:Platform=x64 /p:VCToolsVersion=$VCToolsVersion /m /v:minimal
echo EXIT_CODE=%ERRORLEVEL%
"@ | Set-Content -Path $buildBat -Encoding ASCII

    $output = & $buildBat $project 2>&1
    $output | Select-String -Pattern 'EXIT_CODE|Build succeeded|Build FAILED|error MSB|error C[0-9]|fatal error'
    if ($LASTEXITCODE -ne 0 -or -not ($output -match 'EXIT_CODE=0')) {
        throw "Native build failed."
    }
}

function Get-ForbiddenAutoCadHostDllNames {
    return @(
        'accoremgd.dll',
        'acdbmgd.dll',
        'acdbmgdbrep.dll',
        'acmgd.dll',
        'accui.dll',
        'acdx.dll',
        'acmr.dll',
        'acseamless.dll',
        'actcmgd.dll',
        'acwindows.dll',
        'aduimgd.dll',
        'aduipalettes.dll',
        'adwindows.dll'
    )
}

function Get-ForbiddenRevitHostDllNames {
    return @(
        'revitapi.dll',
        'revitapiui.dll',
        'revitapiifc.dll',
        'revitapisteel.dll',
        'revitapimacros.dll',
        'revitaddinutility.dll',
        'rhinoinside.revit.dll',
        'rhinoinside.revit.addin.dll',
        'rhinoinside.revit.external.dll',
        'rhinoinside.revit.native.dll',
        'uiframework.dll',
        'adwindows.dll'
    )
}

function Assert-RookCadCleanPayloadTree {
    param(
        [Parameter(Mandatory = $true)][string]$CompanionRootDir,
        [Parameter(Mandatory = $true)][string]$Label,
        [string[]]$ExpectedRuntimes = @('net8.0', 'net7.0', 'net48'),
        [switch]$RequireAllRuntimes,
        [switch]$Rhino9SingleRuntime
    )

    if ($ExpectedRuntimes -contains 'net8.0') {
        $net8Dir = Join-Path $CompanionRootDir 'net8.0'
        $rookCadPath = Join-Path $net8Dir 'RookCad.dll'
        if (-not (Test-Path -LiteralPath $rookCadPath -PathType Leaf)) {
            throw "RookCAD $Label verification failed: missing $rookCadPath"
        }
    }

    $forbiddenHostDlls = @((Get-ForbiddenAutoCadHostDllNames) + (Get-ForbiddenRevitHostDllNames) | Select-Object -Unique)
    foreach ($runtime in $ExpectedRuntimes) {
        $runtimeDir = Join-Path $CompanionRootDir $runtime
        if (-not (Test-Path -LiteralPath $runtimeDir -PathType Container)) {
            if ($RequireAllRuntimes) {
                throw "RookCAD $Label verification failed: missing required runtime directory $runtimeDir"
            }
            continue
        }

        if ($RequireAllRuntimes) {
            $requiredFiles = @('Rook.rhp', 'vision-models\fal\catalog.json')
            if ($runtime -ne 'net48') {
                $requiredFiles += @('Rook.deps.json', 'Rook.runtimeconfig.json')
            }
            if ($runtime -eq 'net48' -or $runtime -eq 'net8.0') {
                $requiredFiles += 'RookBim.dll'
            }
            foreach ($rel in $requiredFiles) {
                $reqPath = Join-Path $runtimeDir $rel
                if (-not (Test-Path -LiteralPath $reqPath -PathType Leaf)) {
                    throw "RookCAD $Label verification failed: missing required $runtime file $reqPath"
                }
            }
            $runtimesDir = Join-Path $runtimeDir 'runtimes'
            if (-not (Test-Path -LiteralPath $runtimesDir -PathType Container)) {
                throw "RookCAD $Label verification failed: missing required $runtime runtimes directory $runtimesDir"
            }
        }

        $leaked = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File -Force -Filter '*.dll' |
            Where-Object { $forbiddenHostDlls -contains $_.Name.ToLowerInvariant() } |
            ForEach-Object { $_.FullName.Substring($runtimeDir.Length).TrimStart('\', '/') })
        if ($leaked.Count -gt 0) {
            throw "RookCAD $Label verification failed: host DLLs leaked into $runtime`: $($leaked -join ', ')"
        }

        $leakedRookCad = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File -Force -Filter 'RookCad.dll' |
            ForEach-Object { $_.FullName.Substring($runtimeDir.Length).TrimStart('\', '/') } |
            Where-Object { $runtime -ne 'net8.0' -or $_ -ine 'RookCad.dll' })
        if ($leakedRookCad.Count -gt 0) {
            throw "RookCAD $Label verification failed: misplaced RookCad.dll in $runtime`: $($leakedRookCad -join ', ')"
        }

        $leakedRookBim = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File -Force -Filter 'RookBim.dll' |
            ForEach-Object { $_.FullName.Substring($runtimeDir.Length).TrimStart('\', '/') } |
            Where-Object { ($runtime -ne 'net8.0' -and $runtime -ne 'net48') -or $_ -ine 'RookBim.dll' })
        if ($leakedRookBim.Count -gt 0) {
            throw "RookBIM $Label verification failed: misplaced RookBim.dll in $runtime`: $($leakedRookBim -join ', ')"
        }
    }

    if ($Rhino9SingleRuntime) {
        foreach ($forbiddenDir in @('net7.0', 'net48')) {
            if (Test-Path -LiteralPath (Join-Path $CompanionRootDir $forbiddenDir) -PathType Container) {
                throw "RookCAD $Label verification failed: forbidden runtime directory '$forbiddenDir' in Rhino 9 payload."
            }
        }
        $expectedRookCadFull = [System.IO.Path]::GetFullPath((Join-Path $CompanionRootDir 'net8.0\RookCad.dll'))
        $expectedRookBimFull = [System.IO.Path]::GetFullPath((Join-Path $CompanionRootDir 'net8.0\RookBim.dll'))
        $leakedRootDlls = @(Get-ChildItem -LiteralPath $CompanionRootDir -Recurse -File -Force -Filter '*.dll' |
            Where-Object {
                ($forbiddenHostDlls -contains $_.Name.ToLowerInvariant()) -or
                ($_.Name -ieq 'RookBim.dll' -and [System.IO.Path]::GetFullPath($_.FullName) -ine $expectedRookBimFull) -or
                ($_.Name -ieq 'RookCad.dll' -and [System.IO.Path]::GetFullPath($_.FullName) -ine $expectedRookCadFull)
            })
        if ($leakedRootDlls.Count -gt 0) {
            throw "RookCAD $Label verification failed: disallowed/misplaced DLL in Rhino 9 tree: $($leakedRootDlls[0].FullName)"
        }
    }
}

function Assert-RookCadCleanNet8Payload {
    param([Parameter(Mandatory = $true)][string]$Net8OutputDir)

    $parentRoot = Split-Path -Parent $Net8OutputDir
    if (Test-Path -LiteralPath $parentRoot -PathType Container) {
        Assert-RookCadCleanPayloadTree -CompanionRootDir $parentRoot -Label 'staging'
        return
    }

    $rookCadPath = Join-Path $Net8OutputDir 'RookCad.dll'
    if (-not (Test-Path -LiteralPath $rookCadPath -PathType Leaf)) {
        throw "RookCAD staging verification failed: missing $rookCadPath"
    }

    $forbiddenHostDlls = @((Get-ForbiddenAutoCadHostDllNames) + (Get-ForbiddenRevitHostDllNames) | Select-Object -Unique)
    $present = @(Get-ChildItem -LiteralPath $Net8OutputDir -Recurse -File -Filter '*.dll' |
        Where-Object { $forbiddenHostDlls -contains $_.Name.ToLowerInvariant() } |
        Select-Object -ExpandProperty Name)
    if ($present.Count -gt 0) {
        throw "RookCAD staging verification failed: host DLLs leaked into net8.0 output: $($present -join ', ')"
    }
}

function Invoke-ManagedBuild {
    param(
        [switch]$CompanionOnly,
        [string[]]$TargetHosts = @('8'),
        [hashtable]$DetectedHosts = @{}
    )

    $targets8 = $TargetHosts -contains '8'
    $targets9 = $TargetHosts -contains '9'
    $r9Host = if ($DetectedHosts.Contains('9')) { $DetectedHosts['9'] } else { $null }

    # Release's existing MSBuild target must not deploy before our admission checks.
    [string[]]$buildOptions = if ($CompanionOnly) { @('--no-restore', '-p:RhinoPluginDir=') } else { @('-p:RhinoPluginDir=__skip__') }
    if ($targets9 -and -not $targets8) {
        if (-not $r9Host) {
            throw "Cannot build Rhino 9-only targets without detected Rhino 9 installation."
        }
        $buildOptions += @('-f', 'net8.0', "-p:RhinoSystemDir=$($r9Host.SystemDir)")
    }

    & dotnet build (Join-Path $RepoRoot 'src\Rook\Rook.csproj') -c $Configuration @buildOptions
    if ($LASTEXITCODE -ne 0) {
        throw "Managed build failed."
    }
    if ($CompanionOnly) { return }

    [string[]]$cadOptions = @('-c', $Configuration, '-p:RhinoPluginDir=__skip__')
    if ($targets9 -and -not $targets8) {
        $cadOptions += "-p:RhinoSystemDir=$($r9Host.SystemDir)"
    }
    & dotnet build (Join-Path $RepoRoot 'src\RookCad\RookCad.csproj') @cadOptions
    if ($LASTEXITCODE -ne 0) {
        throw "RookCAD build failed."
    }
    Assert-RookCadCleanNet8Payload -Net8OutputDir (Join-Path $RepoRoot "src\Rook\bin\$Configuration\net8.0")

    if ($targets8 -or $targets9) {
        $rookBimPrereqs = Assert-RookBimBuildPrerequisites -RequireNet48:$targets8
        [string[]]$bimOptions = @()
        if ($targets8) {
            $rookBimRevitInstallDir = $rookBimPrereqs.Net48RevitInstallDir
            $bimOptions += "/p:RevitInstallDir=$rookBimRevitInstallDir"
        } else {
            $bimOptions += @('-f', 'net8.0-windows', "-p:RhinoSystemDir=$($r9Host.SystemDir)")
        }
        if (-not [string]::IsNullOrWhiteSpace($rookBimPrereqs.Net8RevitInstallDir)) {
            $bimOptions += "/p:RevitNet8InstallDir=$($rookBimPrereqs.Net8RevitInstallDir)"
        }
        $bimOptions += '-p:RhinoPluginDir=__skip__'
        & dotnet build (Join-Path $RepoRoot 'src\RookBim\RookBim.csproj') -c $Configuration @bimOptions
        if ($LASTEXITCODE -ne 0) {
            throw "RookBIM build failed."
        }
    }

    if ($targets9) {
        [string[]]$gh2Options = @('-c', $Configuration, '-p:RhinoPluginDir=__skip__')
        if ($r9Host) {
            $gh2Options += @(
                "-p:Rhino9RootDir=$($r9Host.SystemDir)",
                "-p:Rhino9SystemDir=$($r9Host.SystemDir)\netcore",
                "-p:Rhino9Gh2Dir=$(Join-Path $r9Host.InstallRoot 'Plug-ins\Grasshopper2\net8.0')"
            )
        }
        & dotnet build (Join-Path $RepoRoot 'src\Rook.Gh2\Rook.Gh2.csproj') @gh2Options
        if ($LASTEXITCODE -ne 0) {
            throw "Rook.Gh2 build failed."
        }
    }

    if (-not $SkipGhMedia) {
        [string[]]$ghmOptions = @('-c', $Configuration, '-p:RhinoPluginDir=__skip__')
        if (-not $targets8 -and $r9Host) {
            $ghmOptions += @(
                "-p:RhinoSystemDir=$($r9Host.SystemDir)",
                "-p:GrasshopperDir=$(Join-Path $r9Host.InstallRoot 'Plug-ins\Grasshopper')"
            )
        }
        & dotnet build (Join-Path $RepoRoot 'src\Rook.GhMedia\Rook.GhMedia.csproj') @ghmOptions
        if ($LASTEXITCODE -ne 0) {
            throw "Rook.GhMedia build failed."
        }
    }
}

function Copy-RequiredFile {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )
    if (-not (Test-Path $Source)) {
        throw "Required file not found: $Source"
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
}

function Copy-OptionalFile {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )
    if (Test-Path $Source) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
    }
}

function Resolve-OcctRuntimeRoot {
    if (-not [string]::IsNullOrWhiteSpace($env:OCCT_ROOT)) {
        return [pscustomobject]@{ Root = $env:OCCT_ROOT; Source = 'OCCT_ROOT' }
    }
    throw "OCCT_ROOT is not set. Set OCCT_ROOT to a valid OCCT build root before native deploy."
}

function Assert-OcctRuntimeDllsPresent {
    $resolved = Resolve-OcctRuntimeRoot
    if (-not (Test-Path $resolved.Root)) {
        throw "OCCT root not found: $($resolved.Root). Set OCCT_ROOT to a valid OCCT build root."
    }

    $sourceDir = Join-Path $resolved.Root 'win64\vc14\bin'
    if (-not (Test-Path $sourceDir)) {
        throw "OCCT runtime bin directory not found: $sourceDir"
    }

    foreach ($dll in $OcctRuntimeDlls) {
        $source = Join-Path $sourceDir $dll
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Required OCCT runtime DLL missing: $source"
        }
    }

    return $resolved
}

function Copy-OcctRuntimeDlls {
    $resolved = Assert-OcctRuntimeDllsPresent
    Write-Host "OCCT root source: $($resolved.Source)"
    Write-Host "OCCT root:        $($resolved.Root)"

    $sourceDir = Join-Path $resolved.Root 'win64\vc14\bin'
    foreach ($dll in $OcctRuntimeDlls) {
        $source = Join-Path $sourceDir $dll
        Copy-RequiredFile $source (Join-Path $PluginDir $dll)
    }
}

function Copy-EnvFileIfMissing {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )
    if ((Test-Path $Source) -and -not (Test-Path $Destination)) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
        Copy-Item -LiteralPath $Source -Destination $Destination
        Write-Host "Seeded local secret file: $Destination"
    }
}

function Sync-Directory {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination,
        [string[]]$ExtraExcludeDirs = @(),
        [string[]]$ExtraExcludeFiles = @()
    )
    if (-not (Test-Path $Source)) {
        throw "Source directory not found: $Source"
    }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null

    $excludeDirs = @('.git', '.venv', 'venv', '__pycache__', '.pytest_cache', '.mypy_cache', '.ruff_cache', 'node_modules', 'logs', 'data') + $ExtraExcludeDirs
    $excludeFiles = @('.env', '*.pyc', '*.pyo') + $ExtraExcludeFiles

    $args = @($Source, $Destination, '/MIR', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    if ($excludeDirs.Count -gt 0) {
        $args += '/XD'
        $args += $excludeDirs
    }
    if ($excludeFiles.Count -gt 0) {
        $args += '/XF'
        $args += $excludeFiles
    }

    & robocopy @args | Out-Null
    if ($LASTEXITCODE -gt 7) {
        throw "robocopy failed from $Source to $Destination with exit code $LASTEXITCODE"
    }
    $global:LASTEXITCODE = 0
}

function Deploy-NativePayload {
    $nativeDir = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64"
    $nativeRhp = Join-Path $nativeDir 'RookNative.rhp'
    if (-not (Test-Path -LiteralPath $nativeRhp -PathType Leaf)) {
        throw "Required file not found: $nativeRhp"
    }
    Assert-OcctRuntimeDllsPresent | Out-Null
    Assert-NoRunningRhino

    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null

    Copy-RequiredFile (Join-Path $nativeDir 'RookNative.rhp') (Join-Path $PluginDir 'RookNative.rhp')
    Copy-OptionalFile (Join-Path $nativeDir 'RookNative.pdb') (Join-Path $PluginDir 'RookNative.pdb')
    Copy-OcctRuntimeDlls
}

function Remove-StaleRootCompanionPayload {
    foreach ($name in @('Rook.rhp', 'Rook.rui', 'Rook.deps.json', 'Rook.runtimeconfig.json')) {
        $path = Join-Path $PluginDir $name
        if (Test-Path $path) {
            Remove-Item -LiteralPath $path -Force
        }
    }

    $staleRootRuntimes = Join-Path $PluginDir 'runtimes'
    if (Test-Path $staleRootRuntimes) {
        Remove-Item -LiteralPath $staleRootRuntimes -Recurse -Force
    }

    $rootDllNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($runtime in $ManagedCompanionRuntimes) {
        $source = Join-Path $RepoRoot "src\Rook\bin\$Configuration\$runtime"
        if (Test-Path $source) {
            Get-ChildItem $source -Filter '*.dll' -File | ForEach-Object {
                [void]$rootDllNames.Add($_.Name)
            }
        }
    }

    foreach ($dllName in $rootDllNames) {
        $path = Join-Path $PluginDir $dllName
        if (Test-Path $path) {
            Remove-Item -LiteralPath $path -Force
        }
    }
}

function Deploy-CompanionRuntimePayload {
    param([Parameter(Mandatory = $true)][string]$Runtime)

    $sourceDir = Join-Path $RepoRoot "src\Rook\bin\$Configuration\$Runtime"
    $targetDir = Join-Path $PluginDir $Runtime
    # Full deployment includes external catalog data. ManagedOnly remains rhp/pdb only.
    . (Join-Path $RepoRoot 'scripts/deploy-vision-model-catalog.ps1')
    $catalogSource = Join-Path $sourceDir 'vision-models\fal'
    if (-not (Test-Path -LiteralPath (Join-Path $catalogSource 'catalog.json') -PathType Leaf)) { throw "Catalog build output missing: $catalogSource" }
    @(Get-VisionTreeFiles $catalogSource) | Out-Null

    Copy-RequiredFile (Join-Path $sourceDir 'Rook.rhp') (Join-Path $targetDir 'Rook.rhp')
    Remove-Item -LiteralPath (Join-Path $targetDir 'Rook.rui') -Force -ErrorAction SilentlyContinue
    if ($Runtime -ne 'net48') {
        Copy-RequiredFile (Join-Path $sourceDir 'Rook.deps.json') (Join-Path $targetDir 'Rook.deps.json')
        Copy-RequiredFile (Join-Path $sourceDir 'Rook.runtimeconfig.json') (Join-Path $targetDir 'Rook.runtimeconfig.json')
    } else {
        Copy-OptionalFile (Join-Path $sourceDir 'Rook.deps.json') (Join-Path $targetDir 'Rook.deps.json')
        Copy-OptionalFile (Join-Path $sourceDir 'Rook.runtimeconfig.json') (Join-Path $targetDir 'Rook.runtimeconfig.json')
    }

    $sourceDlls = @(Get-ChildItem -LiteralPath $sourceDir -Filter '*.dll' -File -Force)
    $expectedDllNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($dll in $sourceDlls) {
        [void]$expectedDllNames.Add($dll.Name)
    }

    if (Test-Path -LiteralPath $targetDir -PathType Container) {
        Get-ChildItem -LiteralPath $targetDir -Filter '*.dll' -File -Force | ForEach-Object {
            if (-not $expectedDllNames.Contains($_.Name)) {
                Remove-Item -LiteralPath $_.FullName -Force
            }
        }
    }

    foreach ($dll in $sourceDlls) {
        Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $targetDir $dll.Name) -Force
    }

    Sync-Directory (Join-Path $sourceDir 'runtimes') (Join-Path $targetDir 'runtimes')
    $catalogTarget = Join-Path $targetDir 'vision-models\fal'
    Remove-VisionSafeDirectory $catalogTarget $PluginDir
    Copy-VisionCatalogJson $catalogSource $catalogTarget $PluginDir
}

function Deploy-CompanionPayload {
    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null

    $stagedCompanionRoot = Join-Path $RepoRoot "src\Rook\bin\$Configuration"
    Assert-RookCadCleanPayloadTree -CompanionRootDir $stagedCompanionRoot -Label 'staged build' -RequireAllRuntimes

    $ffmpegDir = Join-Path $RepoRoot 'third_party\ffmpeg'

    Remove-StaleRootCompanionPayload

    foreach ($runtime in $ManagedCompanionRuntimes) {
        Deploy-CompanionRuntimePayload -Runtime $runtime
    }

    Assert-RookCadCleanPayloadTree -CompanionRootDir $PluginDir -Label 'installed plugin' -RequireAllRuntimes

    if (Test-Path $ffmpegDir) {
        Sync-Directory $ffmpegDir (Join-Path $PluginDir 'ffmpeg')
    }
}

function Deploy-GhMediaPayload {
    if ($SkipGhMedia) { return }
    $srcDir = Join-Path $RepoRoot "src\Rook.GhMedia\bin\$Configuration\net8.0-windows"
    $ghaSrc = Join-Path $srcDir 'Rook.GhMedia.gha'
    $depsSrc = Join-Path $srcDir 'Rook.GhMedia.deps.json'
    if (-not (Test-Path -LiteralPath $ghaSrc -PathType Leaf)) {
        throw "Rook.GhMedia build output missing: $ghaSrc"
    }
    if (-not (Test-Path -LiteralPath $depsSrc -PathType Leaf)) {
        throw "Rook.GhMedia deps manifest missing: $depsSrc"
    }
    New-Item -ItemType Directory -Force -Path $GhMediaDir | Out-Null
    Copy-RequiredFile $ghaSrc (Join-Path $GhMediaDir 'Rook.GhMedia.gha')
    Copy-RequiredFile $depsSrc (Join-Path $GhMediaDir 'Rook.GhMedia.deps.json')
    Copy-OptionalFile (Join-Path $srcDir 'Rook.GhMedia.pdb') (Join-Path $GhMediaDir 'Rook.GhMedia.pdb')
}

function Copy-CompanionNet8RuntimeToDir {
    param(
        [Parameter(Mandatory = $true)][string]$SourceNet8Dir,
        [Parameter(Mandatory = $true)][string]$TargetNet8Dir,
        [Parameter(Mandatory = $true)][string]$ContainmentRoot,
        [Parameter(Mandatory = $true)][string]$Gh2SourceDir
    )

    . (Join-Path $RepoRoot 'scripts/deploy-vision-model-catalog.ps1')
    $catalogSource = Join-Path $SourceNet8Dir 'vision-models\fal'
    if (-not (Test-Path -LiteralPath (Join-Path $catalogSource 'catalog.json') -PathType Leaf)) {
        throw "Catalog build output missing: $catalogSource"
    }
    @(Get-VisionTreeFiles $catalogSource) | Out-Null

    New-Item -ItemType Directory -Force -Path $TargetNet8Dir | Out-Null
    Copy-RequiredFile (Join-Path $SourceNet8Dir 'Rook.rhp') (Join-Path $TargetNet8Dir 'Rook.rhp')
    Copy-RequiredFile (Join-Path $SourceNet8Dir 'Rook.deps.json') (Join-Path $TargetNet8Dir 'Rook.deps.json')
    Copy-RequiredFile (Join-Path $SourceNet8Dir 'Rook.runtimeconfig.json') (Join-Path $TargetNet8Dir 'Rook.runtimeconfig.json')
    Copy-OptionalFile (Join-Path $SourceNet8Dir 'Rook.pdb') (Join-Path $TargetNet8Dir 'Rook.pdb')

    foreach ($dll in @(Get-ChildItem -LiteralPath $SourceNet8Dir -Filter '*.dll' -File -Force)) {
        Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $TargetNet8Dir $dll.Name) -Force
    }
    Sync-Directory (Join-Path $SourceNet8Dir 'runtimes') (Join-Path $TargetNet8Dir 'runtimes')
    Copy-VisionCatalogJson $catalogSource (Join-Path $TargetNet8Dir 'vision-models\fal') $ContainmentRoot

    foreach ($gh2File in @('Rook.Gh2.dll', 'Rook.Gh2.deps.json', 'Rook.Gh2.Reader.dll', 'Rook.Gh2.Support.dll', 'Rook.Gh2.GraphRoots.dll')) {
        Copy-RequiredFile (Join-Path $Gh2SourceDir $gh2File) (Join-Path $TargetNet8Dir $gh2File)
    }
    foreach ($optPdb in @('Rook.Gh2.pdb', 'Rook.Gh2.Reader.pdb', 'Rook.Gh2.Support.pdb', 'Rook.Gh2.GraphRoots.pdb')) {
        Copy-OptionalFile (Join-Path $Gh2SourceDir $optPdb) (Join-Path $TargetNet8Dir $optPdb)
    }
    $contractsSrc = Join-Path $Gh2SourceDir 'gh2-contracts'
    foreach ($cName in @('examined-types-table.json', 'limits.json', 'refusal-codes.json')) {
        Copy-RequiredFile (Join-Path $contractsSrc $cName) (Join-Path $TargetNet8Dir "gh2-contracts\$cName")
    }
}

function Deploy-PluginPayload {
    param([string[]]$TargetHosts = @('8'))

    Assert-NoForeignRookRegistrationForHosts -TargetHosts $TargetHosts
    Assert-NoRunningFullDeployBlockers

    if ($TargetHosts -contains '8') {
        $nativeRhp = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64\RookNative.rhp"
        if (-not (Test-Path -LiteralPath $nativeRhp -PathType Leaf)) {
            throw "Native plugin build output missing: $nativeRhp"
        }
        $stagedCompanionRoot = Join-Path $RepoRoot "src\Rook\bin\$Configuration"
        Assert-RookCadCleanPayloadTree -CompanionRootDir $stagedCompanionRoot -Label 'staged build' -RequireAllRuntimes
        Assert-OcctRuntimeDllsPresent | Out-Null

        $bridgeCpp = Join-Path $RepoRoot 'src\RookNative\Handlers\GrasshopperProxyHandler.cpp'
        $registrarCs = Join-Path $RepoRoot 'src\Rook\InternalBridge\NativeGhBridgeRegistrar.cs'
        foreach ($req in @($bridgeCpp, $registrarCs)) {
            if (-not (Test-Path -LiteralPath $req -PathType Leaf)) {
                throw "Required bridge source file is missing: $req"
            }
        }
        $cppText = Get-Content -LiteralPath $bridgeCpp -Raw
        $csText = Get-Content -LiteralPath $registrarCs -Raw
        $cppAbi = if ($cppText -match '(?m)\bkGhBridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
        $csAbi = if ($csText -match '(?m)\bBridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
        if ([string]::IsNullOrEmpty($cppAbi) -or [string]::IsNullOrEmpty($csAbi) -or $cppAbi -ne $csAbi) {
            throw "Bridge ABI source mismatch: RookNative ('$cppAbi') != Rook ('$csAbi')."
        }
        $nativeAbi = Get-PluginBridgeAbiVersion -Path $nativeRhp
        if ($nativeAbi -ne $cppAbi) {
            throw "Full deploy bridge ABI mismatch: staged RookNative.rhp reports ABI '$nativeAbi', expected '$cppAbi'. Rebuild without -SkipBuild."
        }
        foreach ($runtime in $ManagedCompanionRuntimes) {
            $companionAbi = Get-PluginBridgeAbiVersion -Path (Join-Path $stagedCompanionRoot "$runtime\Rook.rhp")
            if ($companionAbi -ne $csAbi) {
                throw "Full deploy bridge ABI mismatch: staged $runtime\Rook.rhp reports ABI '$companionAbi', expected '$csAbi'. Rebuild without -SkipBuild."
            }
        }

        . (Join-Path $RepoRoot 'scripts/deploy-vision-model-catalog.ps1')
        foreach ($runtime in $ManagedCompanionRuntimes) {
            $catalogSource = Join-Path $stagedCompanionRoot "$runtime\vision-models\fal"
            if (-not (Test-Path -LiteralPath (Join-Path $catalogSource 'catalog.json') -PathType Leaf)) {
                throw "Catalog build output missing: $catalogSource"
            }
            @(Get-VisionTreeFiles $catalogSource) | Out-Null

            $runtimeTargetDir = Join-Path $PluginDir $runtime
            if (Test-Path -LiteralPath $runtimeTargetDir -PathType Leaf) {
                throw "Installed runtime destination is a file instead of a directory: $runtimeTargetDir"
            }
            $visionModelsTarget = Join-Path $runtimeTargetDir 'vision-models'
            Assert-VisionContainedPath $visionModelsTarget $PluginDir | Out-Null
            $catalogTarget = Join-Path $visionModelsTarget 'fal'
            Assert-VisionContainedPath $catalogTarget $PluginDir | Out-Null
            if (Test-Path -LiteralPath $catalogTarget -PathType Container) {
                @(Get-VisionTreeFiles $catalogTarget) | Out-Null
            }
        }

        Deploy-NativePayload
        Deploy-CompanionPayload
    }

    Deploy-GhMediaPayload
}

function Sync-AppPayload {
    New-Item -ItemType Directory -Force -Path $InstallRoot | Out-Null
    New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
    New-Item -ItemType Directory -Force -Path $LogsRoot | Out-Null

    Sync-Directory (Join-Path $RepoRoot 'mcp_server') (Join-Path $InstallRoot 'mcp_server')
    Copy-EnvFileIfMissing (Join-Path $RepoRoot 'mcp_server\.env') (Join-Path $InstallRoot 'mcp_server\.env')
    Sync-Directory (Join-Path $RepoRoot 'knowledge') (Join-Path $InstallRoot 'knowledge')
    Sync-Directory (Join-Path $RepoRoot 'scripts') (Join-Path $InstallRoot 'scripts')

    foreach ($dir in @('.agents', '.claude', '.claude-plugin', 'hooks')) {
        $source = Join-Path $RepoRoot $dir
        if (Test-Path $source) {
            Sync-Directory $source (Join-Path $InstallRoot $dir) -ExtraExcludeDirs @('worktrees')
        }
    }

    foreach ($file in @('AGENT_SETUP.md', 'BUILDING.md', 'LICENSE', 'QUICK_START.md')) {
        Copy-OptionalFile (Join-Path $RepoRoot $file) (Join-Path $InstallRoot $file)
    }
    $requiredInstallerModules = @('post_install.py', 'python_runtime_install.py', 'process_rebuild_guard.py')
    foreach ($module in $requiredInstallerModules) {
        $modulePath = Join-Path $RepoRoot "installer\$module"
        if (-not (Test-Path $modulePath)) {
            throw "Required installer Python module not found: $modulePath"
        }
    }

    Get-ChildItem (Join-Path $RepoRoot 'installer') -Filter '*.py' -File | ForEach-Object {
        Copy-RequiredFile $_.FullName (Join-Path $InstallRoot $_.Name)
    }
    Copy-RequiredFile (Join-Path $RepoRoot 'mcp_server\src\rook\rook_client_config.py') (Join-Path $InstallRoot 'rook_client_config.py')
    Copy-RequiredFile (Join-Path $RepoRoot 'mcp_server\src\rook\rook_dpapi.py') (Join-Path $InstallRoot 'rook_dpapi.py')
    Copy-OptionalFile (Join-Path $RepoRoot 'installer\rook-icon.ico') (Join-Path $InstallRoot 'rook-icon.ico')
    Copy-OptionalFile (Join-Path $RepoRoot 'installer\CLAUDE.md') (Join-Path $InstallRoot 'CLAUDE.md')
    Copy-OptionalFile (Join-Path $RepoRoot 'installer\AGENTS.md') (Join-Path $InstallRoot 'AGENTS.md')
    Copy-OptionalFile (Join-Path $RepoRoot 'installer\agent-assets\ROOK_ANTIGRAVITY_POST_INSTALL.md') (Join-Path $InstallRoot 'ROOK_ANTIGRAVITY_POST_INSTALL.md')
    $curatedSkillsSrc = Join-Path $RepoRoot 'installer\agent-assets\codex-skills'
    if (Test-Path -LiteralPath $curatedSkillsSrc -PathType Container) {
        Sync-Directory $curatedSkillsSrc (Join-Path $InstallRoot '.agents\skills')
    }
}

function Sync-ReleasePythonPayload {
    $sourceRuntime = Join-Path $RepoRoot 'installer\runtime'
    $sourceWheelhouse = Join-Path $sourceRuntime 'python-wheelhouse'

    if (-not (Test-Path -LiteralPath $sourceWheelhouse -PathType Container)) {
        throw "Staged release wheelhouse not found: $sourceWheelhouse"
    }

    $wheelFiles = @(Get-ChildItem -LiteralPath $sourceWheelhouse -Filter '*.whl' -File)
    if ($wheelFiles.Count -eq 0) {
        throw "Staged release wheelhouse contains no .whl files: $sourceWheelhouse"
    }

    $controlFiles = @(
        'requirements-bootstrap-lock.txt',
        'requirements-installer-tools-lock.txt',
        'requirements-rook-lock.txt',
        'requirements-chirp-lock.txt',
        'python-runtime-manifest.json'
    )
    foreach ($file in $controlFiles) {
        $source = Join-Path $sourceRuntime $file
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Required staged release control file not found: $source"
        }
    }

    Sync-Directory $sourceWheelhouse (Join-Path $InstallRoot 'python-wheelhouse')
    foreach ($file in $controlFiles) {
        $source = Join-Path $sourceRuntime $file
        Copy-RequiredFile $source (Join-Path $InstallRoot $file)
    }
}

function Sync-PrimeKernelPayload {
    $manifestPath = Join-Path $PrimeRuntimePayload 'runtime-manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Prime runtime manifest not found: $manifestPath"
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $schemaVersion = [int]$manifest.schemaVersion
    if ($schemaVersion -ne 2) {
        Write-Host "Skipping Prime kernel wheelhouse sync (selected runtime is schemaVersion $schemaVersion)."
        return
    }

    $sourceKernelWheelhouse = Join-Path $RepoRoot 'installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse'
    $sourceKernelLock = Join-Path $RepoRoot 'installer\python-runtime\requirements-prime-kernel-lock.txt'

    if (-not (Test-Path -LiteralPath $sourceKernelWheelhouse -PathType Container)) {
        throw "Staged Prime kernel wheelhouse not found: $sourceKernelWheelhouse"
    }
    if (-not (Test-Path -LiteralPath $sourceKernelLock -PathType Leaf)) {
        throw "Required Prime kernel lockfile not found: $sourceKernelLock"
    }

    $expectedLockSha = ([string]$manifest.kernelEnv.kernelLockSha256).ToUpperInvariant()
    $actualLockSha = (Get-FileHash -LiteralPath $sourceKernelLock -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actualLockSha -ne $expectedLockSha) {
        throw "Prime kernel lock SHA-256 mismatch against runtime manifest (expected $expectedLockSha, got $actualLockSha)."
    }

    $wheelHashes = @{}
    foreach ($wheel in (Get-ChildItem -LiteralPath $sourceKernelWheelhouse -Filter '*.whl' -File)) {
        $hash = (Get-FileHash -LiteralPath $wheel.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $wheelHashes[$hash] = $wheel.Name
    }
    $lockedCount = 0
    foreach ($line in (Get-Content -LiteralPath $sourceKernelLock -Encoding UTF8)) {
        $trimmed = $line.Trim()
        if (-not $trimmed -or $trimmed.StartsWith('#')) { continue }
        if ($trimmed -notmatch '--hash=sha256:([0-9a-fA-F]{64})\s*$') {
            throw "Prime kernel lock row is not SHA-256 pinned: $trimmed"
        }
        $rowSha = $Matches[1].ToLowerInvariant()
        if (-not $wheelHashes.ContainsKey($rowSha)) {
            throw "Staged Prime kernel wheelhouse is missing locked wheel for '$trimmed'."
        }
        $lockedCount++
    }
    if ($lockedCount -eq 0) {
        throw "Prime kernel lockfile contains no locked packages: $sourceKernelLock"
    }

    Sync-Directory $sourceKernelWheelhouse (Join-Path $InstallRoot 'kernel-wheelhouse')
    Copy-RequiredFile $sourceKernelLock (Join-Path $InstallRoot 'requirements-prime-kernel-lock.txt')
}

function Sync-ChirpPayload {
    if (-not (Test-Path (Join-Path $ChirpSourceRoot 'pyproject.toml'))) {
        throw "Chirp sibling repo not found or incomplete: $ChirpSourceRoot"
    }
    if (-not (Test-Path (Join-Path $ChirpSourceRoot 'src\chirp'))) {
        throw "Chirp source package not found: $(Join-Path $ChirpSourceRoot 'src\chirp')"
    }

    Sync-Directory $ChirpSourceRoot $ChirpInstallRoot -ExtraExcludeDirs @('traces') -ExtraExcludeFiles @('Chirp_API_Key.txt')
}

function Assert-PrimeRuntimePayload {
    if ([string]::IsNullOrWhiteSpace($PrimeRuntimePayload)) {
        throw 'A complete release deploy requires -PrimeRuntimePayload.'
    }
    $payload = Get-Item -LiteralPath $PrimeRuntimePayload -Force
    if (-not $payload.PSIsContainer -or ($payload.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Prime runtime payload must be a direct directory.'
    }
    if ($payload.Name -cnotmatch '^[A-F0-9]{64}$' -or $payload.Parent.Name -cne 'runtimes') {
        throw 'Prime payload must be an assembled runtimes/<runtime-id> directory.'
    }
    $siblings = @(Get-ChildItem -LiteralPath $payload.Parent.FullName -Directory | Where-Object { $_.Name -cmatch '^[A-F0-9]{64}$' })
    if ($siblings.Count -ne 1) { throw 'Select an assembly attempt containing exactly one runtime.' }
    $script:PrimeRuntimePayload = $payload.FullName
    if ([string]::IsNullOrWhiteSpace($PythonBuildRoot) -or -not [IO.Path]::IsPathRooted($PythonBuildRoot)) {
        throw 'Release payload admission requires an explicit absolute -PythonBuildRoot.'
    }
    $buildDirectory = Get-Item -LiteralPath $PythonBuildRoot -ErrorAction Stop
    if (-not $buildDirectory.PSIsContainer -or ($buildDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Python build generation must be a direct directory.'
    }
    $verificationVenv = Join-Path $buildDirectory.FullName 'verify-rook-venv'
    $verificationRecord = Join-Path $buildDirectory.FullName 'verification-rook.json'
    $verificationPython = Join-Path $verificationVenv 'Scripts/python.exe'
    foreach ($path in @($verificationPython, $verificationRecord)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Sealed wheel verification input missing: $path" }
        if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Sealed wheel verification input is a link: $path" }
    }
    if (Test-Path Env:PYTHONPATH) { throw 'PYTHONPATH must be absent for release payload admission.' }
    $wheelManifest = Get-Content -LiteralPath (Join-Path $RepoRoot 'installer/runtime/python-runtime-manifest.json') -Raw | ConvertFrom-Json
    $sourceCommit = (& git -C $RepoRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $wheelManifest.rook_git_sha -cne $sourceCommit) { throw 'Sealed wheel source commit differs.' }
    $project = Get-Content -LiteralPath (Join-Path $RepoRoot 'mcp_server/pyproject.toml') -Raw
    $sourceVersion = [regex]::Match($project, '(?m)^version\s*=\s*"([^"]+)"').Groups[1].Value
    if (-not $sourceVersion -or $wheelManifest.release_version -cne $sourceVersion) { throw 'Sealed wheel version differs.' }
    $originProbe = @'
import importlib.util, json, pathlib, sys
site = pathlib.Path(sys.argv[1]).resolve() / 'Lib' / 'site-packages'
record = json.loads(pathlib.Path(sys.argv[2]).read_text(encoding='utf-8'))
assert pathlib.Path(record["audit_site_packages"]).resolve() == site
manifest = json.loads(pathlib.Path(sys.argv[3]).read_text(encoding='utf-8'))
assert {key: value for key, value in record.items() if key != "audit_site_packages"} == manifest["verification"]["rook"], 'selected verification record differs from wheel manifest'
assert record["installer_tool"]["name"] == "uv" and record["uv_install_offline_contract"] is True
assert record["uv_cache_removed_before_checks"] is True and record["freeze_matches_locks"] is True
assert record["bytecode_compiled"] is True
assert record["pip_check"] == "No broken requirements found."
assert record["import_record"]["module"] == "rook" and record["import_record"]["origin"] == "site-packages"
spec = importlib.util.find_spec('rook.agent.chat.prime_runtime_artifact')
assert spec is not None and spec.origin and pathlib.Path(spec.origin).resolve().is_relative_to(site), 'verifier is not from sealed-wheel site-packages'
'@
    # Run the probe from a temp file: Windows PowerShell 5.1 re-quotes native arguments and
    # splits an inline script at its embedded double quotes.
    $originProbePath = Join-Path ([IO.Path]::GetTempPath()) ('rook-origin-probe-' + [Guid]::NewGuid().ToString('N') + '.py')
    [IO.File]::WriteAllText($originProbePath, $originProbe)
    try {
        & $verificationPython -I $originProbePath $verificationVenv $verificationRecord (Join-Path $RepoRoot 'installer/runtime/python-runtime-manifest.json')
        $originProbeExit = $LASTEXITCODE
    } finally {
        if (Test-Path -LiteralPath $originProbePath) { [IO.File]::Delete($originProbePath) }
    }
    if ($originProbeExit -ne 0) { throw 'Sealed-wheel verifier origin refused.' }
    & $verificationPython -I -m rook.agent.chat.prime_runtime_artifact verify --runtime-root $PrimeRuntimePayload --expected-runtime-id $payload.Name
    if ($LASTEXITCODE -ne 0) { throw 'Prime runtime payload verification refused.' }
}

function Get-PluginProductVersion {
    param([Parameter(Mandatory = $true)][string]$Path)
    return [string](Get-Item -LiteralPath $Path).VersionInfo.ProductVersion
}

function Get-PluginBridgeAbiVersion {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$MarkerName = 'ROOK_GH_BRIDGE_ABI'
    )
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    $resolved = [System.IO.Path]::GetFullPath($Path)
    $bytes = [System.IO.File]::ReadAllBytes($resolved)
    $text = [System.Text.Encoding]::ASCII.GetString($bytes)
    $pattern = [regex]::Escape($MarkerName) + '=(\d+);'
    $matches = [regex]::Matches($text, $pattern)
    if ($matches.Count -eq 0) { return $null }
    $distinct = @($matches | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
    if ($distinct.Count -ne 1) { return $null }
    return $distinct[0]
}

function Test-RookOwnedPluginPathForDeploy {
    param([string]$CandidatePath)
    if ([string]::IsNullOrWhiteSpace($CandidatePath)) { return $true }
    try {
        $norm = [System.IO.Path]::GetFullPath($CandidatePath.Trim()).TrimEnd('\', '/').ToLowerInvariant()
    } catch {
        return $false
    }
    $appDataNorm = [System.IO.Path]::GetFullPath($AppDataRoot).TrimEnd('\', '/').ToLowerInvariant()
    $repoNorm = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').ToLowerInvariant()
    if ($norm -match '([\\/]rooknative\.rhp|[\\/]rook\.rhp)$') {
        foreach ($prefix in @(
            "$appDataNorm\mcneel\rhinoceros\8.0\plug-ins\rooknative\",
            "$appDataNorm\mcneel\rhinoceros\9.0\plug-ins\rooknative\",
            "$appDataNorm\mcneel\rhinoceros\packages\9.0\rook\",
            "$repoNorm\src\rooknative\bin\",
            "$repoNorm\src\rook\bin\"
        )) {
            if ($norm.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
    }
    return $false
}

function Assert-NoForeignRookRegistrationForHosts {
    param([Parameter(Mandatory = $true)][string[]]$TargetHosts)
    $nativeGuid = 'a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906'
    $companionGuid = 'b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b'
    foreach ($hostMajor in $TargetHosts) {
        $regVer = "$hostMajor.0"
        foreach ($guid in @($nativeGuid, $companionGuid)) {
            $plugInKey = "$RookRegistryRoot\$regVer\Plug-Ins\$guid\PlugIn"
            $prop = Get-ItemProperty -Path $plugInKey -Name 'FileName' -ErrorAction SilentlyContinue
            if ($prop -and -not [string]::IsNullOrWhiteSpace([string]$prop.FileName)) {
                if (-not (Test-RookOwnedPluginPathForDeploy -CandidatePath ([string]$prop.FileName))) {
                    throw "Refusing deploy for Rhino ${regVer}: GUID $guid PlugIn\FileName '$($prop.FileName)' belongs to foreign/rook2 installation."
                }
            }
        }
    }
}

function Get-RegisteredNativePluginState {
    param([string]$RegVer = '8.0')
    $plugInKey = "$RookRegistryRoot\$RegVer\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906\PlugIn"
    $prop = Get-ItemProperty -Path $plugInKey -Name 'FileName' -ErrorAction SilentlyContinue
    if ($null -eq $prop) {
        return [pscustomobject]@{ Exists = $false; Path = $null }
    }
    return [pscustomobject]@{ Exists = $true; Path = [string]$prop.FileName }
}

function Resolve-VcRedistDirsForDeploy {
    if (-not [string]::IsNullOrWhiteSpace($env:ROOK_VCREDIST_ROOT_OVERRIDE)) {
        $crt = Join-Path $env:ROOK_VCREDIST_ROOT_OVERRIDE 'Microsoft.VC143.CRT'
        $mfc = Join-Path $env:ROOK_VCREDIST_ROOT_OVERRIDE 'Microsoft.VC143.MFC'
        return [pscustomobject]@{ CrtDir = $crt; MfcDir = $mfc }
    }
    $vsRoot = 'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Redist\MSVC'
    if (Test-Path -LiteralPath $vsRoot -PathType Container) {
        $dirs = @(Get-ChildItem -LiteralPath $vsRoot -Directory | Sort-Object Name -Descending)
        foreach ($d in $dirs) {
            $crt = Join-Path $d.FullName 'x64\Microsoft.VC143.CRT'
            $mfc = Join-Path $d.FullName 'x64\Microsoft.VC143.MFC'
            if ((Test-Path -LiteralPath (Join-Path $crt 'vcruntime140.dll') -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $mfc 'mfc140u.dll') -PathType Leaf)) {
                return [pscustomobject]@{ CrtDir = $crt; MfcDir = $mfc }
            }
        }
    }
    return $null
}

function Get-ActiveRhino9PackageVersion {
    $manifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
    if (-not (Test-Path -LiteralPath $manifestTxt -PathType Leaf)) {
        throw "Rhino 9 active pointer manifest.txt not found: $manifestTxt. Run full deploy first."
    }
    $activeVer = (Get-Content -LiteralPath $manifestTxt -Raw -Encoding UTF8).Trim()
    Assert-ValidRhino9PackageVersion -Version $activeVer -ContainerRoot $Rhino9PkgBase | Out-Null
    if (-not [string]::IsNullOrWhiteSpace($Rhino9PackageVersion)) {
        Assert-ValidRhino9PackageVersion -Version $Rhino9PackageVersion -ContainerRoot $Rhino9PkgBase | Out-Null
        if ($Rhino9PackageVersion -ne $activeVer) {
            throw "Requested -Rhino9PackageVersion '$Rhino9PackageVersion' does not match active manifest.txt version '$activeVer' for one-sided deploy."
        }
    }
    $activeDir = Join-Path $Rhino9PkgBase $activeVer
    if (-not (Test-Path -LiteralPath $activeDir -PathType Container)) {
        throw "Active Rhino 9 package directory missing: $activeDir"
    }
    return $activeVer
}

function Assert-Rhino9OneSidedActiveGuidAlignment {
    param([Parameter(Mandatory = $true)][string]$ActiveDir)
    $nativeGuid = 'a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906'
    $companionGuid = 'b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b'
    $expectedNative = [System.IO.Path]::GetFullPath((Join-Path $ActiveDir 'RookNative.rhp'))
    $expectedComp = [System.IO.Path]::GetFullPath((Join-Path $ActiveDir 'net8.0\Rook.rhp'))

    $natProp = Get-ItemProperty -Path "$RookRegistryRoot\9.0\Plug-Ins\$nativeGuid\PlugIn" -Name 'FileName' -ErrorAction SilentlyContinue
    if (-not $natProp -or [string]::IsNullOrWhiteSpace([string]$natProp.FileName) -or
        [System.IO.Path]::GetFullPath([string]$natProp.FileName) -ine $expectedNative) {
        $got = if ($natProp) { $natProp.FileName } else { '(missing)' }
        throw "Rhino 9 one-sided preflight failed: native GUID FileName '$got' does not match active package binary '$expectedNative' (run full deploy to realign pointer and GUIDs)."
    }

    $compProp = Get-ItemProperty -Path "$RookRegistryRoot\9.0\Plug-Ins\$companionGuid\PlugIn" -Name 'FileName' -ErrorAction SilentlyContinue
    if (-not $compProp -or [string]::IsNullOrWhiteSpace([string]$compProp.FileName) -or
        [System.IO.Path]::GetFullPath([string]$compProp.FileName) -ine $expectedComp) {
        $got = if ($compProp) { $compProp.FileName } else { '(missing)' }
        throw "Rhino 9 one-sided preflight failed: companion GUID FileName '$got' does not match active package binary '$expectedComp' (run full deploy to realign pointer and GUIDs)."
    }
}

function Get-ExpectedBridgeAbis {
    param([string]$Mode = 'FullDeploy')
    $bridgeCpp = Join-Path $RepoRoot 'src\RookNative\Handlers\GrasshopperProxyHandler.cpp'
    $bridgeH = Join-Path $RepoRoot 'src\RookNative\Handlers\GrasshopperProxyHandler.h'
    $registrarCs = Join-Path $RepoRoot 'src\Rook\InternalBridge\NativeGhBridgeRegistrar.cs'
    $gh2LoaderCs = Join-Path $RepoRoot 'src\Rook\InternalBridge\NativeGh2BridgeLoader.cs'

    foreach ($reqBridge in @($bridgeCpp, $bridgeH, $registrarCs, $gh2LoaderCs)) {
        if (-not (Test-Path -LiteralPath $reqBridge -PathType Leaf)) {
            throw "Required bridge source file is missing: $reqBridge. Refusing $Mode deployment."
        }
    }

    $cppText = Get-Content -LiteralPath $bridgeCpp -Raw
    $csText = Get-Content -LiteralPath $registrarCs -Raw
    $gh2CsText = Get-Content -LiteralPath $gh2LoaderCs -Raw
    $cppAbi = if ($cppText -match '(?m)\bkGhBridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
    $csAbi = if ($csText -match '(?m)\bBridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
    $cppGh2Abi = if ($cppText -match '(?m)\bkGh2BridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
    $csGh2Abi = if ($gh2CsText -match '(?m)\bGh2BridgeAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
    if ([string]::IsNullOrEmpty($cppAbi) -or [string]::IsNullOrEmpty($csAbi) -or $cppAbi -ne $csAbi) {
        throw "Bridge ABI source mismatch: RookNative ($cppAbi) != Rook ($csAbi). Refusing $Mode deployment."
    }
    if ([string]::IsNullOrEmpty($cppGh2Abi) -or [string]::IsNullOrEmpty($csGh2Abi) -or $cppGh2Abi -ne $csGh2Abi) {
        throw "GH2 Bridge ABI source mismatch: RookNative ($cppGh2Abi) != Rook ($csGh2Abi). Refusing $Mode deployment."
    }
    return [pscustomobject]@{
        Gh1 = $cppAbi
        Gh2 = $cppGh2Abi
        BridgeCpp = $bridgeCpp
        BridgeH = $bridgeH
        RegistrarCs = $registrarCs
    }
}

function Assert-DualBridgeMarkersPair {
    param(
        [Parameter(Mandatory = $true)][string]$NativePath,
        [Parameter(Mandatory = $true)][string]$CompanionPath,
        [Parameter(Mandatory = $true)][string]$ExpectedGh1Abi,
        [Parameter(Mandatory = $true)][string]$ExpectedGh2Abi,
        [Parameter(Mandatory = $true)][string]$Label
    )
    $n1 = Get-PluginBridgeAbiVersion -Path $NativePath -MarkerName 'ROOK_GH_BRIDGE_ABI'
    $c1 = Get-PluginBridgeAbiVersion -Path $CompanionPath -MarkerName 'ROOK_GH_BRIDGE_ABI'
    if ($n1 -ne $ExpectedGh1Abi -or $c1 -ne $ExpectedGh1Abi) {
        throw "${Label} GH1 bridge ABI mismatch: native='$n1', companion='$c1', expected='$ExpectedGh1Abi'."
    }
    $n2 = Get-PluginBridgeAbiVersion -Path $NativePath -MarkerName 'ROOK_GH2_BRIDGE_ABI'
    $c2 = Get-PluginBridgeAbiVersion -Path $CompanionPath -MarkerName 'ROOK_GH2_BRIDGE_ABI'
    if ($n2 -ne $ExpectedGh2Abi -or $c2 -ne $ExpectedGh2Abi) {
        throw "${Label} GH2 bridge ABI mismatch: native='$n2', companion='$c2', expected='$ExpectedGh2Abi'."
    }
}

function Assert-OneSidedBridgeCompatibility {
    param(
        [ValidateSet('ManagedOnly', 'NativeOnly')][string]$Mode,
        [string[]]$TargetHosts = @('8')
    )

    $abis = Get-ExpectedBridgeAbis -Mode "-$Mode"
    $cppAbi = $abis.Gh1
    $csAbi = $abis.Gh1
    $cppGh2Abi = $abis.Gh2
    $bridgeCpp = $abis.BridgeCpp
    $bridgeH = $abis.BridgeH
    $registrarCs = $abis.RegistrarCs

    if ($TargetHosts -contains '8') {
        Assert-NoForeignRookRegistrationForHosts -TargetHosts @('8')
        if ($Mode -eq 'ManagedOnly') {
            $installedNative = Join-Path $PluginDir 'RookNative.rhp'
            if (-not (Test-Path -LiteralPath $installedNative -PathType Leaf)) {
                throw "Managed-only deploy requires an already installed compatible RookNative.rhp at $installedNative. Run full deploy."
            }
            $nativeTargets = New-Object System.Collections.Generic.List[string]
            $nativeTargets.Add($installedNative)
            $regNativeState = Get-RegisteredNativePluginState -RegVer '8.0'
            if ($regNativeState.Exists) {
                if ([string]::IsNullOrWhiteSpace($regNativeState.Path) -or -not (Test-Path -LiteralPath $regNativeState.Path -PathType Leaf)) {
                    throw "Managed-only deploy found invalid or missing registered RookNative.rhp path ('$($regNativeState.Path)'). Run full deploy."
                }
                if (-not ($nativeTargets | Where-Object { $_ -ieq $regNativeState.Path })) {
                    $nativeTargets.Add($regNativeState.Path)
                }
            }

            $nativeSemvers = New-Object System.Collections.Generic.List[string]
            foreach ($nativeTarget in $nativeTargets) {
                $nativeItem = Get-Item -LiteralPath $nativeTarget
                foreach ($bridgePath in @($bridgeCpp, $bridgeH)) {
                    if ((Get-Item -LiteralPath $bridgePath).LastWriteTimeUtc -gt $nativeItem.LastWriteTimeUtc) {
                        throw "Installed RookNative.rhp ($nativeTarget) predates $bridgePath. Run full deploy."
                    }
                }
                $nVer = Get-PluginProductVersion -Path $nativeTarget
                $nSem = if ($nVer -match '^(\d+\.\d+\.\d+)') { $Matches[1] } else { $null }
                $nativeAbi = Get-PluginBridgeAbiVersion -Path $nativeTarget
                if ($nativeAbi -ne $cppAbi) {
                    throw "Managed-only bridge ABI mismatch: native '$nativeTarget' reports ABI '$nativeAbi', expected '$cppAbi'. Run full deploy."
                }
                $nativeSemvers.Add($nSem)
            }
            $registrarUtc = (Get-Item -LiteralPath $registrarCs).LastWriteTimeUtc

            foreach ($runtime in $ManagedCompanionRuntimes) {
                $builtRhp = Join-Path $RepoRoot "src\Rook\bin\$Configuration\$runtime\Rook.rhp"
                $installedRhp = Join-Path $PluginDir "$runtime\Rook.rhp"
                foreach ($p in @($builtRhp, $installedRhp)) {
                    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
                        throw "Managed-only requires existing build and installed companions: $p"
                    }
                }
                if ($registrarUtc -gt (Get-Item -LiteralPath $builtRhp).LastWriteTimeUtc) {
                    throw "Built $runtime\Rook.rhp predates $registrarCs. Rebuild without -SkipBuild or run full deploy."
                }
                $mVer = Get-PluginProductVersion -Path $builtRhp
                $mSem = if ($mVer -match '^(\d+\.\d+\.\d+)') { $Matches[1] } else { $null }
                foreach ($nSem in $nativeSemvers) {
                    if ([string]::IsNullOrEmpty($nSem) -or [string]::IsNullOrEmpty($mSem) -or $nSem -ne $mSem) {
                        throw "Managed-only version mismatch between native ('$nSem') and $runtime\Rook.rhp ('$mVer'). Run full deploy."
                    }
                }
                $builtAbi = Get-PluginBridgeAbiVersion -Path $builtRhp
                if ($builtAbi -ne $csAbi) {
                    throw "Managed-only bridge ABI mismatch: built $runtime\Rook.rhp reports ABI '$builtAbi', expected '$csAbi'."
                }
            }
            if (Test-Path -LiteralPath (Join-Path $RepoRoot 'src\RookCad\RookCad.csproj') -PathType Leaf) {
                $builtRookCad = Join-Path $RepoRoot "src\Rook\bin\$Configuration\net8.0\RookCad.dll"
                $installedRookCad = Join-Path $PluginDir 'net8.0\RookCad.dll'
                if (-not (Test-Path -LiteralPath $builtRookCad -PathType Leaf) -or
                    -not (Test-Path -LiteralPath $installedRookCad -PathType Leaf) -or
                    (Get-FileHash -LiteralPath $builtRookCad -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $installedRookCad -Algorithm SHA256).Hash) {
                    throw "Managed-only dependency differs: net8.0\RookCad.dll. Run full deploy."
                }
            }
        } else {
            $installedCad = Join-Path $PluginDir 'net8.0\RookCad.dll'
            if ((Test-Path -LiteralPath (Join-Path $RepoRoot 'src\RookCad\RookCad.csproj') -PathType Leaf) -and
                -not (Test-Path -LiteralPath $installedCad -PathType Leaf)) {
                throw "Native-only deploy requires installed net8.0\RookCad.dll at $installedCad. Run full deploy."
            }
            $companionReg = Get-ItemProperty -Path "$RookRegistryRoot\8.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn" -Name 'FileName' -ErrorAction SilentlyContinue
            if (-not $companionReg -or [string]::IsNullOrWhiteSpace([string]$companionReg.FileName) -or
                -not (Test-Path -LiteralPath ([string]$companionReg.FileName) -PathType Leaf)) {
                throw "Native-only preserve-companion registration requires an existing valid Rhino 8 companion registration. Run full deploy."
            }
            $builtNative = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64\RookNative.rhp"
            if (-not (Test-Path -LiteralPath $builtNative -PathType Leaf)) {
                throw "Native-only deploy requires built RookNative.rhp at $builtNative."
            }
            $builtNativeAbi = Get-PluginBridgeAbiVersion -Path $builtNative
            if ($builtNativeAbi -ne $cppAbi) {
                throw "Native-only bridge ABI mismatch: built RookNative.rhp reports ABI '$builtNativeAbi', expected '$cppAbi'."
            }
            $nVer = Get-PluginProductVersion -Path $builtNative
            $nSem = if ($nVer -match '^(\d+\.\d+\.\d+)') { $Matches[1] } else { $null }
            foreach ($runtime in $ManagedCompanionRuntimes) {
                $targetCompanionPath = Join-Path $PluginDir "$runtime\Rook.rhp"
                if (-not (Test-Path -LiteralPath $targetCompanionPath -PathType Leaf)) {
                    throw "Native-only deploy requires installed companion binary at $targetCompanionPath. Run full deploy."
                }
                $mVer = Get-PluginProductVersion -Path $targetCompanionPath
                $mSem = if ($mVer -match '^(\d+\.\d+\.\d+)') { $Matches[1] } else { $null }
                if ([string]::IsNullOrEmpty($nSem) -or [string]::IsNullOrEmpty($mSem) -or $nSem -ne $mSem) {
                    throw "Native-only version mismatch between built RookNative.rhp ('$nVer') and '$targetCompanionPath' ('$mVer')."
                }
                $companionAbi = Get-PluginBridgeAbiVersion -Path $targetCompanionPath
                if ($companionAbi -ne $csAbi) {
                    throw "Native-only bridge ABI mismatch: '$targetCompanionPath' reports ABI '$companionAbi', expected '$csAbi'."
                }
            }
        }
    }

    if ($TargetHosts -contains '9') {
        Assert-NoForeignRookRegistrationForHosts -TargetHosts @('9')
        $activeVer = Get-ActiveRhino9PackageVersion
        $activeDir = Join-Path $Rhino9PkgBase $activeVer
        Assert-Rhino9OneSidedActiveGuidAlignment -ActiveDir $activeDir

        $activeNative = Join-Path $activeDir 'RookNative.rhp'
        $activeCompanion = Join-Path $activeDir 'net8.0\Rook.rhp'
        foreach ($p in @($activeNative, $activeCompanion)) {
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
                throw "Rhino 9 one-sided deploy requires installed active binary: $p"
            }
        }

        if ($Mode -eq 'ManagedOnly') {
            $builtRhp = Join-Path $RepoRoot "src\Rook\bin\$Configuration\net8.0\Rook.rhp"
            if (-not (Test-Path -LiteralPath $builtRhp -PathType Leaf)) {
                throw "Rhino 9 Managed-only requires built net8.0\Rook.rhp: $builtRhp"
            }
            Assert-DualBridgeMarkersPair -NativePath $activeNative -CompanionPath $builtRhp -ExpectedGh1Abi $cppAbi -ExpectedGh2Abi $cppGh2Abi -Label 'Rhino 9 Managed-only'
            $builtNet8Dir = Split-Path -Parent $builtRhp
            $activeNet8Dir = Split-Path -Parent $activeCompanion
            $depsToMatch = New-Object System.Collections.Generic.List[object]
            foreach ($dll in @(Get-ChildItem -LiteralPath $builtNet8Dir -File -Force -Filter '*.dll')) {
                $depsToMatch.Add([pscustomobject]@{ Src = $dll.FullName; Dst = (Join-Path $activeNet8Dir $dll.Name); Label = $dll.Name })
            }
            foreach ($cfgName in @('Rook.deps.json', 'Rook.runtimeconfig.json')) {
                $depsToMatch.Add([pscustomobject]@{ Src = (Join-Path $builtNet8Dir $cfgName); Dst = (Join-Path $activeNet8Dir $cfgName); Label = $cfgName })
            }
            $gh2BuiltDir = Join-Path $RepoRoot "src\Rook.Gh2\bin\$Configuration\net8.0-windows"
            if (Test-Path -LiteralPath $gh2BuiltDir -PathType Container) {
                foreach ($gh2Name in @('Rook.Gh2.dll', 'Rook.Gh2.deps.json', 'Rook.Gh2.Reader.dll', 'Rook.Gh2.Support.dll', 'Rook.Gh2.GraphRoots.dll')) {
                    $depsToMatch.Add([pscustomobject]@{ Src = (Join-Path $gh2BuiltDir $gh2Name); Dst = (Join-Path $activeNet8Dir $gh2Name); Label = $gh2Name })
                }
            }
            foreach ($dep in $depsToMatch) {
                if (-not (Test-Path -LiteralPath $dep.Src -PathType Leaf) -or
                    -not (Test-Path -LiteralPath $dep.Dst -PathType Leaf) -or
                    (Get-FileHash -LiteralPath $dep.Src -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $dep.Dst -Algorithm SHA256).Hash) {
                    throw "Rhino 9 Managed-only dependency differs: $($dep.Label). Run full deploy."
                }
            }
        } else {
            $builtNative = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64\RookNative.rhp"
            if (-not (Test-Path -LiteralPath $builtNative -PathType Leaf)) {
                throw "Rhino 9 Native-only requires built RookNative.rhp: $builtNative"
            }
            Assert-DualBridgeMarkersPair -NativePath $builtNative -CompanionPath $activeCompanion -ExpectedGh1Abi $cppAbi -ExpectedGh2Abi $cppGh2Abi -Label 'Rhino 9 Native-only'
        }
    }
}

function Deploy-ManagedOnlyPayload {
    param([string[]]$TargetHosts = @('8'))
    Assert-OneSidedBridgeCompatibility -Mode 'ManagedOnly' -TargetHosts $TargetHosts
    $copies = @()
    if ($TargetHosts -contains '8') {
        foreach ($runtime in $ManagedCompanionRuntimes) {
            $sourceDir = Join-Path $RepoRoot "src\Rook\bin\$Configuration\$runtime"
            $targetDir = Join-Path $PluginDir $runtime
            foreach ($name in @('Rook.rhp', 'Rook.pdb')) {
                $source = Join-Path $sourceDir $name
                if (Test-Path -LiteralPath $source -PathType Leaf) {
                    $copies += [pscustomobject]@{
                        Source = $source
                        Destination = Join-Path $targetDir $name
                        Hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
                    }
                }
            }
        }
    }
    if ($TargetHosts -contains '9') {
        $activeVer = Get-ActiveRhino9PackageVersion
        $targetNet8 = Join-Path (Join-Path $Rhino9PkgBase $activeVer) 'net8.0'
        $sourceNet8 = Join-Path $RepoRoot "src\Rook\bin\$Configuration\net8.0"
        foreach ($name in @('Rook.rhp', 'Rook.pdb')) {
            $source = Join-Path $sourceNet8 $name
            if (Test-Path -LiteralPath $source -PathType Leaf) {
                $copies += [pscustomobject]@{
                    Source = $source
                    Destination = Join-Path $targetNet8 $name
                    Hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
                }
            }
        }
    }
    Assert-NoRunningRhino
    foreach ($copy in $copies) {
        Copy-RequiredFile $copy.Source $copy.Destination
        if ((Get-FileHash -LiteralPath $copy.Destination -Algorithm SHA256).Hash -ne $copy.Hash) {
            throw "Managed-only installed byte verification failed: $($copy.Destination)"
        }
        Write-Host "Verified SHA256 $($copy.Hash) $($copy.Destination)"
    }
}

function Register-NativeOnlyPlugins {
    $register = Join-Path $RepoRoot 'scripts\register-rooknative-suite.ps1'
    & $register -RhinoRegVersion '8.0' -RegistryRoot $RookRegistryRoot -NativeRhpPath (Join-Path $PluginDir 'RookNative.rhp') -NativeOnlyPreserveCompanion -SkipChatManifest
    if ($LASTEXITCODE -ne 0) {
        throw "Rhino 8 native-only registration failed with exit code $LASTEXITCODE"
    }
}

function Deploy-NativeOnlyHostsPayload {
    param([string[]]$TargetHosts = @('8'))
    Assert-NoRunningRhino
    Assert-OneSidedBridgeCompatibility -Mode 'NativeOnly' -TargetHosts $TargetHosts
    $nativeDir = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64"
    $register = Join-Path $RepoRoot 'scripts\register-rooknative-suite.ps1'

    if ($TargetHosts -contains '8') {
        Deploy-NativePayload
        Register-NativeOnlyPlugins
    }
    if ($TargetHosts -contains '9') {
        $activeVer = Get-ActiveRhino9PackageVersion
        $activeDir = Join-Path $Rhino9PkgBase $activeVer
        Copy-RequiredFile (Join-Path $nativeDir 'RookNative.rhp') (Join-Path $activeDir 'RookNative.rhp')
        Copy-OptionalFile (Join-Path $nativeDir 'RookNative.pdb') (Join-Path $activeDir 'RookNative.pdb')
        & $register -RhinoRegVersion '9.0' -RegistryRoot $RookRegistryRoot -NativeRhpPath (Join-Path $activeDir 'RookNative.rhp') -NativeOnlyPreserveCompanion -SkipChatManifest
        if ($LASTEXITCODE -ne 0) {
            throw "Rhino 9 native-only registration failed with exit code $LASTEXITCODE"
        }
    }
}

function Stage-PrimeRuntimePayload {
    $parent = Join-Path $InstallRoot 'prime/.incoming'
    New-Item -ItemType Directory -Force -Path $parent | Out-Null
    $incoming = Join-Path $parent ([Guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $incoming) { throw 'Incoming Prime generation already exists.' }
    Copy-Item -LiteralPath $PrimeRuntimePayload -Destination $incoming -Recurse
    return $incoming
}

function Invoke-PostInstallConfig {
    $python = Resolve-BootstrapPython
    $postInstall = Join-Path $InstallRoot 'post_install.py'
    $args = @(
        $postInstall,
        '--install-dir', $InstallRoot,
        '--runtime-root', $RuntimeRoot,
        '--mcp-server-dir', (Join-Path $InstallRoot 'mcp_server'),
        '--prime-incoming-dir', $PrimeIncomingDir,
        '--claude',
        '--codex',
        '--antigravity',
        '--plugins',
        '--skip-chat-manifest',
        '--skip-validation'
    )
    if (Test-Path $ChirpInstallRoot) {
        $args += @('--chirp-dir', $ChirpInstallRoot)
        if ($SkipChirpInstall) {
            $args += '--skip-chirp-install'
        }
    }

    $saved = @{}
    foreach ($k in @('APPDATA', 'LOCALAPPDATA', 'USERPROFILE')) {
        $saved[$k] = [Environment]::GetEnvironmentVariable($k)
    }
    try {
        [Environment]::SetEnvironmentVariable('APPDATA', $AppDataRoot)
        [Environment]::SetEnvironmentVariable('LOCALAPPDATA', $LocalAppDataRoot)
        [Environment]::SetEnvironmentVariable('USERPROFILE', $UserHomeRoot)
        & $python @args
        if ($LASTEXITCODE -ne 0) {
            throw "post_install.py config refresh failed with exit code $LASTEXITCODE"
        }
    } finally {
        foreach ($k in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($k, $saved[$k])
        }
    }
}

function Install-ReleaseSourceIntoVenv {
    # Local-deploy coherence: make the release venv's importable `rook` match the
    # just-synced source. Preserve wheel-packaged _contracts/_bundled and mirror
    # sibling gh2 reader/support packages so upgrades from older wheels succeed under -I.
    $sourceRook = Join-Path $InstallRoot 'mcp_server\src\rook'
    $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
    $sitePackages = Join-Path $venvRoot 'Lib\site-packages'
    $destRook = Join-Path $sitePackages 'rook'

    if (-not (Test-Path (Join-Path $sourceRook 'server.py'))) {
        throw "Release source mirror: rook package not found at $sourceRook (Sync-AppPayload must run first)."
    }
    if (-not (Test-Path $VenvPython)) {
        throw "Release source mirror: release venv python not found at $VenvPython (Invoke-PostInstallConfig must run first)."
    }

    Write-Host "Mirroring current rook source into the release venv site-packages (offline; robocopy /MIR)..."
    Write-Host "  source: $sourceRook"
    Write-Host "  dest:   $destRook"
    Sync-Directory $sourceRook $destRook -ExtraExcludeDirs @('_contracts', '_bundled')

    $contractsDest = Join-Path $destRook 'gh2_index\_contracts'
    New-Item -ItemType Directory -Force -Path $contractsDest | Out-Null
    foreach ($contractName in @('examined-types-table.json', 'limits.json', 'refusal-codes.json', 'inspection-result.schema.json')) {
        $contractSrc = Join-Path $RepoRoot "gh2\contracts\$contractName"
        if (Test-Path -LiteralPath $contractSrc -PathType Leaf) {
            Copy-RequiredFile $contractSrc (Join-Path $contractsDest $contractName)
        }
    }

    $gh2KnowledgeSrc = Join-Path $RepoRoot 'knowledge\gh2'
    if (Test-Path -LiteralPath $gh2KnowledgeSrc -PathType Container) {
        Sync-Directory $gh2KnowledgeSrc (Join-Path $destRook 'gh2_knowledge\_bundled') -ExtraExcludeDirs @('sessions')
    }

    $gh2ReaderSrc = Join-Path $RepoRoot 'gh2\reader-py\rook_gh2_reader'
    if (Test-Path -LiteralPath $gh2ReaderSrc -PathType Container) {
        Sync-Directory $gh2ReaderSrc (Join-Path $sitePackages 'rook_gh2_reader')
    }

    $gh2SupportSrc = Join-Path $RepoRoot 'gh2\support-py\rook_gh2_support'
    if (Test-Path -LiteralPath $gh2SupportSrc -PathType Container) {
        Sync-Directory $gh2SupportSrc (Join-Path $sitePackages 'rook_gh2_support')
    }
}

function Register-Plugins {
    param([string[]]$TargetHosts = @('8'))
    $register = Join-Path $RepoRoot 'scripts\register-rooknative-suite.ps1'
    if ($TargetHosts -contains '8') {
        & $register -RhinoRegVersion '8.0' -RegistryRoot $RookRegistryRoot -NativeRhpPath (Join-Path $PluginDir 'RookNative.rhp') -CompanionRhpPath (Join-Path $PluginDir 'net8.0\Rook.rhp') -SkipChatManifest
        if ($LASTEXITCODE -ne 0) {
            throw "Rhino 8 suite registration failed with exit code $LASTEXITCODE"
        }
    }
}

function New-ChatServiceManifestJson {
    param([Parameter(Mandatory = $true)]$Contract)

    $manifest = [ordered]@{
        pythonPath = $Contract.PythonPath
        workingDirectory = $Contract.WorkingDirectory
        module = 'rook.agent.chat.service_main'
        owner = 'rhino-panel'
        pythonPathEntries = @($Contract.PythonPathEntries)
        environment = [ordered]@{
            PYTHONHOME = ''
            ROOK_INSTALL_ROOT = $Contract.InstallRoot.Replace('\', '/')
            ROOK_DATA_DIR = $Contract.DataRoot.Replace('\', '/')
            ROOK_MODE = $Contract.Mode
            DSPY_CACHEDIR = (Join-Path $Contract.DataRoot 'dspy-cache').Replace('\', '/')
            ROOK_DSPY_RESTRICT_PICKLE = '1'
            CHIRP_HOME = $ChirpInstallRoot.Replace('\', '/')
        }
    }

    if ($Contract.IsDev) {
        $manifest.environment.ROOK_PROJECT_ROOT = $Contract.ProjectRoot.Replace('\', '/')
    } else {
        $manifest.environment.PYTHONPATH = ''
    }

    return ($manifest | ConvertTo-Json -Depth 6)
}

function Write-ChatServiceManifestsForPluginDir {
    param(
        [Parameter(Mandatory = $true)][string]$TargetPluginDir,
        [Parameter(Mandatory = $true)][string]$JsonContent,
        [Parameter(Mandatory = $true)][string[]]$Runtimes,
        [Parameter(Mandatory = $true)]$Contract
    )

    $targets = @((Join-Path $TargetPluginDir 'RookChatService.json'))
    foreach ($runtime in $Runtimes) {
        $runtimeDir = Join-Path $TargetPluginDir $runtime
        if (Test-Path -LiteralPath $runtimeDir -PathType Container) {
            $targets += Join-Path $runtimeDir 'RookChatService.json'
        }
    }

    foreach ($manifestPath in $targets) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $manifestPath) | Out-Null
        [System.IO.File]::WriteAllText($manifestPath, $JsonContent, [System.Text.UTF8Encoding]::new($false))
        Write-Host "Wrote chat service manifest: $manifestPath"
    }

    $mcpSrcHint = Join-Path $TargetPluginDir 'rook-mcp-src.txt'
    if ($Contract.IsDev -and @($Contract.PythonPathEntries).Count -gt 0) {
        [System.IO.File]::WriteAllText($mcpSrcHint, [string]@($Contract.PythonPathEntries)[0], [System.Text.UTF8Encoding]::new($false))
    } elseif (Test-Path -LiteralPath $mcpSrcHint -PathType Leaf) {
        Remove-Item -LiteralPath $mcpSrcHint -Force
    }
}

function Write-ChatServiceManifests {
    param(
        [Parameter(Mandatory = $true)]$Contract,
        [string[]]$TargetHosts = @('8')
    )

    $json = New-ChatServiceManifestJson -Contract $Contract
    if ($TargetHosts -contains '8') {
        $targets = @((Join-Path $PluginDir 'RookChatService.json'))
        foreach ($runtime in $ManagedCompanionRuntimes) {
            $runtimeDir = Join-Path $PluginDir $runtime
            if (Test-Path $runtimeDir) {
                $targets += Join-Path (Join-Path $PluginDir $runtime) 'RookChatService.json'
            }
        }
        foreach ($manifestPath in $targets) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $manifestPath) | Out-Null
            Set-Content -LiteralPath $manifestPath -Value $json -Encoding UTF8
            Write-Host "Wrote chat service manifest: $manifestPath"
        }
        $mcpSrcHint = Join-Path $PluginDir 'rook-mcp-src.txt'
        if ($Contract.IsDev -and @($Contract.PythonPathEntries).Count -gt 0) {
            [System.IO.File]::WriteAllText($mcpSrcHint, [string]@($Contract.PythonPathEntries)[0], [System.Text.UTF8Encoding]::new($false))
        } elseif (Test-Path -LiteralPath $mcpSrcHint -PathType Leaf) {
            Remove-Item -LiteralPath $mcpSrcHint -Force
        }
    }
    if ($TargetHosts -contains '9') {
        $manifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
        if (Test-Path -LiteralPath $manifestTxt -PathType Leaf) {
            $ver = (Get-Content -LiteralPath $manifestTxt -Raw -Encoding UTF8).Trim()
            Assert-ValidRhino9PackageVersion -Version $ver -ContainerRoot $Rhino9PkgBase | Out-Null
            $activeDir = Join-Path $Rhino9PkgBase $ver
            if (Test-Path -LiteralPath $activeDir -PathType Container) {
                Write-ChatServiceManifestsForPluginDir -TargetPluginDir $activeDir -JsonContent $json -Runtimes @('net8.0') -Contract $Contract
            }
        }
    }
}

function Test-EffectiveRuntime {
    param([Parameter(Mandatory = $true)]$Contract)

    if (-not (Test-Path $Contract.PythonPath)) {
        throw "Runtime Python not found: $($Contract.PythonPath)"
    }

    $envKeys = @('ROOK_INSTALL_ROOT', 'ROOK_DATA_DIR', 'ROOK_MODE', 'ROOK_PROJECT_ROOT', 'PYTHONPATH', 'APPDATA', 'LOCALAPPDATA', 'USERPROFILE')
    $savedEnv = @{}
    foreach ($key in $envKeys) {
        $savedEnv[$key] = [Environment]::GetEnvironmentVariable($key)
    }

    $checkPath = $null
    try {
        $env:APPDATA = $AppDataRoot
        $env:LOCALAPPDATA = $LocalAppDataRoot
        $env:USERPROFILE = $UserHomeRoot
        $env:ROOK_INSTALL_ROOT = $Contract.InstallRoot.Replace('\', '/')
        $env:ROOK_DATA_DIR = $Contract.DataRoot.Replace('\', '/')
        $env:ROOK_MODE = $Contract.Mode
        if ($Contract.IsDev) {
            $env:ROOK_PROJECT_ROOT = $Contract.ProjectRoot.Replace('\', '/')
        } else {
            Remove-Item Env:\ROOK_PROJECT_ROOT -ErrorAction SilentlyContinue
        }
        $env:PYTHONPATH = (@($Contract.PythonPathEntries) -join [IO.Path]::PathSeparator)

        if ($Contract.IsDev) {
            $expectedRookPrefix = Join-Path $Contract.WorkingDirectory 'src\rook'
        } else {
            # Release venv site-packages: <PythonPath>\..\..\Lib\site-packages\rook
            $venvRoot = Split-Path -Parent (Split-Path -Parent $Contract.PythonPath)
            $expectedRookPrefix = Join-Path $venvRoot 'Lib\site-packages\rook'
        }
        $requireTools = if ($Contract.IsDev) { 'False' } else { 'True' }
        $check = @"
import json
from rook.runtime_paths import resolve_runtime_paths
import rook
import rook.server
import msal
from importlib.metadata import version
if version('msal') != '1.39.0':
    raise SystemExit('vertex_auth_dependency_version')
paths = resolve_runtime_paths()
payload = {
    "rook_file": rook.__file__,
    "rook_server_file": rook.server.__file__,
    "mode": paths.mode,
    "install_root": str(paths.install_root),
    "data_root": str(paths.data_root),
    "mcp_server_dir": str(paths.mcp_server_dir),
}
print(json.dumps(payload, sort_keys=True))
if paths.mode != "$($Contract.Mode)":
    raise SystemExit("ROOK_MODE did not resolve to $($Contract.Mode)")
if str(paths.install_root).replace("\\", "/").lower() != r"$($Contract.InstallRoot.Replace('\','/').ToLowerInvariant())":
    raise SystemExit("ROOK_INSTALL_ROOT mismatch")
if str(paths.data_root).replace("\\", "/").lower() != r"$($Contract.DataRoot.Replace('\','/').ToLowerInvariant())":
    raise SystemExit("ROOK_DATA_DIR mismatch")
expected_rook_prefix = r"$($expectedRookPrefix.Replace('\','/').ToLowerInvariant())"
actual_rook_file = str(rook.__file__).replace("\\", "/").lower()
actual_server_file = str(rook.server.__file__).replace("\\", "/").lower()
if not actual_rook_file.startswith(expected_rook_prefix):
    raise SystemExit(f"rook imported from stale location: {rook.__file__}")
if not actual_server_file.startswith(expected_rook_prefix):
    raise SystemExit(f"rook.server imported from stale location: {rook.server.__file__}")
if $($requireTools):
    import asyncio
    from rook.server import list_tools
    names = {t.name for t in asyncio.run(list_tools())}
    required = {
        "rhino_2d_to_3d_models",
        "rhino_2d_to_3d_submit",
        "rhino_2d_to_3d_jobs",
        "rhino_2d_to_3d_status",
        "rhino_2d_to_3d_cancel",
        "rhino_2d_to_3d_result",
        "rhino_2d_to_3d_import",
    }
    missing = sorted(required - names)
    if missing:
        raise SystemExit(f"release MCP missing reconstruction tools: {missing}")
"@

        $checkPath = Join-Path $env:TEMP 'rook_deploy_local_testing_check.py'
        Set-Content -Path $checkPath -Value $check -Encoding UTF8
        & $Contract.PythonPath $checkPath
        if ($LASTEXITCODE -ne 0) {
            throw "Runtime verification failed."
        }
    } finally {
        if ($checkPath) {
            Remove-Item -LiteralPath $checkPath -ErrorAction SilentlyContinue
        }
        foreach ($key in $envKeys) {
            [Environment]::SetEnvironmentVariable($key, $savedEnv[$key])
        }
    }
}

function Normalize-PathForCompare {
    param([string]$PathValue)
    return $PathValue.Replace('\', '/').TrimEnd('/').ToLowerInvariant()
}

function Assert-RookMcpEntry {
    param(
        [Parameter(Mandatory = $true)][string]$ConfigPath,
        [Parameter(Mandatory = $true)]$Entry
    )

    $expectedCommand = Normalize-PathForCompare $VenvPython
    $expectedCwd = Normalize-PathForCompare (Join-Path $InstallRoot 'mcp_server')
    $expectedInstallRoot = Normalize-PathForCompare $InstallRoot
    $expectedDataRoot = Normalize-PathForCompare $DataRoot
    $expectedChirpHome = Normalize-PathForCompare $ChirpInstallRoot

    if (-not $Entry) {
        throw "Missing Rook MCP entry in $ConfigPath"
    }

    $command = Get-ObjectValue -ObjectValue $Entry -Key 'command'
    $argsValue = Get-ObjectValue -ObjectValue $Entry -Key 'args'
    $cwd = Get-ObjectValue -ObjectValue $Entry -Key 'cwd'
    $envBlock = Get-ObjectValue -ObjectValue $Entry -Key 'env'

    if ((Normalize-PathForCompare ([string]$command)) -ne $expectedCommand) {
        throw "Rook MCP command mismatch in $ConfigPath`: $command"
    }

    $args = @($argsValue)
    if ($args.Count -ne 2 -or $args[0] -ne '-m' -or $args[1] -ne 'rook') {
        throw "Rook MCP args mismatch in $ConfigPath`: $($args -join ' ')"
    }

    if ((Normalize-PathForCompare ([string]$cwd)) -ne $expectedCwd) {
        throw "Rook MCP cwd mismatch in $ConfigPath`: $cwd"
    }

    if (-not $envBlock) {
        throw "Missing Rook MCP env block in $ConfigPath"
    }

    $expectedEnv = @{
        ROOK_INSTALL_ROOT = $expectedInstallRoot
        ROOK_DATA_DIR = $expectedDataRoot
        ROOK_MODE = 'release'
        CHIRP_HOME = $expectedChirpHome
    }

    foreach ($key in $expectedEnv.Keys) {
        $actual = [string](Get-ObjectValue -ObjectValue $envBlock -Key $key)
        if ($key -eq 'ROOK_MODE') {
            if ($actual -ne $expectedEnv[$key]) {
                throw "Rook MCP env $key mismatch in $ConfigPath`: $actual"
            }
        } elseif ((Normalize-PathForCompare $actual) -ne $expectedEnv[$key]) {
            throw "Rook MCP env $key mismatch in $ConfigPath`: $actual"
        }
    }
}

function Get-ObjectValue {
    param(
        [Parameter(Mandatory = $true)]$ObjectValue,
        [Parameter(Mandatory = $true)][string]$Key
    )

    if ($ObjectValue -is [System.Collections.IDictionary]) {
        return $ObjectValue[$Key]
    }

    $property = $ObjectValue.PSObject.Properties[$Key]
    if ($property) {
        return $property.Value
    }

    return $null
}

function Get-CodexRookMcpEntry {
    param([string]$ConfigPath)

    $entry = [ordered]@{
        command = $null
        args = @()
        cwd = $null
        env = [ordered]@{}
    }

    $section = ''
    foreach ($line in Get-Content -LiteralPath $ConfigPath) {
        $trimmed = $line.Trim()
        if (-not $trimmed -or $trimmed.StartsWith('#')) {
            continue
        }
        if ($trimmed -match '^\[(.+)\]$') {
            $section = $matches[1]
            continue
        }
        if ($section -ne 'mcp_servers.rook' -and $section -ne 'mcp_servers.rook.env') {
            continue
        }
        if ($trimmed -notmatch '^([A-Za-z0-9_]+)\s*=\s*(.+)$') {
            continue
        }

        $key = $matches[1]
        $rawValue = $matches[2].Trim()
        if ($rawValue.StartsWith('"') -and $rawValue.EndsWith('"')) {
            $value = $rawValue.Substring(1, $rawValue.Length - 2).Replace('\\"', '"').Replace('\\\\', '\')
        } elseif ($rawValue.StartsWith('[') -and $rawValue.EndsWith(']')) {
            $inner = $rawValue.Substring(1, $rawValue.Length - 2)
            $value = @()
            if ($inner.Trim()) {
                $value = @($inner.Split(',') | ForEach-Object { $_.Trim().Trim('"') })
            }
        } else {
            $value = $rawValue
        }

        if ($section -eq 'mcp_servers.rook.env') {
            $entry.env[$key] = $value
        } else {
            $entry[$key] = $value
        }
    }

    return [pscustomobject]$entry
}

function Get-JsonRookMcpEntry {
    param([string]$ConfigPath)

    $extract = @"
import json
import sys
from pathlib import Path
data = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
entry = data.get("mcpServers", {}).get("rook")
if entry is None:
    raise SystemExit("missing mcpServers.rook")
print(json.dumps(entry))
"@

    $extractPath = Join-Path $env:TEMP 'rook_deploy_local_testing_json_entry.py'
    Set-Content -Path $extractPath -Value $extract -Encoding UTF8
    try {
        $entryJson = & $VenvPython $extractPath $ConfigPath
        if ($LASTEXITCODE -ne 0 -or -not $entryJson) {
            throw "Could not extract mcpServers.rook from $ConfigPath"
        }
        return ($entryJson -join "`n") | ConvertFrom-Json
    } finally {
        Remove-Item -LiteralPath $extractPath -ErrorAction SilentlyContinue
    }
}

function Test-McpClientConfigs {
    $claudeUserConfig = Join-Path $UserHomeRoot '.claude.json'
    $claudeDesktopConfig = Join-Path $AppDataRoot 'Claude\claude_desktop_config.json'
    $codexConfig = Join-Path $UserHomeRoot '.codex\config.toml'
    $checked = 0

    if (Test-Path $claudeUserConfig) {
        Assert-RookMcpEntry -ConfigPath $claudeUserConfig -Entry (Get-JsonRookMcpEntry -ConfigPath $claudeUserConfig)
        $checked += 1
    }

    if (Test-Path $claudeDesktopConfig) {
        $desktopEntry = Get-JsonRookMcpEntry -ConfigPath $claudeDesktopConfig
        Assert-RookMcpEntry -ConfigPath $claudeDesktopConfig -Entry $desktopEntry
        if ([string](Get-ObjectValue -ObjectValue $desktopEntry.env -Key 'ROOK_MCP_TARGET_MODE') -ne 'shared_client') {
            throw "Claude Desktop Rook MCP env ROOK_MCP_TARGET_MODE must be 'shared_client' in $claudeDesktopConfig"
        }
        $checked += 1
    }

    if (Test-Path $codexConfig) {
        Assert-RookMcpEntry -ConfigPath $codexConfig -Entry (Get-CodexRookMcpEntry -ConfigPath $codexConfig)
        $checked += 1
    }

    $antigravityPluginDir = Join-Path $UserHomeRoot '.gemini\config\plugins\rook'
    if (Test-Path (Join-Path $antigravityPluginDir '.rook-managed.json')) {
        $agManifestPath = Join-Path $antigravityPluginDir 'plugin.json'
        if (-not (Test-Path -LiteralPath $agManifestPath -PathType Leaf)) {
            throw "Antigravity plugin manifest missing: $agManifestPath"
        }
        $agManifest = Get-Content -LiteralPath $agManifestPath -Raw | ConvertFrom-Json
        if ($agManifest.name -ne 'rook' -or [string]::IsNullOrWhiteSpace([string]$agManifest.version)) {
            throw "Antigravity plugin manifest invalid in $agManifestPath"
        }
        $expectedCurated = @(
            'capture-convention', 'chirp', 'chirp-cascade', 'clean-layers',
            'design-grasshopper', 'execute-grasshopper', 'grasshopper2',
            'plan-grasshopper', 'project-setup', 'twisted-column'
        )
        foreach ($skillName in $expectedCurated) {
            $skillMd = Join-Path $antigravityPluginDir "skills\$skillName\SKILL.md"
            if (-not (Test-Path -LiteralPath $skillMd -PathType Leaf)) {
                throw "Antigravity plugin curated skill missing: $skillMd"
            }
        }
        $agPluginMcpPath = Join-Path $antigravityPluginDir 'mcp_config.json'
        $agGlobalMcpPath = Join-Path $UserHomeRoot '.gemini\config\mcp_config.json'
        $globalState = 'missing'
        if (Test-Path -LiteralPath $agGlobalMcpPath -PathType Leaf) {
            $inspectScript = @"
import json, sys
from pathlib import Path
p = Path(sys.argv[1])
raw = None
for enc in ("utf-8-sig", "cp1252"):
    try:
        raw = p.read_text(encoding=enc)
        break
    except UnicodeDecodeError:
        pass
    except OSError:
        print("unreadable")
        raise SystemExit(0)
if raw is None:
    print("unreadable")
    raise SystemExit(0)
if not raw.strip():
    print("no_rook")
    raise SystemExit(0)
try:
    data = json.loads(raw)
except json.JSONDecodeError:
    print("unreadable")
    raise SystemExit(0)
if not isinstance(data, dict) or ("mcpServers" in data and not isinstance(data["mcpServers"], dict)):
    print("unreadable")
    raise SystemExit(0)
servers = data.get("mcpServers") or {}
print("has_rook" if "rook" in servers else "no_rook")
"@
            $inspectPath = Join-Path $env:TEMP 'rook_deploy_local_testing_ag_global.py'
            Set-Content -Path $inspectPath -Value $inspectScript -Encoding UTF8
            try {
                $globalState = ([string](& $VenvPython $inspectPath $agGlobalMcpPath)).Trim()
            } finally {
                Remove-Item -LiteralPath $inspectPath -ErrorAction SilentlyContinue
            }
        }
        if ($globalState -eq 'has_rook' -or $globalState -eq 'unreadable') {
            if (Test-Path -LiteralPath $agPluginMcpPath -PathType Leaf) {
                throw "Antigravity plugin mcp_config.json must not coexist with global rook or unreadable $agGlobalMcpPath (state=$globalState)"
            }
        } else {
            $agEntry = Get-JsonRookMcpEntry -ConfigPath $agPluginMcpPath
            Assert-RookMcpEntry -ConfigPath $agPluginMcpPath -Entry $agEntry
            if ([string](Get-ObjectValue -ObjectValue $agEntry.env -Key 'ROOK_MCP_TOOL_PROFILE') -ne 'lean') {
                throw "Antigravity plugin Rook MCP env ROOK_MCP_TOOL_PROFILE must be 'lean' in $agPluginMcpPath"
            }
            if ([string](Get-ObjectValue -ObjectValue $agEntry.env -Key 'ROOK_MCP_TARGET_MODE') -ne 'shared_client') {
                throw "Antigravity plugin Rook MCP env ROOK_MCP_TARGET_MODE must be 'shared_client' in $agPluginMcpPath"
            }
        }
        $checked += 1
    }

    if ($checked -eq 0) {
        throw "No MCP client config files were found to verify."
    }
}

function Test-ChatServiceManifestAtPath {
    param(
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)]$Contract
    )

    if (-not (Test-Path $manifestPath)) {
        throw "Chat service manifest not found: $manifestPath"
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $expectedPython = Normalize-PathForCompare $Contract.PythonPath
    $expectedWorkingDirectory = Normalize-PathForCompare $Contract.WorkingDirectory

    if ((Normalize-PathForCompare ([string]$manifest.pythonPath)) -ne $expectedPython) {
        throw "Chat service pythonPath mismatch in $ManifestPath`: $($manifest.pythonPath)"
    }
    if ((Normalize-PathForCompare ([string]$manifest.workingDirectory)) -ne $expectedWorkingDirectory) {
        throw "Chat service workingDirectory mismatch in $ManifestPath`: $($manifest.workingDirectory)"
    }
    if ($manifest.module -ne 'rook.agent.chat.service_main') {
        throw "Chat service module mismatch in $ManifestPath`: $($manifest.module)"
    }

    $entries = @($manifest.pythonPathEntries)
    if ($Contract.IsDev) {
        $expectedSourcePath = Normalize-PathForCompare ([string]@($Contract.PythonPathEntries)[0])
        if ($entries.Count -lt 1 -or (Normalize-PathForCompare ([string]$entries[0])) -ne $expectedSourcePath) {
            throw "Chat service pythonPathEntries mismatch in $ManifestPath`: $($entries -join ', ')"
        }
    } else {
        # Release imports rook from site-packages, so pythonPathEntries must be
        # empty/absent (matching the empty-PYTHONPATH MCP config).
        $nonEmptyEntries = @($entries | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        if ($nonEmptyEntries.Count -gt 0) {
            throw "Chat service pythonPathEntries must be empty in release in $ManifestPath`: $($entries -join ', ')"
        }
    }

    $envBlock = $manifest.environment
    if (-not $envBlock) {
        throw "Chat service environment missing in $ManifestPath"
    }
    if ([string]$envBlock.ROOK_MODE -ne $Contract.Mode) {
        throw "Chat service ROOK_MODE mismatch in $ManifestPath`: $($envBlock.ROOK_MODE)"
    }
    if ((Normalize-PathForCompare ([string]$envBlock.ROOK_INSTALL_ROOT)) -ne (Normalize-PathForCompare $Contract.InstallRoot)) {
        throw "Chat service ROOK_INSTALL_ROOT mismatch in $ManifestPath`: $($envBlock.ROOK_INSTALL_ROOT)"
    }
    if ((Normalize-PathForCompare ([string]$envBlock.ROOK_DATA_DIR)) -ne (Normalize-PathForCompare $Contract.DataRoot)) {
        throw "Chat service ROOK_DATA_DIR mismatch in $ManifestPath`: $($envBlock.ROOK_DATA_DIR)"
    }
    if ($Contract.IsDev) {
        if ((Normalize-PathForCompare ([string]$envBlock.ROOK_PROJECT_ROOT)) -ne (Normalize-PathForCompare $Contract.ProjectRoot)) {
            throw "Chat service ROOK_PROJECT_ROOT mismatch in $ManifestPath`: $($envBlock.ROOK_PROJECT_ROOT)"
        }
    } else {
        if (-not [string]::IsNullOrEmpty([string]$envBlock.PYTHONPATH)) {
            throw "Chat service PYTHONPATH must be empty in release in $ManifestPath`: $($envBlock.PYTHONPATH)"
        }
    }
}

function Test-ChatServiceManifest {
    param(
        [Parameter(Mandatory = $true)]$Contract,
        [string[]]$TargetHosts = @('8')
    )

    if ($TargetHosts -contains '8') {
        Test-ChatServiceManifestAtPath -ManifestPath (Join-Path $PluginDir 'RookChatService.json') -Contract $Contract
        foreach ($runtime in $ManagedCompanionRuntimes) {
            $runtimeDir = Join-Path $PluginDir $runtime
            if (Test-Path $runtimeDir) {
                Test-ChatServiceManifestAtPath -ManifestPath (Join-Path $runtimeDir 'RookChatService.json') -Contract $Contract
            }
        }
    }
    if ($TargetHosts -contains '9') {
        $manifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
        if (-not (Test-Path -LiteralPath $manifestTxt -PathType Leaf)) {
            throw "Rhino 9 active pointer missing during manifest check: $manifestTxt"
        }
        $ver = (Get-Content -LiteralPath $manifestTxt -Raw -Encoding UTF8).Trim()
        Assert-ValidRhino9PackageVersion -Version $ver -ContainerRoot $Rhino9PkgBase | Out-Null
        $activeDir = Join-Path $Rhino9PkgBase $ver
        Test-ChatServiceManifestAtPath -ManifestPath (Join-Path $activeDir 'RookChatService.json') -Contract $Contract
        Test-ChatServiceManifestAtPath -ManifestPath (Join-Path $activeDir 'net8.0\RookChatService.json') -Contract $Contract
    }
}

function Invoke-DeployTestFailurePoint {
    param([Parameter(Mandatory = $true)][string]$Phase)
    if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_TEST_FAIL_AT) -and
        $env:ROOK_DEPLOY_TEST_FAIL_AT -eq $Phase) {
        throw "Injected deploy test failure at phase '$Phase'."
    }
}

function Export-RegistryKeyTreeSnapshot {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) {
        return [pscustomobject]@{ Exists = $false; Path = $Path; Values = @(); SubKeys = @() }
    }
    $item = Get-Item -LiteralPath $Path
    $vals = @()
    foreach ($name in $item.GetValueNames()) {
        $vals += [pscustomobject]@{
            Name = $name
            Value = $item.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
            Kind = $item.GetValueKind($name)
        }
    }
    $subs = @()
    foreach ($subName in $item.GetSubKeyNames()) {
        $subs += (Export-RegistryKeyTreeSnapshot -Path "$Path\$subName")
    }
    return [pscustomobject]@{ Exists = $true; Path = $Path; Values = $vals; SubKeys = $subs }
}

function Restore-RegistryKeyTreeSnapshot {
    param([Parameter(Mandatory = $true)]$Snapshot)
    if (Test-Path -LiteralPath $Snapshot.Path) {
        Remove-Item -LiteralPath $Snapshot.Path -Recurse -Force
    }
    if (-not $Snapshot.Exists) { return }
    New-Item -Path $Snapshot.Path -Force | Out-Null
    foreach ($v in $Snapshot.Values) {
        Set-ItemProperty -Path $Snapshot.Path -Name $v.Name -Value $v.Value -Type $v.Kind
    }
    foreach ($sub in $Snapshot.SubKeys) {
        Restore-RegistryKeyTreeSnapshot -Snapshot $sub
    }
}

function Copy-DirectoryRecursiveRaw {
    param([string]$Source, [string]$Destination)
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    & robocopy $Source $Destination '/E' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
    if ($LASTEXITCODE -gt 7) {
        throw "robocopy backup failed from $Source to $Destination ($LASTEXITCODE)"
    }
    $global:LASTEXITCODE = 0
}

function Invoke-PythonOriginAndDoctorCheck {
    param(
        [Parameter(Mandatory = $true)][string]$PythonExe,
        [Parameter(Mandatory = $true)][bool]$Isolated,
        [string]$PythonPathEnv,
        [string]$ExpectedOriginPrefix,
        [string]$ExpectedMode,
        [string]$ExpectedInstallRoot,
        [string[]]$DoctorArgs
    )

    $saved = @{}
    foreach ($k in @('PYTHONPATH', 'PYTHONHOME', 'ROOK_INSTALL_ROOT', 'ROOK_DATA_DIR', 'ROOK_MODE', 'ROOK_PROJECT_ROOT', 'APPDATA', 'LOCALAPPDATA', 'USERPROFILE', 'ROOK_DEPLOY_REGISTRY_ROOT')) {
        $saved[$k] = [Environment]::GetEnvironmentVariable($k)
    }
    try {
        if ($Isolated) {
            Remove-Item Env:\PYTHONPATH -ErrorAction SilentlyContinue
            [Environment]::SetEnvironmentVariable('ROOK_INSTALL_ROOT', $InstallRoot.Replace('\', '/'))
            [Environment]::SetEnvironmentVariable('ROOK_DATA_DIR', $DataRoot.Replace('\', '/'))
            [Environment]::SetEnvironmentVariable('ROOK_MODE', 'release')
            Remove-Item Env:\ROOK_PROJECT_ROOT -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable('PYTHONPATH', $PythonPathEnv)
            [Environment]::SetEnvironmentVariable('ROOK_INSTALL_ROOT', $InstallRoot.Replace('\', '/'))
            [Environment]::SetEnvironmentVariable('ROOK_DATA_DIR', $DataRoot.Replace('\', '/'))
            [Environment]::SetEnvironmentVariable('ROOK_MODE', 'dev')
            [Environment]::SetEnvironmentVariable('ROOK_PROJECT_ROOT', $RepoRoot.Replace('\', '/'))
        }
        [Environment]::SetEnvironmentVariable('APPDATA', $AppDataRoot)
        [Environment]::SetEnvironmentVariable('LOCALAPPDATA', $LocalAppDataRoot)
        [Environment]::SetEnvironmentVariable('USERPROFILE', $UserHomeRoot)
        if ($RookRegistryRoot -ne 'HKCU:\Software\McNeel\Rhinoceros') {
            [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_REGISTRY_ROOT', $RookRegistryRoot)
        } else {
            Remove-Item Env:\ROOK_DEPLOY_REGISTRY_ROOT -ErrorAction SilentlyContinue
        }

        $originCode = @"
import pathlib, sys
import rook.doctor, rook.runtime_paths
actual = pathlib.Path(rook.doctor.__file__).resolve()
expected = pathlib.Path(r'$ExpectedOriginPrefix').resolve()
if not (actual == expected or actual.is_relative_to(expected)):
    raise SystemExit(f'wrong doctor origin: {actual} not under {expected}')
rp = rook.runtime_paths.resolve_runtime_paths()
expected_mode = r'$ExpectedMode'
if expected_mode and rp.mode != expected_mode:
    raise SystemExit(f'wrong runtime mode: {rp.mode} != {expected_mode}')
expected_root = r'$ExpectedInstallRoot'
if expected_root:
    act_root = str(rp.install_root.resolve()).replace('\\', '/').lower()
    exp_root = str(pathlib.Path(expected_root).resolve()).replace('\\', '/').lower()
    if act_root != exp_root:
        raise SystemExit(f'wrong install_root: {act_root} != {exp_root}')
print(str(actual))
"@
        if ($Isolated) {
            $originOut = & $PythonExe -I -c $originCode
        } else {
            $originOut = & $PythonExe -c $originCode
        }
        if ($LASTEXITCODE -ne 0) {
            throw "Doctor module origin verification failed (Isolated=$Isolated, Expected=$ExpectedOriginPrefix): $originOut"
        }

        if ($Isolated) {
            $docOut = & $PythonExe -I -m rook doctor @DoctorArgs
        } else {
            $docOut = & $PythonExe -m rook doctor @DoctorArgs
        }
        if ($LASTEXITCODE -ne 0) {
            throw "Doctor verification failed (Isolated=$Isolated, Args=$($DoctorArgs -join ' ')):`n$($docOut -join "`n")"
        }
    } finally {
        foreach ($k in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($k, $saved[$k])
        }
    }
}

function Stage-Rhino9CandidateAndValidate {
    param(
        [Parameter(Mandatory = $true)][string]$TargetVer,
        [Parameter(Mandatory = $true)][string]$AttemptGuid,
        [Parameter(Mandatory = $true)]$Contract
    )

    $nativeRhp = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64\RookNative.rhp"
    $nativePdb = Join-Path $RepoRoot "src\RookNative\bin\$Configuration\x64\RookNative.pdb"
    $sourceNet8Dir = Join-Path $RepoRoot "src\Rook\bin\$Configuration\net8.0"
    $gh2SourceDir = Join-Path $RepoRoot "src\Rook.Gh2\bin\$Configuration\net8.0-windows"
    $ffmpegDir = Join-Path $RepoRoot 'third_party\ffmpeg'

    if (-not (Test-Path -LiteralPath $nativeRhp -PathType Leaf)) {
        throw "Rhino 9 candidate staging failed: missing native binary $nativeRhp"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $gh2SourceDir 'Rook.Gh2.dll') -PathType Leaf)) {
        throw "Rhino 9 candidate staging failed: missing Rook.Gh2.dll in $gh2SourceDir"
    }
    $abis = Get-ExpectedBridgeAbis -Mode 'Rhino 9 full'
    Assert-DualBridgeMarkersPair `
        -NativePath $nativeRhp `
        -CompanionPath (Join-Path $sourceNet8Dir 'Rook.rhp') `
        -ExpectedGh1Abi $abis.Gh1 `
        -ExpectedGh2Abi $abis.Gh2 `
        -Label 'Rhino 9 staged full deploy'

    Assert-OcctRuntimeDllsPresent | Out-Null
    $vcDirs = Resolve-VcRedistDirsForDeploy
    if ($null -eq $vcDirs) {
        throw "Could not resolve Microsoft.VC143.CRT / Microsoft.VC143.MFC directories."
    }

    $pkgParent = Split-Path -Parent $Rhino9PkgBase
    $stageParent = Join-Path $pkgParent ".rook-stage-$AttemptGuid"
    $stageDir = Join-Path $stageParent $TargetVer
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    try {
        $manifestYml = @"
name: Rook
version: $TargetVer
authors:
- Bringfire
description: Rook + Grasshopper 2 AI Bridge for Rhino 9
"@
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'manifest.yml'), $manifestYml, [System.Text.UTF8Encoding]::new($false))
        Copy-RequiredFile $nativeRhp (Join-Path $stageDir 'RookNative.rhp')
        Copy-OptionalFile $nativePdb (Join-Path $stageDir 'RookNative.pdb')

        foreach ($dll in @('concrt140.dll', 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')) {
            Copy-RequiredFile (Join-Path $vcDirs.CrtDir $dll) (Join-Path $stageDir $dll)
        }
        foreach ($dll in @('mfc140.dll', 'mfc140u.dll')) {
            Copy-RequiredFile (Join-Path $vcDirs.MfcDir $dll) (Join-Path $stageDir $dll)
        }
        $occtBin = Join-Path (Resolve-OcctRuntimeRoot).Root 'win64\vc14\bin'
        foreach ($dll in $OcctRuntimeDlls) {
            Copy-RequiredFile (Join-Path $occtBin $dll) (Join-Path $stageDir $dll)
        }
        Sync-Directory $ffmpegDir (Join-Path $stageDir 'ffmpeg')

        $stageNet8 = Join-Path $stageDir 'net8.0'
        Copy-CompanionNet8RuntimeToDir -SourceNet8Dir $sourceNet8Dir -TargetNet8Dir $stageNet8 -ContainmentRoot $stageDir -Gh2SourceDir $gh2SourceDir
        Assert-RookCadCleanPayloadTree -CompanionRootDir $stageDir -Label 'Rhino 9 staged candidate' -ExpectedRuntimes @('net8.0') -RequireAllRuntimes -Rhino9SingleRuntime

        $chatJson = New-ChatServiceManifestJson -Contract $Contract
        Write-ChatServiceManifestsForPluginDir -TargetPluginDir $stageDir -JsonContent $chatJson -Runtimes @('net8.0') -Contract $Contract

        $repoSrc = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot 'mcp_server\src'))
        $candPython = if ($Contract.IsDev) { $Contract.PythonPath } else { Resolve-BootstrapPython }
        Invoke-PythonOriginAndDoctorCheck `
            -PythonExe $candPython `
            -Isolated:$false `
            -PythonPathEnv $repoSrc `
            -ExpectedOriginPrefix $repoSrc `
            -ExpectedMode '' `
            -ExpectedInstallRoot '' `
            -DoctorArgs @('--json', '--skip-handshake', '--rhino9-candidate-dir', $stageDir, '--rhino9-candidate-version', $TargetVer, '--check-chat-manifests')
    } catch {
        if (Test-Path -LiteralPath $stageParent) {
            Remove-Item -LiteralPath $stageParent -Recurse -Force -ErrorAction SilentlyContinue
        }
        throw
    }

    return [pscustomobject]@{
        StageParent = $stageParent
        CandidateDir = $stageDir
        TargetVersion = $TargetVer
    }
}

function Commit-Rhino9StagedCandidate {
    param(
        [Parameter(Mandatory = $true)]$StageInfo,
        [Parameter(Mandatory = $true)][string]$AttemptGuid,
        [Parameter(Mandatory = $true)]$TxState
    )

    New-Item -ItemType Directory -Force -Path $Rhino9PkgBase | Out-Null
    $finalVerDir = Join-Path $Rhino9PkgBase $StageInfo.TargetVersion
    if (Test-Path -LiteralPath $finalVerDir) {
        $rollbackDir = Join-Path (Split-Path -Parent $Rhino9PkgBase) ".rook-rollback-$($StageInfo.TargetVersion)-$AttemptGuid"
        Move-Item -LiteralPath $finalVerDir -Destination $rollbackDir
        $TxState.Rhino9RollbackDir = $rollbackDir
        $TxState.Rhino9MovedTargetDir = $finalVerDir
    }
    Move-Item -LiteralPath $StageInfo.CandidateDir -Destination $finalVerDir
    $TxState.Rhino9MovedTargetDir = $finalVerDir
    Invoke-DeployTestFailurePoint -Phase 'after_r9_swap'

    $register = Join-Path $RepoRoot 'scripts\register-rooknative-suite.ps1'
    $nativeGuid = 'a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906'
    & $register `
        -RhinoRegVersion '9.0' `
        -RegistryRoot $RookRegistryRoot `
        -NativeRhpPath (Join-Path $finalVerDir 'RookNative.rhp') `
        -CompanionRhpPath (Join-Path $finalVerDir 'net8.0\Rook.rhp') `
        -SkipChatManifest
    if ($LASTEXITCODE -ne 0) {
        throw "Rhino 9 suite registration failed with exit code $LASTEXITCODE"
    }
    Invoke-DeployTestFailurePoint -Phase 'after_r9_reg'

    $manifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
    $manifestTmp = Join-Path $Rhino9PkgBase ".manifest.txt.tmp-$AttemptGuid"
    [System.IO.File]::WriteAllText($manifestTmp, "$($StageInfo.TargetVersion)`n", [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $manifestTmp -Destination $manifestTxt -Force
    Invoke-DeployTestFailurePoint -Phase 'after_r9_manifest_txt'
}

function Invoke-DeployTransactionRollback {
    param([Parameter(Mandatory = $true)]$TxState)

    if ($TxState.ProtectRhino9) {
        foreach ($snap in $TxState.Rhino9RegSnapshots) {
            try { Restore-RegistryKeyTreeSnapshot -Snapshot $snap } catch { Write-Warning "Failed to restore reg snapshot $($snap.Path): $_" }
        }
        $manifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
        if ($TxState.PriorManifestTxtBytes) {
            New-Item -ItemType Directory -Force -Path $Rhino9PkgBase | Out-Null
            [System.IO.File]::WriteAllBytes($manifestTxt, $TxState.PriorManifestTxtBytes)
        } elseif (Test-Path -LiteralPath $manifestTxt) {
            Remove-Item -LiteralPath $manifestTxt -Force -ErrorAction SilentlyContinue
        }
        if ($TxState.Rhino9MovedTargetDir -and (Test-Path -LiteralPath $TxState.Rhino9MovedTargetDir)) {
            Remove-Item -LiteralPath $TxState.Rhino9MovedTargetDir -Recurse -Force -ErrorAction SilentlyContinue
        }
        if ($TxState.Rhino9RollbackDir -and (Test-Path -LiteralPath $TxState.Rhino9RollbackDir) -and $TxState.Rhino9MovedTargetDir) {
            Move-Item -LiteralPath $TxState.Rhino9RollbackDir -Destination $TxState.Rhino9MovedTargetDir
        }
        if ($TxState.Rhino9StageParent -and (Test-Path -LiteralPath $TxState.Rhino9StageParent)) {
            Remove-Item -LiteralPath $TxState.Rhino9StageParent -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    if ($TxState.ProtectReleaseRuntime) {
        $primeCurr = Join-Path $InstallRoot 'prime\current.json'
        if ($TxState.HadPriorPrimePointer) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $primeCurr) | Out-Null
            [System.IO.File]::WriteAllBytes($primeCurr, $TxState.PriorPrimeBytes)
        } elseif (Test-Path -LiteralPath $primeCurr) {
            Remove-Item -LiteralPath $primeCurr -Force -ErrorAction SilentlyContinue
        }

        $installStateFile = Join-Path $DataRoot 'install-state.json'
        if ($TxState.HadPriorInstallState) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $installStateFile) | Out-Null
            [System.IO.File]::WriteAllBytes($installStateFile, $TxState.PriorInstallStateBytes)
        } elseif (Test-Path -LiteralPath $installStateFile) {
            Remove-Item -LiteralPath $installStateFile -Force -ErrorAction SilentlyContinue
        }

        if ($TxState.VenvBackupDir -and (Test-Path -LiteralPath $TxState.VenvBackupDir)) {
            $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
            if (Test-Path -LiteralPath $venvRoot) {
                Remove-Item -LiteralPath $venvRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
            Move-Item -LiteralPath $TxState.VenvBackupDir -Destination $venvRoot
        }

        if ($TxState.ChirpVenvBackupDir -and (Test-Path -LiteralPath $TxState.ChirpVenvBackupDir)) {
            $chirpVenv = Join-Path $ChirpInstallRoot '.venv'
            if (Test-Path -LiteralPath $chirpVenv) {
                Remove-Item -LiteralPath $chirpVenv -Recurse -Force -ErrorAction SilentlyContinue
            }
            Move-Item -LiteralPath $TxState.ChirpVenvBackupDir -Destination $chirpVenv
        }
    }
}

function Test-ChirpRuntime {
    $chirpPython = Join-Path $ChirpInstallRoot '.venv\Scripts\python.exe'
    if (-not (Test-Path (Join-Path $ChirpInstallRoot 'pyproject.toml'))) {
        throw "Installed Chirp pyproject.toml not found: $ChirpInstallRoot"
    }
    if (-not (Test-Path (Join-Path $ChirpInstallRoot 'src\chirp'))) {
        throw "Installed Chirp source package not found: $(Join-Path $ChirpInstallRoot 'src\chirp')"
    }
    if (-not (Test-Path $chirpPython)) {
        throw "Installed Chirp venv Python not found: $chirpPython"
    }

    $expected = $ChirpInstallRoot.Replace('\', '/').ToLowerInvariant()
    $check = @"
import json
import chirp
from pathlib import Path
payload = {
    "chirp_file": chirp.__file__,
    "chirp_root": str(Path(chirp.__file__).resolve().parents[2]),
}
print(json.dumps(payload, sort_keys=True))
if not str(Path(chirp.__file__).resolve()).replace("\\", "/").lower().startswith(r"$expected"):
    raise SystemExit("chirp did not import from installed AppData Chirp")
"@

    $checkPath = Join-Path $env:TEMP 'rook_deploy_local_testing_chirp_check.py'
    Set-Content -Path $checkPath -Value $check -Encoding UTF8
    try {
        & $chirpPython $checkPath
        if ($LASTEXITCODE -ne 0) {
            throw "Installed Chirp verification failed."
        }
    } finally {
        Remove-Item -LiteralPath $checkPath -ErrorAction SilentlyContinue
    }

}

function Test-LiveSmoke {
    param([Parameter(Mandatory = $true)][pscustomobject]$Contract)

    $smoke = @"
import asyncio
import json
from rook.bridge import call_rhino
from rook.local_testing_proof import ProofFailure, _run_chirp_smoke_mutation
from rook.server import _call_tool_dispatch, call_tool, list_tools

async def public_call(name, arguments):
    response = await call_tool(name, arguments)
    if not response:
        raise SystemExit(f"{name} returned no content")
    text = str(response[0].text)
    if text.startswith("Error:"):
        raise SystemExit(f"{name} failed: {text}")
    return json.loads(text)

async def main():
    ping = await _call_tool_dispatch("rhino_ping", {})
    if not ping.get("success"):
        raise SystemExit(f"rhino_ping failed: {ping}")

    status = await _call_tool_dispatch("gh_status", {})
    if not status.get("success"):
        raise SystemExit(f"gh_status failed: {status}")

    tools = await list_tools()
    names = {tool.name for tool in tools}
    gateways = {"rook_tools_ls", "rook_tools_search", "rook_tools_read", "rook_tools_call"}
    if not gateways <= names or "gh_status" in names:
        raise SystemExit(f"lean progressive catalog failed: names={sorted(names)}")
    search = await public_call("rook_tools_search", {"query": "gh_status", "limit": 10})
    if not any(item.get("name") == "gh_status" for item in search):
        raise SystemExit(f"gh_status exact-name search failed: {search}")
    read = await public_call("rook_tools_read", {"name": "gh_status"})
    if not (read.get("name") == "gh_status" and read.get("mcp_dispatchable") is True
            and isinstance(read.get("input_schema"), dict)
            and read["input_schema"].get("type") == "object"):
        raise SystemExit(f"gh_status read contract failed: {read}")
    called = await public_call("rook_tools_call", {"name": "gh_status", "arguments": {}})
    progressive_discovery = {
        "profile": "lean", "gateways": sorted(gateways), "target": "gh_status",
        "target_hidden": True, "search": search, "read": read, "call": called,
    }

    try:
        mutation = await _run_chirp_smoke_mutation(
            {},
            component_name="Rook Local Deploy Smoke",
            dispatch_fn=_call_tool_dispatch,
            call_rhino_fn=call_rhino,
        )
    except ProofFailure as exc:
        failure_payload = {
            "failure_label": exc.failure_label,
            "message": str(exc),
            "details": exc.details,
        }
        raise SystemExit(json.dumps(failure_payload, default=str, sort_keys=True))

    live_evidence = {
        "rhino_ping": ping,
        "gh_status": status,
        "progressive_discovery": progressive_discovery,
        "chirp_create": mutation["chirp_create"],
        "gh_errors": mutation["gh_errors"],
        "gh_undo": mutation["gh_undo"],
    }
    print(json.dumps(live_evidence, default=str, sort_keys=True))

asyncio.run(main())
"@

    $smokePath = Join-Path $env:TEMP 'rook_deploy_local_testing_live_smoke.py'
    $environmentNames = @(
        'ROOK_MODE',
        'ROOK_INSTALL_ROOT',
        'ROOK_DATA_DIR',
        'CHIRP_HOME',
        'ROOK_PROJECT_ROOT',
        'ROOK_MCP_TOOL_PROFILE',
        'PYTHONPATH'
    )
    $previousEnvironment = @{}
    foreach ($name in $environmentNames) {
        $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }

    $locationPushed = $false
    Set-Content -Path $smokePath -Value $smoke -Encoding UTF8
    try {
        $environmentPropertyNames = @($Contract.Environment.PSObject.Properties.Name)
        foreach ($name in $environmentNames) {
            if ($environmentPropertyNames -contains $name) {
                [Environment]::SetEnvironmentVariable($name, [string]$Contract.Environment.$name, 'Process')
            } else {
                [Environment]::SetEnvironmentVariable($name, $null, 'Process')
            }
        }

        [Environment]::SetEnvironmentVariable('ROOK_MCP_TOOL_PROFILE', 'lean', 'Process')

        Push-Location $Contract.WorkingDirectory
        $locationPushed = $true
        & $Contract.PythonPath $smokePath
        if ($LASTEXITCODE -ne 0) {
            throw "Live Rhino/Grasshopper/Chirp smoke failed."
        }
    } finally {
        if ($locationPushed) {
            Pop-Location
        }

        foreach ($name in $environmentNames) {
            [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
        }

        Remove-Item -LiteralPath $smokePath -ErrorAction SilentlyContinue
    }
}

function Invoke-PostDeployDoctorAndOriginChecks {
    param(
        [Parameter(Mandatory = $true)]$Contract,
        [Parameter(Mandatory = $true)][string[]]$TargetHosts,
        [bool]$CheckGhMedia = $false
    )

    $docArgs = New-Object System.Collections.Generic.List[string]
    $docArgs.Add('--json')
    $docArgs.Add('--skip-handshake')
    $docArgs.Add('--check-chat-manifests')
    if ($TargetHosts -contains '8') { $docArgs.Add('--rhino8') }
    if ($TargetHosts -contains '9') { $docArgs.Add('--rhino9') }
    if ($CheckGhMedia) { $docArgs.Add('--ghmedia') }

    if ($Contract.IsDev) {
        $repoSrc = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot 'mcp_server\src'))
        $expectedOrigin = Join-Path $repoSrc 'rook'
        Invoke-PythonOriginAndDoctorCheck `
            -PythonExe $Contract.PythonPath `
            -Isolated:$false `
            -PythonPathEnv $repoSrc `
            -ExpectedOriginPrefix $expectedOrigin `
            -ExpectedMode $Contract.Mode `
            -ExpectedInstallRoot $Contract.InstallRoot `
            -DoctorArgs @($docArgs)
    } else {
        $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
        $expectedOrigin = Join-Path $venvRoot 'Lib\site-packages\rook'
        Invoke-PythonOriginAndDoctorCheck `
            -PythonExe $VenvPython `
            -Isolated:$true `
            -PythonPathEnv '' `
            -ExpectedOriginPrefix $expectedOrigin `
            -ExpectedMode 'release' `
            -ExpectedInstallRoot $Contract.InstallRoot `
            -DoctorArgs @($docArgs)
    }
}

function Remove-OldRookRhino9PackageVersions {
    param([Parameter(Mandatory = $true)][string]$KeepVersion)
    if (-not (Test-Path -LiteralPath $Rhino9PkgBase -PathType Container)) { return }
    foreach ($dir in @(Get-ChildItem -LiteralPath $Rhino9PkgBase -Directory -Force)) {
        if ($dir.Name -ieq $KeepVersion) { continue }
        $manifestYml = Join-Path $dir.FullName 'manifest.yml'
        $nativeRhp = Join-Path $dir.FullName 'RookNative.rhp'
        if ((Test-Path -LiteralPath $nativeRhp -PathType Leaf) -or
            ((Test-Path -LiteralPath $manifestYml -PathType Leaf) -and ((Get-Content -LiteralPath $manifestYml -Raw) -match 'Bringfire'))) {
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Set-Location $RepoRoot
Assert-DeployMode
$DetectedHosts = Get-InstalledRhinoHosts
if ($ManagedOnly) {
    $TargetHosts = Resolve-TargetRhinoHosts -DetectedHosts $DetectedHosts -RequestedTarget $RhinoTarget
    if ($TargetHosts -contains '9' -and -not [string]::IsNullOrWhiteSpace($Rhino9PackageVersion)) {
        Assert-ValidRhino9PackageVersion -Version $Rhino9PackageVersion -ContainerRoot $Rhino9PkgBase | Out-Null
    }
    Assert-NoRunningRhino
    $rookCsproj = Join-Path $RepoRoot 'src\Rook\Rook.csproj'
    if (-not (Test-Path -LiteralPath $rookCsproj -PathType Leaf)) {
        throw "Managed-only deploy requires a complete source checkout containing $rookCsproj."
    }
    if (-not $SkipBuild) {
        Write-Step "Build managed companion only (no restore or automatic deploy)"
        Invoke-ManagedBuild -CompanionOnly -TargetHosts $TargetHosts -DetectedHosts $DetectedHosts
    }
    Deploy-ManagedOnlyPayload -TargetHosts $TargetHosts
    Write-Host "Managed-only deploy complete. Only Rook.rhp and available Rook.pdb files were replaced."
    Write-Host "Native, BIM, Python, Prime, Chirp, manifests and registration remain unchanged."
    Write-Host "This local mixed-version installation is not a full release qualification. Restart Rhino to test."
    exit 0
}
$RuntimeContract = Resolve-DeployRuntimeContract

if ($ManifestSmokeOnly) {
    Write-Step "Dev manifest smoke"
    Write-Host "Mode:             $($RuntimeContract.Mode)"
    Write-Host "Python:           $($RuntimeContract.PythonPath)"
    Write-Host "WorkingDirectory: $($RuntimeContract.WorkingDirectory)"
    Write-Host "ProjectRoot:      $($RuntimeContract.ProjectRoot)"
    Write-Host "SourcePath:       $(@($RuntimeContract.PythonPathEntries)[0])"
    exit 0
}

if ($NativeOnly) {
    $TargetHosts = Resolve-TargetRhinoHosts -DetectedHosts $DetectedHosts -RequestedTarget $RhinoTarget
    if ($TargetHosts -contains '9' -and -not [string]::IsNullOrWhiteSpace($Rhino9PackageVersion)) {
        Assert-ValidRhino9PackageVersion -Version $Rhino9PackageVersion -ContainerRoot $Rhino9PkgBase | Out-Null
    }
    Write-Step "Native-only deploy surfaces"
    Write-Host "  Target hosts:            $($TargetHosts -join ', ')"
    Write-Host "  Builds native:           $(-not $SkipBuild)"
    Write-Host "  Copies native payload:   true"
    Write-Host "  Updates native registry: true"
    Write-Host "  Copies companion:        false"
    Write-Host "  Syncs MCP payload:       false"
    Write-Host "  Syncs Chirp payload:     false"
    Write-Host "  Refreshes MCP config:    false"
    Write-Host "  Checks MCP processes:    false"

    Assert-NoRunningRhino

    if (-not $SkipBuild) {
        Write-Step "Build native plugin"
        Invoke-NativeBuild
    } else {
        Write-Step "Build native plugin"
        Write-Host "Skipping native build because -SkipBuild was specified."
    }

    Deploy-NativeOnlyHostsPayload -TargetHosts $TargetHosts

    Write-Host ""
    Write-Host "Skipping MCP payload, Chirp payload, post-install config, and MCP client config validation."
    Write-Host ""
    Write-Host "Native-only deploy complete."
    Write-Host "  Repo:       $RepoRoot"
    Write-Host "  Targets:    $($TargetHosts -join ', ')"
    Write-Host ""
    Write-Host "Restart Rhino before testing native plugin changes loaded before this deploy."
    exit 0
}

$TargetHosts = Resolve-TargetRhinoHosts -DetectedHosts $DetectedHosts -RequestedTarget $RhinoTarget -IsPayloadOnly:$PayloadOnly
$resolvedRhino9Ver = if ([string]::IsNullOrWhiteSpace($Rhino9PackageVersion)) { Get-RookDefaultPackageVersion } else { $Rhino9PackageVersion }
if (-not $PayloadOnly -and ($TargetHosts -contains '9')) {
    Assert-ValidRhino9PackageVersion -Version $resolvedRhino9Ver -ContainerRoot $Rhino9PkgBase | Out-Null
}

if (-not $RuntimeContract.IsDev) { Assert-PrimeRuntimePayload }
Assert-NoRunningFullDeployBlockers

$AttemptGuid = [Guid]::NewGuid().ToString('N')
$txState = [pscustomobject]@{
    ProtectRhino9 = ((-not $PayloadOnly) -and ($TargetHosts -contains '9'))
    ProtectReleaseRuntime = (-not $RuntimeContract.IsDev)
    Rhino9RegSnapshots = @()
    PriorManifestTxtBytes = $null
    Rhino9MovedTargetDir = $null
    Rhino9RollbackDir = $null
    Rhino9StageParent = $null
    HadPriorPrimePointer = $false
    PriorPrimeBytes = $null
    HadPriorInstallState = $false
    PriorInstallStateBytes = $null
    VenvBackupDir = $null
    ChirpVenvBackupDir = $null
}

$r9LockStream = $null
$r9LockPath = $null
$r9LockAcquired = $false

try {
    if ($txState.ProtectRhino9) {
        New-Item -ItemType Directory -Force -Path $Rhino9PkgBase | Out-Null
        $r9LockPath = Join-Path $Rhino9PkgBase '.rook-deploy.lock'
        $r9LockStream = [System.IO.File]::Open($r9LockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $r9LockAcquired = $true
        Assert-NoForeignRookRegistrationForHosts -TargetHosts $TargetHosts
        $txState.Rhino9RegSnapshots = @(
            (Export-RegistryKeyTreeSnapshot -Path "$RookRegistryRoot\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906"),
            (Export-RegistryKeyTreeSnapshot -Path "$RookRegistryRoot\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b")
        )
        $r9ManifestTxt = Join-Path $Rhino9PkgBase 'manifest.txt'
        if (Test-Path -LiteralPath $r9ManifestTxt -PathType Leaf) {
            $txState.PriorManifestTxtBytes = [System.IO.File]::ReadAllBytes($r9ManifestTxt)
        }
    }

    if ($txState.ProtectReleaseRuntime) {
        $primeCurr = Join-Path $InstallRoot 'prime\current.json'
        if (Test-Path -LiteralPath $primeCurr -PathType Leaf) {
            $txState.HadPriorPrimePointer = $true
            $txState.PriorPrimeBytes = [System.IO.File]::ReadAllBytes($primeCurr)
        }
        $installStateFile = Join-Path $DataRoot 'install-state.json'
        if (Test-Path -LiteralPath $installStateFile -PathType Leaf) {
            $txState.HadPriorInstallState = $true
            $txState.PriorInstallStateBytes = [System.IO.File]::ReadAllBytes($installStateFile)
        }
        $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
        if (Test-Path -LiteralPath $venvRoot -PathType Container) {
            $venvBak = Join-Path $RuntimeRoot ".venv-rollback-$AttemptGuid"
            Copy-DirectoryRecursiveRaw -Source $venvRoot -Destination $venvBak
            $txState.VenvBackupDir = $venvBak
        }
        $chirpVenv = Join-Path $ChirpInstallRoot '.venv'
        if (Test-Path -LiteralPath $chirpVenv -PathType Container) {
            $chirpBak = Join-Path $RuntimeRoot ".chirp-venv-rollback-$AttemptGuid"
            Copy-DirectoryRecursiveRaw -Source $chirpVenv -Destination $chirpBak
            $txState.ChirpVenvBackupDir = $chirpBak
        }
    }

    $r9StageInfo = $null
    if (-not $PayloadOnly) {
        if (-not $SkipBuild) {
            Write-Step "Build native plugin"
            Invoke-NativeBuild

            Write-Step "Build managed companion"
            Invoke-ManagedBuild -TargetHosts $TargetHosts -DetectedHosts $DetectedHosts
        }

        if ($TargetHosts -contains '9') {
            Write-Step "Stage and validate Rhino 9 candidate package ($resolvedRhino9Ver)"
            $r9StageInfo = Stage-Rhino9CandidateAndValidate -TargetVer $resolvedRhino9Ver -AttemptGuid $AttemptGuid -Contract $RuntimeContract
            $txState.Rhino9StageParent = $r9StageInfo.StageParent
        }

        Write-Step "Deploy Rhino plugin payload"
        Deploy-PluginPayload -TargetHosts $TargetHosts

        Write-Step "Register Rhino plugins"
        Register-Plugins -TargetHosts $TargetHosts

        if ($TargetHosts -contains '9') {
            Write-Step "Commit Rhino 9 package and registration ($resolvedRhino9Ver)"
            Commit-Rhino9StagedCandidate -StageInfo $r9StageInfo -AttemptGuid $AttemptGuid -TxState $txState
        }
    } else {
        Write-Step "Payload-only deploy"
        Write-Host "Skipping native/managed build, plugin copy, and Rhino registration."
    }

    Write-Step "Sync installed AppData runtime payload"
    Sync-AppPayload

    Write-Step "Sync installed Chirp payload"
    Sync-ChirpPayload

    if ($RuntimeContract.IsDev) {
        Write-Step "Refresh dev chat runtime manifest"
        Write-Host "Skipping release post_install.py because an explicit dev runtime was selected."
        Write-ChatServiceManifests -Contract $RuntimeContract -TargetHosts $TargetHosts
    } else {
        Write-Step "Sync sealed Python release payload"
        Sync-ReleasePythonPayload
        Sync-PrimeKernelPayload
        $PrimeIncomingDir = Stage-PrimeRuntimePayload
        Write-Step "Refresh MCP, Chirp, and config installs"
        Invoke-PostInstallConfig
        Invoke-DeployTestFailurePoint -Phase 'after_post_install'
        Write-Step "Mirror current source into release venv site-packages"
        Install-ReleaseSourceIntoVenv
        Invoke-DeployTestFailurePoint -Phase 'after_venv_mirror'
        Write-ChatServiceManifests -Contract $RuntimeContract -TargetHosts $TargetHosts
        Invoke-DeployTestFailurePoint -Phase 'after_chat_manifests'
    }

    Write-Step "Verify effective runtime"
    Test-EffectiveRuntime -Contract $RuntimeContract

    if ($RuntimeContract.IsDev) {
        Write-Step "Verify dev chat manifest"
        Write-Host "Skipping release MCP client config and Chirp venv verification because an explicit dev runtime was selected."
        Test-ChatServiceManifest -Contract $RuntimeContract -TargetHosts $TargetHosts
    } else {
        Write-Step "Verify installed Chirp runtime"
        Test-ChirpRuntime

        Write-Step "Verify MCP client config and chat manifest"
        Test-McpClientConfigs
        Test-ChatServiceManifest -Contract $RuntimeContract -TargetHosts $TargetHosts
    }

    Write-Step "Verify Python module origin and multi-host doctor"
    Invoke-PostDeployDoctorAndOriginChecks -Contract $RuntimeContract -TargetHosts $TargetHosts -CheckGhMedia:((-not $PayloadOnly) -and (-not $SkipGhMedia))
    Invoke-DeployTestFailurePoint -Phase 'after_verify'

    if ($txState.Rhino9RollbackDir -and (Test-Path -LiteralPath $txState.Rhino9RollbackDir)) {
        Remove-Item -LiteralPath $txState.Rhino9RollbackDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($txState.Rhino9StageParent -and (Test-Path -LiteralPath $txState.Rhino9StageParent)) {
        Remove-Item -LiteralPath $txState.Rhino9StageParent -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($txState.VenvBackupDir -and (Test-Path -LiteralPath $txState.VenvBackupDir)) {
        Remove-Item -LiteralPath $txState.VenvBackupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($txState.ChirpVenvBackupDir -and (Test-Path -LiteralPath $txState.ChirpVenvBackupDir)) {
        Remove-Item -LiteralPath $txState.ChirpVenvBackupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (-not $PayloadOnly -and ($TargetHosts -contains '9')) {
        Remove-OldRookRhino9PackageVersions -KeepVersion $resolvedRhino9Ver
    }
} catch {
    Invoke-DeployTransactionRollback -TxState $txState
    throw
} finally {
    if ($r9LockStream) {
        try { $r9LockStream.Dispose() } catch { }
    }
    if ($r9LockAcquired -and $r9LockPath -and (Test-Path -LiteralPath $r9LockPath)) {
        Remove-Item -LiteralPath $r9LockPath -Force -ErrorAction SilentlyContinue
    }
}

if ($LiveSmoke) {
    Write-Step "Run live Rhino/Grasshopper/Chirp smoke"
    Test-LiveSmoke -Contract $RuntimeContract
} else {
    Write-Host ""
    Write-Host "Live Rhino/Grasshopper/Chirp smoke not run. Use -PayloadOnly -AllowRunning -LiveSmoke after restarting Rhino."
    Write-Host "Dev runtime smoke: use -PayloadOnly -AllowRunning -UseRepoVenv -LiveSmoke, or pass -DevPythonRuntime with a Python executable path."
}

Write-Host ""
Write-Host "Local testing deploy complete."
Write-Host "  Repo:         $RepoRoot"
Write-Host "  Targets:      $($TargetHosts -join ', ')"
Write-Host "  InstallRoot:  $InstallRoot"
Write-Host "  DataRoot:     $DataRoot"
if ($TargetHosts -contains '8') {
    Write-Host "  PluginDir(8): $PluginDir"
}
if ($TargetHosts -contains '9') {
    Write-Host "  PkgBase(9):   $Rhino9PkgBase ($resolvedRhino9Ver)"
}
Write-Host "  ChirpRoot:    $ChirpInstallRoot"
Write-Host "  Python:       $VenvPython"
Write-Host ""
Write-Host "Restart Rhino and MCP clients before testing changes loaded before this deploy."
