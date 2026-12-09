<#
.SYNOPSIS
    Read-only diagnostic baseline collector for Rhino.Inside.AutoCAD + Rook.

.DESCRIPTION
    Collects single-PID correlated runtime, registry, bundle, discovery, log,
    and HTTP probe evidence from an unmodified Rook + Rhino.Inside.AutoCAD host
    before making ABI or startup changes. Never modifies registry, Rhino,
    AutoCAD, or Rook files.

.PARAMETER Phase
    Label for the capture phase (e.g. hidden, rhino_shown, gh_open).

.PARAMETER OutDir
    Destination folder for baseline-<Phase>.json and copied logs. Defaults to
    %TEMP%\rookcad-ria-baseline-<timestamp>.

.PARAMETER TimeoutSec
    HTTP probe timeout in seconds (default 5).

.PARAMETER TargetPid
    Optional PID filter for HTTP probing (0 = probe all discovered native instances).
#>
[CmdletBinding()]
param(
    [string]$Phase = "default",
    [string]$OutDir = "",
    [int]$TimeoutSec = 5,
    [int]$TargetPid = 0
)

$ErrorActionPreference = "Stop"

function Sanitize-PhaseName {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return "default" }
    $clean = [System.Text.RegularExpressions.Regex]::Replace($Value, '[^A-Za-z0-9._-]', '_')
    if ([string]::IsNullOrWhiteSpace($clean)) { return "default" }
    return $clean
}

function Read-JsonSafe {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        $raw = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
        return $raw | ConvertFrom-Json
    } catch {
        return [ordered]@{
            parseError = $_.Exception.Message
            path       = $Path
        }
    }
}

function Invoke-RookHttpProbe {
    param(
        [string]$Method,
        [string]$Url,
        [string]$BodyJson,
        [int]$TimeoutSeconds
    )

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $result = [ordered]@{
        method     = $Method
        url        = $Url
        ok         = $false
        statusCode = $null
        elapsedMs  = 0
        body       = $null
        bodyJson   = $null
        error      = $null
    }

    try {
        $req = [System.Net.HttpWebRequest]::Create($Url)
        $req.Method = $Method
        $req.Timeout = $TimeoutSeconds * 1000
        $req.ReadWriteTimeout = $TimeoutSeconds * 1000
        $req.Headers.Add("X-Rook-Client", "rook-baseline-collector")

        if ($Method -eq "POST") {
            $payload = if ([string]::IsNullOrEmpty($BodyJson)) { "{}" } else { $BodyJson }
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($payload)
            $req.ContentType = "application/json"
            $req.ContentLength = $bytes.Length
            $reqStream = $req.GetRequestStream()
            try {
                $reqStream.Write($bytes, 0, $bytes.Length)
            } finally {
                $reqStream.Dispose()
            }
        }

        $resp = [System.Net.HttpWebResponse]$req.GetResponse()
        try {
            $result.statusCode = [int]$resp.StatusCode
            $result.ok = ($result.statusCode -ge 200 -and $result.statusCode -lt 300)
            $reader = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
            try {
                $text = $reader.ReadToEnd()
            } finally {
                $reader.Dispose()
            }
            $result.body = $text
            try { $result.bodyJson = $text | ConvertFrom-Json } catch {}
        } finally {
            $resp.Dispose()
        }
    } catch [System.Net.WebException] {
        $ex = $_.Exception
        $result.error = $ex.Message
        if ($ex.Response -ne $null) {
            try {
                $errResp = [System.Net.HttpWebResponse]$ex.Response
                $result.statusCode = [int]$errResp.StatusCode
                $reader = New-Object System.IO.StreamReader($errResp.GetResponseStream(), [System.Text.Encoding]::UTF8)
                try {
                    $text = $reader.ReadToEnd()
                } finally {
                    $reader.Dispose()
                }
                $result.body = $text
                try { $result.bodyJson = $text | ConvertFrom-Json } catch {}
                $errResp.Dispose()
            } catch {}
        }
    } catch {
        $result.error = $_.Exception.Message
    } finally {
        $sw.Stop()
        $result.elapsedMs = [int]$sw.ElapsedMilliseconds
    }

    return $result
}

function Read-RegistryKeyValues {
    param([string]$RegPath)
    if (-not (Test-Path -LiteralPath $RegPath)) {
        return [ordered]@{ exists = $false; path = $RegPath }
    }

    $props = [ordered]@{}
    try {
        $item = Get-ItemProperty -LiteralPath $RegPath
        foreach ($p in $item.PSObject.Properties) {
            if ($p.Name -in @("PSPath", "PSParentPath", "PSChildName", "PSDrive", "PSProvider")) { continue }
            $props[$p.Name] = $p.Value
        }
    } catch {
        $props["_error"] = $_.Exception.Message
    }

    $subkeys = [ordered]@{}
    try {
        foreach ($child in (Get-ChildItem -LiteralPath $RegPath -ErrorAction SilentlyContinue)) {
            $subkeys[$child.PSChildName] = Read-RegistryKeyValues -RegPath $child.PSPath
        }
    } catch {}

    return [ordered]@{
        exists     = $true
        path       = $RegPath
        properties = $props
        subkeys    = $subkeys
    }
}

function Get-HostProcessSnapshot {
    $items = New-Object System.Collections.ArrayList
    $procs = Get-Process -Name "acad", "Rhino" -ErrorAction SilentlyContinue
    foreach ($proc in $procs) {
        $exePath = $null
        $fileVer = $null
        $modules = New-Object System.Collections.ArrayList
        $modErr = $null

        try {
            $exePath = $proc.MainModule.FileName
            $fileVer = $proc.MainModule.FileVersionInfo.FileVersion
        } catch {}

        try {
            foreach ($mod in $proc.Modules) {
                $name = $mod.ModuleName
                if ($name -match 'Rook|Rhino|ac.*mgd|coreclr|hostfxr|clrjit|mscor') {
                    $ver = $null
                    try { $ver = $mod.FileVersionInfo.FileVersion } catch {}
                    [void]$modules.Add([ordered]@{
                        moduleName  = $name
                        fileName    = $mod.FileName
                        fileVersion = $ver
                    })
                }
            }
        } catch {
            $modErr = $_.Exception.Message
        }

        [void]$items.Add([ordered]@{
            pid             = $proc.Id
            processName     = $proc.ProcessName
            mainWindowTitle = $proc.MainWindowTitle
            mainWindowHwnd  = ("0x{0:X}" -f $proc.MainWindowHandle.ToInt64())
            executablePath  = $exePath
            fileVersion     = $fileVer
            matchedModules  = @($modules)
            modulesError    = $modErr
        })
    }
    return @($items)
}

function Get-PluginBundlesSnapshot {
    $roots = @(
        "C:\ProgramData\Autodesk\ApplicationPlugins",
        (Join-Path $env:APPDATA "Autodesk\ApplicationPlugins")
    )
    $bundles = New-Object System.Collections.ArrayList
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($dir in (Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) {
            $pkgXml = Join-Path $dir.FullName "PackageContents.xml"
            $interesting = ($dir.Name -match 'Rhino|Rook|AutoCAD') -or (Test-Path -LiteralPath $pkgXml)
            if (-not $interesting) { continue }
            $xmlText = $null
            if (Test-Path -LiteralPath $pkgXml) {
                try { $xmlText = Get-Content -LiteralPath $pkgXml -Raw -Encoding UTF8 } catch {}
            }
            $dlls = @(Get-ChildItem -LiteralPath $dir.FullName -Recurse -File -Include "*.dll","*.rhp" -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -match 'RhinoInside|Rook' } |
                ForEach-Object {
                    $fv = $null
                    try { $fv = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName).FileVersion } catch {}
                    [ordered]@{
                        path        = $_.FullName
                        fileVersion = $fv
                    }
                })
            [void]$bundles.Add([ordered]@{
                root               = $root
                bundleName         = $dir.Name
                bundlePath         = $dir.FullName
                packageContentsXml = $xmlText
                matchedBinaries    = $dlls
            })
        }
    }
    return @($bundles)
}

function Get-SanitizedMcpConfigSnapshot {
    $allowedEnvKeys = @("ROOK_MCP_TOOL_PROFILE", "ROOK_MODE", "ROOK_INSTALL_ROOT", "ROOK_DATA_DIR")
    $out = [ordered]@{}

    $claudeJsonCandidates = @(
        (Join-Path $env:USERPROFILE ".claude.json"),
        (Join-Path $env:APPDATA "Claude\claude_desktop_config.json")
    )
    foreach ($path in $claudeJsonCandidates) {
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $entry = [ordered]@{ exists = $true; path = $path; rookServer = $null }
        try {
            $json = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($json.mcpServers -and $json.mcpServers.rook) {
                $r = $json.mcpServers.rook
                $safeEnv = [ordered]@{}
                if ($r.env) {
                    foreach ($k in $allowedEnvKeys) {
                        if ($r.env.PSObject.Properties.Name -contains $k) {
                            $safeEnv[$k] = $r.env.$k
                        }
                    }
                }
                $entry.rookServer = [ordered]@{
                    command      = if ($r.command) { Split-Path -Leaf ([string]$r.command) } else { $null }
                    argCount     = if ($null -eq $r.args) { 0 } else { @($r.args).Count }
                    argsRedacted = $true
                    env          = $safeEnv
                }
            }
        } catch {
            $entry["parseError"] = $_.Exception.Message
        }
        $out[$path] = $entry
    }

    $codexToml = Join-Path $env:USERPROFILE ".codex\config.toml"
    if (Test-Path -LiteralPath $codexToml) {
        $hasRookSection = $false
        $safeCodexEnv = [ordered]@{}
        $currentSection = ""
        try {
            foreach ($line in (Get-Content -LiteralPath $codexToml -Encoding UTF8)) {
                if ($line -cmatch '^\s*\[\[[^\]\r\n]+\]\]\s*(?:#.*)?$') {
                    $currentSection = ""
                    continue
                }

                if ($line -cmatch '^\s*\[([^\]\r\n]+)\]\s*(?:#.*)?$') {
                    $currentSection = $Matches[1].Trim()
                    if ($currentSection -ceq "mcp_servers.rook" -or $currentSection -clike "mcp_servers.rook.*") {
                        $hasRookSection = $true
                    }
                    continue
                }

                if ($currentSection -ceq "mcp_servers.rook.env" -and
                    $line -cmatch '^\s*(ROOK_MCP_TOOL_PROFILE|ROOK_MODE|ROOK_INSTALL_ROOT|ROOK_DATA_DIR)\s*=\s*(?:"((?:\\.|[^"\\])*)"|''([^'']*)''|([^#\r\n]+?))\s*(?:#.*)?$') {
                    $keyName = $Matches[1]
                    $parsedVal = if ($Matches.ContainsKey(2)) {
                        [regex]::Replace(
                            $Matches[2],
                            '\\(["\\nrtbf])',
                            {
                                param($m)
                                switch ($m.Groups[1].Value) {
                                    '"' { '"' }
                                    '\' { '\' }
                                    'n' { "`n" }
                                    'r' { "`r" }
                                    't' { "`t" }
                                    'b' { "`b" }
                                    'f' { "`f" }
                                }
                            })
                    } elseif ($Matches.ContainsKey(3)) {
                        $Matches[3]
                    } else {
                        $Matches[4].Trim()
                    }
                    $safeCodexEnv[$keyName] = $parsedVal
                }
            }
        } catch {}
        $out[$codexToml] = [ordered]@{
            exists         = $true
            path           = $codexToml
            hasRookSection = $hasRookSection
            env            = $safeCodexEnv
        }
    }

    return $out
}

$safePhase = Sanitize-PhaseName $Phase
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $env:TEMP "rookcad-ria-baseline-$stamp"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$rawDir = Join-Path $OutDir "raw-$safePhase"
if (Test-Path -LiteralPath $rawDir) {
    Remove-Item -LiteralPath $rawDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $rawDir | Out-Null

$dotnetRuntimes = @()
try {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnetCmd) {
        $dotnetRuntimes = @(& dotnet --list-runtimes 2>$null)
    }
} catch {}

$processes = @(Get-HostProcessSnapshot)
$acadPids = @($processes | Where-Object { $_.processName -ieq "acad" } | ForEach-Object { [int]$_.pid })

$sharedDiscovery = Join-Path $env:LOCALAPPDATA "Rook\discovery"
$legacyDiscovery = Join-Path $env:TEMP "rook"
$discoveryRoots = @($sharedDiscovery, $legacyDiscovery) | Select-Object -Unique

$nativeInstances = New-Object System.Collections.ArrayList
$companionStatuses = New-Object System.Collections.ArrayList
$copiedFiles = New-Object System.Collections.ArrayList

foreach ($droot in $discoveryRoots) {
    if (-not (Test-Path -LiteralPath $droot)) { continue }

    foreach ($file in (Get-ChildItem -LiteralPath $droot -File -ErrorAction SilentlyContinue)) {
        $shouldCopy = $false
        if ($file.Name -like "instance-*-native.json") {
            $parsed = Read-JsonSafe -Path $file.FullName
            [void]$nativeInstances.Add([ordered]@{
                root = $droot
                file = $file.FullName
                data = $parsed
            })
            $shouldCopy = $true
        } elseif ($file.Name -like "companion-*.json") {
            $parsed = Read-JsonSafe -Path $file.FullName
            [void]$companionStatuses.Add([ordered]@{
                root = $droot
                file = $file.FullName
                data = $parsed
            })
            $shouldCopy = $true
        } elseif ($file.Name -like "companion-load-*.log" -or $file.Name -eq "companion-startup.log") {
            $shouldCopy = $true
        }

        if ($shouldCopy) {
            try {
                $destName = "$(Split-Path $droot -Leaf)_$($file.Name)"
                $destPath = Join-Path $rawDir $destName
                Copy-Item -LiteralPath $file.FullName -Destination $destPath -Force
                [void]$copiedFiles.Add($destPath)
            } catch {}
        }
    }
}

$startupLogTail = @()
foreach ($droot in $discoveryRoots) {
    $startupLog = Join-Path $droot "companion-startup.log"
    if (Test-Path -LiteralPath $startupLog) {
        try {
            $startupLogTail = @(Get-Content -LiteralPath $startupLog -Tail 200 -Encoding UTF8)
            break
        } catch {}
    }
}

function Try-ConvertToStrictPositiveInt {
    param($Value)

    if ($null -eq $Value) {
        return $null
    }

    if ($Value -is [byte] -or $Value -is [sbyte] -or $Value -is [int16] -or $Value -is [uint16] -or
        $Value -is [int32] -or $Value -is [uint32] -or $Value -is [int64] -or $Value -is [uint64]) {
        if ($Value -gt 0 -and $Value -le [int]::MaxValue) {
            return [int]$Value
        }
        return $null
    }

    if ($Value -is [string]) {
        if ($Value -cmatch '\A\d+\z') {
            $parsed = 0
            if ([int]::TryParse($Value, [ref]$parsed) -and $parsed -gt 0) {
                return $parsed
            }
        }
    }

    return $null
}

$probes = New-Object System.Collections.ArrayList
$seenEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$seenVerifiedHosts = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($inst in $nativeInstances) {
    $d = $inst.data
    if ($null -eq $d) { continue }
    $rawPidVal = if ($null -ne $d.pid) { $d.pid } else { $d.processId }
    $parsedInstPid = Try-ConvertToStrictPositiveInt -Value $rawPidVal
    $instPid = if ($null -ne $parsedInstPid) { $parsedInstPid } else { 0 }
    if ($TargetPid -gt 0 -and $instPid -ne $TargetPid) { continue }

    $port = Try-ConvertToStrictPositiveInt -Value $d.port
    $discoveryGenId = [string]$d.hostGenerationId
    if ($null -eq $port -or $port -gt 65535) {
        [void]$probes.Add([ordered]@{
            pid                  = $instPid
            port                 = $d.port
            hostGenerationId     = $d.hostGenerationId
            livePid              = $null
            liveHostGenerationId = $null
            identityMatched      = $false
            skippedReason        = "invalid_port"
            rhinoInside          = $d.rhinoInside
            isAcadProcess        = ($acadPids -contains $instPid)
            processName          = $null
            ping                 = $null
            capabilities         = $null
            ghStatus             = $null
            viewportLegacy       = $null
            viewportTier3        = $null
        })
        continue
    }

    $entryKey = "$instPid|$discoveryGenId|$port"
    if (-not $seenEntries.Add($entryKey)) { continue }

    $baseUrl = "http://127.0.0.1:$port"
    $caps = Invoke-RookHttpProbe -Method "GET" -Url "$baseUrl/capabilities" -BodyJson "" -TimeoutSeconds $TimeoutSec
    $rawLivePidVal = if ($caps.bodyJson) { $caps.bodyJson.processId } else { $null }
    $livePid = Try-ConvertToStrictPositiveInt -Value $rawLivePidVal
    $liveGenId = if ($caps.bodyJson -and $null -ne $caps.bodyJson.hostGenerationId) { [string]$caps.bodyJson.hostGenerationId } else { $null }
    $pidMatches = ($instPid -gt 0) -and ($null -ne $livePid) -and ($livePid -eq $instPid)
    $genMatches = (-not [string]::IsNullOrEmpty($discoveryGenId)) -and (-not [string]::IsNullOrEmpty($liveGenId)) -and ($liveGenId -ceq $discoveryGenId)
    $identityMatched = ($caps.ok -and $pidMatches -and $genMatches)

    if ($identityMatched) {
        $verifiedKey = "$livePid|$liveGenId"
        if (-not $seenVerifiedHosts.Add($verifiedKey)) { continue }
    }

    $isAcadHost = ($acadPids -contains $instPid)
    $procMatch = $processes | Where-Object { $_.pid -eq $instPid } | Select-Object -First 1

    [void]$probes.Add([ordered]@{
        pid                       = $instPid
        port                      = $port
        hostGenerationId          = $d.hostGenerationId
        livePid                   = $livePid
        liveHostGenerationId      = $liveGenId
        identityMatched           = $identityMatched
        rhinoInside               = $d.rhinoInside
        isAcadProcess             = $isAcadHost
        processName               = if ($procMatch) { $procMatch.processName } else { $null }
        ping                      = if ($identityMatched) { Invoke-RookHttpProbe -Method "GET" -Url "$baseUrl/ping" -BodyJson "" -TimeoutSeconds $TimeoutSec } else { $null }
        capabilities              = $caps
        ghStatus                  = if ($identityMatched) { Invoke-RookHttpProbe -Method "GET" -Url "$baseUrl/gh/status" -BodyJson "" -TimeoutSeconds $TimeoutSec } else { $null }
        viewportLegacy            = if ($identityMatched) { Invoke-RookHttpProbe -Method "POST" -Url "$baseUrl/viewport" -BodyJson "{}" -TimeoutSeconds $TimeoutSec } else { $null }
        viewportTier3             = if ($identityMatched) { Invoke-RookHttpProbe -Method "POST" -Url "$baseUrl/viewport" -BodyJson '{"captureBackend":"tier3"}' -TimeoutSeconds $TimeoutSec } else { $null }
    })
}

$registrySnapshot = [ordered]@{
    rookNativePlugIn    = Read-RegistryKeyValues -RegPath "HKCU:\Software\McNeel\Rhinoceros\8.0\Plug-Ins\a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906"
    rookCompanionPlugIn = Read-RegistryKeyValues -RegPath "HKCU:\Software\McNeel\Rhinoceros\8.0\Plug-Ins\b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b"
    rhino8RootSubkeys   = @()
    schemeKeys          = [ordered]@{}
}

$rhino8Reg = "HKCU:\Software\McNeel\Rhinoceros\8.0"
if (Test-Path -LiteralPath $rhino8Reg) {
    try {
        $children = Get-ChildItem -LiteralPath $rhino8Reg -ErrorAction SilentlyContinue
        $registrySnapshot.rhino8RootSubkeys = @($children | ForEach-Object { $_.PSChildName })
        foreach ($child in $children) {
            if ($child.PSChildName -like "Scheme*") {
                $schemePlugins = Join-Path $child.PSPath "Plug-Ins"
                $registrySnapshot.schemeKeys[$child.PSChildName] = [ordered]@{
                    rookNative    = Read-RegistryKeyValues -RegPath (Join-Path $schemePlugins "a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906")
                    rookCompanion = Read-RegistryKeyValues -RegPath (Join-Path $schemePlugins "b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b")
                }
            }
        }
    } catch {}
}

$report = [ordered]@{
    schemaVersion        = 1
    phase                = $safePhase
    capturedUtc          = (Get-Date).ToUniversalTime().ToString("o")
    machineName          = $env:COMPUTERNAME
    osVersion            = [System.Environment]::OSVersion.VersionString
    dotnetRuntimes       = $dotnetRuntimes
    processes            = @($processes)
    applicationPlugins   = @(Get-PluginBundlesSnapshot)
    registry             = $registrySnapshot
    discoveryRoots       = $discoveryRoots
    nativeInstances      = @($nativeInstances)
    companionStatuses    = @($companionStatuses)
    startupLogTail       = $startupLogTail
    httpProbes           = @($probes)
    mcpClientConfigs     = Get-SanitizedMcpConfigSnapshot
    copiedRawFiles       = @($copiedFiles)
}

$reportPath = Join-Path $OutDir "baseline-$safePhase.json"
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $reportPath -Encoding UTF8

$parentDir = Split-Path -Parent $OutDir
$leafName = Split-Path -Leaf $OutDir
$zipPath = Join-Path $parentDir "$leafName.zip"
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
$archivePhases = @("hidden", "rhino_shown", "gh_open", $safePhase) | Select-Object -Unique
$archivePaths = New-Object System.Collections.ArrayList
foreach ($phaseName in $archivePhases) {
    $phaseJson = Join-Path $OutDir "baseline-$phaseName.json"
    if (Test-Path -LiteralPath $phaseJson -PathType Leaf) {
        [void]$archivePaths.Add($phaseJson)
    }
    $phaseRaw = Join-Path $OutDir "raw-$phaseName"
    if (Test-Path -LiteralPath $phaseRaw -PathType Container) {
        [void]$archivePaths.Add($phaseRaw)
    }
}
Compress-Archive -LiteralPath @($archivePaths) -DestinationPath $zipPath -Force

Write-Host "=== RookCAD RiA Baseline Capture ($safePhase) ==="
Write-Host "Report : $reportPath"
Write-Host "Archive: $zipPath"
Write-Host ("Processes found (acad/Rhino): {0}" -f $processes.Count)
Write-Host ("Native discovery files      : {0}" -f $nativeInstances.Count)
Write-Host ("Companion status files      : {0}" -f $companionStatuses.Count)
Write-Host ("HTTP probes executed        : {0}" -f $probes.Count)
foreach ($p in $probes) {
    $pingCode = if ($p.ping) { $p.ping.statusCode } else { "skipped" }
    $capsCode = if ($p.capabilities) { $p.capabilities.statusCode } else { "skipped" }
    $ghCode = if ($p.ghStatus) { $p.ghStatus.statusCode } else { "skipped" }
    $vpLegacyCode = if ($p.viewportLegacy) { $p.viewportLegacy.statusCode } else { "skipped" }
    $vpTier3Code = if ($p.viewportTier3) { $p.viewportTier3.statusCode } else { "skipped" }
    Write-Host ("  PID={0} Port={1} Matched={2} Acad={3} | /ping={4} /capabilities={5} /gh/status={6} /viewport(legacy)={7} /viewport(tier3)={8}" -f `
        $p.pid, $p.port, $p.identityMatched, $p.isAcadProcess, $pingCode, $capsCode, $ghCode, $vpLegacyCode, $vpTier3Code)
}
