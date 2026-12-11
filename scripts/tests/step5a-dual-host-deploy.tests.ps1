$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
Set-Location $RepoRoot

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw "Assertion failed: $Message"
    }
}

function Assert-Equal {
    param($Actual, $Expected, [string]$Message)
    if ($Actual -cne $Expected) {
        throw "Assertion failed: $Message (expected '$Expected', got '$Actual')"
    }
}

function Assert-Throws {
    param([scriptblock]$Action, [string]$Pattern = '', [string]$Message = 'Expected action to throw')
    $threw = $false
    $errMsg = ''
    try {
        & $Action
    } catch {
        $threw = $true
        $errMsg = $_.Exception.Message
    }
    if (-not $threw) {
        throw "Assertion failed: $Message (no exception thrown)"
    }
    if ($Pattern -and ($errMsg -notmatch $Pattern)) {
        throw "Assertion failed: $Message (exception '$errMsg' did not match '$Pattern')"
    }
}

$DeployScript = Join-Path $RepoRoot 'scripts\deploy-local-testing.ps1'
$RegisterSuiteScript = Join-Path $RepoRoot 'scripts\register-rooknative-suite.ps1'
$RegisterCompanionScript = Join-Path $RepoRoot 'scripts\register-companion.ps1'
$BundledPython = Join-Path $env:LOCALAPPDATA 'Rook\python\cpython-3.11.9\python.exe'
$DevTestPython = 'C:\repos\Rook\mcp_server\.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $DevTestPython -PathType Leaf)) {
    $DevTestPython = Join-Path $env:LOCALAPPDATA 'Rook\venv\Scripts\python.exe'
}

Assert-True (Test-Path -LiteralPath $BundledPython -PathType Leaf) "Bundled stdlib CPython missing: $BundledPython"
Assert-True (Test-Path -LiteralPath $DevTestPython -PathType Leaf) "Dev/test Python interpreter missing: $DevTestPython"

$TestGuid = [Guid]::NewGuid().ToString('N')
$TempRoot = Join-Path ([IO.Path]::GetTempPath()) "rook-step5a-test-$TestGuid"
$TestRegRoot = "HKCU:\Software\RookStep5aTest_$TestGuid"
New-Item -ItemType Directory -Force -Path $TempRoot | Out-Null

# Load function ASTs from deploy-local-testing.ps1 without running top-level statements
$tokens = $null
$parseErrors = $null
$DeployAst = [System.Management.Automation.Language.Parser]::ParseFile($DeployScript, [ref]$tokens, [ref]$parseErrors)
Assert-True ($parseErrors.Count -eq 0) "deploy-local-testing.ps1 must parse without errors"
$DeployFunctions = @($DeployAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
    $node.Parent -is [System.Management.Automation.Language.NamedBlockAst]
}, $true))

function Import-DeployHelpersIntoScope {
    foreach ($fn in $DeployFunctions) {
        Invoke-Expression $fn.Extent.Text
    }
}

function New-IsolatedProfile {
    param([string]$Name)
    $root = Join-Path $TempRoot $Name
    $app = Join-Path $root 'AppData'
    $loc = Join-Path $root 'LocalAppData'
    $homeDir = Join-Path $root 'UserProfile'
    New-Item -ItemType Directory -Force -Path $app, $loc, $homeDir | Out-Null
    return [pscustomobject]@{
        Root = $root
        AppData = $app
        LocalAppData = $loc
        UserHome = $homeDir
        RegRoot = "$TestRegRoot\$Name"
    }
}

function Invoke-DeploySubprocess {
    param(
        [Parameter(Mandatory = $true)]$Profile,
        [Parameter(Mandatory = $true)][string[]]$Args,
        [string]$FailAt = ''
    )
    $envVars = @{
        ROOK_DEPLOY_APPDATA_OVERRIDE = $Profile.AppData
        ROOK_DEPLOY_LOCALAPPDATA_OVERRIDE = $Profile.LocalAppData
        ROOK_DEPLOY_USERPROFILE_OVERRIDE = $Profile.UserHome
        ROOK_DEPLOY_REGISTRY_ROOT = $Profile.RegRoot
        ROOK_DEPLOY_TEST_FAIL_AT = $FailAt
    }
    $saved = @{}
    foreach ($k in $envVars.Keys) {
        $saved[$k] = [Environment]::GetEnvironmentVariable($k)
        [Environment]::SetEnvironmentVariable($k, $envVars[$k])
    }
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $DeployScript @Args 2>&1
        return [pscustomobject]@{
            ExitCode = $LASTEXITCODE
            Output = ($out -join "`n")
        }
    } finally {
        $ErrorActionPreference = $prevEap
        foreach ($k in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($k, $saved[$k])
        }
    }
}

function Seed-FakeRhino9Install {
    param(
        [Parameter(Mandatory = $true)]$Profile,
        [string]$Version = '1.7.0',
        [switch]$UseRealBinaries
    )
    $pkgBase = Join-Path $Profile.AppData 'McNeel\Rhinoceros\packages\9.0\Rook'
    $verDir = Join-Path $pkgBase $Version
    $net8Dir = Join-Path $verDir 'net8.0'
    New-Item -ItemType Directory -Force -Path $net8Dir | Out-Null
    $nativeRhp = Join-Path $verDir 'RookNative.rhp'
    $compRhp = Join-Path $net8Dir 'Rook.rhp'

    if ($UseRealBinaries) {
        Copy-Item -LiteralPath (Join-Path $RepoRoot 'src\RookNative\bin\Release\x64\RookNative.rhp') -Destination $nativeRhp -Force
        Copy-Item -LiteralPath (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp') -Destination $compRhp -Force
        foreach ($f in @('Rook.deps.json', 'Rook.runtimeconfig.json')) {
            Copy-Item -LiteralPath (Join-Path $RepoRoot "src\Rook\bin\Release\net8.0\$f") -Destination (Join-Path $net8Dir $f) -Force
        }
        foreach ($dll in @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0') -Filter '*.dll' -File -Force)) {
            if ($dll.Name -ine 'RookBim.dll') {
                Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $net8Dir $dll.Name) -Force
            }
        }
        $gh2Src = Join-Path $RepoRoot 'src\Rook.Gh2\bin\Release\net8.0-windows'
        foreach ($f in @('Rook.Gh2.dll', 'Rook.Gh2.deps.json', 'Rook.Gh2.Reader.dll', 'Rook.Gh2.Support.dll', 'Rook.Gh2.GraphRoots.dll')) {
            Copy-Item -LiteralPath (Join-Path $gh2Src $f) -Destination (Join-Path $net8Dir $f) -Force
        }
    } else {
        [System.IO.File]::WriteAllText($nativeRhp, "prior-native-$Version", [System.Text.Encoding]::ASCII)
        [System.IO.File]::WriteAllText($compRhp, "prior-comp-$Version", [System.Text.Encoding]::ASCII)
    }
    [System.IO.File]::WriteAllText((Join-Path $verDir 'manifest.yml'), "name: Rook`nversion: $Version`nauthors:`n- Bringfire`n", [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $pkgBase 'manifest.txt'), "$Version`n", [System.Text.UTF8Encoding]::new($false))

    $savedAppOverride = [Environment]::GetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE')
    [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $Profile.AppData)
    try {
        & $RegisterSuiteScript -RhinoRegVersion '9.0' -RegistryRoot $Profile.RegRoot -NativeRhpPath $nativeRhp -CompanionRhpPath $compRhp -SkipChatManifest | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to seed Rhino 9 suite registration for $Version"
        }
    } finally {
        [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $savedAppOverride)
    }
    return [pscustomobject]@{
        PkgBase = $pkgBase
        VerDir = $verDir
        NativeRhp = $nativeRhp
        CompanionRhp = $compRhp
    }
}

try {
    # -----------------------------------------------------------------------
    # 1. Real compiled binary ASCII marker scans + dual-bridge mismatch
    # -----------------------------------------------------------------------
    & {
        $AppDataRoot = Join-Path $TempRoot 'scope1\AppData'
        $LocalAppDataRoot = Join-Path $TempRoot 'scope1\LocalAppData'
        $UserHomeRoot = Join-Path $TempRoot 'scope1\UserHome'
        $RookRegistryRoot = "$TestRegRoot\scope1"
        $PluginDir = Join-Path $AppDataRoot 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
        $Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
        . Import-DeployHelpersIntoScope

        $realNative = Join-Path $RepoRoot 'src\RookNative\bin\Release\x64\RookNative.rhp'
        $realComp = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp'
        Assert-Equal (Get-PluginBridgeAbiVersion -Path $realNative -MarkerName 'ROOK_GH_BRIDGE_ABI') '19' 'Real RookNative.rhp GH1 marker'
        Assert-Equal (Get-PluginBridgeAbiVersion -Path $realNative -MarkerName 'ROOK_GH2_BRIDGE_ABI') '1' 'Real RookNative.rhp GH2 marker'
        Assert-Equal (Get-PluginBridgeAbiVersion -Path $realComp -MarkerName 'ROOK_GH_BRIDGE_ABI') '19' 'Real Rook.rhp GH1 marker'
        Assert-Equal (Get-PluginBridgeAbiVersion -Path $realComp -MarkerName 'ROOK_GH2_BRIDGE_ABI') '1' 'Real Rook.rhp GH2 marker'

        $synA = Join-Path $TempRoot 'synA.rhp'
        $synB = Join-Path $TempRoot 'synB.rhp'
        [System.IO.File]::WriteAllText($synA, 'ROOK_GH_BRIDGE_ABI=19;ROOK_GH2_BRIDGE_ABI=1;', [System.Text.Encoding]::ASCII)
        [System.IO.File]::WriteAllText($synB, 'ROOK_GH_BRIDGE_ABI=19;ROOK_GH2_BRIDGE_ABI=2;', [System.Text.Encoding]::ASCII)
        Assert-Throws {
            Assert-DualBridgeMarkersPair -NativePath $synA -CompanionPath $synB -ExpectedGh1Abi '19' -ExpectedGh2Abi '1' -Label 'test'
        } 'GH2 bridge ABI mismatch' 'Matching GH1 with mismatched GH2 must be rejected'
    }
    Write-Host '[PASS] 1. Compiled binary ASCII markers & GH2 mismatch rejection'

    # -----------------------------------------------------------------------
    # 2. Early rejection of invalid Rhino 9 package versions (zero side effects)
    # -----------------------------------------------------------------------
    & {
        $AppDataRoot = Join-Path $TempRoot 'scope2\AppData'
        $Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
        . Import-DeployHelpersIntoScope
        foreach ($badVer in @('../escape', '1.8.0.', 'manifest.txt', 'CON')) {
            Assert-Throws { Assert-ValidRhino9PackageVersion -Version $badVer -ContainerRoot $Rhino9PkgBase | Out-Null } 'Invalid Rhino 9 package version' "Must reject bad version '$badVer'"
        }
    }
    $profBad = New-IsolatedProfile -Name 'badver'
    $badRes = Invoke-DeploySubprocess -Profile $profBad -Args @('-RhinoTarget', '9', '-Rhino9PackageVersion', '../escape', '-SkipBuild', '-DevPythonRuntime', $DevTestPython)
    Assert-True ($badRes.ExitCode -ne 0) "Subprocess with bad Rhino9PackageVersion must exit non-zero"
    Assert-Equal @(Get-ChildItem -LiteralPath $profBad.AppData -Force).Count 0 "Early rejection must leave AppData empty"
    Assert-Equal @(Get-ChildItem -LiteralPath $profBad.LocalAppData -Force).Count 0 "Early rejection must leave LocalAppData empty"
    Assert-True (-not (Test-Path -LiteralPath $profBad.RegRoot)) "Early rejection must leave HKCU hive absent"
    Write-Host '[PASS] 2. Early Rhino 9 package version validation (zero FS/registry side effects)'

    # -----------------------------------------------------------------------
    # 3. Host detection (no 7.0 query, major check) & Resolve-TargetRhinoHosts
    # -----------------------------------------------------------------------
    & {
        $AppDataRoot = Join-Path $TempRoot 'scope3\AppData'
        $PluginDir = Join-Path $AppDataRoot 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
        $Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
        . Import-DeployHelpersIntoScope

        $hBoth = Get-InstalledRhinoHosts `
            -RegistryInstallReader { param($rv) if ($rv -notin @('8.0', '9.0')) { throw "Forbidden reg query: $rv" }; @{ Path = "C:\Fake\$rv\System"; InstallPath = "C:\Fake\$rv" } } `
            -PathExistsChecker { param($p) $p -like 'C:\Fake\*' } `
            -ExeMajorReader { param($p) if ($p -match '8\.0') { 8 } elseif ($p -match '9\.0') { 9 } else { 0 } }
        Assert-True ($hBoth.Contains('8') -and $hBoth.Contains('9')) 'Mock both hosts detected'

        $hOnly9 = Get-InstalledRhinoHosts `
            -RegistryInstallReader { param($rv) if ($rv -eq '9.0') { @{ Path = 'C:\Fake\9.0\System'; InstallPath = 'C:\Fake\9.0' } } else { $null } } `
            -PathExistsChecker { param($p) $p -like 'C:\Fake\9.0\*' } `
            -ExeMajorReader { param($p) 9 }
        Assert-True ((-not $hOnly9.Contains('8')) -and $hOnly9.Contains('9')) 'Mock 9-only detected'

        $hWrongMajor = Get-InstalledRhinoHosts `
            -RegistryInstallReader { param($rv) @{ Path = "C:\Fake\$rv\System"; InstallPath = "C:\Fake\$rv" } } `
            -PathExistsChecker { param($p) $true } `
            -ExeMajorReader { param($p) 8 } # 9.0 exe reports major 8 -> ignored!
        Assert-True ($hWrongMajor.Contains('8') -and (-not $hWrongMajor.Contains('9'))) 'Wrong-major Rhino 9 exe must be ignored'

        Assert-Equal ((Resolve-TargetRhinoHosts -DetectedHosts $hBoth -RequestedTarget 'Auto') -join ',') '8,9' 'Auto with both'
        Assert-Equal ((Resolve-TargetRhinoHosts -DetectedHosts $hOnly9 -RequestedTarget 'Auto') -join ',') '9' 'Auto with 9-only'
        Assert-Equal ((Resolve-TargetRhinoHosts -DetectedHosts $hOnly9 -RequestedTarget 'All') -join ',') '9' 'All with 9-only'
        Assert-Throws { Resolve-TargetRhinoHosts -DetectedHosts $hOnly9 -RequestedTarget '8' } 'not detected' 'Target 8 with 9-only must fail'
        Assert-Throws { Resolve-TargetRhinoHosts -DetectedHosts @{ '8' = @{} } -RequestedTarget '9' } 'not detected' 'Target 9 with 8-only must fail'

        New-Item -ItemType Directory -Force -Path $Rhino9PkgBase | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $Rhino9PkgBase 'manifest.txt'), "1.8.0`n", [System.Text.UTF8Encoding]::new($false))
        Assert-Equal ((Resolve-TargetRhinoHosts -DetectedHosts $hBoth -RequestedTarget 'Auto' -IsPayloadOnly) -join ',') '9' 'PayloadOnly Auto must target deployed hosts only'
    }
    Write-Host '[PASS] 3. Host detection (no 7.0, FileVersion major) & target truth table'

    # -----------------------------------------------------------------------
    # 4. Revit.exe stopped-host guard in Assert-NoRunningRhino & FullBlockers
    # -----------------------------------------------------------------------
    & {
        $deployRaw = Get-Content -LiteralPath $DeployScript -Raw
        . Import-DeployHelpersIntoScope
        $bodyRhino = ($DeployFunctions | Where-Object Name -eq 'Assert-NoRunningRhino').Extent.Text
        $bodyFull = ($DeployFunctions | Where-Object Name -eq 'Assert-NoRunningFullDeployBlockers').Extent.Text
        Assert-True ($bodyRhino -match 'Assert-NoRunningRevit') 'Assert-NoRunningRhino must invoke Assert-NoRunningRevit'
        Assert-True ($bodyFull -match 'Get-RunningRevitProcesses') 'Assert-NoRunningFullDeployBlockers must check Get-RunningRevitProcesses'
        function Get-RunningRevitProcesses { return @([pscustomobject]@{ ProcessName = 'Revit'; Id = 99999; Path = 'C:\Revit.exe' }) }
        Assert-Throws { Assert-NoRunningRevit } 'Revit' 'Running Revit.exe must abort deploy'
    }
    Write-Host '[PASS] 4. Revit.exe stopped-host guard checks before copies'

    # -----------------------------------------------------------------------
    # 5. register-rooknative-suite.ps1 + LoadProtection=1 + foreign rook2 unregister
    # -----------------------------------------------------------------------
    $profReg = New-IsolatedProfile -Name 'regtest'
    $seededReg = Seed-FakeRhino9Install -Profile $profReg -Version '1.8.0' -UseRealBinaries
    $lpNat = (Get-ItemProperty -Path "$($profReg.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906" -Name 'LoadProtection').LoadProtection
    $lpComp = (Get-ItemProperty -Path "$($profReg.RegRoot)\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b" -Name 'LoadProtection').LoadProtection
    Assert-Equal "$lpNat" '1' 'Native LoadProtection must be 1'
    Assert-Equal "$lpComp" '1' 'Companion LoadProtection must be 1'

    $compPlugInKey = "$($profReg.RegRoot)\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn"
    Set-ItemProperty -Path $compPlugInKey -Name 'FileName' -Value 'C:\Users\bring\AppData\Roaming\McNeel\Rhinoceros\9.0\Plug-ins\rook2\Rook.rhp'
    $savedAppReg = [Environment]::GetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE')
    [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $profReg.AppData)
    try {
        Assert-Throws {
            & $RegisterSuiteScript -RhinoRegVersion '9.0' -RegistryRoot $profReg.RegRoot -NativeRhpPath $seededReg.NativeRhp -CompanionRhpPath $seededReg.CompanionRhp -SkipChatManifest
        } 'foreign/rook2' 'Register with foreign rook2 companion must fail closed'
        Assert-True (Test-Path "$($profReg.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906") 'Owned native key must remain intact on register refusal'

        Assert-Throws {
            & $RegisterSuiteScript -RhinoRegVersion '9.0' -RegistryRoot $profReg.RegRoot -Unregister -SkipChatManifest
        } 'foreign/rook2' 'Unregister with foreign rook2 companion must fail closed'
        Assert-True (Test-Path "$($profReg.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906") 'Owned native key must be preserved when -Unregister refuses foreign companion'

        Set-ItemProperty -Path $compPlugInKey -Name 'FileName' -Value $seededReg.CompanionRhp
        & $RegisterSuiteScript -RhinoRegVersion '9.0' -RegistryRoot $profReg.RegRoot -Unregister -SkipChatManifest | Out-Null
        Assert-Equal $LASTEXITCODE 0 'Clean Unregister must succeed'
        Assert-True (-not (Test-Path "$($profReg.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906")) 'Native key removed after clean Unregister'
    } finally {
        [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $savedAppReg)
    }
    Write-Host '[PASS] 5. Registration LoadProtection=1 & foreign rook2 fail-closed + Unregister'

    # -----------------------------------------------------------------------
    # 6. Install-ReleaseSourceIntoVenv with -I & preserved _contracts/_bundled + siblings
    # -----------------------------------------------------------------------
    $profVenv = New-IsolatedProfile -Name 'venvmirror'
    & {
        $InstallRoot = Join-Path $profVenv.LocalAppData 'Rook\app'
        $RuntimeRoot = Join-Path $profVenv.LocalAppData 'Rook'
        $venvRoot = Join-Path $RuntimeRoot 'venv'
        $VenvPython = Join-Path $venvRoot 'Scripts\python.exe'
        . Import-DeployHelpersIntoScope

        & $BundledPython -m venv --without-pip $venvRoot
        Assert-Equal $LASTEXITCODE 0 'Create isolated test venv'

        $sitePackages = Join-Path $venvRoot 'Lib\site-packages'
        New-Item -ItemType Directory -Force -Path (Join-Path $sitePackages 'rook\gh2_index\_contracts'), (Join-Path $sitePackages 'rook\gh2_knowledge\_bundled') | Out-Null
        Set-Content -LiteralPath (Join-Path $sitePackages 'rook\gh2_index\_contracts\wheel-sentinel.json') -Value '{}' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $sitePackages 'rook\gh2_knowledge\_bundled\wheel-sentinel.txt') -Value 'keep' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $sitePackages 'rook\server.py') -Value '# stale wheel server' -Encoding UTF8

        $destSrcRook = Join-Path $InstallRoot 'mcp_server\src\rook'
        New-Item -ItemType Directory -Force -Path $destSrcRook | Out-Null
        & robocopy (Join-Path $RepoRoot 'mcp_server\src\rook') $destSrcRook '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null

        Install-ReleaseSourceIntoVenv

        Assert-True (Test-Path (Join-Path $sitePackages 'rook\gh2_index\_contracts\wheel-sentinel.json')) '_contracts must preserve wheel-packaged sentinel'
        Assert-True (Test-Path (Join-Path $sitePackages 'rook\gh2_index\_contracts\examined-types-table.json')) '_contracts must receive repo contract JSONs'
        Assert-True (Test-Path (Join-Path $sitePackages 'rook\gh2_knowledge\_bundled\manifest.json')) '_bundled must contain synced GH2 knowledge manifest'
        Assert-True (Test-Path (Join-Path $sitePackages 'rook_gh2_reader\__init__.py')) 'Sibling rook_gh2_reader must be synced'
        Assert-True (Test-Path (Join-Path $sitePackages 'rook_gh2_support\__init__.py')) 'Sibling rook_gh2_support must be synced'

        $importOut = & $VenvPython -I -c "import pathlib, rook, rook.doctor, rook_gh2_reader, rook_gh2_support; print(pathlib.Path(rook.doctor.__file__).resolve())"
        Assert-Equal $LASTEXITCODE 0 "Isolated -I import must succeed after venv mirror: $importOut"
        Assert-True (($importOut -join '') -like "*venvmirror*Lib*site-packages*rook*doctor.py") "Unexpected -I import origin: $importOut"
    }
    Write-Host '[PASS] 6. Install-ReleaseSourceIntoVenv (_contracts/_bundled preserved, siblings + -I verified)'

    # -----------------------------------------------------------------------
    # 7. One-sided Rhino 9 -ManagedOnly and -NativeOnly (skew, mismatch, hash preservation)
    # -----------------------------------------------------------------------
    & {
        $profOne = New-IsolatedProfile -Name 'onesided'
        $seeded = Seed-FakeRhino9Install -Profile $profOne -Version '1.8.0' -UseRealBinaries

        $Configuration = 'Release'
        $AppDataRoot = $profOne.AppData
        $LocalAppDataRoot = $profOne.LocalAppData
        $UserHomeRoot = $profOne.UserHome
        $RookRegistryRoot = $profOne.RegRoot
        $PluginDir = Join-Path $AppDataRoot 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
        $Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
        $GhMediaDir = Join-Path $AppDataRoot 'Grasshopper\Libraries\Rook.GhMedia'
        $ManagedCompanionRuntimes = @('net8.0', 'net7.0', 'net48')
        . Import-DeployHelpersIntoScope
        function Get-RunningRhinoProcesses { return @() }
        function Get-RunningRevitProcesses { return @() }
        function Get-RunningAutoCadProcesses { return @() }

        # Pointer/GUID skew refusal
        Set-ItemProperty -Path "$RookRegistryRoot\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn" -Name 'FileName' -Value (Join-Path $Rhino9PkgBase '0.9.0\net8.0\Rook.rhp')
        Assert-Throws { Deploy-ManagedOnlyPayload -TargetHosts @('9') } 'does not match active package binary' 'ManagedOnly must reject GUID/pointer skew'
        Set-ItemProperty -Path "$RookRegistryRoot\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn" -Name 'FileName' -Value $seeded.CompanionRhp

        $savedOneApp = [Environment]::GetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE')
        [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $profOne.AppData)
        try {
            # Also seed Rhino 8 payload + reg so dual-host one-sided paths (@('8','9')) are verified
            New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'src\RookNative\bin\Release\x64\RookNative.rhp') -Destination (Join-Path $PluginDir 'RookNative.rhp') -Force
            foreach ($rt in $ManagedCompanionRuntimes) {
                $rtSrc = Join-Path $RepoRoot "src\Rook\bin\Release\$rt"
                $rtDir = Join-Path $PluginDir $rt
                New-Item -ItemType Directory -Force -Path $rtDir | Out-Null
                & robocopy $rtSrc $rtDir '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
            }
            & $RegisterSuiteScript -RhinoRegVersion '8.0' -RegistryRoot $profOne.RegRoot -NativeRhpPath (Join-Path $PluginDir 'RookNative.rhp') -CompanionRhpPath (Join-Path $PluginDir 'net8.0\Rook.rhp') -SkipChatManifest | Out-Null
            Assert-Equal $LASTEXITCODE 0 'Seed Rhino 8 suite registration for one-sided test'

            # NativeOnly preserves companion & manifest.txt across both hosts
            $compHashBefore = (Get-FileHash -LiteralPath $seeded.CompanionRhp -Algorithm SHA256).Hash
            $r8CompHashBefore = (Get-FileHash -LiteralPath (Join-Path $PluginDir 'net8.0\Rook.rhp') -Algorithm SHA256).Hash
            $manifestBefore = [System.IO.File]::ReadAllBytes((Join-Path $seeded.PkgBase 'manifest.txt'))
            Deploy-NativeOnlyHostsPayload -TargetHosts @('8', '9')
            Assert-Equal (Get-FileHash -LiteralPath $seeded.CompanionRhp -Algorithm SHA256).Hash $compHashBefore 'NativeOnly must preserve Rhino 9 companion Rook.rhp'
            Assert-Equal (Get-FileHash -LiteralPath (Join-Path $PluginDir 'net8.0\Rook.rhp') -Algorithm SHA256).Hash $r8CompHashBefore 'NativeOnly must preserve Rhino 8 companion Rook.rhp'
            Assert-Equal ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path $seeded.PkgBase 'manifest.txt')))) ([Convert]::ToBase64String($manifestBefore)) 'NativeOnly must preserve manifest.txt'

            # ManagedOnly preserves native & manifest.txt across both hosts
            $natHashBefore = (Get-FileHash -LiteralPath $seeded.NativeRhp -Algorithm SHA256).Hash
            $r8NatHashBefore = (Get-FileHash -LiteralPath (Join-Path $PluginDir 'RookNative.rhp') -Algorithm SHA256).Hash
            Deploy-ManagedOnlyPayload -TargetHosts @('8', '9')
            Assert-Equal (Get-FileHash -LiteralPath $seeded.NativeRhp -Algorithm SHA256).Hash $natHashBefore 'ManagedOnly must preserve Rhino 9 native RookNative.rhp'
            Assert-Equal (Get-FileHash -LiteralPath (Join-Path $PluginDir 'RookNative.rhp') -Algorithm SHA256).Hash $r8NatHashBefore 'ManagedOnly must preserve Rhino 8 native RookNative.rhp'
            Assert-Equal ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path $seeded.PkgBase 'manifest.txt')))) ([Convert]::ToBase64String($manifestBefore)) 'ManagedOnly must preserve manifest.txt'
        } finally {
            [Environment]::SetEnvironmentVariable('ROOK_DEPLOY_APPDATA_OVERRIDE', $savedOneApp)
        }
    }
    Write-Host '[PASS] 7. One-sided Rhino 9 -ManagedOnly and -NativeOnly (skew refusal & hash preservation)'

    # -----------------------------------------------------------------------
    # 8 & 9. Rhino 8 absent (-RhinoTarget 9 -SkipBuild), existing R8 manifest untouched,
    #        dev + release doctor origins, and -PayloadOnly -AllowRunning immutability
    # -----------------------------------------------------------------------
    $profR9Only = New-IsolatedProfile -Name 'r9only'
    Seed-FakeRhino9Install -Profile $profR9Only -Version '1.7.0' -UseRealBinaries | Out-Null
    $r8Dir = Join-Path $profR9Only.AppData 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
    New-Item -ItemType Directory -Force -Path $r8Dir | Out-Null
    $r8SentinelManifest = Join-Path $r8Dir 'RookChatService.json'
    $r8SentinelText = '{"sentinel":"preserve-r8-chat-manifest"}'
    [System.IO.File]::WriteAllText($r8SentinelManifest, $r8SentinelText, [System.Text.UTF8Encoding]::new($false))

    $resR9 = Invoke-DeploySubprocess -Profile $profR9Only -Args @('-RhinoTarget', '9', '-Rhino9PackageVersion', '1.8.0', '-SkipBuild', '-DevPythonRuntime', $DevTestPython)
    Assert-Equal $resR9.ExitCode 0 "Deploy -RhinoTarget 9 -SkipBuild failed:`n$($resR9.Output)"
    $pkg180 = Join-Path $profR9Only.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.8.0'
    Assert-True (Test-Path (Join-Path $pkg180 'net8.0\Rook.Gh2.dll')) 'Rhino 9 1.8.0 Rook.Gh2.dll missing'
    Assert-True (-not (Test-Path (Join-Path $profR9Only.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\1.7.0'))) 'Old Rook-owned 1.7.0 dir must be pruned after successful deploy'
    Assert-Equal ([System.IO.File]::ReadAllText($r8SentinelManifest)) $r8SentinelText 'Deploying -RhinoTarget 9 must preserve untouched Rhino 8 RookChatService.json'
    Assert-True (Test-Path (Join-Path $profR9Only.AppData 'Grasshopper\Libraries\Rook.GhMedia\Rook.GhMedia.gha')) 'Rook.GhMedia.gha must be deployed'

    # -PayloadOnly -AllowRunning with Rhino 9 preserves binaries, manifest.txt, GUIDs, .gha
    $natHash180 = (Get-FileHash (Join-Path $pkg180 'RookNative.rhp') -Algorithm SHA256).Hash
    $compHash180 = (Get-FileHash (Join-Path $pkg180 'net8.0\Rook.rhp') -Algorithm SHA256).Hash
    $ghaHash180 = (Get-FileHash (Join-Path $profR9Only.AppData 'Grasshopper\Libraries\Rook.GhMedia\Rook.GhMedia.gha') -Algorithm SHA256).Hash
    $mtxtBefore = [System.IO.File]::ReadAllText((Join-Path $profR9Only.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt'))
    $regNatBefore = (Get-ItemProperty "$($profR9Only.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906\PlugIn" -Name 'FileName').FileName

    $resPay = Invoke-DeploySubprocess -Profile $profR9Only -Args @('-PayloadOnly', '-AllowRunning', '-RhinoTarget', '9', '-DevPythonRuntime', $DevTestPython)
    Assert-Equal $resPay.ExitCode 0 "-PayloadOnly -AllowRunning -RhinoTarget 9 failed:`n$($resPay.Output)"
    Assert-Equal (Get-FileHash (Join-Path $pkg180 'RookNative.rhp') -Algorithm SHA256).Hash $natHash180 'PayloadOnly must leave RookNative.rhp untouched'
    Assert-Equal (Get-FileHash (Join-Path $pkg180 'net8.0\Rook.rhp') -Algorithm SHA256).Hash $compHash180 'PayloadOnly must leave Rook.rhp untouched'
    Assert-Equal (Get-FileHash (Join-Path $profR9Only.AppData 'Grasshopper\Libraries\Rook.GhMedia\Rook.GhMedia.gha') -Algorithm SHA256).Hash $ghaHash180 'PayloadOnly must leave Rook.GhMedia.gha untouched'
    Assert-Equal ([System.IO.File]::ReadAllText((Join-Path $profR9Only.AppData 'McNeel\Rhinoceros\packages\9.0\Rook\manifest.txt'))) $mtxtBefore 'PayloadOnly must leave manifest.txt untouched'
    Assert-Equal (Get-ItemProperty "$($profR9Only.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906\PlugIn" -Name 'FileName').FileName $regNatBefore 'PayloadOnly must leave registry untouched'
    Assert-Equal ([System.IO.File]::ReadAllText($r8SentinelManifest)) $r8SentinelText 'PayloadOnly -RhinoTarget 9 must leave Rhino 8 RookChatService.json untouched'

    # Bare bundled CPython candidate doctor verification + Dev/Release -I steady-state origin checks (with Rhino 8 absent)
    & {
        $env:PYTHONPATH = Join-Path $RepoRoot 'mcp_server\src'
        $docCand = & $BundledPython -m rook doctor --json --skip-handshake --rhino9-candidate-dir $pkg180 --rhino9-candidate-version '1.8.0' --check-chat-manifests
        Assert-Equal $LASTEXITCODE 0 "Bundled stdlib CPython candidate doctor must pass: $docCand"
    }
    Remove-Item Env:\PYTHONPATH -ErrorAction SilentlyContinue

    # Also verify Release -I Invoke-PostDeployDoctorAndOriginChecks + Test-ChatServiceManifest against a Rhino 9 install with Rhino 8 directory absent
    & {
        $profRelDoc = New-IsolatedProfile -Name 'reldoc'
        Seed-FakeRhino9Install -Profile $profRelDoc -Version '1.8.0' -UseRealBinaries | Out-Null
        $AppDataRoot = $profRelDoc.AppData
        $LocalAppDataRoot = $profRelDoc.LocalAppData
        $UserHomeRoot = $profRelDoc.UserHome
        $RookRegistryRoot = $profRelDoc.RegRoot
        $InstallRoot = Join-Path $LocalAppDataRoot 'Rook\app'
        $RuntimeRoot = Join-Path $LocalAppDataRoot 'Rook'
        $DataRoot = Join-Path $RuntimeRoot 'data'
        $LogsRoot = Join-Path $RuntimeRoot 'logs'
        $VenvPython = Join-Path $RuntimeRoot 'venv\Scripts\python.exe'
        $PluginDir = Join-Path $AppDataRoot 'McNeel\Rhinoceros\8.0\Plug-ins\RookNative'
        $Rhino9PkgBase = Join-Path $AppDataRoot 'McNeel\Rhinoceros\packages\9.0\Rook'
        $ChirpInstallRoot = Join-Path $InstallRoot 'chirp'
        $ManagedCompanionRuntimes = @('net8.0', 'net7.0', 'net48')
        . Import-DeployHelpersIntoScope

        # Seed Rhino 9 extra required files (fal catalog, deps, runtimeconfig, Rook.Gh2.dll) from Release build
        $ver180 = Join-Path $Rhino9PkgBase '1.8.0'
        $net8Dest = Join-Path $ver180 'net8.0'
        $r9Deps = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0'
        New-Item -ItemType Directory -Force -Path (Join-Path $ver180 'ffmpeg'), (Join-Path $net8Dest 'runtimes'), (Join-Path $net8Dest 'vision-models\fal'), (Join-Path $net8Dest 'gh2-contracts') | Out-Null
        Copy-Item -LiteralPath (Join-Path $r9Deps 'vision-models\fal\catalog.json') -Destination (Join-Path $net8Dest 'vision-models\fal\catalog.json') -Force
        & robocopy (Join-Path $r9Deps 'vision-models\fal') (Join-Path $net8Dest 'vision-models\fal') '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
        & robocopy (Join-Path $r9Deps 'runtimes') (Join-Path $net8Dest 'runtimes') '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
        & robocopy (Join-Path $RepoRoot 'third_party\ffmpeg') (Join-Path $ver180 'ffmpeg') '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
        $occtList = @('TKernel.dll','TKMath.dll','TKG2d.dll','TKG3d.dll','TKGeomBase.dll','TKGeomAlgo.dll','TKBRep.dll','TKTopAlgo.dll','TKPrim.dll','TKBO.dll','TKShHealing.dll')
        foreach ($dll in (@('concrt140.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','mfc140.dll','mfc140u.dll') + $occtList)) {
            [System.IO.File]::WriteAllText((Join-Path $ver180 $dll), 'ok', [System.Text.Encoding]::ASCII)
        }
        $gh2C = Join-Path $RepoRoot 'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts'
        foreach ($cf in @('examined-types-table.json','limits.json','refusal-codes.json')) {
            Copy-Item -LiteralPath (Join-Path $gh2C $cf) -Destination (Join-Path $net8Dest "gh2-contracts\$cf") -Force
        }

        # Create isolated release venv + mirror source into site-packages
        New-Item -ItemType Directory -Force -Path $InstallRoot, $DataRoot, $LogsRoot | Out-Null
        $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
        & $BundledPython -m venv --without-pip $venvRoot
        Assert-Equal $LASTEXITCODE 0 'Create isolated release doctor venv'
        & robocopy (Join-Path $RepoRoot 'mcp_server\src\rook') (Join-Path $InstallRoot 'mcp_server\src\rook') '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP' | Out-Null
        Install-ReleaseSourceIntoVenv

        $relContract = [pscustomobject]@{
            Mode = 'release'
            IsDev = $false
            PythonPath = $VenvPython
            WorkingDirectory = (Join-Path $InstallRoot 'mcp_server')
            ProjectRoot = ''
            InstallRoot = $InstallRoot
            DataRoot = $DataRoot
            PythonPathEntries = @()
        }
        Write-ChatServiceManifests -Contract $relContract -TargetHosts @('9')
        Test-ChatServiceManifest -Contract $relContract -TargetHosts @('9')
        Invoke-PostDeployDoctorAndOriginChecks -Contract $relContract -TargetHosts @('9') -CheckGhMedia:$false
        Assert-True (-not (Test-Path -LiteralPath $PluginDir)) 'Rhino 8 dir must remain absent when verifying Rhino 9 release origin'
    }
    Write-Host '[PASS] 8 & 9. Rhino 9 deploy (R8 manifest untouched), -PayloadOnly isolation, & Dev/Release -I doctor'

    # -----------------------------------------------------------------------
    # 10. Transactional rollback across Rhino 9 & Release Runtime (Prime/install-state/venv/chirp)
    # -----------------------------------------------------------------------
    foreach ($failPhase in @('after_r9_swap', 'after_r9_reg', 'after_r9_manifest_txt', 'after_verify')) {
        $profRb = New-IsolatedProfile -Name "rb-$failPhase"
        $prior = Seed-FakeRhino9Install -Profile $profRb -Version '1.7.0' -UseRealBinaries
        $priorManifestBytes = [System.IO.File]::ReadAllBytes((Join-Path $prior.PkgBase 'manifest.txt'))
        $priorNatPath = (Get-ItemProperty "$($profRb.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906\PlugIn" -Name 'FileName').FileName
        $priorCompPath = (Get-ItemProperty "$($profRb.RegRoot)\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn" -Name 'FileName').FileName

        $rbRes = Invoke-DeploySubprocess -Profile $profRb -Args @('-RhinoTarget', '9', '-Rhino9PackageVersion', '1.8.0', '-SkipBuild', '-DevPythonRuntime', $DevTestPython) -FailAt $failPhase
        Assert-True ($rbRes.ExitCode -ne 0) "Expected non-zero exit at injected failure phase '$failPhase'"
        Assert-True (Test-Path $prior.VerDir) "Prior Rhino 9 1.7.0 must be restored at '$failPhase'"
        Assert-True (-not (Test-Path (Join-Path $prior.PkgBase '1.8.0'))) "Failed 1.8.0 dir must be cleaned up at '$failPhase'"
        Assert-Equal ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path $prior.PkgBase 'manifest.txt')))) ([Convert]::ToBase64String($priorManifestBytes)) "Prior manifest.txt bytes must be restored at '$failPhase'"
        Assert-Equal (Get-ItemProperty "$($profRb.RegRoot)\9.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906\PlugIn" -Name 'FileName').FileName $priorNatPath "Prior native reg must be restored at '$failPhase'"
        Assert-Equal (Get-ItemProperty "$($profRb.RegRoot)\9.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b\PlugIn" -Name 'FileName').FileName $priorCompPath "Prior companion reg must be restored at '$failPhase'"
        Assert-True (-not (Test-Path (Join-Path $prior.PkgBase '.rook-deploy.lock'))) "Lockfile must be cleaned up at '$failPhase'"
    }

    # Verify Invoke-DeployTransactionRollback restores venv, Chirp .venv, install-state.json (both prior-present & prior-absent), and prime\current.json
    foreach ($hadInstallState in @($true, $false)) {
        & {
            $profRelRb = New-IsolatedProfile -Name "relrb-$hadInstallState"
            $InstallRoot = Join-Path $profRelRb.LocalAppData 'Rook\app'
            $RuntimeRoot = Join-Path $profRelRb.LocalAppData 'Rook'
            $DataRoot = Join-Path $RuntimeRoot 'data'
            $VenvPython = Join-Path $RuntimeRoot 'venv\Scripts\python.exe'
            $ChirpInstallRoot = Join-Path $InstallRoot 'chirp'
            $Rhino9PkgBase = Join-Path $profRelRb.AppData 'McNeel\Rhinoceros\packages\9.0\Rook'
            . Import-DeployHelpersIntoScope

            New-Item -ItemType Directory -Force -Path $DataRoot, (Join-Path $InstallRoot 'prime'), (Join-Path $ChirpInstallRoot 'src\chirp') | Out-Null
            Set-Content -LiteralPath (Join-Path $ChirpInstallRoot 'src\chirp\__init__.py') -Value '__version__ = "prior"' -Encoding UTF8
            $primeCurr = Join-Path $InstallRoot 'prime\current.json'
            [System.IO.File]::WriteAllText($primeCurr, '{"runtimeId":"PRIOR_PRIME"}', [System.Text.UTF8Encoding]::new($false))

            $instState = Join-Path $DataRoot 'install-state.json'
            if ($hadInstallState) {
                [System.IO.File]::WriteAllText($instState, '{"prior":true}', [System.Text.UTF8Encoding]::new($false))
            }

            $venvRoot = Split-Path -Parent (Split-Path -Parent $VenvPython)
            & $BundledPython -m venv --without-pip $venvRoot
            Set-Content -LiteralPath (Join-Path $venvRoot 'Lib\site-packages\prior_marker.py') -Value 'PRIOR = True' -Encoding UTF8

            $chirpVenv = Join-Path $ChirpInstallRoot '.venv'
            & $BundledPython -m venv --without-pip $chirpVenv
            [System.IO.File]::WriteAllText((Join-Path $chirpVenv 'Lib\site-packages\chirp.pth'), (Join-Path $ChirpInstallRoot 'src') + "`n", [System.Text.UTF8Encoding]::new($false))

            $venvBak = Join-Path $RuntimeRoot '.venv-rollback-test'
            $chirpBak = Join-Path $RuntimeRoot '.chirp-venv-rollback-test'
            Copy-DirectoryRecursiveRaw -Source $venvRoot -Destination $venvBak
            Copy-DirectoryRecursiveRaw -Source $chirpVenv -Destination $chirpBak

            # Verify Sync-ChirpPayload (robocopy /MIR on $ChirpInstallRoot) does NOT destroy $chirpBak!
            $ChirpSourceRoot = Join-Path (Split-Path -Parent $RepoRoot) 'Chirp'
            if (Test-Path (Join-Path $ChirpSourceRoot 'src\chirp')) {
                Sync-ChirpPayload
                Assert-True (Test-Path $chirpBak) 'Chirp .venv rollback backup must survive Sync-ChirpPayload'
                Set-Content -LiteralPath (Join-Path $ChirpInstallRoot 'src\chirp\__init__.py') -Value '__version__ = "prior"' -Encoding UTF8
            }

            $tx = [pscustomobject]@{
                ProtectRhino9 = $false
                ProtectReleaseRuntime = $true
                Rhino9RegSnapshots = @()
                PriorManifestTxtBytes = $null
                Rhino9MovedTargetDir = $null
                Rhino9RollbackDir = $null
                Rhino9StageParent = $null
                HadPriorPrimePointer = $true
                PriorPrimeBytes = [System.IO.File]::ReadAllBytes($primeCurr)
                HadPriorInstallState = $hadInstallState
                PriorInstallStateBytes = if ($hadInstallState) { [System.IO.File]::ReadAllBytes($instState) } else { $null }
                VenvBackupDir = $venvBak
                ChirpVenvBackupDir = $chirpBak
            }

            # Mutate runtime as if post_install partially ran then failed
            [System.IO.File]::WriteAllText($primeCurr, '{"runtimeId":"BROKEN_PRIME"}', [System.Text.UTF8Encoding]::new($false))
            [System.IO.File]::WriteAllText($instState, '{"broken":true}', [System.Text.UTF8Encoding]::new($false))
            Remove-Item -LiteralPath (Join-Path $venvRoot 'Lib\site-packages\prior_marker.py') -Force
            Remove-Item -LiteralPath (Join-Path $chirpVenv 'Lib\site-packages\chirp.pth') -Force

            Invoke-DeployTransactionRollback -TxState $tx

            Assert-Equal ([System.IO.File]::ReadAllText($primeCurr)) '{"runtimeId":"PRIOR_PRIME"}' 'Prior prime\current.json restored'
            if ($hadInstallState) {
                Assert-Equal ([System.IO.File]::ReadAllText($instState)) '{"prior":true}' 'Prior install-state.json restored byte-identically'
            } else {
                Assert-True (-not (Test-Path $instState)) 'Absent prior install-state.json removed on rollback'
            }
            & $VenvPython -c "import prior_marker; assert prior_marker.PRIOR"
            Assert-Equal $LASTEXITCODE 0 'Restored venv must execute and import prior_marker'
            & (Join-Path $chirpVenv 'Scripts\python.exe') -c "import chirp; assert chirp.__version__ == 'prior'"
            Assert-Equal $LASTEXITCODE 0 'Restored Chirp .venv must execute and import chirp'
        }
    }
    Write-Host '[PASS] 10. Transactional rollback across Rhino 9 & Release Runtime (Prime/install-state/venv/Chirp)'
    Write-Host 'ALL STEP 5A DUAL-HOST DEPLOY TESTS PASSED.'
} finally {
    foreach ($k in @('ROOK_DEPLOY_APPDATA_OVERRIDE', 'ROOK_DEPLOY_LOCALAPPDATA_OVERRIDE', 'ROOK_DEPLOY_USERPROFILE_OVERRIDE', 'ROOK_DEPLOY_REGISTRY_ROOT', 'ROOK_DEPLOY_TEST_FAIL_AT')) {
        [Environment]::SetEnvironmentVariable($k, $null)
    }
    if (Test-Path -LiteralPath $TestRegRoot) {
        Remove-Item -LiteralPath $TestRegRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $TempRoot) {
        Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
