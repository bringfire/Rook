# register-companion.ps1
#
# Pre-registers the managed Rook companion plugin with Rhino 8.
#
# Rhino builds its in-memory plugin record list from the registry at startup.
# LoadPlugIn(GUID) only searches that list -- runtime registry writes are
# invisible.  This script must be run ONCE after deploy, BEFORE launching
# Rhino, so that native can call LoadPlugIn(companionGuid) successfully.
#
# Usage:
#   .\scripts\register-companion.ps1                              # auto-detect
#   .\scripts\register-companion.ps1 -RhpPath "C:\...\Rook.rhp"  # explicit path
#   .\scripts\register-companion.ps1 -Unregister                  # remove

[CmdletBinding()]
param(
    [string]$RhpPath,
    [ValidateSet('8.0', '9.0')]
    [string]$RhinoRegVersion = '8.0',
    [string]$RegistryRoot = 'HKCU:\Software\McNeel\Rhinoceros',
    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'

$NativeGuid    = 'a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906'
$CompanionGuid = 'b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b'
$RegBase       = "$RegistryRoot\$RhinoRegVersion\Plug-Ins\$CompanionGuid"
$UnsupportedNet48CompanionMessage = 'net48 Rook companion builds are not supported; use net8.0 Rook.rhp. net7.0 is accepted as fallback.'
$UnsupportedRuntimeMetadataMessage = 'Rook companion runtime metadata must identify a net8.0 or net7.0 build for registration.'

$ScriptDir     = Split-Path -Parent $PSCommandPath
$RepoRoot      = Split-Path -Parent $ScriptDir

function Test-RookOwnedPluginPath {
    param([string]$CandidatePath)
    if ([string]::IsNullOrWhiteSpace($CandidatePath)) { return $true }
    try {
        $norm = [System.IO.Path]::GetFullPath($CandidatePath.Trim()).TrimEnd('\', '/').ToLowerInvariant()
    } catch {
        return $false
    }
    $repoNorm = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').ToLowerInvariant()
    $appDataRaw = if (-not [string]::IsNullOrWhiteSpace($env:ROOK_DEPLOY_APPDATA_OVERRIDE)) {
        $env:ROOK_DEPLOY_APPDATA_OVERRIDE
    } else {
        [Environment]::GetFolderPath('ApplicationData')
    }
    $appDataNorm = [System.IO.Path]::GetFullPath($appDataRaw).TrimEnd('\', '/').ToLowerInvariant()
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

function Assert-NoForeignRookRegistration {
    foreach ($guid in @($NativeGuid, $CompanionGuid)) {
        $plugInSubKey = "$RegistryRoot\$RhinoRegVersion\Plug-Ins\$guid\PlugIn"
        $prop = Get-ItemProperty -Path $plugInSubKey -Name 'FileName' -ErrorAction SilentlyContinue
        if ($prop -and -not [string]::IsNullOrWhiteSpace([string]$prop.FileName)) {
            if (-not (Test-RookOwnedPluginPath -CandidatePath ([string]$prop.FileName))) {
                throw "Refusing registration change for Rhino $RhinoRegVersion GUID ${guid}: FileName '$($prop.FileName)' belongs to a foreign/rook2 installation."
            }
        }
    }
}

function Test-PathHasExactSegment {
    param(
        [string]$Path,
        [string]$Segment
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $segments = $fullPath -split '[\\/]+'
    foreach ($part in $segments) {
        if ($part -ieq $Segment) {
            return $true
        }
    }

    return $false
}

function Assert-SupportedCompanionRhpPath {
    param([string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)

    if (Test-PathHasExactSegment -Path $Path -Segment 'net48') {
        throw $UnsupportedNet48CompanionMessage
    }

    if ((Test-PathHasExactSegment -Path $Path -Segment 'net8.0') -or
        (Test-PathHasExactSegment -Path $Path -Segment 'net7.0')) {
        return
    }

    $runtimeConfigPath = [System.IO.Path]::ChangeExtension($fullPath, '.runtimeconfig.json')
    if (-not (Test-Path $runtimeConfigPath)) {
        throw "$UnsupportedRuntimeMetadataMessage Missing runtime metadata at $runtimeConfigPath."
    }

    try {
        $metadata = Get-Content -Path $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        throw "$UnsupportedRuntimeMetadataMessage Runtime metadata at ${runtimeConfigPath} is not valid JSON: $_"
    }

    $tfm = $metadata.runtimeOptions.tfm
    if ($tfm -eq 'net8.0' -or $tfm -eq 'net7.0') {
        return
    }

    if ($tfm -eq 'net48') {
        throw $UnsupportedNet48CompanionMessage
    }

    $reportedTfm = if ($tfm) { $tfm } else { '(missing)' }
    throw "$UnsupportedRuntimeMetadataMessage Found target framework '$reportedTfm' in $runtimeConfigPath."
}

# ---- Unregister -----------------------------------------------------------

if ($Unregister) {
    Assert-NoForeignRookRegistration
    if (Test-Path $RegBase) {
        Remove-Item -Path $RegBase -Recurse -Force
        Write-Host "Removed registration at $RegBase"
    } else {
        Write-Host 'Not registered -- nothing to remove.'
    }
    exit 0
}

Assert-NoForeignRookRegistration

# ---- Resolve RHP path -----------------------------------------------------

if (-not $RhpPath) {
    $ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $RepoRoot  = Split-Path -Parent $ScriptDir
    $RhpSource = $null

    # Priority 1: Sibling runtime payload beside deployed RookNative.rhp.
    # The release installer keeps RookNative at the root and managed payloads
    # under runtime subdirectories.
    $NativeRegPath = "$RegistryRoot\$RhinoRegVersion\Plug-Ins\$NativeGuid\PlugIn"
    $NativeReg     = Get-ItemProperty -Path $NativeRegPath -Name 'FileName' -ErrorAction SilentlyContinue

    if ($NativeReg -and $NativeReg.FileName) {
        $NativeDir = Split-Path -Parent $NativeReg.FileName
        if ($RhinoRegVersion -eq '9.0') {
            $ColocatedCandidates = @(
                (Join-Path $NativeDir 'net8.0\Rook.rhp')
            )
        } else {
            $ColocatedCandidates = @(
                (Join-Path $NativeDir 'net8.0\Rook.rhp'),
                (Join-Path $NativeDir 'net7.0\Rook.rhp'),
                (Join-Path $NativeDir 'Rook.rhp')
            )
        }

        foreach ($Colocated in $ColocatedCandidates) {
            if (Test-Path $Colocated) {
                $RhpPath = (Resolve-Path $Colocated).Path
                $RhpSource = 'installed beside RookNative'
                break
            }
        }
    }

    # Priority 2: Repo build outputs (development workflow).
    if (-not $RhpPath) {
        if ($RhinoRegVersion -eq '9.0') {
            $Candidates = @(
                (Join-Path $RepoRoot 'src\Rook\bin\Debug\net8.0\Rook.rhp'),
                (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp')
            )
        } else {
            $Candidates = @(
                (Join-Path $RepoRoot 'src\Rook\bin\Debug\net8.0\Rook.rhp'),
                (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp'),
                (Join-Path $RepoRoot 'src\Rook\bin\Debug\net7.0\Rook.rhp'),
                (Join-Path $RepoRoot 'src\Rook\bin\Release\net7.0\Rook.rhp')
            )
        }

        foreach ($c in $Candidates) {
            if (Test-Path $c) {
                $RhpPath = (Resolve-Path $c).Path
                $RhpSource = 'repo managed build output'
                break
            }
        }
    }

    if (-not $RhpPath) {
        $msg = "Could not find Rook.rhp.`n"
        $msg += "  Checked runtime payload beside registered RookNative (not found or native not registered).`n"
        $msg += "  Checked repo net8.0/net7.0 build outputs (not built).`n`n"
        $msg += "Build the managed companion first:`n"
        $msg += "  dotnet build src\Rook\Rook.csproj -c Debug`n`n"
        $msg += "Or pass -RhpPath explicitly:`n"
        $msg += "  .\scripts\register-companion.ps1 -RhpPath 'C:\path\to\Rook.rhp'"
        Write-Error $msg
        exit 1
    }
}

if (-not (Test-Path $RhpPath)) {
    Write-Error "File not found: $RhpPath"
    exit 1
}

$RhpPath = (Resolve-Path $RhpPath).Path
Assert-SupportedCompanionRhpPath -Path $RhpPath

if ($RhpSource) {
    Write-Host "Found companion $RhpSource`: $RhpPath"
}
Write-Host "Registering companion: $RhpPath"

# ---- Write registry -------------------------------------------------------

# Main plugin key -- mirrors structure of existing Rhino .NET plugins.
if (-not (Test-Path $RegBase)) {
    New-Item -Path $RegBase -Force | Out-Null
}
Remove-ItemProperty -LiteralPath $RegBase -Name 'RuiFile' -ErrorAction SilentlyContinue

# String values
Set-ItemProperty -Path $RegBase -Name 'Name'         -Value 'Rook'         -Type String
Set-ItemProperty -Path $RegBase -Name 'EnglishName'  -Value 'Rook'         -Type String
Set-ItemProperty -Path $RegBase -Name 'Organization' -Value 'Bringfire'    -Type String
Set-ItemProperty -Path $RegBase -Name 'Address'      -Value ''             -Type String
Set-ItemProperty -Path $RegBase -Name 'Country'      -Value ''             -Type String
Set-ItemProperty -Path $RegBase -Name 'Phone'        -Value ''             -Type String
Set-ItemProperty -Path $RegBase -Name 'EMail'        -Value ''             -Type String
Set-ItemProperty -Path $RegBase -Name 'WebSite'      -Value 'https://github.com/bringfire/rook-release'          -Type String
Set-ItemProperty -Path $RegBase -Name 'UpdateURL'    -Value 'https://github.com/bringfire/rook-release/releases' -Type String
Set-ItemProperty -Path $RegBase -Name 'Fax'          -Value ''             -Type String
Set-ItemProperty -Path $RegBase -Name 'RegPath'      -Value "\\HKEY_CURRENT_USER\Software\McNeel\Rhinoceros\$RhinoRegVersion\Plug-Ins\$CompanionGuid" -Type String

# DWORD values
Set-ItemProperty -Path $RegBase -Name 'Type'             -Value 0x10 -Type DWord  # utility plugin
Set-ItemProperty -Path $RegBase -Name 'IsDotNETPlugIn'   -Value 1    -Type DWord
Set-ItemProperty -Path $RegBase -Name 'LoadMode'         -Value 2    -Type DWord  # when needed
Set-ItemProperty -Path $RegBase -Name 'LoadProtection'   -Value 1    -Type DWord
Set-ItemProperty -Path $RegBase -Name 'AddToHelpMenu'    -Value 0    -Type DWord
Set-ItemProperty -Path $RegBase -Name 'DirectoryInstall' -Value 0    -Type DWord

# PlugIn subkey with FileName -- this is how Rhino locates the .rhp on disk.
$PlugInKey = "$RegBase\PlugIn"
if (-not (Test-Path $PlugInKey)) {
    New-Item -Path $PlugInKey -Force | Out-Null
}
Set-ItemProperty -Path $PlugInKey -Name 'FileName' -Value $RhpPath -Type String

# CommandList subkey (empty -- Rhino expects it to exist).
$CmdKey = "$RegBase\CommandList"
if (-not (Test-Path $CmdKey)) {
    New-Item -Path $CmdKey -Force | Out-Null
}

# ---- Verify ---------------------------------------------------------------

$Errors = @()

$verifyRuiFile = Get-ItemProperty -LiteralPath $RegBase -Name 'RuiFile' -ErrorAction SilentlyContinue
if ($verifyRuiFile) { $Errors += 'RuiFile: expected absent' }

# Check PlugIn\FileName
$verifyFile = Get-ItemProperty -Path "$RegBase\PlugIn" -Name 'FileName' -ErrorAction SilentlyContinue
if (-not $verifyFile -or $verifyFile.FileName -ne $RhpPath) {
    $got = '(null)'
    if ($verifyFile) { $got = $verifyFile.FileName }
    $Errors += "PlugIn\FileName: expected '$RhpPath', got '$got'"
}

# Check critical metadata on root key
$verifyRoot = Get-ItemProperty -Path $RegBase -ErrorAction SilentlyContinue
if ($verifyRoot) {
    if ($verifyRoot.IsDotNETPlugIn -ne 1) { $Errors += "IsDotNETPlugIn: expected 1, got $($verifyRoot.IsDotNETPlugIn)" }
    if ($verifyRoot.LoadProtection -ne 1) { $Errors += "LoadProtection: expected 1, got $($verifyRoot.LoadProtection)" }
    if ($verifyRoot.Name -ne 'Rook')      { $Errors += "Name: expected 'Rook', got '$($verifyRoot.Name)'" }
    if ($verifyRoot.Type -ne 0x10)        { $Errors += "Type: expected 16, got $($verifyRoot.Type)" }
} else {
    $Errors += "Root key not found at $RegBase"
}

# Check CommandList subkey exists
if (-not (Test-Path "$RegBase\CommandList")) {
    $Errors += 'CommandList subkey missing'
}

if ($Errors.Count -gt 0) {
    Write-Error ("Verification failed:`n  " + ($Errors -join "`n  "))
    exit 1
}

Write-Host ''
Write-Host 'Registration verified.'
Write-Host "  GUID:           $CompanionGuid"
Write-Host "  FileName:       $RhpPath"
Write-Host '  IsDotNETPlugIn: 1'
Write-Host '  Type:           0x10 (utility)'
Write-Host ''
Write-Host 'Start Rhino now -- RookNative will auto-load the companion.'
exit 0
