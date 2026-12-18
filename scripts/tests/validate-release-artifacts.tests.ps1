param([switch]$CatalogOnly, [string]$QualificationPath = '')
$ErrorActionPreference = 'Stop'

$TestRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent (Split-Path -Parent $TestRoot)
$Validator = Join-Path $RepoRoot 'scripts\validate-release-artifacts.ps1'

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Contains {
    param([string]$Text, [string]$Expected, [string]$Message)
    Assert-True -Condition $Text.Contains($Expected) -Message $Message
}

function Get-RepoReleaseVersion {
    $pyprojectPath = Join-Path $RepoRoot 'mcp_server\pyproject.toml'
    $pyprojectText = Get-Content -LiteralPath $pyprojectPath -Raw
    if ($pyprojectText -notmatch '(?m)^version\s*=\s*"([^"]+)"') {
        throw "Could not resolve release version from $pyprojectPath"
    }
    return $Matches[1]
}

function Invoke-Validator {
    param([string[]]$Arguments)

    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& powershell -NoProfile -ExecutionPolicy Bypass @Arguments 2>&1 | ForEach-Object { $_.ToString() })
        return [pscustomobject]@{
            ExitCode = $LASTEXITCODE
            Output = ($output -join "`n")
        }
    } finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
}

function New-ValidatorFixture {
    param(
        [string]$Version = (Get-RepoReleaseVersion),
        [string]$GitSha = '',
        [string]$PingResult = 'pong',
        [int]$NativePort = 9876,
        [object]$PluginManagerListed = $true,
        [string]$ChatServiceHealth = 'ok',
        [string]$R8ChatServiceManifestPath = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net8.0/RookChatService.json',
        [string]$R8LoadedNativePath = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/RookNative.rhp',
        [string]$LoadedCompanionPath = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net8.0/Rook.rhp',
        [string]$SmokeStartedUtc = '2026-05-26T17:59:00.0000000Z',
        [string]$R8HostRuntime = 'net8.0',
        [string]$R8CompanionAssemblyLocation = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net8.0/Rook.rhp',
        [string]$R8CompanionRuntimeChild = 'net8.0',
        [string]$R8TargetFramework = '.NETCoreApp,Version=v8.0',
        [string]$R9HostRuntime = 'net8.0',
        [string]$R9LoadedNativePath = '',
        [string]$R9CompanionAssemblyLocation = '',
        [string]$R9ChatServiceManifestPath = '',
        [string]$RhinoInsideCompanionAssemblyLocation = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net48/Rook.rhp',
        [string]$RhinoInsideCompanionRuntimeChild = 'net48',
        [string]$RhinoInsideChatServiceManifestPath = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net48/RookChatService.json',
        [object]$CompanionStartupComplete = $true,
        [object]$CompanionBridgeRegistered = $true,
        [string]$CompanionStatusUpdatedUtc = '2026-05-26T18:00:06.0000000Z',
        [object]$GhMediaLoaded = $true,
        [object]$Gh2BridgeReady = $true,
        [object]$RookBimLoaded = $true,
        [switch]$LegacySingleHost
    )

    if ([string]::IsNullOrWhiteSpace($GitSha)) {
        $GitSha = ((& git -C $RepoRoot rev-parse HEAD) -join '').Trim()
        Assert-True -Condition ($LASTEXITCODE -eq 0 -and $GitSha) -Message 'Could not resolve git SHA for validator test.'
    }
    if ([string]::IsNullOrWhiteSpace($R9LoadedNativePath)) {
        $R9LoadedNativePath = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$Version/RookNative.rhp"
    }
    if ([string]::IsNullOrWhiteSpace($R9CompanionAssemblyLocation)) {
        $R9CompanionAssemblyLocation = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$Version/net8.0/Rook.rhp"
    }
    if ([string]::IsNullOrWhiteSpace($R9ChatServiceManifestPath)) {
        $R9ChatServiceManifestPath = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$Version/net8.0/RookChatService.json"
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("rook-release-artifact-test-" + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

    $installerPath = Join-Path $tempRoot "Rook-Setup-$Version.exe"
    Set-Content -LiteralPath $installerPath -Value 'fake installer bytes' -Encoding ASCII
    $installerSha = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash

    $sourceBundlePath = Join-Path $tempRoot 'rook-ffmpeg-8.1.1-source-bundle.zip'
    Set-Content -LiteralPath $sourceBundlePath -Value 'fake ffmpeg source bundle bytes' -Encoding ASCII
    $sourceBundleSha = (Get-FileHash -LiteralPath $sourceBundlePath -Algorithm SHA256).Hash
    $sourceBundleManifestPath = Join-Path $tempRoot 'rook-ffmpeg-source-bundle-manifest.json'
    [ordered]@{
        bundle_path = $sourceBundlePath
        bundle_sha256 = $sourceBundleSha
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $sourceBundleManifestPath -Encoding UTF8

    $occtProvenance = Get-Content -LiteralPath (Join-Path $RepoRoot 'third_party\occt\occt-provenance.json') -Raw | ConvertFrom-Json
    $occtBundlePath = Join-Path $tempRoot ([string]$occtProvenance.source_bundle_name)
    Set-Content -LiteralPath $occtBundlePath -Value 'fake occt source bundle bytes' -Encoding ASCII
    $occtManifestPath = Join-Path $tempRoot 'rook-occt-source-bundle-manifest.json'
    [ordered]@{
        bundle_path = $occtBundlePath
        bundle_sha256 = (Get-FileHash -LiteralPath $occtBundlePath -Algorithm SHA256).Hash
        source_commit = [string]$occtProvenance.source.commit
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $occtManifestPath -Encoding UTF8

    $smokeManifestPath = Join-Path $tempRoot "smoke-$Version.json"
    $pythonRuntimeManifestPath = Join-Path $tempRoot 'python-runtime-manifest.json'
    $installStatePath = Join-Path $tempRoot 'install-state.json'
    $rookLockPath = Join-Path $tempRoot 'requirements-rook-lock.txt'
    $chirpLockPath = Join-Path $tempRoot 'requirements-chirp-lock.txt'
    $privatePythonPath = 'C:/Users/test/AppData/Local/Rook/python/cpython-3.11.9/python.exe'
    $rookVenvPath = 'C:/Users/test/AppData/Local/Rook/venv'
    $chirpVenvPath = 'C:/Users/test/AppData/Local/Rook/app/chirp/.venv'
    $rookImportFile = 'C:/Users/test/AppData/Local/Rook/venv/Lib/site-packages/rook/__init__.py'
    $chirpImportFile = 'C:/Users/test/AppData/Local/Rook/app/chirp/.venv/Lib/site-packages/chirp/__init__.py'
    $chirpSourceArchiveSha = '1111111111111111111111111111111111111111111111111111111111111111'
    Set-Content -LiteralPath $rookLockPath -Value 'rook-mcp==1.5.10 --hash=sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' -Encoding ASCII
    Set-Content -LiteralPath $chirpLockPath -Value 'chirp==0.1.0 --hash=sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' -Encoding ASCII
    $rookLockSha = (Get-FileHash -LiteralPath $rookLockPath -Algorithm SHA256).Hash.ToUpperInvariant()
    $chirpLockSha = (Get-FileHash -LiteralPath $chirpLockPath -Algorithm SHA256).Hash.ToUpperInvariant()

    [ordered]@{
        schema_version = 1
        release_version = $Version
        rook_git_sha = $GitSha
        rook_source_archive_sha256 = '2222222222222222222222222222222222222222222222222222222222222222'
        python_runtime = [ordered]@{
            package = 'python'
            version = '3.11.9'
            nuget_sha256 = '9283876D58C017E0E846F95B490DA3BCA0FC0A6EE1134B2870677CFB7EEC3C67'
        }
        license_provenance = [ordered]@{
            python_runtime = [ordered]@{
                package = 'python'
                version = '3.11.9'
            }
            third_party_wheels = @(
                [ordered]@{
                    name = 'rook-mcp'
                    version = $Version
                    license = 'MIT'
                }
            )
        }
        lockfiles = [ordered]@{
            rook = [ordered]@{
                path = $rookLockPath
                sha256 = $rookLockSha
            }
            chirp = [ordered]@{
                path = $chirpLockPath
                sha256 = $chirpLockSha
            }
        }
        security_mitigations = [ordered]@{
            diskcache_cve_2025_69872 = [ordered]@{
                id = 'CVE-2025-69872'
                package = 'diskcache'
                rook = [ordered]@{
                    restrict_pickle = $true
                    disk_cache_dir = 'C:/Users/test/AppData/Local/Rook/data/dspy-cache'
                }
                chirp = [ordered]@{
                    restrict_pickle = $true
                    disk_cache_dir = 'C:/Users/test/AppData/Local/Rook/app/chirp/data/dspy-cache'
                }
            }
        }
        chirp_git_sha = $GitSha
        chirp_source_archive_sha256 = $chirpSourceArchiveSha
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pythonRuntimeManifestPath -Encoding UTF8
    $pythonRuntimeManifestSha = (Get-FileHash -LiteralPath $pythonRuntimeManifestPath -Algorithm SHA256).Hash.ToUpperInvariant()

    [ordered]@{
        schema_version = 1
        python = [ordered]@{
            path = $privatePythonPath
            version = '3.11.9'
            identity_hash = $pythonRuntimeManifestSha
            runtime_manifest_sha256 = $pythonRuntimeManifestSha
        }
        rook = [ordered]@{
            venv_path = $rookVenvPath
            python_path = "$rookVenvPath/Scripts/python.exe"
            python_identity_hash = $pythonRuntimeManifestSha
            lockfile_path = $rookLockPath
            lockfile_sha256 = $rookLockSha
            pip_check = 'No broken requirements found.'
        }
        chirp = [ordered]@{
            venv_path = $chirpVenvPath
            python_path = "$chirpVenvPath/Scripts/python.exe"
            python_identity_hash = $pythonRuntimeManifestSha
            lockfile_path = $chirpLockPath
            lockfile_sha256 = $chirpLockSha
            pip_check = 'No broken requirements found.'
        }
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

    if ($LegacySingleHost) {
        [ordered]@{
            git_sha = $GitSha
            installer_sha256 = $installerSha
            rhino_version = '8.test'
            revit_version = '2025.test'
            rhino_inside_version = 'test'
            rook_version = $Version
            smoke_started_utc = $SmokeStartedUtc
            native_port = $NativePort
            ping_result = $PingResult
            loaded_native_path = $R8LoadedNativePath
            loaded_companion_path = $LoadedCompanionPath
        } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $smokeManifestPath -Encoding UTF8
    } else {
        $expectedFileVersion = "$Version.0"
        [ordered]@{
            git_sha = $GitSha
            installer_sha256 = $installerSha
            rook_version = $Version
            smoke_started_utc = $SmokeStartedUtc
            python_runtime_manifest = $pythonRuntimeManifestPath
            install_state = $installStatePath
            private_python_path = $privatePythonPath
            private_python_version = '3.11.9'
            rook_venv_path = $rookVenvPath
            chirp_venv_path = $chirpVenvPath
            rook_import_file = $rookImportFile
            chirp_import_file = $chirpImportFile
            pip_check = [ordered]@{
                rook = [ordered]@{ ok = $true }
                chirp = [ordered]@{ ok = $true }
            }
            rook_dspy_cache = [ordered]@{
                restrict_pickle = $true
                disk_cache_dir = 'C:/Users/test/AppData/Local/Rook/data/dspy-cache'
            }
            chirp_dspy_cache = [ordered]@{
                restrict_pickle = $true
                disk_cache_dir = 'C:/Users/test/AppData/Local/Rook/app/chirp/data/dspy-cache'
            }
            license_provenance = [ordered]@{
                manifest_path = $pythonRuntimeManifestPath
            }
            config_identity = [ordered]@{
                chat_service_python_path = "$rookVenvPath/Scripts/python.exe"
                chirp_home = 'C:/Users/test/AppData/Local/Rook/app/chirp'
                release_pythonpath_entries = $false
            }
            no_index_install = $true
            chirp_git_sha = $GitSha
            chirp_source_archive_sha256 = $chirpSourceArchiveSha
            hosts = [ordered]@{
                rhino8_standalone = [ordered]@{
                    expected_host_major = 8
                    rhino_version = '8.18.25100.13001'
                    host_runtime = $R8HostRuntime
                    native_port = $NativePort
                    ping_result = $PingResult
                    plugin_manager_listed = $PluginManagerListed
                    chat_service_manifest_path = $R8ChatServiceManifestPath
                    chat_service_health = $ChatServiceHealth
                    loaded_native_path = $R8LoadedNativePath
                    loaded_companion_path = $LoadedCompanionPath
                    ghmedia_loaded = $GhMediaLoaded
                    ghmedia_component = [ordered]@{
                        componentGuid = '3E7C8F92-45C4-4A84-9F1A-200000000014'
                        assemblyLocation = 'C:/Users/test/AppData/Roaming/Grasshopper/Libraries/Rook.GhMedia/Rook.GhMedia.gha'
                        processId = 1111
                        capturedUtc = $CompanionStatusUpdatedUtc
                    }
                    companion_self_report = [ordered]@{
                        processId = 1111
                        processName = 'Rhino'
                        rhinoInside = $false
                        assemblyLocation = $R8CompanionAssemblyLocation
                        runtimeChild = $R8CompanionRuntimeChild
                        targetFramework = $R8TargetFramework
                        startupGateAttached = $false
                        deferredLocalStartupComplete = $true
                        startupComplete = $CompanionStartupComplete
                        bridgeRegistered = $CompanionBridgeRegistered
                        onLoadUtc = '2026-05-26T18:00:00.0000000Z'
                        startupCompleteUtc = '2026-05-26T18:00:05.0000000Z'
                        statusUpdatedUtc = $CompanionStatusUpdatedUtc
                    }
                }
                rhino9_standalone = [ordered]@{
                    expected_host_major = 9
                    rhino_version = '9.0.25100.12005'
                    host_runtime = $R9HostRuntime
                    native_port = ($NativePort + 1)
                    ping_result = $PingResult
                    plugin_manager_listed = $PluginManagerListed
                    chat_service_manifest_path = $R9ChatServiceManifestPath
                    chat_service_health = $ChatServiceHealth
                    loaded_native_path = $R9LoadedNativePath
                    gh2_bridge_ready = $Gh2BridgeReady
                    gh2_document = [ordered]@{
                        ok = $true
                        docIdentity = 'gh2-doc-001'
                        processId = 3333
                        capturedUtc = $CompanionStatusUpdatedUtc
                    }
                    gh2_snapshot = [ordered]@{
                        ok = $true
                        docIdentity = 'gh2-doc-001'
                        processId = 3333
                        capturedUtc = $CompanionStatusUpdatedUtc
                    }
                    ghmedia_loaded = $GhMediaLoaded
                    ghmedia_component = [ordered]@{
                        componentGuid = '3E7C8F92-45C4-4A84-9F1A-200000000014'
                        assemblyLocation = 'C:/Users/test/AppData/Roaming/Grasshopper/Libraries/Rook.GhMedia/Rook.GhMedia.gha'
                        processId = 3333
                        capturedUtc = $CompanionStatusUpdatedUtc
                    }
                    companion_self_report = [ordered]@{
                        processId = 3333
                        processName = 'Rhino'
                        rhinoInside = $false
                        assemblyLocation = $R9CompanionAssemblyLocation
                        runtimeChild = 'net8.0'
                        targetFramework = '.NETCoreApp,Version=v8.0'
                        startupGateAttached = $false
                        deferredLocalStartupComplete = $true
                        startupComplete = $CompanionStartupComplete
                        bridgeRegistered = $CompanionBridgeRegistered
                        onLoadUtc = '2026-05-26T18:00:00.0000000Z'
                        startupCompleteUtc = '2026-05-26T18:00:05.0000000Z'
                        statusUpdatedUtc = $CompanionStatusUpdatedUtc
                    }
                }
                rhino_inside_revit = [ordered]@{
                    rhino_version = '8.18.25100.13001'
                    revit_version = '2024.2'
                    rhino_inside_version = '1.27.9100'
                    host_runtime = $RhinoInsideCompanionRuntimeChild
                    native_port = ($NativePort + 2)
                    ping_result = $PingResult
                    plugin_manager_listed = $PluginManagerListed
                    chat_service_manifest_path = $RhinoInsideChatServiceManifestPath
                    chat_service_health = $ChatServiceHealth
                    loaded_native_path = $R8LoadedNativePath
                    loaded_companion_path = $RhinoInsideCompanionAssemblyLocation
                    rookbim_loaded = $RookBimLoaded
                    rookbim_assembly = [ordered]@{
                        processId = 2222
                        assemblyLocation = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net48/RookBim.dll'
                        assemblyVersion = $expectedFileVersion
                        capturedUtc = $CompanionStatusUpdatedUtc
                    }
                    companion_self_report = [ordered]@{
                        processId = 2222
                        processName = 'Revit'
                        rhinoInside = $true
                        assemblyLocation = $RhinoInsideCompanionAssemblyLocation
                        runtimeChild = $RhinoInsideCompanionRuntimeChild
                        targetFramework = '.NETFramework,Version=v4.8'
                        startupGateAttached = $false
                        deferredLocalStartupComplete = $true
                        startupComplete = $CompanionStartupComplete
                        bridgeRegistered = $CompanionBridgeRegistered
                        onLoadUtc = '2026-05-26T18:00:00.0000000Z'
                        startupCompleteUtc = '2026-05-26T18:00:05.0000000Z'
                        statusUpdatedUtc = $CompanionStatusUpdatedUtc
                    }
                }
            }
        } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $smokeManifestPath -Encoding UTF8
    }

    return [pscustomobject]@{
        Version = $Version
        GitSha = $GitSha
        TempRoot = $tempRoot
        InstallerPath = $installerPath
        SmokeManifestPath = $smokeManifestPath
        OutputManifestPath = (Join-Path $tempRoot "release-manifest-$Version.json")
        SourceBundleManifestPath = $sourceBundleManifestPath
        OcctSourceBundleManifestPath = $occtManifestPath
        OcctBundlePath = $occtBundlePath
    }
}

function Test-ReleaseValidatorRequiresPythonRuntimeEvidence {
    $validator = Get-Content -Path $Validator -Raw
    Assert-Contains -Text $validator -Expected 'python_runtime_manifest' -Message 'Release validator must require python_runtime_manifest in smoke evidence.'
    Assert-Contains -Text $validator -Expected 'install_state' -Message 'Release validator must require install_state evidence.'
    Assert-Contains -Text $validator -Expected 'private_python_path' -Message 'Smoke manifest must record private Python path.'
    Assert-Contains -Text $validator -Expected 'private_python_version' -Message 'Smoke manifest must record private Python version.'
    Assert-Contains -Text $validator -Expected 'rook_import_file' -Message 'Smoke manifest must record rook.__file__.'
    Assert-Contains -Text $validator -Expected 'chirp_import_file' -Message 'Smoke manifest must record chirp.__file__.'
    Assert-Contains -Text $validator -Expected 'pip_check' -Message 'Smoke manifest must record pip check results.'
    Assert-Contains -Text $validator -Expected 'rook_dspy_cache' -Message 'Smoke manifest must record installed Rook DSPy cache mitigation evidence.'
    Assert-Contains -Text $validator -Expected 'chirp_dspy_cache' -Message 'Smoke manifest must record installed Chirp DSPy cache mitigation evidence.'
    Assert-Contains -Text $validator -Expected 'license_provenance' -Message 'Release validator must require runtime and wheel license/provenance evidence.'
    Assert-Contains -Text $validator -Expected 'security_mitigations' -Message 'Release validator must require runtime security mitigation evidence.'
    Assert-Contains -Text $validator -Expected 'diskcache_cve_2025_69872' -Message 'Release validator must require the DiskCache CVE mitigation evidence.'
    Assert-Contains -Text $validator -Expected 'restrict_pickle' -Message 'Release validator must require DSPy restricted pickle evidence.'
    Assert-Contains -Text $validator -Expected 'rook_git_sha' -Message 'Release validator must bind the Python payload to the Rook release git SHA.'
    Assert-Contains -Text $validator -Expected 'rook_source_archive_sha256' -Message 'Release validator must require Rook source archive provenance.'
    Assert-Contains -Text $validator -Expected 'release_version' -Message 'Release validator must bind the Python payload to the release version.'
    Assert-Contains -Text $validator -Expected 'chirp_git_sha' -Message 'Release validator must require Chirp source identity.'
}

function Test-ValidatorWritesExactArtifactManifest {
    Assert-True -Condition (Test-Path $Validator) -Message "Validator script is missing: $Validator"
    $version = Get-RepoReleaseVersion
    $fixture = New-ValidatorFixture -Version $version

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -eq 0) -Message "Validator failed unexpectedly. Output: $($result.Output)"
        Assert-True -Condition (Test-Path $fixture.OutputManifestPath) -Message 'Validator did not write the release manifest.'

        $manifest = Get-Content -LiteralPath $fixture.OutputManifestPath -Raw | ConvertFrom-Json
        Assert-True -Condition ($manifest.git_sha -eq $fixture.GitSha) -Message 'Release manifest git_sha mismatch.'
        Assert-True -Condition ($manifest.installer_sha256 -eq (Get-FileHash -LiteralPath $fixture.InstallerPath -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest installer_sha256 mismatch.'
        Assert-True -Condition ($manifest.occt_source_bundle_sha256 -eq (Get-FileHash -LiteralPath $fixture.OcctBundlePath -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest occt_source_bundle_sha256 mismatch.'
        Assert-True -Condition ($manifest.rook_cad.runtime -eq 'net8.0') -Message 'Release manifest must identify RookCAD as a net8.0 artifact.'
        Assert-True -Condition ($manifest.rook_cad.sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_cad.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_cad sha256 mismatch.'
        Assert-True -Condition ($manifest.rook_bim.runtime -eq 'net48') -Message 'Release manifest must identify RookBIM as a net48 artifact.'
        Assert-True -Condition ($manifest.rook_bim.sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_bim.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_bim sha256 mismatch.'
        Assert-True -Condition ($manifest.rook_bim_net8.runtime -eq 'net8.0') -Message 'Release manifest must identify RookBIM net8.0 artifact.'
        Assert-True -Condition ($manifest.rook_bim_net8.sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_bim_net8.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_bim_net8 sha256 mismatch.'
        Assert-True -Condition (@($manifest.rook_gh2.assemblies).Count -eq 4) -Message 'Release manifest must record all 4 Rook.Gh2 assemblies.'
        foreach ($asm in @($manifest.rook_gh2.assemblies)) {
            Assert-True -Condition ($asm.sha256 -eq (Get-FileHash -LiteralPath $asm.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message "Release manifest rook_gh2 sha256 mismatch for $($asm.name)."
        }
        Assert-True -Condition ($manifest.rook_gh2.deps_sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_gh2.deps_path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_gh2 deps_sha256 mismatch.'
        Assert-True -Condition (@($manifest.rook_gh2.contracts).Count -eq 3) -Message 'Release manifest must record all 3 gh2-contracts.'
        foreach ($contract in @($manifest.rook_gh2.contracts)) {
            Assert-True -Condition ($contract.sha256 -eq (Get-FileHash -LiteralPath $contract.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message "Release manifest contract sha256 mismatch for $($contract.name)."
        }
        Assert-True -Condition ($manifest.rook_ghmedia.sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_ghmedia.path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_ghmedia sha256 mismatch.'
        Assert-True -Condition ($manifest.rook_ghmedia.deps_sha256 -eq (Get-FileHash -LiteralPath $manifest.rook_ghmedia.deps_path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest rook_ghmedia deps_sha256 mismatch.'
        Assert-True -Condition ($manifest.gh2_knowledge.manifest_sha256 -eq (Get-FileHash -LiteralPath $manifest.gh2_knowledge.manifest_path -Algorithm SHA256).Hash.ToUpperInvariant()) -Message 'Release manifest gh2_knowledge manifest_sha256 mismatch.'
        Assert-True -Condition ($manifest.gh2_knowledge.curriculum_unit_count -eq 7) -Message 'Release manifest gh2_knowledge must record 7 curriculum units.'
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorAcceptsInstallerOlderThanInstallerScriptByDefault {
    $fixture = New-ValidatorFixture

    try {
        $installerScript = Get-Item -LiteralPath (Join-Path $RepoRoot 'installer\RookSetup.iss')
        (Get-Item -LiteralPath $fixture.InstallerPath).LastWriteTimeUtc = $installerScript.LastWriteTimeUtc.AddMinutes(-5)

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -eq 0) -Message "Validator treated working-tree mtimes as a portable artifact invariant. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsInstallerOlderThanInstallerScriptWhenRequired {
    $fixture = New-ValidatorFixture

    try {
        $installerScript = Get-Item -LiteralPath (Join-Path $RepoRoot 'installer\RookSetup.iss')
        (Get-Item -LiteralPath $fixture.InstallerPath).LastWriteTimeUtc = $installerScript.LastWriteTimeUtc.AddMinutes(-5)

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1',
            '-RequireInstallerNewerThanScript'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted an installer built before the current installer script.'
        Assert-Contains -Text $result.Output -Expected 'installer (RookSetup.iss) is stale' -Message "Validator stale-installer error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-DocumentedValidatorCommandDefaultsRepoRoot {
    $fixture = New-ValidatorFixture

    try {
        Push-Location $RepoRoot
        try {
            $result = Invoke-Validator -Arguments @(
                '-File', 'scripts\validate-release-artifacts.ps1',
                '-Version', $fixture.Version,
                '-GitSha', $fixture.GitSha,
                '-InstallerPath', $fixture.InstallerPath,
                '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
                '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
                '-SmokeManifestPath', $fixture.SmokeManifestPath,
                '-OutputManifestPath', $fixture.OutputManifestPath,
                '-MinInstallerBytes', '1'
            )
        } finally {
            Pop-Location
        }

        Assert-True -Condition ($result.ExitCode -eq 0) -Message "Documented validator invocation without -RepoRoot failed. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsGitShaThatDoesNotMatchCheckout {
    $bogusSha = '0000000000000000000000000000000000000000'
    $fixture = New-ValidatorFixture -GitSha $bogusSha

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $bogusSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator must reject a release GitSha that does not match the checked-out HEAD.'
        Assert-Contains -Text $result.Output -Expected 'does not match checked-out HEAD' -Message "Validator mismatch error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsFailedSmokeEvidence {
    $fixture = New-ValidatorFixture -PingResult 'FAILED' -NativePort 0 -R8LoadedNativePath 'C:/bogus/RookNative.rhp' -LoadedCompanionPath 'C:/bogus/Rook.rhp'

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator must reject smoke evidence that records a failed ping, invalid port, or implausible loaded paths.'
        Assert-Contains -Text $result.Output -Expected 'ping_result' -Message "Validator smoke error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsMissingPluginManagerEvidence {
    $fixture = New-ValidatorFixture -PluginManagerListed $false

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted smoke evidence without Plugin Manager enumeration.'
        Assert-Contains -Text $result.Output -Expected 'plugin_manager_listed' -Message "Validator Plugin Manager evidence error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsMissingChatServiceEvidence {
    $fixture = New-ValidatorFixture -ChatServiceHealth 'not_connected'

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted smoke evidence without successful chat service health.'
        Assert-Contains -Text $result.Output -Expected 'chat_service_health' -Message "Validator chat service evidence error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsLegacySingleHostSmokeManifest {
    $fixture = New-ValidatorFixture -LegacySingleHost

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator must reject legacy single-host smoke manifests that do not prove Rhino 8, Rhino 9, and Rhino.Inside.Revit were all tested.'
        Assert-Contains -Text $result.Output -Expected 'legacy standalone_rhino format' -Message "Validator host coverage error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsRhino8Net7AndGhMediaOnNet48 {
    $fixtureNet7 = New-ValidatorFixture -R8HostRuntime 'net7.0' -R8CompanionAssemblyLocation 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net7.0/Rook.rhp' -R8CompanionRuntimeChild 'net7.0' -R8TargetFramework '.NETCoreApp,Version=v7.0' -R8ChatServiceManifestPath 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net7.0/RookChatService.json'
    try {
        $r1 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureNet7.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureNet7.GitSha, '-InstallerPath', $fixtureNet7.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureNet7.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureNet7.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureNet7.SmokeManifestPath, '-OutputManifestPath', $fixtureNet7.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r1.ExitCode -ne 0) -Message 'Validator must reject Rhino 8 standalone on net7.0.'
        Assert-Contains -Text $r1.Output -Expected "host_runtime' must be net8.0" -Message "Expected net8.0 rejection. Output: $($r1.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureNet7.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureRevitGhMedia = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureRevitGhMedia.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit | Add-Member -NotePropertyName 'ghmedia_loaded' -NotePropertyValue $true -Force
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureRevitGhMedia.SmokeManifestPath -Encoding UTF8
        $r2 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureRevitGhMedia.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureRevitGhMedia.GitSha, '-InstallerPath', $fixtureRevitGhMedia.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureRevitGhMedia.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureRevitGhMedia.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureRevitGhMedia.SmokeManifestPath, '-OutputManifestPath', $fixtureRevitGhMedia.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r2.ExitCode -ne 0) -Message 'Validator must reject ghmedia_loaded=true paired with net48 on an otherwise valid Revit record.'
        Assert-Contains -Text $r2.Output -Expected 'ghmedia_loaded=true' -Message "Expected ghmedia_loaded+net48 diagnostic. Output: $($r2.Output)"
        Assert-Contains -Text $r2.Output -Expected 'net48' -Message "Expected net48 in diagnostic. Output: $($r2.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureRevitGhMedia.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureRevitStringGhMedia = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureRevitStringGhMedia.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit | Add-Member -NotePropertyName 'ghmedia_loaded' -NotePropertyValue 'true' -Force
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureRevitStringGhMedia.SmokeManifestPath -Encoding UTF8
        $r2s = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureRevitStringGhMedia.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureRevitStringGhMedia.GitSha, '-InstallerPath', $fixtureRevitStringGhMedia.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureRevitStringGhMedia.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureRevitStringGhMedia.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureRevitStringGhMedia.SmokeManifestPath, '-OutputManifestPath', $fixtureRevitStringGhMedia.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r2s.ExitCode -ne 0) -Message 'Validator must reject string "true" for ghmedia_loaded paired with net48 on Revit.'
        Assert-Contains -Text $r2s.Output -Expected 'ghmedia_loaded=true' -Message "Expected ghmedia_loaded+net48 diagnostic. Output: $($r2s.Output)"
        Assert-Contains -Text $r2s.Output -Expected 'net48' -Message "Expected net48 in diagnostic. Output: $($r2s.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureRevitStringGhMedia.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureR8Net48GhMedia = New-ValidatorFixture -R8HostRuntime 'net48' -R8CompanionAssemblyLocation 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net48/Rook.rhp' -R8CompanionRuntimeChild 'net48' -R8TargetFramework '.NETFramework,Version=v4.8' -R8ChatServiceManifestPath 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net48/RookChatService.json' -GhMediaLoaded $true
    try {
        $r3 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureR8Net48GhMedia.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureR8Net48GhMedia.GitSha, '-InstallerPath', $fixtureR8Net48GhMedia.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureR8Net48GhMedia.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureR8Net48GhMedia.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureR8Net48GhMedia.SmokeManifestPath, '-OutputManifestPath', $fixtureR8Net48GhMedia.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r3.ExitCode -ne 0) -Message 'Validator must reject ghmedia_loaded=true paired with net48 on Rhino 8 standalone.'
        Assert-Contains -Text $r3.Output -Expected 'ghmedia_loaded=true' -Message "Expected ghmedia_loaded+net48 diagnostic before runtime check. Output: $($r3.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureR8Net48GhMedia.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStringBooleansMixedRootsAndMissingPid {
    $fixtureStrBool = New-ValidatorFixture -GhMediaLoaded 'true'
    try {
        $r1 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureStrBool.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureStrBool.GitSha, '-InstallerPath', $fixtureStrBool.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureStrBool.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureStrBool.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureStrBool.SmokeManifestPath, '-OutputManifestPath', $fixtureStrBool.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r1.ExitCode -ne 0) -Message 'Validator must reject string "true" for boolean fields.'
        Assert-Contains -Text $r1.Output -Expected 'JSON boolean' -Message "Expected strict boolean error. Output: $($r1.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureStrBool.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureMixedRoot = New-ValidatorFixture -R8ChatServiceManifestPath 'C:/Users/OTHER_USER/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net8.0/RookChatService.json'
    try {
        $r2 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureMixedRoot.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureMixedRoot.GitSha, '-InstallerPath', $fixtureMixedRoot.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureMixedRoot.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureMixedRoot.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureMixedRoot.SmokeManifestPath, '-OutputManifestPath', $fixtureMixedRoot.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r2.ExitCode -ne 0) -Message 'Validator must reject chat_service_manifest_path from a different user root than companion_self_report.assemblyLocation.'
        Assert-Contains -Text $r2.Output -Expected 'chat_service_manifest_path' -Message "Expected mixed-root error. Output: $($r2.Output)"
        Assert-Contains -Text $r2.Output -Expected 'mismatch' -Message "Expected mixed-root mismatch error. Output: $($r2.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureMixedRoot.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureZeroPid = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureZeroPid.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino8_standalone.companion_self_report.processId = 0
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureZeroPid.SmokeManifestPath -Encoding UTF8
        $r3 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureZeroPid.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureZeroPid.GitSha, '-InstallerPath', $fixtureZeroPid.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureZeroPid.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureZeroPid.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureZeroPid.SmokeManifestPath, '-OutputManifestPath', $fixtureZeroPid.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r3.ExitCode -ne 0) -Message 'Validator must reject zero or missing processId.'
        Assert-Contains -Text $r3.Output -Expected 'processId' -Message "Expected processId error. Output: $($r3.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureZeroPid.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureFloatMajor = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureFloatMajor.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino8_standalone.expected_host_major = 8.4
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureFloatMajor.SmokeManifestPath -Encoding UTF8
        $rFloat = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureFloatMajor.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureFloatMajor.GitSha, '-InstallerPath', $fixtureFloatMajor.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureFloatMajor.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureFloatMajor.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureFloatMajor.SmokeManifestPath, '-OutputManifestPath', $fixtureFloatMajor.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rFloat.ExitCode -ne 0) -Message 'Validator must reject fractional expected_host_major (8.4).'
        Assert-Contains -Text $rFloat.Output -Expected 'integer' -Message "Expected integer rejection. Output: $($rFloat.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureFloatMajor.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureSingletonBool = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureSingletonBool.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino8_standalone.ghmedia_loaded = @($true)
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureSingletonBool.SmokeManifestPath -Encoding UTF8
        $rArrBool = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureSingletonBool.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureSingletonBool.GitSha, '-InstallerPath', $fixtureSingletonBool.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureSingletonBool.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureSingletonBool.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureSingletonBool.SmokeManifestPath, '-OutputManifestPath', $fixtureSingletonBool.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rArrBool.ExitCode -ne 0) -Message 'Validator must reject singleton array [true] for boolean fields.'
        Assert-Contains -Text $rArrBool.Output -Expected 'JSON boolean' -Message "Expected strict boolean error for array. Output: $($rArrBool.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureSingletonBool.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsGh2AndRookBimSmokeMismatches {
    $fixtureDocMismatch = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureDocMismatch.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino9_standalone.gh2_snapshot.docIdentity = 'different-doc'
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureDocMismatch.SmokeManifestPath -Encoding UTF8
        $r1 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureDocMismatch.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureDocMismatch.GitSha, '-InstallerPath', $fixtureDocMismatch.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureDocMismatch.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureDocMismatch.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureDocMismatch.SmokeManifestPath, '-OutputManifestPath', $fixtureDocMismatch.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r1.ExitCode -ne 0) -Message 'Validator must reject mismatched docIdentity between gh2_document and gh2_snapshot.'
        Assert-Contains -Text $r1.Output -Expected 'docIdentity' -Message "Expected docIdentity mismatch error. Output: $($r1.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureDocMismatch.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureBimPid = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureBimPid.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit.rookbim_assembly.processId = 999999
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureBimPid.SmokeManifestPath -Encoding UTF8
        $r2 = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureBimPid.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureBimPid.GitSha, '-InstallerPath', $fixtureBimPid.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureBimPid.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureBimPid.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureBimPid.SmokeManifestPath, '-OutputManifestPath', $fixtureBimPid.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($r2.ExitCode -ne 0) -Message 'Validator must reject rookbim_assembly processId mismatch.'
        Assert-Contains -Text $r2.Output -Expected 'rookbim_assembly.processId' -Message "Expected rookbim_assembly processId error. Output: $($r2.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureBimPid.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Missing & stale ghmedia_component (on Rhino 8)
    $fixtureMissingGhMediaComp = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureMissingGhMediaComp.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino8_standalone.PSObject.Properties.Remove('ghmedia_component')
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureMissingGhMediaComp.SmokeManifestPath -Encoding UTF8
        $rGmMiss = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureMissingGhMediaComp.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureMissingGhMediaComp.GitSha, '-InstallerPath', $fixtureMissingGhMediaComp.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureMissingGhMediaComp.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureMissingGhMediaComp.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureMissingGhMediaComp.SmokeManifestPath, '-OutputManifestPath', $fixtureMissingGhMediaComp.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rGmMiss.ExitCode -ne 0) -Message 'Validator must reject missing ghmedia_component.'
        Assert-Contains -Text $rGmMiss.Output -Expected 'ghmedia_component' -Message "Expected missing ghmedia_component error. Output: $($rGmMiss.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureMissingGhMediaComp.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureStaleGhMediaComp = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureStaleGhMediaComp.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino8_standalone.ghmedia_component.capturedUtc = '2026-05-26T17:58:00.0000000Z'
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureStaleGhMediaComp.SmokeManifestPath -Encoding UTF8
        $rGmStale = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureStaleGhMediaComp.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureStaleGhMediaComp.GitSha, '-InstallerPath', $fixtureStaleGhMediaComp.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureStaleGhMediaComp.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureStaleGhMediaComp.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureStaleGhMediaComp.SmokeManifestPath, '-OutputManifestPath', $fixtureStaleGhMediaComp.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rGmStale.ExitCode -ne 0) -Message 'Validator must reject stale ghmedia_component.capturedUtc.'
        Assert-Contains -Text $rGmStale.Output -Expected 'ghmedia_component.capturedUtc' -Message "Expected stale ghmedia_component.capturedUtc error. Output: $($rGmStale.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureStaleGhMediaComp.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Wrong Rhino 9 version path (1.0.0) & missing gh2_document
    $fixtureWrongR9Ver = New-ValidatorFixture -R9LoadedNativePath 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/1.0.0/RookNative.rhp'
    try {
        $rR9Ver = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureWrongR9Ver.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureWrongR9Ver.GitSha, '-InstallerPath', $fixtureWrongR9Ver.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureWrongR9Ver.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureWrongR9Ver.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureWrongR9Ver.SmokeManifestPath, '-OutputManifestPath', $fixtureWrongR9Ver.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rR9Ver.ExitCode -ne 0) -Message 'Validator must reject wrong Rhino 9 version path (1.0.0).'
        Assert-Contains -Text $rR9Ver.Output -Expected 'loaded_native_path' -Message "Expected Rhino 9 loaded_native_path error. Output: $($rR9Ver.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureWrongR9Ver.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureMissingGh2Doc = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureMissingGh2Doc.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino9_standalone.PSObject.Properties.Remove('gh2_document')
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureMissingGh2Doc.SmokeManifestPath -Encoding UTF8
        $rGh2Doc = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureMissingGh2Doc.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureMissingGh2Doc.GitSha, '-InstallerPath', $fixtureMissingGh2Doc.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureMissingGh2Doc.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureMissingGh2Doc.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureMissingGh2Doc.SmokeManifestPath, '-OutputManifestPath', $fixtureMissingGh2Doc.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rGh2Doc.ExitCode -ne 0) -Message 'Validator must reject missing gh2_document on Rhino 9 standalone.'
        Assert-Contains -Text $rGh2Doc.Output -Expected 'gh2_document' -Message "Expected missing gh2_document error. Output: $($rGh2Doc.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureMissingGh2Doc.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Wrong rookbim_assembly path, version, and stale timestamp
    $fixtureBimPath = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureBimPath.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit.rookbim_assembly.assemblyLocation = 'C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/8.0/Plug-ins/RookNative/net8.0/RookBim.dll'
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureBimPath.SmokeManifestPath -Encoding UTF8
        $rBimPath = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureBimPath.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureBimPath.GitSha, '-InstallerPath', $fixtureBimPath.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureBimPath.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureBimPath.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureBimPath.SmokeManifestPath, '-OutputManifestPath', $fixtureBimPath.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rBimPath.ExitCode -ne 0) -Message 'Validator must reject wrong rookbim_assembly.assemblyLocation.'
        Assert-Contains -Text $rBimPath.Output -Expected 'rookbim_assembly.assemblyLocation' -Message "Expected rookbim_assembly.assemblyLocation error. Output: $($rBimPath.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureBimPath.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureBimVer = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureBimVer.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit.rookbim_assembly.assemblyVersion = '0.0.0.0'
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureBimVer.SmokeManifestPath -Encoding UTF8
        $rBimVer = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureBimVer.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureBimVer.GitSha, '-InstallerPath', $fixtureBimVer.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureBimVer.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureBimVer.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureBimVer.SmokeManifestPath, '-OutputManifestPath', $fixtureBimVer.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rBimVer.ExitCode -ne 0) -Message 'Validator must reject wrong rookbim_assembly.assemblyVersion.'
        Assert-Contains -Text $rBimVer.Output -Expected 'rookbim_assembly.assemblyVersion' -Message "Expected rookbim_assembly.assemblyVersion error. Output: $($rBimVer.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureBimVer.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureBimTs = New-ValidatorFixture
    try {
        $smoke = Get-Content -LiteralPath $fixtureBimTs.SmokeManifestPath -Raw | ConvertFrom-Json
        $smoke.hosts.rhino_inside_revit.rookbim_assembly.PSObject.Properties.Remove('capturedUtc')
        $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixtureBimTs.SmokeManifestPath -Encoding UTF8
        $rBimTs = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureBimTs.Version, '-RepoRoot', $RepoRoot,
            '-GitSha', $fixtureBimTs.GitSha, '-InstallerPath', $fixtureBimTs.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureBimTs.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureBimTs.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureBimTs.SmokeManifestPath, '-OutputManifestPath', $fixtureBimTs.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rBimTs.ExitCode -ne 0) -Message 'Validator must reject missing rookbim_assembly.capturedUtc.'
        Assert-Contains -Text $rBimTs.Output -Expected 'capturedUtc' -Message "Expected missing rookbim_assembly.capturedUtc error. Output: $($rBimTs.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureBimTs.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Additional locked host-smoke single-field negative mutations
    foreach ($mutation in @(
        @{
            Name = 'gh2_document.processId mismatch'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.gh2_document.processId = 999999 }
            Expected = 'gh2_document.processId'
        },
        @{
            Name = 'gh2_document.capturedUtc stale'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.gh2_document.capturedUtc = '2026-05-26T17:58:00.0000000Z' }
            Expected = 'gh2_document.capturedUtc'
        },
        @{
            Name = 'missing gh2_snapshot'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.PSObject.Properties.Remove('gh2_snapshot') }
            Expected = 'gh2_snapshot'
        },
        @{
            Name = 'gh2_snapshot.processId mismatch'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.gh2_snapshot.processId = 999999 }
            Expected = 'gh2_snapshot.processId'
        },
        @{
            Name = 'gh2_snapshot.capturedUtc stale'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.gh2_snapshot.capturedUtc = '2026-05-26T17:58:00.0000000Z' }
            Expected = 'gh2_snapshot.capturedUtc'
        },
        @{
            Name = 'gh2_bridge_ready false'
            Mutate = { param($smoke) $smoke.hosts.rhino9_standalone.gh2_bridge_ready = $false }
            Expected = 'gh2_bridge_ready'
        },
        @{
            Name = 'rookbim_loaded false'
            Mutate = { param($smoke) $smoke.hosts.rhino_inside_revit.rookbim_loaded = $false }
            Expected = 'rookbim_loaded'
        },
        @{
            Name = 'empty array docIdentity on document and snapshot'
            Mutate = {
                param($smoke)
                $smoke.hosts.rhino9_standalone.gh2_document.docIdentity = @()
                $smoke.hosts.rhino9_standalone.gh2_snapshot.docIdentity = @()
            }
            Expected = 'docIdentity'
        },
        @{
            Name = 'single-element array docIdentity on document vs string snapshot'
            Mutate = {
                param($smoke)
                $smoke.hosts.rhino9_standalone.gh2_document.docIdentity = @('doc-001')
                $smoke.hosts.rhino9_standalone.gh2_snapshot.docIdentity = 'doc-001'
            }
            Expected = 'docIdentity'
        }
    )) {
        $fix = New-ValidatorFixture
        try {
            $smoke = Get-Content -LiteralPath $fix.SmokeManifestPath -Raw | ConvertFrom-Json
            & $mutation.Mutate $smoke
            $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fix.SmokeManifestPath -Encoding UTF8
            $res = Invoke-Validator -Arguments @(
                '-File', $Validator, '-Version', $fix.Version, '-RepoRoot', $RepoRoot,
                '-GitSha', $fix.GitSha, '-InstallerPath', $fix.InstallerPath,
                '-FfmpegSourceBundleManifestPath', $fix.SourceBundleManifestPath,
                '-OcctSourceBundleManifestPath', $fix.OcctSourceBundleManifestPath,
                '-SmokeManifestPath', $fix.SmokeManifestPath, '-OutputManifestPath', $fix.OutputManifestPath,
                '-MinInstallerBytes', '1'
            )
            Assert-True -Condition ($res.ExitCode -ne 0) -Message "Validator must reject $($mutation.Name)."
            Assert-Contains -Text $res.Output -Expected $mutation.Expected -Message "Expected $($mutation.Expected) diagnostic for $($mutation.Name). Output: $($res.Output)"
        } finally {
            Remove-Item -LiteralPath $fix.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function New-IsolatedBuiltRepoClone {
    param([string]$TempRoot)
    $cloneDir = Join-Path $TempRoot 'repo-copy'
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $null = & git clone --shared --no-checkout $RepoRoot $cloneDir 2>&1
        Assert-True -Condition ($LASTEXITCODE -eq 0) -Message 'git clone --shared failed for isolated repo test'
        $null = & git -C $cloneDir checkout HEAD 2>&1
        Assert-True -Condition ($LASTEXITCODE -eq 0) -Message 'git checkout failed for isolated repo test'
    } finally {
        $ErrorActionPreference = $prevPref
    }
    foreach ($relDir in @(
        'src\RookNative\bin\Release\x64',
        'src\Rook\bin\Release',
        'src\Rook.Gh2\bin\Release\net8.0-windows',
        'src\Rook.GhMedia\bin\Release\net8.0-windows',
        'src\Rook.Vision.Qualification\bin\Release\net48'
    )) {
        $dst = Join-Path $cloneDir $relDir
        New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $RepoRoot $relDir) -Destination $dst -Recurse -Force
    }
    return $cloneDir
}

function Test-ValidatorAcceptsOlderPreserveNewestContractsAndRejectsAlteredContracts {
    $generatedOutputs = @(
        'src\RookNative\bin\Release\x64\RookNative.rhp',
        'src\Rook\bin\Release\net8.0\Rook.rhp',
        'src\Rook\bin\Release\net7.0\Rook.rhp',
        'src\Rook\bin\Release\net48\Rook.rhp',
        'src\Rook\bin\Release\net8.0\RookCad.dll',
        'src\Rook\bin\Release\net8.0\RookBim.dll',
        'src\Rook\bin\Release\net48\RookBim.dll',
        'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.dll',
        'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.deps.json',
        'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.Reader.dll',
        'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.Support.dll',
        'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.GraphRoots.dll',
        'src\Rook.GhMedia\bin\Release\net8.0-windows\Rook.GhMedia.gha',
        'src\Rook.GhMedia\bin\Release\net8.0-windows\Rook.GhMedia.deps.json'
    )

    # 1. Explicit backdated PreserveNewest contracts/knowledge (2020) + fresh binaries (2026-12-12) + BuildStartedAt (2026-12-11)
    $fixtureOldContracts = New-ValidatorFixture
    try {
        $cloneOld = New-IsolatedBuiltRepoClone -TempRoot $fixtureOldContracts.TempRoot
        $oldUtc = [datetime]::SpecifyKind([datetime]'2020-01-01T00:00:00Z', [System.DateTimeKind]::Utc)
        $freshUtc = [datetime]::SpecifyKind([datetime]'2026-12-12T00:00:00Z', [System.DateTimeKind]::Utc)
        foreach ($rel in $generatedOutputs) {
            (Get-Item -LiteralPath (Join-Path $cloneOld $rel)).LastWriteTimeUtc = $freshUtc
        }
        foreach ($contractName in @('examined-types-table.json', 'limits.json', 'refusal-codes.json')) {
            (Get-Item -LiteralPath (Join-Path $cloneOld "src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\$contractName")).LastWriteTimeUtc = $oldUtc
        }
        (Get-Item -LiteralPath (Join-Path $cloneOld 'knowledge\gh2\manifest.json')).LastWriteTimeUtc = $oldUtc

        $rOk = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureOldContracts.Version, '-RepoRoot', $cloneOld,
            '-GitSha', $fixtureOldContracts.GitSha, '-InstallerPath', $fixtureOldContracts.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureOldContracts.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureOldContracts.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureOldContracts.SmokeManifestPath, '-OutputManifestPath', $fixtureOldContracts.OutputManifestPath,
            '-MinInstallerBytes', '1', '-BuildStartedAt', '2026-12-11T00:00:00Z'
        )
        Assert-True -Condition ($rOk.ExitCode -eq 0) -Message "Validator must pass -BuildStartedAt with explicitly backdated contracts/knowledge. Output: $($rOk.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureOldContracts.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 2. Isolated repo copy with an altered newer gh2-contracts\limits.json
    $fixtureAltered = New-ValidatorFixture
    try {
        $cloneDir = New-IsolatedBuiltRepoClone -TempRoot $fixtureAltered.TempRoot
        $alteredContract = Join-Path $cloneDir 'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\limits.json'
        Set-Content -LiteralPath $alteredContract -Value '{"tampered":true}' -Encoding UTF8
        $rBad = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureAltered.Version, '-RepoRoot', $cloneDir,
            '-GitSha', $fixtureAltered.GitSha, '-InstallerPath', $fixtureAltered.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureAltered.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureAltered.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureAltered.SmokeManifestPath, '-OutputManifestPath', $fixtureAltered.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rBad.ExitCode -ne 0) -Message 'Validator must reject altered gh2-contracts\limits.json even when newer.'
        Assert-Contains -Text $rBad.Output -Expected 'SHA-256 mismatch' -Message "Expected contract SHA-256 mismatch error. Output: $($rBad.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureAltered.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 3. Blank/whitespace gh2-contracts\limits.json rejected (must alter source too so SHA check does not mask JSON parse check, or blank built copy if unbacked - adjust both so blank JSON gate runs)
    $fixtureBlank = New-ValidatorFixture
    try {
        $cloneBlank = New-IsolatedBuiltRepoClone -TempRoot $fixtureBlank.TempRoot
        Set-Content -LiteralPath (Join-Path $cloneBlank 'gh2\contracts\limits.json') -Value '   ' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $cloneBlank 'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\limits.json') -Value '   ' -Encoding UTF8
        $rBlank = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureBlank.Version, '-RepoRoot', $cloneBlank,
            '-GitSha', $fixtureBlank.GitSha, '-InstallerPath', $fixtureBlank.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureBlank.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureBlank.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureBlank.SmokeManifestPath, '-OutputManifestPath', $fixtureBlank.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rBlank.ExitCode -ne 0) -Message 'Validator must reject blank/whitespace gh2-contracts\limits.json.'
        Assert-Contains -Text $rBlank.Output -Expected 'empty, null, or non-object JSON' -Message "Expected empty/null/non-object JSON error. Output: $($rBlank.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureBlank.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 3b. Scalar JSON root (`false`) in gh2-contracts\limits.json rejected even when source & built match
    $fixtureScalar = New-ValidatorFixture
    try {
        $cloneScalar = New-IsolatedBuiltRepoClone -TempRoot $fixtureScalar.TempRoot
        Set-Content -LiteralPath (Join-Path $cloneScalar 'gh2\contracts\limits.json') -Value 'false' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $cloneScalar 'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\limits.json') -Value 'false' -Encoding UTF8
        $rScalar = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureScalar.Version, '-RepoRoot', $cloneScalar,
            '-GitSha', $fixtureScalar.GitSha, '-InstallerPath', $fixtureScalar.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureScalar.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureScalar.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureScalar.SmokeManifestPath, '-OutputManifestPath', $fixtureScalar.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rScalar.ExitCode -ne 0) -Message 'Validator must reject scalar JSON root (false) in gh2-contracts\limits.json.'
        Assert-Contains -Text $rScalar.Output -Expected 'non-object JSON' -Message "Expected non-object JSON error. Output: $($rScalar.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureScalar.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 4. Duplicate & path-escaped curriculumUnits in knowledge\gh2\manifest.json rejected starting from real units
    $fixtureDup = New-ValidatorFixture
    try {
        $cloneDup = New-IsolatedBuiltRepoClone -TempRoot $fixtureDup.TempRoot
        $manifestPath = Join-Path $cloneDup 'knowledge\gh2\manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $realUnits = @($manifest.curriculumUnits)
        $dupUnits = @($realUnits)
        $dupUnits[1] = $realUnits[0]
        $manifest.curriculumUnits = $dupUnits
        $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        $rDup = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureDup.Version, '-RepoRoot', $cloneDup,
            '-GitSha', $fixtureDup.GitSha, '-InstallerPath', $fixtureDup.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureDup.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureDup.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureDup.SmokeManifestPath, '-OutputManifestPath', $fixtureDup.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rDup.ExitCode -ne 0) -Message 'Validator must reject duplicate curriculumUnits.'
        Assert-Contains -Text $rDup.Output -Expected 'duplicate curriculum unit' -Message "Expected duplicate curriculum unit error. Output: $($rDup.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureDup.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $fixtureTrav = New-ValidatorFixture
    try {
        $cloneTrav = New-IsolatedBuiltRepoClone -TempRoot $fixtureTrav.TempRoot
        $manifestPath = Join-Path $cloneTrav 'knowledge\gh2\manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $realUnits = @($manifest.curriculumUnits)
        $travUnits = @($realUnits)
        $travUnits[0] = '../' + $realUnits[0]
        $manifest.curriculumUnits = $travUnits
        $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        $rTrav = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixtureTrav.Version, '-RepoRoot', $cloneTrav,
            '-GitSha', $fixtureTrav.GitSha, '-InstallerPath', $fixtureTrav.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixtureTrav.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixtureTrav.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixtureTrav.SmokeManifestPath, '-OutputManifestPath', $fixtureTrav.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($rTrav.ExitCode -ne 0) -Message 'Validator must reject path-escaped curriculumUnits.'
        Assert-Contains -Text $rTrav.Output -Expected 'must be a direct .ghz filename' -Message "Expected direct .ghz filename error. Output: $($rTrav.Output)"
    } finally {
        Remove-Item -LiteralPath $fixtureTrav.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsInstallerOlderThanRookSetupCodeInc {
    $fixture = New-ValidatorFixture
    try {
        $cloneInc = New-IsolatedBuiltRepoClone -TempRoot $fixture.TempRoot
        $issUtc = [datetime]::SpecifyKind([datetime]'2026-01-01T00:00:00Z', [System.DateTimeKind]::Utc)
        $instUtc = [datetime]::SpecifyKind([datetime]'2026-06-01T00:00:00Z', [System.DateTimeKind]::Utc)
        $incUtc = [datetime]::SpecifyKind([datetime]'2026-12-01T00:00:00Z', [System.DateTimeKind]::Utc)
        (Get-Item -LiteralPath (Join-Path $cloneInc 'installer\RookSetup.iss')).LastWriteTimeUtc = $issUtc
        (Get-Item -LiteralPath $fixture.InstallerPath).LastWriteTimeUtc = $instUtc
        (Get-Item -LiteralPath (Join-Path $cloneInc 'installer\RookSetupCode.inc')).LastWriteTimeUtc = $incUtc
        $r = Invoke-Validator -Arguments @(
            '-File', $Validator, '-Version', $fixture.Version, '-RepoRoot', $cloneInc,
            '-GitSha', $fixture.GitSha, '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath, '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1', '-RequireInstallerNewerThanScript'
        )
        Assert-True -Condition ($r.ExitCode -ne 0) -Message 'Validator accepted installer older than RookSetupCode.inc.'
        Assert-Contains -Text $r.Output -Expected 'installer (RookSetupCode.inc)' -Message "Expected RookSetupCode.inc label in error. Output: $($r.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorUsesCompanionSelfReportAsAuthoritativePath {
    $fixture = New-ValidatorFixture -LoadedCompanionPath 'C:/bogus/from-module-enumeration/Rook.rhp'

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -eq 0) -Message "Validator must accept companion self-report even when loaded_companion_path is unusable module evidence. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsIncompleteCompanionSelfReport {
    $fixture = New-ValidatorFixture -CompanionStartupComplete $false

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted companion self-report without startup completion.'
        Assert-Contains -Text $result.Output -Expected 'companion_self_report.startupComplete' -Message "Validator companion self-report error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStaleCompanionSelfReport {
    $fixture = New-ValidatorFixture `
        -SmokeStartedUtc '2026-05-26T18:00:00.0000000Z' `
        -CompanionStatusUpdatedUtc '2026-05-26T17:59:59.0000000Z'

    try {
        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted a stale companion self-report.'
        Assert-Contains -Text $result.Output -Expected 'companion_self_report.statusUpdatedUtc' -Message "Validator stale self-report error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStaleInstallStateHashes {
    $fixture = New-ValidatorFixture

    try {
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.rook.lockfile_sha256 = '0000000000000000000000000000000000000000000000000000000000000000'
        $installState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted stale Rook install-state lockfile hash.'
        Assert-Contains -Text $result.Output -Expected 'install_state.rook.lockfile_sha256' -Message "Validator install-state hash error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStaleInstallStateLockfilePath {
    $fixture = New-ValidatorFixture

    try {
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.chirp.lockfile_path = (Join-Path $fixture.TempRoot 'missing-chirp-lock.txt')
        $installState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted missing Chirp install-state lockfile path.'
        Assert-Contains -Text $result.Output -Expected 'install_state.chirp.lockfile_path' -Message "Validator install-state lockfile path error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStaleInstallStatePythonPath {
    $fixture = New-ValidatorFixture

    try {
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.rook.python_path = 'C:/Users/test/AppData/Local/Rook/old-venv/Scripts/python.exe'
        $installState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted stale Rook install-state python path.'
        Assert-Contains -Text $result.Output -Expected 'install_state.rook.python_path' -Message "Validator install-state python path error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStaleInstallStateRuntimePythonIdentity {
    $fixture = New-ValidatorFixture

    try {
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.chirp.python_identity_hash = '0000000000000000000000000000000000000000000000000000000000000000'
        $installState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted stale Chirp install-state Python identity hash.'
        Assert-Contains -Text $result.Output -Expected 'install_state.chirp.python_identity_hash' -Message "Validator install-state Python identity error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsSuffixOnlyDspyCachePaths {
    $fixture = New-ValidatorFixture

    try {
        $smokeManifest = Get-Content -LiteralPath $fixture.SmokeManifestPath -Raw | ConvertFrom-Json
        $smokeManifest.rook_dspy_cache.disk_cache_dir = 'D:/shadow/Rook/data/dspy-cache'
        $smokeManifest.chirp_dspy_cache.disk_cache_dir = 'D:/shadow/Rook/app/chirp/data/dspy-cache'
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted suffix-only DSPy cache paths outside the installed Rook root.'
        Assert-Contains -Text $result.Output -Expected 'rook_dspy_cache.disk_cache_dir' -Message "Validator DSPy cache path error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsBaseRuntimeChatServicePython {
    $fixture = New-ValidatorFixture

    try {
        $smokeManifest = Get-Content -LiteralPath $fixture.SmokeManifestPath -Raw | ConvertFrom-Json
        $smokeManifest.config_identity.chat_service_python_path = $smokeManifest.private_python_path
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted a chat service path pointing at the base private CPython runtime.'
        Assert-Contains -Text $result.Output -Expected 'chat_service_python_path' -Message "Validator chat service Python path error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsSuffixOnlyImportOrigins {
    $fixture = New-ValidatorFixture

    try {
        $smokeManifest = Get-Content -LiteralPath $fixture.SmokeManifestPath -Raw | ConvertFrom-Json
        $smokeManifest.rook_import_file = 'D:/shadow/Rook/venv/Lib/site-packages/rook/__init__.py'
        $smokeManifest.chirp_import_file = 'D:/shadow/Rook/app/chirp/.venv/Lib/site-packages/chirp/__init__.py'
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted import origins from a shadow Rook root.'
        Assert-Contains -Text $result.Output -Expected 'rook_import_file' -Message "Validator import origin error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsStalePythonRuntimeRookGitSha {
    $fixture = New-ValidatorFixture

    try {
        $pythonRuntimeManifestPath = Join-Path $fixture.TempRoot 'python-runtime-manifest.json'
        $runtimeManifest = Get-Content -LiteralPath $pythonRuntimeManifestPath -Raw | ConvertFrom-Json
        $runtimeManifest.rook_git_sha = '0000000000000000000000000000000000000000'
        $runtimeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $pythonRuntimeManifestPath -Encoding UTF8
        $runtimeManifestSha = (Get-FileHash -LiteralPath $pythonRuntimeManifestPath -Algorithm SHA256).Hash.ToUpperInvariant()
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.python.identity_hash = $runtimeManifestSha
        $installState.python.runtime_manifest_sha256 = $runtimeManifestSha
        $installState.rook.python_identity_hash = $runtimeManifestSha
        $installState.chirp.python_identity_hash = $runtimeManifestSha
        $installState | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted a Python runtime manifest built from a stale Rook git SHA.'
        Assert-Contains -Text $result.Output -Expected 'rook_git_sha' -Message "Validator Rook git SHA error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsPythonRuntimeReleaseVersionMismatch {
    $fixture = New-ValidatorFixture

    try {
        $pythonRuntimeManifestPath = Join-Path $fixture.TempRoot 'python-runtime-manifest.json'
        $runtimeManifest = Get-Content -LiteralPath $pythonRuntimeManifestPath -Raw | ConvertFrom-Json
        $runtimeManifest.release_version = '0.0.0'
        $runtimeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $pythonRuntimeManifestPath -Encoding UTF8
        $runtimeManifestSha = (Get-FileHash -LiteralPath $pythonRuntimeManifestPath -Algorithm SHA256).Hash.ToUpperInvariant()
        $installStatePath = Join-Path $fixture.TempRoot 'install-state.json'
        $installState = Get-Content -LiteralPath $installStatePath -Raw | ConvertFrom-Json
        $installState.python.identity_hash = $runtimeManifestSha
        $installState.python.runtime_manifest_sha256 = $runtimeManifestSha
        $installState.rook.python_identity_hash = $runtimeManifestSha
        $installState.chirp.python_identity_hash = $runtimeManifestSha
        $installState | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $installStatePath -Encoding UTF8

        $result = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )

        Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator accepted a Python runtime manifest built for a different release version.'
        Assert-Contains -Text $result.Output -Expected 'release_version' -Message "Validator release version error was not specific. Output: $($result.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-ValidatorWithOcctDamage {
    param([string]$Damage)
    $fixture = New-ValidatorFixture
    try {
        if ($Damage -eq 'bundle-bytes') {
            Add-Content -LiteralPath $fixture.OcctBundlePath -Value 'tampered' -Encoding ASCII
        } else {
            $manifest = Get-Content -LiteralPath $fixture.OcctSourceBundleManifestPath -Raw | ConvertFrom-Json
            $manifest.source_commit = '0000000000000000000000000000000000000000'
            $manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $fixture.OcctSourceBundleManifestPath -Encoding UTF8
        }
        return Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-ValidatorRejectsChangedOcctSourceBundle {
    $result = Invoke-ValidatorWithOcctDamage -Damage 'bundle-bytes'
    Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator must reject an OCCT source bundle whose bytes differ from its manifest.'
    Assert-Contains -Text $result.Output -Expected 'OCCT source bundle checksum mismatch' -Message "OCCT checksum error was not specific. Output: $($result.Output)"
}

function Test-ValidatorRejectsOcctSourceBundleForAnotherCommit {
    $result = Invoke-ValidatorWithOcctDamage -Damage 'commit'
    Assert-True -Condition ($result.ExitCode -ne 0) -Message 'Validator must reject an OCCT source bundle bound to a different commit.'
    Assert-Contains -Text $result.Output -Expected 'does not match the provenance commit' -Message "OCCT commit error was not specific. Output: $($result.Output)"
}

function Test-ReleaseValidatesCatalogSemanticsAndHashParity {
    $text = Get-Content -LiteralPath $Validator -Raw
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$errors)
    $function = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-PackagedVisionCatalogs' }, $true)
    Assert-True ($null -ne $function) 'Release validation must require semantic catalog admission and source hash parity.'
    . (Join-Path $RepoRoot 'scripts/deploy-vision-model-catalog.ps1')
    Invoke-Expression $function.Extent.Text
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('rook-package-catalog-test-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temp | Out-Null
    try {
        $source = Join-Path $temp 'source'
        $package = Join-Path $temp 'package'
        New-Item -ItemType Directory -Path $source | Out-Null
        '{"schema_version":1,"definitions":[]}' | Set-Content (Join-Path $source 'catalog.json') -Encoding ASCII
        foreach ($runtime in @('net48','net7.0','net8.0')) {
            Copy-VisionCatalogJson $source (Join-Path $package "$runtime/vision-models/fal") $temp
        }
        $valid = { param($root,$validator) if (-not (Test-Path (Join-Path $root 'catalog.json'))) { throw 'Missing manifest' } }
        if ($QualificationPath) { $valid = { param($root,$validator) Invoke-VisionCatalogValidation $root $validator } }
        $qualification = if ($QualificationPath) { (Resolve-Path -LiteralPath $QualificationPath).ProviderPath } else { 'injected' }
        $result = @(Test-PackagedVisionCatalogs $source $package $qualification -ValidateCatalog $valid)
        Assert-True ($result.Count -eq 3 -and $result[0].files.Count -eq 1 -and $result[0].files[0].sha256.Length -eq 64) 'Release manifest must record all three validated catalogs and JSON hashes, including empty catalogs.'
        '{ "schema_version": 1, "definitions": [] }' | Set-Content (Join-Path $package 'net7.0/vision-models/fal/catalog.json') -Encoding ASCII
        $rejected = $false
        try { Test-PackagedVisionCatalogs $source $package $qualification -ValidateCatalog $valid | Out-Null } catch { $rejected = $_.Exception.Message -like '*hash parity*' }
        Assert-True $rejected 'Packaged JSON drift must fail validation.'
        $rejected = $false
        try { Test-PackagedVisionCatalogs $source $package 'injected' -ValidateCatalog { throw 'semantic invalid' } | Out-Null } catch { $rejected = $_.Exception.Message -like '*semantic invalid*' }
        Assert-True $rejected 'Semantic validation must fail the package before acceptance.'
        if ($QualificationPath) {
            '{"schema_version":1,"definitions":["missing.json"]}' | Set-Content (Join-Path $source 'catalog.json') -Encoding ASCII
            $rejected = $false
            try { Test-PackagedVisionCatalogs $source $package $qualification -ValidateCatalog $valid | Out-Null } catch { $rejected = $true }
            Assert-True $rejected 'Production compiler must reject missing references before package acceptance.'
        }
    } finally { Remove-VisionSafeDirectory $temp ([IO.Path]::GetTempPath()) }
}
Test-ReleaseValidatesCatalogSemanticsAndHashParity
if ($CatalogOnly) { Write-Host 'Release catalog tests passed (temporary package roots only).'; return }
Test-ReleaseValidatorRequiresPythonRuntimeEvidence
Test-ValidatorWritesExactArtifactManifest
Test-ValidatorAcceptsInstallerOlderThanInstallerScriptByDefault
Test-ValidatorRejectsInstallerOlderThanInstallerScriptWhenRequired
Test-DocumentedValidatorCommandDefaultsRepoRoot
Test-ValidatorRejectsGitShaThatDoesNotMatchCheckout
Test-ValidatorRejectsFailedSmokeEvidence
Test-ValidatorRejectsMissingPluginManagerEvidence
Test-ValidatorRejectsMissingChatServiceEvidence
Test-ValidatorRejectsLegacySingleHostSmokeManifest
Test-ValidatorRejectsRhino8Net7AndGhMediaOnNet48
Test-ValidatorRejectsStringBooleansMixedRootsAndMissingPid
Test-ValidatorRejectsGh2AndRookBimSmokeMismatches
Test-ValidatorAcceptsOlderPreserveNewestContractsAndRejectsAlteredContracts
Test-ValidatorRejectsInstallerOlderThanRookSetupCodeInc
Test-ValidatorUsesCompanionSelfReportAsAuthoritativePath
Test-ValidatorRejectsIncompleteCompanionSelfReport
Test-ValidatorRejectsStaleCompanionSelfReport
Test-ValidatorRejectsStaleInstallStateHashes
Test-ValidatorRejectsStaleInstallStateLockfilePath
Test-ValidatorRejectsStaleInstallStatePythonPath
Test-ValidatorRejectsStaleInstallStateRuntimePythonIdentity
Test-ValidatorRejectsSuffixOnlyDspyCachePaths
Test-ValidatorRejectsBaseRuntimeChatServicePython
Test-ValidatorRejectsSuffixOnlyImportOrigins
Test-ValidatorRejectsStalePythonRuntimeRookGitSha
Test-ValidatorRejectsPythonRuntimeReleaseVersionMismatch
Test-ValidatorRejectsChangedOcctSourceBundle
Test-ValidatorRejectsOcctSourceBundleForAnotherCommit

function Test-ValidatorAcceptsOptionalRhinoInsideRevitNet8ForNet8AndNet10 {
    foreach ($tfm in @('.NETCoreApp,Version=v8.0', '.NETCoreApp,Version=v10.0')) {
        $fixture = New-ValidatorFixture
        try {
            $expectedFileVersion = "$($fixture.Version).0"
            $smoke = Get-Content -LiteralPath $fixture.SmokeManifestPath -Raw | ConvertFrom-Json
            $smoke.hosts | Add-Member -NotePropertyName rhino_inside_revit_net8 -NotePropertyValue ([ordered]@{
                rhino_version = '9.1.26315.10001'
                revit_version = '2026.5'
                rhino_inside_version = '1.36.9838'
                host_runtime = 'net8.0'
                native_port = 9879
                ping_result = 'pong'
                plugin_manager_listed = $true
                chat_service_manifest_path = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$($fixture.Version)/net8.0/RookChatService.json"
                chat_service_health = 'ok'
                loaded_native_path = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$($fixture.Version)/RookNative.rhp"
                loaded_companion_path = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$($fixture.Version)/net8.0/Rook.rhp"
                rookbim_loaded = $true
                rookbim_assembly = [ordered]@{
                    processId = 3333
                    assemblyLocation = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$($fixture.Version)/net8.0/RookBim.dll"
                    assemblyVersion = $expectedFileVersion
                    capturedUtc = '2026-05-26T18:00:06.0000000Z'
                }
                companion_self_report = [ordered]@{
                    processId = 3333
                    processName = 'Revit'
                    rhinoInside = $true
                    assemblyLocation = "C:/Users/test/AppData/Roaming/McNeel/Rhinoceros/packages/9.0/Rook/$($fixture.Version)/net8.0/Rook.rhp"
                    runtimeChild = 'net8.0'
                    targetFramework = $tfm
                    startupGateAttached = $false
                    deferredLocalStartupComplete = $true
                    startupComplete = $true
                    bridgeRegistered = $true
                    onLoadUtc = '2026-05-26T18:00:00.0000000Z'
                    startupCompleteUtc = '2026-05-26T18:00:05.0000000Z'
                    statusUpdatedUtc = '2026-05-26T18:00:06.0000000Z'
                }
            })
            $smoke | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8

            $result = Invoke-Validator -Arguments @(
                '-File', $Validator, '-Version', $fixture.Version, '-RepoRoot', $RepoRoot,
                '-GitSha', $fixture.GitSha, '-InstallerPath', $fixture.InstallerPath,
                '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
                '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
                '-SmokeManifestPath', $fixture.SmokeManifestPath, '-OutputManifestPath', $fixture.OutputManifestPath,
                '-MinInstallerBytes', '1'
            )
            Assert-True -Condition ($result.ExitCode -eq 0) -Message "Validator must accept rhino_inside_revit_net8 for $tfm. Output: $($result.Output)"
        } finally {
            Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Test-ValidatorAcceptsOptionalRhinoInsideRevitNet8ForNet8AndNet10

function Test-ValidatorChecksAntigravityPluginConfigIdentityWhenPresent {
    $fixture = New-ValidatorFixture

    try {
        $smokeManifest = Get-Content -LiteralPath $fixture.SmokeManifestPath -Raw | ConvertFrom-Json
        $smokeManifest.config_identity | Add-Member -NotePropertyName antigravity_plugin -NotePropertyValue ([ordered]@{
            managed = $true
            plugin_dir = 'C:/Users/test/.gemini/config/plugins/rook'
            skill_count = 10
            target_mode = 'shared_client'
            tool_profile = 'lean'
        })
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8

        $okResult = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($okResult.ExitCode -eq 0) -Message "Validator rejected valid antigravity_plugin config_identity. Output: $($okResult.Output)"

        $smokeManifest.config_identity.antigravity_plugin.target_mode = 'default'
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8
        $badResult = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($badResult.ExitCode -ne 0) -Message 'Validator accepted Antigravity config_identity with target_mode != shared_client.'
        Assert-Contains -Text $badResult.Output -Expected 'antigravity_plugin.target_mode' -Message "Antigravity validator error was not specific. Output: $($badResult.Output)"

        $smokeManifest.config_identity.antigravity_plugin['target_mode'] = 'default'
        $smokeManifest.config_identity.antigravity_plugin['global_rook_preserved'] = 'false'
        $smokeManifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $fixture.SmokeManifestPath -Encoding UTF8
        $badStrBoolResult = Invoke-Validator -Arguments @(
            '-File', $Validator,
            '-Version', $fixture.Version,
            '-RepoRoot', $RepoRoot,
            '-GitSha', $fixture.GitSha,
            '-InstallerPath', $fixture.InstallerPath,
            '-FfmpegSourceBundleManifestPath', $fixture.SourceBundleManifestPath,
            '-OcctSourceBundleManifestPath', $fixture.OcctSourceBundleManifestPath,
            '-SmokeManifestPath', $fixture.SmokeManifestPath,
            '-OutputManifestPath', $fixture.OutputManifestPath,
            '-MinInstallerBytes', '1'
        )
        Assert-True -Condition ($badStrBoolResult.ExitCode -ne 0) -Message 'Validator accepted non-boolean string global_rook_preserved.'
        Assert-Contains -Text $badStrBoolResult.Output -Expected 'must be a boolean' -Message "Boolean error not reported. Output: $($badStrBoolResult.Output)"
    } finally {
        Remove-Item -LiteralPath $fixture.TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Test-ValidatorChecksAntigravityPluginConfigIdentityWhenPresent

Write-Host 'Release artifact validator tests passed.'
