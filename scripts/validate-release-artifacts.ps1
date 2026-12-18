param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$RepoRoot = '',
    [string]$GitSha = '',
    [string]$InstallerPath = '',
    [string]$FfmpegSourceBundleManifestPath = '',
    [string]$OcctSourceBundleManifestPath = '',
    [Parameter(Mandatory = $true)]
    [string]$SmokeManifestPath,
    [string]$OutputManifestPath = '',
    [string]$VisionCatalogValidatorPath = '',
    [long]$MinInstallerBytes = 5242880,
    [string]$BuildStartedAt = '',
    [switch]$RequireInstallerNewerThanScript
)

$ErrorActionPreference = 'Stop'

function Fail {
    param([string]$Message)
    throw "Release artifact validation failed: $Message"
}

function Require-File {
    param([string]$Path, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        Fail "$Label is missing: $Path"
    }
    return (Resolve-Path -LiteralPath $Path).Path
}

function Require-Directory {
    param([string]$Path, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Container)) {
        Fail "$Label is missing: $Path"
    }
    return (Resolve-Path -LiteralPath $Path).Path
}

function Require-JsonField {
    param([object]$Json, [string]$Field, [string]$Label)
    $property = $Json.PSObject.Properties[$Field]
    if ($null -eq $property -or $null -eq $property.Value) {
        Fail "$Label field '$Field' is missing"
    }
    if ($property.Value -is [string] -and [string]::IsNullOrWhiteSpace($property.Value)) {
        Fail "$Label field '$Field' is empty"
    }
    return $property.Value
}

function Get-Sha256 {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
}

function Test-PackagedVisionCatalogs {
    param(
        [string]$SourceRoot,
        [string]$PackageRoot,
        [string]$ValidatorPath,
        [scriptblock]$ValidateCatalog = { param($root,$validator) Invoke-VisionCatalogValidation $root $validator }
    )
    & $ValidateCatalog $SourceRoot $ValidatorPath | Out-Null
    $sourceFiles = @(Get-VisionCatalogFileManifest $SourceRoot)
    $sourceManifest = ConvertTo-Json -InputObject $sourceFiles -Depth 4 -Compress
    foreach ($runtime in @('net48','net7.0','net8.0')) {
        $root = Assert-VisionContainedPath (Join-Path $PackageRoot "$runtime/vision-models/fal") $PackageRoot
        & $ValidateCatalog $root $ValidatorPath | Out-Null
        $files = @(Get-VisionCatalogFileManifest $root)
        if ($sourceManifest -cne (ConvertTo-Json -InputObject $files -Depth 4 -Compress)) {
            throw "Catalog source/package hash parity failed: $runtime"
        }
        [ordered]@{ runtime = $runtime; root = $root; semantic_validation = 'passed'; files = $files }
    }
}

function Assert-FileNewerThanBuildStart {
    param([string]$Path, [Nullable[DateTimeOffset]]$StartedAt)
    if ($null -eq $StartedAt) {
        return
    }
    $item = Get-Item -LiteralPath $Path
    if ([DateTimeOffset]$item.LastWriteTime -lt $StartedAt) {
        Fail "$Path is older than the recorded build start time $($StartedAt.ToString('o'))"
    }
}

function Assert-FileNotOlderThanSource {
    param([string]$Path, [string]$SourcePath, [string]$Label)
    $item = Get-Item -LiteralPath $Path
    $sourceItem = Get-Item -LiteralPath $SourcePath
    if ($item.LastWriteTimeUtc -lt $sourceItem.LastWriteTimeUtc) {
        Fail "$Label is stale: $Path was last written at $($item.LastWriteTime.ToString('o')), but $SourcePath was modified at $($sourceItem.LastWriteTime.ToString('o'))"
    }
}

function Assert-ManagedAssemblyVersion {
    param([string]$Path, [string]$Expected)
    try {
        $assemblyName = [System.Reflection.AssemblyName]::GetAssemblyName($Path)
    } catch {
        Fail "managed assembly version could not be read from $Path`: $($_.Exception.Message)"
    }
    $actual = $assemblyName.Version.ToString()
    if ($actual -ne $Expected) {
        Fail "managed assembly version mismatch for $Path. Expected $Expected, actual $actual"
    }
}

function Assert-ManagedFileVersion {
    param([string]$Path, [string]$Expected)
    $versionInfo = (Get-Item -LiteralPath $Path).VersionInfo
    if ($versionInfo.FileVersion -ne $Expected) {
        Fail "managed FileVersion mismatch for $Path. Expected $Expected, actual $($versionInfo.FileVersion)"
    }
}

function Assert-DepsJsonProjectTarget {
    param(
        [string]$Path,
        [string]$ProjectName,
        [string]$ReleaseVersion,
        [string]$ExpectedTargetName = '.NETCoreApp,Version=v8.0'
    )
    try {
        $deps = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    } catch {
        Fail "$Path is not valid JSON: $($_.Exception.Message)"
    }
    $runtimeTarget = Require-JsonField -Json $deps -Field 'runtimeTarget' -Label $Path
    $actualTarget = [string](Require-JsonField -Json $runtimeTarget -Field 'name' -Label "$Path.runtimeTarget")
    if ($actualTarget -ne $ExpectedTargetName) {
        Fail "$Path runtimeTarget.name must be $ExpectedTargetName; actual value: $actualTarget"
    }
    $targets = Require-JsonField -Json $deps -Field 'targets' -Label $Path
    $targetMap = $targets.PSObject.Properties[$ExpectedTargetName]
    if ($null -eq $targetMap -or $null -eq $targetMap.Value) {
        Fail "$Path is missing target '$ExpectedTargetName'"
    }
    $expectedKey = "$ProjectName/$ReleaseVersion"
    if ($null -eq $targetMap.Value.PSObject.Properties[$expectedKey]) {
        Fail "$Path target '$ExpectedTargetName' is missing '$expectedKey'"
    }
    $libraries = Require-JsonField -Json $deps -Field 'libraries' -Label $Path
    if ($null -eq $libraries.PSObject.Properties[$expectedKey]) {
        Fail "$Path libraries is missing '$expectedKey'"
    }
}

function Assert-NativeFileVersion {
    param([string]$Path, [string]$Expected)
    $versionInfo = (Get-Item -LiteralPath $Path).VersionInfo
    if ($versionInfo.FileVersion -ne $Expected) {
        Fail "native FileVersion mismatch for $Path. Expected $Expected, actual $($versionInfo.FileVersion)"
    }
    if ($versionInfo.ProductVersion -ne $Expected) {
        Fail "native ProductVersion mismatch for $Path. Expected $Expected, actual $($versionInfo.ProductVersion)"
    }
}

function Assert-RuntimeConfigTfm {
    param([string]$Path, [string]$ExpectedTfm)
    $runtimeConfig = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $actual = $runtimeConfig.runtimeOptions.tfm
    if ($actual -ne $ExpectedTfm) {
        Fail "$Path must declare runtimeOptions.tfm == $ExpectedTfm; actual value: $actual"
    }
}

function Resolve-GitHead {
    param([string]$Root)
    $head = ((& git -C $Root rev-parse HEAD 2>$null) -join '').Trim()
    if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-fA-F]{40}$') {
        Fail 'could not resolve checked-out git HEAD'
    }
    return $head.ToLowerInvariant()
}

function Assert-GitCommitExists {
    param([string]$Root, [string]$CommitSha)
    $null = & git -C $Root cat-file -e "$CommitSha^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) {
        Fail "GitSha is not a valid git commit: $CommitSha"
    }
}

function Assert-PositiveIntField {
    param([object]$Json, [string]$Field, [string]$Label)
    $prop = $Json.PSObject.Properties[$Field]
    if ($null -eq $prop -or $null -eq $prop.Value) {
        Fail "$Label field '$Field' is missing"
    }
    $value = $prop.Value
    if ($value -isnot [int] -and $value -isnot [long]) {
        Fail "$Label.$Field must be an integer; actual type/value: $value"
    }
    $parsed = [long]$value
    if ($parsed -le 0) {
        Fail "$Label.$Field must be greater than 0; actual value: $value"
    }
    return $parsed
}

function Assert-SmokeHostSuccess {
    param(
        [object]$HostManifest,
        [string]$Label,
        [ValidateSet('rhino8_standalone', 'rhino9_standalone', 'rhino_inside_revit', 'rhino_inside_revit_net8')]
        [string]$HostKind,
        [string]$ExpectedVersion,
        [string]$ExpectedFileVersion,
        [DateTimeOffset]$SmokeStartedAt
    )

    $hostRuntimeProp = $HostManifest.PSObject.Properties['host_runtime']
    $rawHostRuntime = if ($null -ne $hostRuntimeProp -and $null -ne $hostRuntimeProp.Value) { ([string]$hostRuntimeProp.Value).Trim() } else { '' }
    $ghmediaLoadedProp = $HostManifest.PSObject.Properties['ghmedia_loaded']
    if ($rawHostRuntime -eq 'net48' -and $null -ne $ghmediaLoadedProp) {
        if (-not ($ghmediaLoadedProp.Value -is [bool]) -or $ghmediaLoadedProp.Value -ne $false) {
            Fail "$Label cannot assert ghmedia_loaded=true (or non-false/non-boolean value) on host_runtime 'net48'"
        }
    }

    $hostRuntime = ([string](Require-JsonField -Json $HostManifest -Field 'host_runtime' -Label $Label)).Trim()
    $rhinoVersion = [string](Require-JsonField -Json $HostManifest -Field 'rhino_version' -Label $Label)
    $escapedVersion = [regex]::Escape($ExpectedVersion)

    $expectedHostRuntime = 'net8.0'
    $expectedRhinoInside = $false
    $expectedProcessName = 'Rhino'
    $expectedTargetFrameworkPattern = '^\.NETCoreApp,Version=v8\.0'
    $expectedNativePattern = '(?i)\\8\.0\\Plug-ins\\RookNative\\RookNative\.rhp$'
    $expectedCompanionPattern = '(?i)\\8\.0\\Plug-ins\\RookNative\\net8\.0\\Rook\.rhp$'

    if ($HostKind -eq 'rhino8_standalone') {
        $expectedMajor = Assert-PositiveIntField -Json $HostManifest -Field 'expected_host_major' -Label $Label
        if ($expectedMajor -ne 8) {
            Fail "$Label field 'expected_host_major' must be 8; actual value: $expectedMajor"
        }
        if ($rhinoVersion -notmatch '^8\.') {
            Fail "$Label field 'rhino_version' must start with '8.'; actual value: $rhinoVersion"
        }
        if ($hostRuntime -ne 'net8.0') {
            Fail "$Label field 'host_runtime' must be net8.0; actual value: $hostRuntime"
        }
    } elseif ($HostKind -eq 'rhino9_standalone') {
        $expectedMajor = Assert-PositiveIntField -Json $HostManifest -Field 'expected_host_major' -Label $Label
        if ($expectedMajor -ne 9) {
            Fail "$Label field 'expected_host_major' must be 9; actual value: $expectedMajor"
        }
        if ($rhinoVersion -notmatch '^9\.') {
            Fail "$Label field 'rhino_version' must start with '9.'; actual value: $rhinoVersion"
        }
        if ($hostRuntime -ne 'net8.0') {
            Fail "$Label field 'host_runtime' must be net8.0; actual value: $hostRuntime"
        }
        $expectedNativePattern = "(?i)\\packages\\9\.0\\Rook\\$escapedVersion\\RookNative\.rhp$"
        $expectedCompanionPattern = "(?i)\\packages\\9\.0\\Rook\\$escapedVersion\\net8\.0\\Rook\.rhp$"
    } elseif ($HostKind -eq 'rhino_inside_revit_net8') {
        $null = Require-JsonField -Json $HostManifest -Field 'revit_version' -Label $Label
        $null = Require-JsonField -Json $HostManifest -Field 'rhino_inside_version' -Label $Label
        if ($rhinoVersion -notmatch '^(8|9)\.') {
            Fail "$Label field 'rhino_version' must start with '8.' or '9.'; actual value: $rhinoVersion"
        }
        if ($hostRuntime -ne 'net8.0') {
            Fail "$Label field 'host_runtime' must be net8.0; actual value: $hostRuntime"
        }
        $expectedHostRuntime = 'net8.0'
        $expectedRhinoInside = $true
        $expectedProcessName = 'Revit'
        $expectedTargetFrameworkPattern = '^\.NETCoreApp,Version=v(?:8|10)\.0'
        if ($rhinoVersion -match '^9\.') {
            $expectedNativePattern = "(?i)\\packages\\9\.0\\Rook\\$escapedVersion\\RookNative\.rhp$"
            $expectedCompanionPattern = "(?i)\\packages\\9\.0\\Rook\\$escapedVersion\\net8\.0\\Rook\.rhp$"
        } else {
            $expectedNativePattern = '(?i)\\8\.0\\Plug-ins\\RookNative\\RookNative\.rhp$'
            $expectedCompanionPattern = '(?i)\\8\.0\\Plug-ins\\RookNative\\net8\.0\\Rook\.rhp$'
        }
    } else {
        $null = Require-JsonField -Json $HostManifest -Field 'revit_version' -Label $Label
        $null = Require-JsonField -Json $HostManifest -Field 'rhino_inside_version' -Label $Label
        if ($rhinoVersion -notmatch '^8\.') {
            Fail "$Label field 'rhino_version' must start with '8.'; actual value: $rhinoVersion"
        }
        if ($hostRuntime -ne 'net48') {
            Fail "$Label field 'host_runtime' must be net48; actual value: $hostRuntime"
        }
        $expectedHostRuntime = 'net48'
        $expectedRhinoInside = $true
        $expectedProcessName = 'Revit'
        $expectedTargetFrameworkPattern = '^\.NETFramework,Version=v4\.8'
        $expectedCompanionPattern = '(?i)\\8\.0\\Plug-ins\\RookNative\\net48\\Rook\.rhp$'
    }

    $pingResult = ([string](Require-JsonField -Json $HostManifest -Field 'ping_result' -Label $Label)).Trim()
    $successPingValues = @('pong', 'ok', 'success')
    if (-not ($successPingValues -contains $pingResult.ToLowerInvariant())) {
        Fail "$Label field 'ping_result' must be a success value (pong, ok, or success); actual value: $pingResult"
    }

    Assert-BooleanField -Json $HostManifest -Field 'plugin_manager_listed' -Label $Label -Expected $true

    $chatManifestPath = ([string](Require-JsonField -Json $HostManifest -Field 'chat_service_manifest_path' -Label $Label)).Replace('/', '\')

    $chatServiceHealth = ([string](Require-JsonField -Json $HostManifest -Field 'chat_service_health' -Label $Label)).Trim()
    $successHealthValues = @('ok', 'healthy', 'success')
    if (-not ($successHealthValues -contains $chatServiceHealth.ToLowerInvariant())) {
        Fail "$Label field 'chat_service_health' must be a success value (ok, healthy, or success); actual value: $chatServiceHealth"
    }

    $nativePortProp = $HostManifest.PSObject.Properties['native_port']
    if ($null -eq $nativePortProp -or $null -eq $nativePortProp.Value) {
        Fail "$Label field 'native_port' is missing"
    }
    $nativePortValue = $nativePortProp.Value
    if (($nativePortValue -isnot [int] -and $nativePortValue -isnot [long]) -or [long]$nativePortValue -lt 1 -or [long]$nativePortValue -gt 65535) {
        Fail "$Label field 'native_port' must be an integer between 1 and 65535; actual value: $nativePortValue"
    }

    $nativePath = ([string](Require-JsonField -Json $HostManifest -Field 'loaded_native_path' -Label $Label)).Replace('/', '\')
    if ($nativePath -notmatch $expectedNativePattern) {
        Fail "$Label field 'loaded_native_path' must match $expectedNativePattern; actual value: $($HostManifest.loaded_native_path)"
    }

    $selfReport = Require-JsonField -Json $HostManifest -Field 'companion_self_report' -Label $Label
    Assert-CompanionSelfReport `
        -SelfReport $selfReport `
        -Label "$Label companion_self_report" `
        -HostRuntime $expectedHostRuntime `
        -ExpectedRhinoInside $expectedRhinoInside `
        -ExpectedProcessName $expectedProcessName `
        -ExpectedTargetFrameworkPattern $expectedTargetFrameworkPattern `
        -ExpectedCompanionPattern $expectedCompanionPattern `
        -SmokeStartedAt $SmokeStartedAt

    $companionAssemblyPath = ([string]$selfReport.assemblyLocation).Replace('/', '\')
    $expectedChatManifestPath = Join-Path (Split-Path -Parent $companionAssemblyPath) 'RookChatService.json'
    Assert-NormalizedPathEquals -Actual $chatManifestPath -Expected $expectedChatManifestPath -Label "$Label chat_service_manifest_path"

    $companionPid = [long]$selfReport.processId

    if ($HostKind -in @('rhino8_standalone', 'rhino9_standalone')) {
        Assert-BooleanField -Json $HostManifest -Field 'ghmedia_loaded' -Label $Label -Expected $true
        $ghMediaComponent = Require-JsonField -Json $HostManifest -Field 'ghmedia_component' -Label $Label
        $componentGuid = ([string](Require-JsonField -Json $ghMediaComponent -Field 'componentGuid' -Label "$Label.ghmedia_component")).Trim()
        if ($componentGuid -cne '3E7C8F92-45C4-4A84-9F1A-200000000014' -and $componentGuid.ToUpperInvariant() -cne '3E7C8F92-45C4-4A84-9F1A-200000000014') {
            Fail "$Label.ghmedia_component.componentGuid mismatch; actual value: $componentGuid"
        }
        $ghMediaAsmPath = ([string](Require-JsonField -Json $ghMediaComponent -Field 'assemblyLocation' -Label "$Label.ghmedia_component")).Replace('/', '\')
        if ($ghMediaAsmPath -notmatch '(?i)\\Grasshopper\\Libraries\\Rook\.GhMedia\\Rook\.GhMedia\.gha$') {
            Fail "$Label.ghmedia_component.assemblyLocation must point to installed Rook.GhMedia.gha; actual value: $($ghMediaComponent.assemblyLocation)"
        }
        $ghMediaPid = Assert-PositiveIntField -Json $ghMediaComponent -Field 'processId' -Label "$Label.ghmedia_component"
        if ($ghMediaPid -ne $companionPid) {
            Fail "$Label.ghmedia_component.processId ($ghMediaPid) must match companion_self_report.processId ($companionPid)"
        }
        $ghMediaCaptured = Require-TimestampField -Json $ghMediaComponent -Field 'capturedUtc' -Label "$Label.ghmedia_component"
        if ($ghMediaCaptured -lt $SmokeStartedAt) {
            Fail "$Label.ghmedia_component.capturedUtc must be at or after release smoke start $($SmokeStartedAt.ToString('o'))"
        }
    }

    if ($HostKind -eq 'rhino9_standalone') {
        Assert-BooleanField -Json $HostManifest -Field 'gh2_bridge_ready' -Label $Label -Expected $true

        $gh2Doc = Require-JsonField -Json $HostManifest -Field 'gh2_document' -Label $Label
        Assert-BooleanField -Json $gh2Doc -Field 'ok' -Label "$Label.gh2_document" -Expected $true
        $docProp = $gh2Doc.PSObject.Properties['docIdentity']
        if ($null -eq $docProp -or -not ($docProp.Value -is [string]) -or [string]::IsNullOrWhiteSpace($docProp.Value)) {
            Fail "$Label.gh2_document.docIdentity must be a non-empty string"
        }
        $docIdentity = [string]$docProp.Value
        $docPid = Assert-PositiveIntField -Json $gh2Doc -Field 'processId' -Label "$Label.gh2_document"
        if ($docPid -ne $companionPid) {
            Fail "$Label.gh2_document.processId ($docPid) must match companion_self_report.processId ($companionPid)"
        }
        $docCaptured = Require-TimestampField -Json $gh2Doc -Field 'capturedUtc' -Label "$Label.gh2_document"
        if ($docCaptured -lt $SmokeStartedAt) {
            Fail "$Label.gh2_document.capturedUtc must be at or after release smoke start $($SmokeStartedAt.ToString('o'))"
        }

        $gh2Snapshot = Require-JsonField -Json $HostManifest -Field 'gh2_snapshot' -Label $Label
        Assert-BooleanField -Json $gh2Snapshot -Field 'ok' -Label "$Label.gh2_snapshot" -Expected $true
        $snapDocProp = $gh2Snapshot.PSObject.Properties['docIdentity']
        if ($null -eq $snapDocProp -or -not ($snapDocProp.Value -is [string]) -or [string]::IsNullOrWhiteSpace($snapDocProp.Value)) {
            Fail "$Label.gh2_snapshot.docIdentity must be a non-empty string"
        }
        $snapDocIdentity = [string]$snapDocProp.Value
        if ($snapDocIdentity -cne $docIdentity) {
            Fail "$Label.gh2_snapshot.docIdentity ($snapDocIdentity) must match gh2_document.docIdentity ($docIdentity)"
        }
        $snapPid = Assert-PositiveIntField -Json $gh2Snapshot -Field 'processId' -Label "$Label.gh2_snapshot"
        if ($snapPid -ne $companionPid) {
            Fail "$Label.gh2_snapshot.processId ($snapPid) must match companion_self_report.processId ($companionPid)"
        }
        $snapCaptured = Require-TimestampField -Json $gh2Snapshot -Field 'capturedUtc' -Label "$Label.gh2_snapshot"
        if ($snapCaptured -lt $SmokeStartedAt) {
            Fail "$Label.gh2_snapshot.capturedUtc must be at or after release smoke start $($SmokeStartedAt.ToString('o'))"
        }
    }

    if ($HostKind -in @('rhino_inside_revit', 'rhino_inside_revit_net8')) {
        Assert-BooleanField -Json $HostManifest -Field 'rookbim_loaded' -Label $Label -Expected $true
        $rookBimAsm = Require-JsonField -Json $HostManifest -Field 'rookbim_assembly' -Label $Label
        $bimPid = Assert-PositiveIntField -Json $rookBimAsm -Field 'processId' -Label "$Label.rookbim_assembly"
        if ($bimPid -ne $companionPid) {
            Fail "$Label.rookbim_assembly.processId ($bimPid) must match companion_self_report.processId ($companionPid)"
        }
        $expectedBimPath = Join-Path (Split-Path -Parent $companionAssemblyPath) 'RookBim.dll'
        $actualBimPath = [string](Require-JsonField -Json $rookBimAsm -Field 'assemblyLocation' -Label "$Label.rookbim_assembly")
        Assert-NormalizedPathEquals -Actual $actualBimPath -Expected $expectedBimPath -Label "$Label.rookbim_assembly.assemblyLocation"
        $actualBimVer = [string](Require-JsonField -Json $rookBimAsm -Field 'assemblyVersion' -Label "$Label.rookbim_assembly")
        if ($actualBimVer -cne $ExpectedFileVersion) {
            Fail "$Label.rookbim_assembly.assemblyVersion mismatch. Expected $ExpectedFileVersion, actual $actualBimVer"
        }
        $bimCaptured = Require-TimestampField -Json $rookBimAsm -Field 'capturedUtc' -Label "$Label.rookbim_assembly"
        if ($bimCaptured -lt $SmokeStartedAt) {
            Fail "$Label.rookbim_assembly.capturedUtc must be at or after release smoke start $($SmokeStartedAt.ToString('o'))"
        }
    }
}

function Assert-BooleanField {
    param(
        [object]$Json,
        [string]$Field,
        [string]$Label,
        [bool]$Expected
    )

    $prop = $Json.PSObject.Properties[$Field]
    if ($null -eq $prop -or $null -eq $prop.Value) {
        Fail "$Label field '$Field' is missing"
    }
    $value = $prop.Value
    if ($value -isnot [bool] -or $value -ne $Expected) {
        Fail "$Label.$Field must be JSON boolean $Expected; actual value: $value"
    }
}

function Normalize-Sha256 {
    param([string]$Value, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value -notmatch '^[0-9a-fA-F]{64}$') {
        Fail "$Label must be a 64-character SHA256 hex digest; actual value: $Value"
    }
    return $Value.ToUpperInvariant()
}

function Assert-NormalizedPathEquals {
    param([string]$Actual, [string]$Expected, [string]$Label)
    $actualNormalized = $Actual.Replace('/', '\').TrimEnd('\')
    $expectedNormalized = $Expected.Replace('/', '\').TrimEnd('\')
    if ($actualNormalized -ne $expectedNormalized) {
        Fail "$Label mismatch. Expected $Expected, actual $Actual"
    }
}

function Assert-NormalizedPathUnder {
    param([string]$Actual, [string]$ExpectedRoot, [string]$Label)
    $actualNormalized = $Actual.Replace('/', '\').TrimEnd('\')
    $expectedRootNormalized = $ExpectedRoot.Replace('/', '\').TrimEnd('\')
    if ($actualNormalized -ne $expectedRootNormalized -and -not $actualNormalized.StartsWith($expectedRootNormalized + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        Fail "$Label must resolve under $ExpectedRoot; actual value: $Actual"
    }
}

function Resolve-RuntimePayloadPath {
    param([string]$ManifestPath, [string]$DeclaredPath, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($DeclaredPath)) {
        Fail "$Label path is empty"
    }
    if ([System.IO.Path]::IsPathRooted($DeclaredPath)) {
        return Require-File -Path $DeclaredPath -Label $Label
    }
    $repoCandidate = Join-Path $RepoRoot $DeclaredPath
    if (Test-Path -LiteralPath $repoCandidate -PathType Leaf) {
        return (Resolve-Path -LiteralPath $repoCandidate).Path
    }
    $manifestCandidate = Join-Path (Split-Path -Parent $ManifestPath) $DeclaredPath
    return Require-File -Path $manifestCandidate -Label $Label
}

function Assert-InstallStateRuntime {
    param(
        [object]$InstallState,
        [object]$PythonRuntimeManifest,
        [string]$PythonRuntimeManifestPath,
        [object]$SmokeManifest,
        [object]$PipCheck,
        [string]$RuntimeName,
        [string]$SmokeVenvField
    )

    $runtimeState = Require-JsonField -Json $InstallState -Field $RuntimeName -Label 'install_state'
    $runtimeLock = Require-JsonField -Json (Require-JsonField -Json $PythonRuntimeManifest -Field 'lockfiles' -Label 'python_runtime_manifest') -Field $RuntimeName -Label 'python_runtime_manifest.lockfiles'
    $lockPath = Resolve-RuntimePayloadPath -ManifestPath $PythonRuntimeManifestPath -DeclaredPath ([string](Require-JsonField -Json $runtimeLock -Field 'path' -Label "python_runtime_manifest.lockfiles.$RuntimeName")) -Label "python_runtime_manifest.lockfiles.$RuntimeName.path"
    $manifestLockSha = Normalize-Sha256 -Value ([string](Require-JsonField -Json $runtimeLock -Field 'sha256' -Label "python_runtime_manifest.lockfiles.$RuntimeName")) -Label "python_runtime_manifest.lockfiles.$RuntimeName.sha256"
    $actualLockSha = Get-Sha256 -Path $lockPath
    if ($actualLockSha -ne $manifestLockSha) {
        Fail "python_runtime_manifest.lockfiles.$RuntimeName.sha256 does not match packaged lockfile hash. Expected $actualLockSha, actual $manifestLockSha"
    }

    $stateLockSha = Normalize-Sha256 -Value ([string](Require-JsonField -Json $runtimeState -Field 'lockfile_sha256' -Label "install_state.$RuntimeName")) -Label "install_state.$RuntimeName.lockfile_sha256"
    if ($stateLockSha -ne $manifestLockSha) {
        Fail "install_state.$RuntimeName.lockfile_sha256 must match python_runtime_manifest.lockfiles.$RuntimeName.sha256"
    }
    $statePythonIdentityHash = Normalize-Sha256 -Value ([string](Require-JsonField -Json $runtimeState -Field 'python_identity_hash' -Label "install_state.$RuntimeName")) -Label "install_state.$RuntimeName.python_identity_hash"
    $installStatePython = Require-JsonField -Json $InstallState -Field 'python' -Label 'install_state'
    $expectedPythonIdentityHash = Normalize-Sha256 -Value ([string](Require-JsonField -Json $installStatePython -Field 'identity_hash' -Label 'install_state.python')) -Label 'install_state.python.identity_hash'
    if ($statePythonIdentityHash -ne $expectedPythonIdentityHash) {
        Fail "install_state.$RuntimeName.python_identity_hash must match install_state.python.identity_hash"
    }
    $stateLockPath = Require-File -Path ([string](Require-JsonField -Json $runtimeState -Field 'lockfile_path' -Label "install_state.$RuntimeName")) -Label "install_state.$RuntimeName.lockfile_path"
    $stateLockPathSha = Get-Sha256 -Path $stateLockPath
    if ($stateLockPathSha -ne $stateLockSha) {
        Fail "install_state.$RuntimeName.lockfile_path hash must match install_state.$RuntimeName.lockfile_sha256"
    }

    $stateVenvPath = [string](Require-JsonField -Json $runtimeState -Field 'venv_path' -Label "install_state.$RuntimeName")
    $smokeVenvPath = [string](Require-JsonField -Json $SmokeManifest -Field $SmokeVenvField -Label 'release smoke manifest')
    Assert-NormalizedPathEquals -Actual $stateVenvPath -Expected $smokeVenvPath -Label "install_state.$RuntimeName.venv_path"
    $expectedRuntimePythonPath = Join-Path $stateVenvPath 'Scripts\python.exe'
    Assert-NormalizedPathEquals -Actual ([string](Require-JsonField -Json $runtimeState -Field 'python_path' -Label "install_state.$RuntimeName")) -Expected $expectedRuntimePythonPath -Label "install_state.$RuntimeName.python_path"

    $statePipCheck = [string](Require-JsonField -Json $runtimeState -Field 'pip_check' -Label "install_state.$RuntimeName")
    if ($statePipCheck -notmatch 'No broken requirements found') {
        Fail "install_state.$RuntimeName.pip_check must record successful pip check output; actual value: $statePipCheck"
    }
    Assert-BooleanField -Json (Require-JsonField -Json $PipCheck -Field $RuntimeName -Label 'release smoke manifest.pip_check') -Field 'ok' -Label "release smoke manifest.pip_check.$RuntimeName" -Expected $true
}

function Require-TimestampField {
    param(
        [object]$Json,
        [string]$Field,
        [string]$Label
    )

    $rawValue = [string](Require-JsonField -Json $Json -Field $Field -Label $Label)
    $parsed = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse($rawValue, [ref]$parsed)) {
        Fail "$Label.$Field must be a valid timestamp; actual value: $rawValue"
    }

    return $parsed
}

function Assert-CompanionSelfReport {
    param(
        [object]$SelfReport,
        [string]$Label,
        [string]$HostRuntime,
        [bool]$ExpectedRhinoInside,
        [string]$ExpectedProcessName,
        [string]$ExpectedTargetFrameworkPattern,
        [string]$ExpectedCompanionPattern,
        [DateTimeOffset]$SmokeStartedAt
    )

    foreach ($field in @(
        'processId',
        'processName',
        'rhinoInside',
        'assemblyLocation',
        'runtimeChild',
        'targetFramework',
        'startupGateAttached',
        'deferredLocalStartupComplete',
        'startupComplete',
        'bridgeRegistered',
        'onLoadUtc',
        'startupCompleteUtc',
        'statusUpdatedUtc'
    )) {
        $null = Require-JsonField -Json $SelfReport -Field $field -Label $Label
    }

    $null = Assert-PositiveIntField -Json $SelfReport -Field 'processId' -Label $Label
    $processName = ([string]$SelfReport.processName).Trim()
    if ($processName -ne $ExpectedProcessName) {
        Fail "$Label.processName must be '$ExpectedProcessName'; actual value: $processName"
    }
    Assert-BooleanField -Json $SelfReport -Field 'rhinoInside' -Label $Label -Expected $ExpectedRhinoInside
    $startupGateProp = $SelfReport.PSObject.Properties['startupGateAttached']
    if ($null -eq $startupGateProp -or $startupGateProp.Value -isnot [bool]) {
        Fail "$Label.startupGateAttached must be a JSON boolean; actual value: $($SelfReport.startupGateAttached)"
    }
    Assert-BooleanField -Json $SelfReport -Field 'deferredLocalStartupComplete' -Label $Label -Expected $true
    Assert-BooleanField -Json $SelfReport -Field 'startupComplete' -Label $Label -Expected $true
    Assert-BooleanField -Json $SelfReport -Field 'bridgeRegistered' -Label $Label -Expected $true

    $runtimeChild = ([string](Require-JsonField -Json $SelfReport -Field 'runtimeChild' -Label $Label)).Trim()
    if ($runtimeChild -ne $HostRuntime) {
        Fail "$Label.runtimeChild must match host_runtime $HostRuntime; actual value: $runtimeChild"
    }

    $targetFramework = ([string](Require-JsonField -Json $SelfReport -Field 'targetFramework' -Label $Label)).Trim()
    if ($targetFramework -notmatch $ExpectedTargetFrameworkPattern) {
        Fail "$Label.targetFramework must match $ExpectedTargetFrameworkPattern; actual value: $targetFramework"
    }

    $assemblyLocation = ([string](Require-JsonField -Json $SelfReport -Field 'assemblyLocation' -Label $Label)).Replace('/', '\')
    if ($assemblyLocation -notmatch $ExpectedCompanionPattern) {
        Fail "$Label.assemblyLocation must match $ExpectedCompanionPattern; actual value: $($SelfReport.assemblyLocation)"
    }

    $null = Require-TimestampField -Json $SelfReport -Field 'onLoadUtc' -Label $Label
    $null = Require-TimestampField -Json $SelfReport -Field 'startupCompleteUtc' -Label $Label
    $statusUpdatedUtc = Require-TimestampField -Json $SelfReport -Field 'statusUpdatedUtc' -Label $Label
    if ($statusUpdatedUtc -lt $SmokeStartedAt) {
        Fail "$Label.statusUpdatedUtc must be at or after release smoke start $($SmokeStartedAt.ToString('o')); actual value: $($statusUpdatedUtc.ToString('o'))"
    }
}

function Assert-PythonRuntimeEvidence {
    param([object]$SmokeManifest)

    foreach ($field in @(
        'python_runtime_manifest',
        'install_state',
        'private_python_path',
        'private_python_version',
        'rook_venv_path',
        'chirp_venv_path',
        'rook_import_file',
        'chirp_import_file',
        'pip_check',
        'rook_dspy_cache',
        'chirp_dspy_cache',
        'license_provenance',
        'config_identity',
        'no_index_install',
        'chirp_git_sha',
        'chirp_source_archive_sha256'
    )) {
        $null = Require-JsonField -Json $SmokeManifest -Field $field -Label 'release smoke manifest'
    }

    $pythonRuntimeManifestPath = Require-File -Path ([string]$SmokeManifest.python_runtime_manifest) -Label 'python_runtime_manifest'
    $installStatePath = Require-File -Path ([string]$SmokeManifest.install_state) -Label 'install_state'
    $pythonRuntimeManifest = Get-Content -LiteralPath $pythonRuntimeManifestPath -Raw | ConvertFrom-Json
    $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json

    $privatePythonPath = ([string]$SmokeManifest.private_python_path).Replace('/', '\')
    if ($privatePythonPath -notmatch '(?i)\\Rook\\python\\cpython-3\.11\.9\\python\.exe$') {
        Fail "release smoke manifest.private_python_path must point to Rook private CPython 3.11.9; actual value: $($SmokeManifest.private_python_path)"
    }
    if ([string]$SmokeManifest.private_python_version -ne '3.11.9') {
        Fail "release smoke manifest.private_python_version must be 3.11.9; actual value: $($SmokeManifest.private_python_version)"
    }
    $installedRookRoot = $privatePythonPath -replace '(?i)\\python\\cpython-3\.11\.9\\python\.exe$', ''
    if ($installedRookRoot -eq $privatePythonPath) {
        Fail "could not derive installed Rook root from private_python_path: $($SmokeManifest.private_python_path)"
    }
    $expectedRookDataDir = Join-Path $installedRookRoot 'data'
    $expectedRookAppDir = Join-Path $installedRookRoot 'app'
    $expectedRookVenvPath = Join-Path $installedRookRoot 'venv'
    $expectedChirpVenvPath = Join-Path $expectedRookAppDir 'chirp\.venv'
    Assert-NormalizedPathEquals -Actual ([string]$SmokeManifest.rook_venv_path) -Expected $expectedRookVenvPath -Label 'release smoke manifest.rook_venv_path'
    Assert-NormalizedPathEquals -Actual ([string]$SmokeManifest.chirp_venv_path) -Expected $expectedChirpVenvPath -Label 'release smoke manifest.chirp_venv_path'

    $rookImportFile = ([string]$SmokeManifest.rook_import_file).Replace('/', '\')
    Assert-NormalizedPathUnder -Actual $rookImportFile -ExpectedRoot (Join-Path $expectedRookVenvPath 'Lib\site-packages\rook') -Label 'release smoke manifest.rook_import_file'

    $chirpImportFile = ([string]$SmokeManifest.chirp_import_file).Replace('/', '\')
    Assert-NormalizedPathUnder -Actual $chirpImportFile -ExpectedRoot (Join-Path $expectedChirpVenvPath 'Lib\site-packages\chirp') -Label 'release smoke manifest.chirp_import_file'

    Assert-BooleanField -Json $SmokeManifest -Field 'no_index_install' -Label 'release smoke manifest' -Expected $true
    $pipCheck = Require-JsonField -Json $SmokeManifest -Field 'pip_check' -Label 'release smoke manifest'
    Assert-BooleanField -Json (Require-JsonField -Json $pipCheck -Field 'rook' -Label 'release smoke manifest.pip_check') -Field 'ok' -Label 'release smoke manifest.pip_check.rook' -Expected $true
    Assert-BooleanField -Json (Require-JsonField -Json $pipCheck -Field 'chirp' -Label 'release smoke manifest.pip_check') -Field 'ok' -Label 'release smoke manifest.pip_check.chirp' -Expected $true

    $rookDspyCache = Require-JsonField -Json $SmokeManifest -Field 'rook_dspy_cache' -Label 'release smoke manifest'
    Assert-BooleanField -Json $rookDspyCache -Field 'restrict_pickle' -Label 'release smoke manifest.rook_dspy_cache' -Expected $true
    $rookDspyCacheDir = ([string](Require-JsonField -Json $rookDspyCache -Field 'disk_cache_dir' -Label 'release smoke manifest.rook_dspy_cache')).Replace('/', '\')
    Assert-NormalizedPathEquals -Actual $rookDspyCacheDir -Expected (Join-Path $expectedRookDataDir 'dspy-cache') -Label 'release smoke manifest.rook_dspy_cache.disk_cache_dir'

    $chirpDspyCache = Require-JsonField -Json $SmokeManifest -Field 'chirp_dspy_cache' -Label 'release smoke manifest'
    Assert-BooleanField -Json $chirpDspyCache -Field 'restrict_pickle' -Label 'release smoke manifest.chirp_dspy_cache' -Expected $true
    $chirpDspyCacheDir = ([string](Require-JsonField -Json $chirpDspyCache -Field 'disk_cache_dir' -Label 'release smoke manifest.chirp_dspy_cache')).Replace('/', '\')
    Assert-NormalizedPathEquals -Actual $chirpDspyCacheDir -Expected (Join-Path $expectedRookAppDir 'chirp\data\dspy-cache') -Label 'release smoke manifest.chirp_dspy_cache.disk_cache_dir'

    $configIdentity = Require-JsonField -Json $SmokeManifest -Field 'config_identity' -Label 'release smoke manifest'
    $chatServicePythonPath = ([string](Require-JsonField -Json $configIdentity -Field 'chat_service_python_path' -Label 'release smoke manifest.config_identity')).Replace('/', '\')
    Assert-NormalizedPathEquals -Actual $chatServicePythonPath -Expected (Join-Path ([string]$SmokeManifest.rook_venv_path) 'Scripts\python.exe') -Label 'release smoke manifest.config_identity.chat_service_python_path'
    $chirpHome = ([string](Require-JsonField -Json $configIdentity -Field 'chirp_home' -Label 'release smoke manifest.config_identity')).Replace('/', '\')
    Assert-NormalizedPathEquals -Actual $chirpHome -Expected (Join-Path $expectedRookAppDir 'chirp') -Label 'release smoke manifest.config_identity.chirp_home'
    if ($configIdentity.PSObject.Properties['antigravity_plugin'] -and $null -ne $configIdentity.antigravity_plugin) {
        $agPlugin = $configIdentity.antigravity_plugin
        Assert-BooleanField -Json $agPlugin -Field 'managed' -Label 'release smoke manifest.config_identity.antigravity_plugin' -Expected $true
        $null = Require-JsonField -Json $agPlugin -Field 'plugin_dir' -Label 'release smoke manifest.config_identity.antigravity_plugin'
        $skillCount = [int](Require-JsonField -Json $agPlugin -Field 'skill_count' -Label 'release smoke manifest.config_identity.antigravity_plugin')
        if ($skillCount -ne 10) {
            Fail "release smoke manifest.config_identity.antigravity_plugin.skill_count must be 10; actual: $skillCount"
        }
        $globalPreserved = $false
        if ($agPlugin.PSObject.Properties['global_rook_preserved']) {
            if ($agPlugin.global_rook_preserved -isnot [bool]) {
                Fail "release smoke manifest.config_identity.antigravity_plugin.global_rook_preserved must be a boolean."
            }
            $globalPreserved = [bool]$agPlugin.global_rook_preserved
        }
        if (-not $globalPreserved) {
            $agTargetMode = [string](Require-JsonField -Json $agPlugin -Field 'target_mode' -Label 'release smoke manifest.config_identity.antigravity_plugin')
            if ($agTargetMode -ne 'shared_client') {
                Fail "release smoke manifest.config_identity.antigravity_plugin.target_mode must be 'shared_client'; actual: $agTargetMode"
            }
            $agProfile = [string](Require-JsonField -Json $agPlugin -Field 'tool_profile' -Label 'release smoke manifest.config_identity.antigravity_plugin')
            if ($agProfile -ne 'lean') {
                Fail "release smoke manifest.config_identity.antigravity_plugin.tool_profile must be 'lean'; actual: $agProfile"
            }
        }
    }

    if ([int]$installState.schema_version -ne 1) {
        Fail 'install_state.schema_version must be 1'
    }
    $actualRuntimeManifestSha = Get-Sha256 -Path $pythonRuntimeManifestPath
    $installStatePython = Require-JsonField -Json $installState -Field 'python' -Label 'install_state'
    Assert-NormalizedPathEquals -Actual ([string](Require-JsonField -Json $installStatePython -Field 'path' -Label 'install_state.python')) -Expected $privatePythonPath -Label 'install_state.python.path'
    if ([string](Require-JsonField -Json $installStatePython -Field 'version' -Label 'install_state.python') -ne '3.11.9') {
        Fail "install_state.python.version must be 3.11.9; actual value: $($installStatePython.version)"
    }
    $stateRuntimeManifestSha = Normalize-Sha256 -Value ([string](Require-JsonField -Json $installStatePython -Field 'runtime_manifest_sha256' -Label 'install_state.python')) -Label 'install_state.python.runtime_manifest_sha256'
    if ($stateRuntimeManifestSha -ne $actualRuntimeManifestSha) {
        Fail "install_state.python.runtime_manifest_sha256 must match python_runtime_manifest file hash"
    }
    $stateIdentityHash = Normalize-Sha256 -Value ([string](Require-JsonField -Json $installStatePython -Field 'identity_hash' -Label 'install_state.python')) -Label 'install_state.python.identity_hash'
    if ($stateIdentityHash -ne $actualRuntimeManifestSha) {
        Fail "install_state.python.identity_hash must match python_runtime_manifest file hash"
    }
    Assert-InstallStateRuntime -InstallState $installState -PythonRuntimeManifest $pythonRuntimeManifest -PythonRuntimeManifestPath $pythonRuntimeManifestPath -SmokeManifest $SmokeManifest -PipCheck $pipCheck -RuntimeName 'rook' -SmokeVenvField 'rook_venv_path'
    Assert-InstallStateRuntime -InstallState $installState -PythonRuntimeManifest $pythonRuntimeManifest -PythonRuntimeManifestPath $pythonRuntimeManifestPath -SmokeManifest $SmokeManifest -PipCheck $pipCheck -RuntimeName 'chirp' -SmokeVenvField 'chirp_venv_path'

    $licenseProvenance = Require-JsonField -Json $pythonRuntimeManifest -Field 'license_provenance' -Label 'python_runtime_manifest'
    $pythonRuntimeLicense = Require-JsonField -Json $licenseProvenance -Field 'python_runtime' -Label 'python_runtime_manifest.license_provenance'
    if ([string]$pythonRuntimeLicense.package -ne 'python') {
        Fail "python_runtime_manifest.license_provenance.python_runtime.package must be python; actual value: $($pythonRuntimeLicense.package)"
    }
    $thirdPartyWheels = @(Require-JsonField -Json $licenseProvenance -Field 'third_party_wheels' -Label 'python_runtime_manifest.license_provenance')
    if ($thirdPartyWheels.Count -lt 1) {
        Fail 'python_runtime_manifest.license_provenance.third_party_wheels must contain at least one wheel entry'
    }

    $securityMitigations = Require-JsonField -Json $pythonRuntimeManifest -Field 'security_mitigations' -Label 'python_runtime_manifest'
    $diskcacheMitigation = Require-JsonField -Json $securityMitigations -Field 'diskcache_cve_2025_69872' -Label 'python_runtime_manifest.security_mitigations'
    if ([string]$diskcacheMitigation.id -ne 'CVE-2025-69872') {
        Fail "python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872.id must be CVE-2025-69872; actual value: $($diskcacheMitigation.id)"
    }
    if ([string]$diskcacheMitigation.package -ne 'diskcache') {
        Fail "python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872.package must be diskcache; actual value: $($diskcacheMitigation.package)"
    }
    foreach ($runtimeName in @('rook', 'chirp')) {
        $runtimeMitigation = Require-JsonField -Json $diskcacheMitigation -Field $runtimeName -Label 'python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872'
        Assert-BooleanField -Json $runtimeMitigation -Field 'restrict_pickle' -Label "python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872.$runtimeName" -Expected $true
        $cacheDir = [string](Require-JsonField -Json $runtimeMitigation -Field 'disk_cache_dir' -Label "python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872.$runtimeName")
        if ($cacheDir -notmatch '(?i)dspy-cache') {
            Fail "python_runtime_manifest.security_mitigations.diskcache_cve_2025_69872.$runtimeName.disk_cache_dir must point to a Rook-owned DSPy cache; actual value: $cacheDir"
        }
    }

    $manifestReleaseVersion = [string](Require-JsonField -Json $pythonRuntimeManifest -Field 'release_version' -Label 'python_runtime_manifest')
    if ($manifestReleaseVersion -ne $Version) {
        Fail "python_runtime_manifest.release_version must match release version $Version; actual value: $manifestReleaseVersion"
    }
    $manifestRookGitSha = [string](Require-JsonField -Json $pythonRuntimeManifest -Field 'rook_git_sha' -Label 'python_runtime_manifest')
    if ($manifestRookGitSha.ToLowerInvariant() -ne $GitSha.ToLowerInvariant()) {
        Fail "python_runtime_manifest.rook_git_sha must match release GitSha $GitSha; actual value: $manifestRookGitSha"
    }
    $null = Normalize-Sha256 -Value ([string](Require-JsonField -Json $pythonRuntimeManifest -Field 'rook_source_archive_sha256' -Label 'python_runtime_manifest')) -Label 'python_runtime_manifest.rook_source_archive_sha256'

    $manifestChirpGitSha = [string](Require-JsonField -Json $pythonRuntimeManifest -Field 'chirp_git_sha' -Label 'python_runtime_manifest')
    if ([string]$SmokeManifest.chirp_git_sha -ne $manifestChirpGitSha) {
        Fail 'release smoke manifest chirp_git_sha must match python_runtime_manifest chirp_git_sha'
    }
    $manifestChirpSourceArchiveSha = [string](Require-JsonField -Json $pythonRuntimeManifest -Field 'chirp_source_archive_sha256' -Label 'python_runtime_manifest')
    if ([string]$SmokeManifest.chirp_source_archive_sha256 -ne $manifestChirpSourceArchiveSha) {
        Fail 'release smoke manifest chirp_source_archive_sha256 must match python_runtime_manifest chirp_source_archive_sha256'
    }

    return [ordered]@{
        python_runtime_manifest_path = $pythonRuntimeManifestPath
        install_state_path = $installStatePath
        private_python_path = [string]$SmokeManifest.private_python_path
        private_python_version = [string]$SmokeManifest.private_python_version
        rook_venv_path = [string]$SmokeManifest.rook_venv_path
        chirp_venv_path = [string]$SmokeManifest.chirp_venv_path
        rook_import_file = [string]$SmokeManifest.rook_import_file
        chirp_import_file = [string]$SmokeManifest.chirp_import_file
        no_index_install = $true
        pip_check = $pipCheck
        rook_dspy_cache = $rookDspyCache
        chirp_dspy_cache = $chirpDspyCache
        license_provenance = [ordered]@{
            python_runtime_package = [string]$pythonRuntimeLicense.package
            third_party_wheel_count = $thirdPartyWheels.Count
        }
        security_mitigations = [ordered]@{
            diskcache_cve_2025_69872 = [ordered]@{
                package = [string]$diskcacheMitigation.package
                rook_restrict_pickle = $true
                chirp_restrict_pickle = $true
            }
        }
        release_version = $manifestReleaseVersion
        rook_git_sha = $manifestRookGitSha
        rook_source_archive_sha256 = [string]$pythonRuntimeManifest.rook_source_archive_sha256
        chirp_git_sha = [string]$SmokeManifest.chirp_git_sha
        chirp_source_archive_sha256 = [string]$SmokeManifest.chirp_source_archive_sha256
    }
}

if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
    Fail "version must be X.Y.Z; actual value: $Version"
}

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$RepoRoot = Require-Directory -Path $RepoRoot -Label 'RepoRoot'

$checkedOutHead = Resolve-GitHead -Root $RepoRoot
if ([string]::IsNullOrWhiteSpace($GitSha)) {
    $GitSha = $checkedOutHead
} else {
    $rawGitSha = $GitSha.Trim().ToLowerInvariant()
    if ($rawGitSha -notmatch '^[0-9a-f]{40}$') {
        Fail "GitSha must be a full 40-character commit SHA; actual value: $GitSha"
    }
    if ($rawGitSha -ne $checkedOutHead) {
        Fail "GitSha does not match checked-out HEAD. Expected $checkedOutHead, actual $rawGitSha"
    }
    Assert-GitCommitExists -Root $RepoRoot -CommitSha $rawGitSha
    $GitSha = $rawGitSha
}

if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
    $InstallerPath = Join-Path $RepoRoot "installer\output\Rook-Setup-$Version.exe"
}
if ([string]::IsNullOrWhiteSpace($FfmpegSourceBundleManifestPath)) {
    $FfmpegSourceBundleManifestPath = Join-Path $RepoRoot 'third_party\ffmpeg\source\source-bundle-manifest.json'
}
if ([string]::IsNullOrWhiteSpace($OcctSourceBundleManifestPath)) {
    $OcctSourceBundleManifestPath = Join-Path $RepoRoot 'artifacts\occt\rook-occt-source-bundle-manifest.json'
}
if ([string]::IsNullOrWhiteSpace($OutputManifestPath)) {
    $OutputManifestPath = Join-Path $RepoRoot "installer\output\release-manifest-$Version.json"
}

$buildStartedAtValue = $null
if (-not [string]::IsNullOrWhiteSpace($BuildStartedAt)) {
    $parsedBuildStart = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse($BuildStartedAt, [ref]$parsedBuildStart)) {
        Fail "BuildStartedAt is not a valid timestamp: $BuildStartedAt"
    }
    $buildStartedAtValue = $parsedBuildStart
}

$expectedFileVersion = "$Version.0"
$installerPathResolved = Require-File -Path $InstallerPath -Label 'installer'
$installerItem = Get-Item -LiteralPath $installerPathResolved
if ($installerItem.Name -ne "Rook-Setup-$Version.exe") {
    Fail "installer filename must be Rook-Setup-$Version.exe; actual value: $($installerItem.Name)"
}
if ($installerItem.Length -lt $MinInstallerBytes) {
    Fail "installer is smaller than expected: $($installerItem.Length) bytes"
}
Assert-FileNewerThanBuildStart -Path $installerPathResolved -StartedAt $buildStartedAtValue
if ($RequireInstallerNewerThanScript) {
    $installerScriptPath = Require-File -Path (Join-Path $RepoRoot 'installer\RookSetup.iss') -Label 'installer script'
    Assert-FileNotOlderThanSource -Path $installerPathResolved -SourcePath $installerScriptPath -Label 'installer (RookSetup.iss)'
    $installerCodePath = Require-File -Path (Join-Path $RepoRoot 'installer\RookSetupCode.inc') -Label 'installer Pascal code'
    Assert-FileNotOlderThanSource -Path $installerPathResolved -SourcePath $installerCodePath -Label 'installer (RookSetupCode.inc)'
}
$installerSha256 = Get-Sha256 -Path $installerPathResolved

$nativePath = Require-File -Path (Join-Path $RepoRoot 'src\RookNative\bin\Release\x64\RookNative.rhp') -Label 'native RHP'
Assert-NativeFileVersion -Path $nativePath -Expected $expectedFileVersion
Assert-FileNewerThanBuildStart -Path $nativePath -StartedAt $buildStartedAtValue

$managedArtifacts = @(
    @{ Runtime = 'net8.0'; Path = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp'; RuntimeConfig = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.runtimeconfig.json' },
    @{ Runtime = 'net7.0'; Path = Join-Path $RepoRoot 'src\Rook\bin\Release\net7.0\Rook.rhp'; RuntimeConfig = Join-Path $RepoRoot 'src\Rook\bin\Release\net7.0\Rook.runtimeconfig.json' },
    @{ Runtime = 'net48'; Path = Join-Path $RepoRoot 'src\Rook\bin\Release\net48\Rook.rhp'; RuntimeConfig = $null }
)

foreach ($artifact in $managedArtifacts) {
    $managedPath = Require-File -Path $artifact.Path -Label "$($artifact.Runtime) managed RHP"
    Assert-ManagedAssemblyVersion -Path $managedPath -Expected $expectedFileVersion
    Assert-ManagedFileVersion -Path $managedPath -Expected $expectedFileVersion
    Assert-FileNewerThanBuildStart -Path $managedPath -StartedAt $buildStartedAtValue
    if ($artifact.RuntimeConfig) {
        $runtimeConfigPath = Require-File -Path $artifact.RuntimeConfig -Label "$($artifact.Runtime) runtimeconfig"
        Assert-RuntimeConfigTfm -Path $runtimeConfigPath -ExpectedTfm $artifact.Runtime
    }
}

$rookCadPath = Require-File -Path (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\RookCad.dll') -Label 'RookCAD net8.0 module'
Assert-ManagedAssemblyVersion -Path $rookCadPath -Expected $expectedFileVersion
Assert-ManagedFileVersion -Path $rookCadPath -Expected $expectedFileVersion
Assert-FileNewerThanBuildStart -Path $rookCadPath -StartedAt $buildStartedAtValue

$rookBimPath = Require-File -Path (Join-Path $RepoRoot 'src\Rook\bin\Release\net48\RookBim.dll') -Label 'RookBIM net48 module'
Assert-ManagedAssemblyVersion -Path $rookBimPath -Expected $expectedFileVersion
Assert-ManagedFileVersion -Path $rookBimPath -Expected $expectedFileVersion
Assert-FileNewerThanBuildStart -Path $rookBimPath -StartedAt $buildStartedAtValue

$rookBimNet8Path = Require-File -Path (Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\RookBim.dll') -Label 'RookBIM net8.0 module'
Assert-ManagedAssemblyVersion -Path $rookBimNet8Path -Expected $expectedFileVersion
Assert-ManagedFileVersion -Path $rookBimNet8Path -Expected $expectedFileVersion
Assert-FileNewerThanBuildStart -Path $rookBimNet8Path -StartedAt $buildStartedAtValue

$gh2OutputDir = Join-Path $RepoRoot 'src\Rook.Gh2\bin\Release\net8.0-windows'
$gh2AssemblySpecs = @(
    @{ Name = 'Rook.Gh2'; Path = Join-Path $gh2OutputDir 'Rook.Gh2.dll'; Label = 'Rook.Gh2 assembly' },
    @{ Name = 'Rook.Gh2.Reader'; Path = Join-Path $gh2OutputDir 'Rook.Gh2.Reader.dll'; Label = 'Rook.Gh2.Reader assembly' },
    @{ Name = 'Rook.Gh2.Support'; Path = Join-Path $gh2OutputDir 'Rook.Gh2.Support.dll'; Label = 'Rook.Gh2.Support assembly' },
    @{ Name = 'Rook.Gh2.GraphRoots'; Path = Join-Path $gh2OutputDir 'Rook.Gh2.GraphRoots.dll'; Label = 'Rook.Gh2.GraphRoots assembly' }
)
$gh2ManifestEntries = @()
foreach ($spec in $gh2AssemblySpecs) {
    $resolvedGh2Path = Require-File -Path $spec.Path -Label $spec.Label
    Assert-ManagedAssemblyVersion -Path $resolvedGh2Path -Expected $expectedFileVersion
    Assert-ManagedFileVersion -Path $resolvedGh2Path -Expected $expectedFileVersion
    Assert-FileNewerThanBuildStart -Path $resolvedGh2Path -StartedAt $buildStartedAtValue
    $gh2ManifestEntries += [ordered]@{
        name = $spec.Name
        path = $resolvedGh2Path
        assembly_version = $expectedFileVersion
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $resolvedGh2Path
    }
}
$gh2DepsPath = Require-File -Path (Join-Path $gh2OutputDir 'Rook.Gh2.deps.json') -Label 'Rook.Gh2 deps.json'
Assert-DepsJsonProjectTarget -Path $gh2DepsPath -ProjectName 'Rook.Gh2' -ReleaseVersion $Version
Assert-FileNewerThanBuildStart -Path $gh2DepsPath -StartedAt $buildStartedAtValue

$gh2ContractNames = @('examined-types-table.json', 'limits.json', 'refusal-codes.json')
$gh2ContractsManifest = @()
foreach ($contractName in $gh2ContractNames) {
    $sourceContractPath = Require-File -Path (Join-Path $RepoRoot "gh2\contracts\$contractName") -Label "GH2 source contract $contractName"
    $builtContractPath = Require-File -Path (Join-Path $gh2OutputDir "gh2-contracts\$contractName") -Label "GH2 built contract $contractName"
    $contractRaw = Get-Content -LiteralPath $builtContractPath -Raw
    if ([string]::IsNullOrWhiteSpace($contractRaw) -or -not $contractRaw.TrimStart().StartsWith('{')) {
        Fail "GH2 built contract $contractName is empty, null, or non-object JSON"
    }
    try {
        $parsedContract = $contractRaw | ConvertFrom-Json
    } catch {
        Fail "GH2 built contract $contractName is not valid JSON: $($_.Exception.Message)"
    }
    if ($null -eq $parsedContract -or $parsedContract.GetType().FullName -cne 'System.Management.Automation.PSCustomObject') {
        Fail "GH2 built contract $contractName is empty, null, or non-object JSON"
    }
    $sourceContractSha = Get-Sha256 -Path $sourceContractPath
    $builtContractSha = Get-Sha256 -Path $builtContractPath
    if ($builtContractSha -ne $sourceContractSha) {
        Fail "GH2 built contract $contractName SHA-256 mismatch with source $sourceContractPath. Expected $sourceContractSha, actual $builtContractSha"
    }
    $gh2ContractsManifest += [ordered]@{
        name = $contractName
        path = $builtContractPath
        sha256 = $builtContractSha
    }
}

$ghMediaDir = Join-Path $RepoRoot 'src\Rook.GhMedia\bin\Release\net8.0-windows'
$ghMediaPath = Require-File -Path (Join-Path $ghMediaDir 'Rook.GhMedia.gha') -Label 'Rook.GhMedia assembly'
Assert-ManagedAssemblyVersion -Path $ghMediaPath -Expected $expectedFileVersion
Assert-ManagedFileVersion -Path $ghMediaPath -Expected $expectedFileVersion
Assert-FileNewerThanBuildStart -Path $ghMediaPath -StartedAt $buildStartedAtValue
$ghMediaDepsPath = Require-File -Path (Join-Path $ghMediaDir 'Rook.GhMedia.deps.json') -Label 'Rook.GhMedia deps.json'
Assert-DepsJsonProjectTarget -Path $ghMediaDepsPath -ProjectName 'Rook.GhMedia' -ReleaseVersion $Version
Assert-FileNewerThanBuildStart -Path $ghMediaDepsPath -StartedAt $buildStartedAtValue

$gh2KnowledgeDir = Join-Path $RepoRoot 'knowledge\gh2'
$gh2KnowledgeManifestPath = Require-File -Path (Join-Path $gh2KnowledgeDir 'manifest.json') -Label 'GH2 knowledge manifest'
$gh2KnowledgeRaw = Get-Content -LiteralPath $gh2KnowledgeManifestPath -Raw
if ([string]::IsNullOrWhiteSpace($gh2KnowledgeRaw) -or -not $gh2KnowledgeRaw.TrimStart().StartsWith('{')) {
    Fail 'GH2 knowledge manifest is empty, null, or non-object JSON'
}
try {
    $gh2KnowledgeManifest = $gh2KnowledgeRaw | ConvertFrom-Json
} catch {
    Fail "GH2 knowledge manifest is not valid JSON: $($_.Exception.Message)"
}
if ($null -eq $gh2KnowledgeManifest -or $gh2KnowledgeManifest.GetType().FullName -cne 'System.Management.Automation.PSCustomObject') {
    Fail 'GH2 knowledge manifest is empty, null, or non-object JSON'
}
if ([string]$gh2KnowledgeManifest.schemaVersion -cne 'rook.gh2.knowledge/1') {
    Fail "GH2 knowledge manifest schemaVersion must be rook.gh2.knowledge/1; actual value: $($gh2KnowledgeManifest.schemaVersion)"
}
if ([int]$gh2KnowledgeManifest.noteCount -lt 25) {
    Fail "GH2 knowledge manifest noteCount must be >= 25; actual value: $($gh2KnowledgeManifest.noteCount)"
}
$curriculumUnits = @($gh2KnowledgeManifest.curriculumUnits)
if ($curriculumUnits.Count -ne 7) {
    Fail "GH2 knowledge manifest must list 7 curriculumUnits; actual count: $($curriculumUnits.Count)"
}
$curriculumDir = Require-Directory -Path (Join-Path $gh2KnowledgeDir 'examples\curriculum') -Label 'GH2 curriculum directory'
$seenUnits = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$curriculumDigests = Require-JsonField -Json $gh2KnowledgeManifest -Field 'curriculumUnitDigests' -Label 'GH2 knowledge manifest'
foreach ($unitName in $curriculumUnits) {
    if ($unitName -notmatch '^[A-Za-z0-9._-]+\.ghz$') {
        Fail "GH2 curriculum unit name must be a direct .ghz filename; actual value: $unitName"
    }
    if (-not $seenUnits.Add($unitName)) {
        Fail "GH2 knowledge manifest lists duplicate curriculum unit: $unitName"
    }
    $unitPath = Require-File -Path (Join-Path $curriculumDir $unitName) -Label "GH2 curriculum unit $unitName"
    if ((Split-Path -Parent $unitPath) -ine $curriculumDir) {
        Fail "GH2 curriculum unit $unitName escaped $curriculumDir"
    }
    $expectedUnitSha = Normalize-Sha256 -Value ([string](Require-JsonField -Json $curriculumDigests -Field $unitName -Label 'GH2 knowledge manifest.curriculumUnitDigests')) -Label "curriculumUnitDigests.$unitName"
    $actualUnitSha = Get-Sha256 -Path $unitPath
    if ($actualUnitSha -ne $expectedUnitSha) {
        Fail "GH2 curriculum unit $unitName checksum mismatch. Expected $expectedUnitSha, actual $actualUnitSha"
    }
}

$sourceBundleManifestPathResolved = Require-File -Path $FfmpegSourceBundleManifestPath -Label 'FFmpeg source-bundle manifest'
$sourceBundleManifest = Get-Content -LiteralPath $sourceBundleManifestPathResolved -Raw | ConvertFrom-Json
$sourceBundleRelativePath = [string](Require-JsonField -Json $sourceBundleManifest -Field 'bundle_path' -Label 'FFmpeg source-bundle manifest')
if (-not [IO.Path]::IsPathRooted($sourceBundleRelativePath)) {
    # The committed LFS manifest names its bundle relative to the manifest, as validate-ffmpeg-bundle.ps1 resolves it.
    $sourceBundleRelativePath = Join-Path (Split-Path -Parent $sourceBundleManifestPathResolved) $sourceBundleRelativePath
}
$sourceBundlePath = Require-File -Path $sourceBundleRelativePath -Label 'FFmpeg source bundle'
$sourceBundleSha256 = Get-Sha256 -Path $sourceBundlePath
$manifestSourceBundleSha = ([string](Require-JsonField -Json $sourceBundleManifest -Field 'bundle_sha256' -Label 'FFmpeg source-bundle manifest')).ToUpperInvariant()
if ($sourceBundleSha256 -ne $manifestSourceBundleSha) {
    Fail "FFmpeg source bundle checksum mismatch. Expected $manifestSourceBundleSha, actual $sourceBundleSha256"
}

# OCCT corresponding source (#598): the separate bundle published beside the installer.
# Its contents were validated against the pinned commit by scripts\occt\rook_occt_bundle.py;
# here the release binds that exact bundle file to the provenance commit.
$occtProvenancePath = Require-File -Path (Join-Path $RepoRoot 'third_party\occt\occt-provenance.json') -Label 'OCCT provenance'
$occtProvenance = Get-Content -LiteralPath $occtProvenancePath -Raw | ConvertFrom-Json
$occtManifestPathResolved = Require-File -Path $OcctSourceBundleManifestPath -Label 'OCCT source-bundle manifest'
$occtManifest = Get-Content -LiteralPath $occtManifestPathResolved -Raw | ConvertFrom-Json
$occtBundlePath = Require-File -Path (Require-JsonField -Json $occtManifest -Field 'bundle_path' -Label 'OCCT source-bundle manifest') -Label 'OCCT source bundle'
if ((Split-Path -Leaf $occtBundlePath) -cne [string]$occtProvenance.source_bundle_name) {
    Fail "OCCT source bundle must be named $($occtProvenance.source_bundle_name); actual $(Split-Path -Leaf $occtBundlePath)"
}
$occtBundleSha256 = Get-Sha256 -Path $occtBundlePath
$manifestOcctBundleSha = ([string](Require-JsonField -Json $occtManifest -Field 'bundle_sha256' -Label 'OCCT source-bundle manifest')).ToUpperInvariant()
if ($occtBundleSha256 -ne $manifestOcctBundleSha) {
    Fail "OCCT source bundle checksum mismatch. Expected $manifestOcctBundleSha, actual $occtBundleSha256"
}
$occtSourceCommit = [string](Require-JsonField -Json $occtManifest -Field 'source_commit' -Label 'OCCT source-bundle manifest')
if ($occtSourceCommit -cne [string]$occtProvenance.source.commit) {
    Fail "OCCT source bundle commit $occtSourceCommit does not match the provenance commit $($occtProvenance.source.commit)"
}

$smokeManifestPathResolved = Require-File -Path $SmokeManifestPath -Label 'release smoke manifest'
$smokeManifest = Get-Content -LiteralPath $smokeManifestPathResolved -Raw | ConvertFrom-Json
if ($null -ne $smokeManifest.PSObject.Properties['standalone_rhino'] -or $null -ne $smokeManifest.PSObject.Properties['rhino_version']) {
    Fail 'release smoke manifest uses legacy standalone_rhino format; expected unified hosts.{rhino8_standalone, rhino9_standalone, rhino_inside_revit}'
}
foreach ($field in @(
    'git_sha',
    'installer_sha256',
    'rook_version',
    'smoke_started_utc',
    'hosts'
)) {
    $null = Require-JsonField -Json $smokeManifest -Field $field -Label 'release smoke manifest'
}

$smokeHosts = Require-JsonField -Json $smokeManifest -Field 'hosts' -Label 'release smoke manifest'
foreach ($hostKey in @('rhino8_standalone', 'rhino9_standalone', 'rhino_inside_revit')) {
    $null = Require-JsonField -Json $smokeHosts -Field $hostKey -Label 'release smoke manifest.hosts'
}

$smokeStartedAt = Require-TimestampField -Json $smokeManifest -Field 'smoke_started_utc' -Label 'release smoke manifest'

if ([string]$smokeManifest.git_sha -ne $GitSha) {
    Fail "smoke manifest git_sha does not match release git SHA. Expected $GitSha, actual $($smokeManifest.git_sha)"
}
if (([string]$smokeManifest.installer_sha256).ToUpperInvariant() -ne $installerSha256) {
    Fail "smoke manifest installer_sha256 does not match installer hash"
}
if ([string]$smokeManifest.rook_version -ne $Version) {
    Fail "smoke manifest rook_version does not match release version. Expected $Version, actual $($smokeManifest.rook_version)"
}
Assert-SmokeHostSuccess -HostManifest $smokeHosts.rhino8_standalone -Label 'release smoke manifest hosts.rhino8_standalone' -HostKind 'rhino8_standalone' -ExpectedVersion $Version -ExpectedFileVersion $expectedFileVersion -SmokeStartedAt $smokeStartedAt
Assert-SmokeHostSuccess -HostManifest $smokeHosts.rhino9_standalone -Label 'release smoke manifest hosts.rhino9_standalone' -HostKind 'rhino9_standalone' -ExpectedVersion $Version -ExpectedFileVersion $expectedFileVersion -SmokeStartedAt $smokeStartedAt
Assert-SmokeHostSuccess -HostManifest $smokeHosts.rhino_inside_revit -Label 'release smoke manifest hosts.rhino_inside_revit' -HostKind 'rhino_inside_revit' -ExpectedVersion $Version -ExpectedFileVersion $expectedFileVersion -SmokeStartedAt $smokeStartedAt
$r9RevitProp = $smokeHosts.PSObject.Properties['rhino_inside_revit_net8']
if ($null -ne $r9RevitProp -and $null -ne $r9RevitProp.Value) {
    Assert-SmokeHostSuccess -HostManifest $r9RevitProp.Value -Label 'release smoke manifest hosts.rhino_inside_revit_net8' -HostKind 'rhino_inside_revit_net8' -ExpectedVersion $Version -ExpectedFileVersion $expectedFileVersion -SmokeStartedAt $smokeStartedAt
}
$pythonRuntimeEvidence = Assert-PythonRuntimeEvidence -SmokeManifest $smokeManifest

# Use the frozen verification host and production compiler, never another schema.
. (Join-Path $PSScriptRoot 'deploy-vision-model-catalog.ps1')
if ([string]::IsNullOrWhiteSpace($VisionCatalogValidatorPath)) {
    $VisionCatalogValidatorPath = Join-Path $RepoRoot 'src/Rook.Vision.Qualification/bin/Release/net48/Rook.Vision.Qualification.exe'
}
$visionCatalogs = @(Test-PackagedVisionCatalogs `
    -SourceRoot (Join-Path $RepoRoot 'src/Rook/Services/Vision/Fal/Models') `
    -PackageRoot (Join-Path $RepoRoot 'src/Rook/bin/Release') `
    -ValidatorPath $VisionCatalogValidatorPath)

$outputManifestParent = Split-Path -Parent $OutputManifestPath
if ($outputManifestParent) {
    New-Item -ItemType Directory -Path $outputManifestParent -Force | Out-Null
}

$releaseManifest = [ordered]@{
    schema_version = 1
    version = $Version
    git_sha = $GitSha
    generated_at = [DateTimeOffset]::UtcNow.ToString('o')
    installer_path = $installerPathResolved
    installer_sha256 = $installerSha256
    ffmpeg_source_bundle_path = $sourceBundlePath
    ffmpeg_source_bundle_sha256 = $sourceBundleSha256
    ffmpeg_source_bundle_manifest_path = $sourceBundleManifestPathResolved
    occt_source_bundle_path = $occtBundlePath
    occt_source_bundle_sha256 = $occtBundleSha256
    occt_source_bundle_manifest_path = $occtManifestPathResolved
    occt_source_commit = $occtSourceCommit
    smoke_manifest_path = $smokeManifestPathResolved
    smoke = $smokeManifest
    python_runtime = $pythonRuntimeEvidence
    vision_catalogs = $visionCatalogs
    native = [ordered]@{
        path = $nativePath
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $nativePath
    }
    managed = @($managedArtifacts | ForEach-Object {
        $path = (Resolve-Path -LiteralPath $_.Path).Path
        [ordered]@{
            runtime = $_.Runtime
            path = $path
            assembly_version = $expectedFileVersion
            sha256 = Get-Sha256 -Path $path
        }
    })
    rook_cad = [ordered]@{
        runtime = 'net8.0'
        path = $rookCadPath
        assembly_version = $expectedFileVersion
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $rookCadPath
    }
    rook_bim = [ordered]@{
        runtime = 'net48'
        path = $rookBimPath
        assembly_version = $expectedFileVersion
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $rookBimPath
    }
    rook_bim_net8 = [ordered]@{
        runtime = 'net8.0'
        path = $rookBimNet8Path
        assembly_version = $expectedFileVersion
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $rookBimNet8Path
    }
    rook_gh2 = [ordered]@{
        runtime = 'net8.0-windows'
        assemblies = $gh2ManifestEntries
        deps_path = $gh2DepsPath
        deps_sha256 = Get-Sha256 -Path $gh2DepsPath
        contracts = $gh2ContractsManifest
    }
    rook_ghmedia = [ordered]@{
        runtime = 'net8.0-windows'
        path = $ghMediaPath
        assembly_version = $expectedFileVersion
        file_version = $expectedFileVersion
        sha256 = Get-Sha256 -Path $ghMediaPath
        deps_path = $ghMediaDepsPath
        deps_sha256 = Get-Sha256 -Path $ghMediaDepsPath
    }
    gh2_knowledge = [ordered]@{
        manifest_path = $gh2KnowledgeManifestPath
        manifest_sha256 = Get-Sha256 -Path $gh2KnowledgeManifestPath
        note_count = [int]$gh2KnowledgeManifest.noteCount
        curriculum_unit_count = $curriculumUnits.Count
    }
}

$releaseManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutputManifestPath -Encoding UTF8

Write-Host "Release artifact validation passed: $Version $GitSha"
Write-Host "Release manifest: $OutputManifestPath"
