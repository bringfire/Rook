param(
    [ValidateSet("All", "Debug", "Release")]
    [string]$Configuration = "All"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
Set-Location $repoRoot

function Fail($message) {
    Write-Error $message
    exit 1
}

$coreFiles = Get-ChildItem -Path "src/Rook" -Recurse -Include *.cs,*.csproj,*.props,*.targets -File
$coreAutoCadMatches = $coreFiles | Select-String -Pattern "Autodesk\.AutoCAD|accoremgd|acdbmgd|AcMgd" -CaseSensitive:$false
if ($coreAutoCadMatches) {
    $formatted = $coreAutoCadMatches | ForEach-Object { "$($_.Path):$($_.LineNumber): $($_.Line.Trim())" }
    Fail "src/Rook must not reference AutoCAD APIs:`n$($formatted -join "`n")"
}

$nativeProjectFiles = @(
    "src/RookNative/RookNative.vcxproj",
    "src/RookNative/RookNative.vcxproj.filters"
)
foreach ($path in $nativeProjectFiles) {
    $nativeCadMatches = Select-String -Path $path -Pattern "RookCad|CadHandler|autocad" -CaseSensitive:$false
    if ($nativeCadMatches) {
        $formatted = $nativeCadMatches | ForEach-Object { "$($_.Path):$($_.LineNumber): $($_.Line.Trim())" }
        Fail "$path must not gain CAD project-file entries; keep native CAD routing in RookServer.cpp and GrasshopperProxyHandler.cpp:`n$($formatted -join "`n")"
    }
}

$routeLines = Get-Content "src/RookNative/RookServer.cpp"
$badRoutes = for ($index = 0; $index -lt $routeLines.Count; $index++) {
    $normalized = $routeLines[$index] -replace "\\+/", "/"
    if ($normalized -match '["(]\^?/(?:autocad|rookcad)(?=$|[^A-Za-z0-9_-])|["(]\^?/rhino/cad(?=$|[^A-Za-z0-9_-])') {
        [pscustomobject]@{
            Path = (Resolve-Path "src/RookNative/RookServer.cpp").Path
            LineNumber = $index + 1
            Line = $routeLines[$index]
        }
    }
}
if ($badRoutes) {
    $formatted = $badRoutes | ForEach-Object { "$($_.Path):$($_.LineNumber): $($_.Line.Trim())" }
    Fail "CAD public routes must use /cad/* only:`n$($formatted -join "`n")"
}

$forbiddenHostDlls = @(
    "accoremgd.dll",
    "acdbmgd.dll",
    "acdbmgdbrep.dll",
    "acmgd.dll",
    "accui.dll",
    "acdx.dll",
    "acmr.dll",
    "acseamless.dll",
    "actcmgd.dll",
    "acwindows.dll",
    "aduimgd.dll",
    "aduipalettes.dll",
    "adwindows.dll",
    "revitapi.dll",
    "revitapiui.dll",
    "revitapiifc.dll",
    "revitapisteel.dll",
    "revitapimacros.dll",
    "revitaddinutility.dll",
    "rhinoinside.revit.dll",
    "rhinoinside.revit.addin.dll",
    "rhinoinside.revit.external.dll",
    "rhinoinside.revit.native.dll",
    "uiframework.dll"
)

$configs = if ($Configuration -eq "All") { @("Debug", "Release") } else { @($Configuration) }
foreach ($config in $configs) {
    foreach ($runtime in @("net8.0", "net7.0", "net48")) {
        $runtimeDir = Join-Path $repoRoot "src\Rook\bin\$config\$runtime"
        if (Test-Path -LiteralPath $runtimeDir) {
            if ($runtime -eq "net8.0" -and (Test-Path -LiteralPath (Join-Path $runtimeDir "Rook.rhp"))) {
                $stagedRookCad = Join-Path $runtimeDir "RookCad.dll"
                if (-not (Test-Path -LiteralPath $stagedRookCad -PathType Leaf)) {
                    Fail "$runtimeDir contains Rook.rhp without required RookCad.dll ($stagedRookCad)."
                }
                $stagedRookBim = Join-Path $runtimeDir "RookBim.dll"
                if (-not (Test-Path -LiteralPath $stagedRookBim -PathType Leaf)) {
                    Fail "$runtimeDir contains Rook.rhp without required RookBim.dll ($stagedRookBim)."
                }
            }

            $leaked = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File -Force -Filter "*.dll" |
                Where-Object { $forbiddenHostDlls -contains $_.Name.ToLowerInvariant() } |
                ForEach-Object { $_.FullName.Substring($runtimeDir.Length).TrimStart('\', '/') })
            if ($leaked.Count -gt 0) {
                Fail "$runtimeDir contains forbidden Autodesk host DLLs: $($leaked -join ', ')"
            }

            if ($runtime -ne "net8.0") {
                $wrongRuntimeCad = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File -Force -Filter "RookCad.dll")
                if ($wrongRuntimeCad.Count -gt 0) {
                    Fail "$runtimeDir must not contain RookCad.dll."
                }
            }
        }
    }

    $rookCadOutDir = Join-Path $repoRoot "src\RookCad\bin\$config\net8.0-windows"
    if (Test-Path -LiteralPath $rookCadOutDir) {
        $leaked = @(Get-ChildItem -LiteralPath $rookCadOutDir -Recurse -File -Force -Filter "*.dll" |
            Where-Object { $forbiddenHostDlls -contains $_.Name.ToLowerInvariant() } |
            ForEach-Object { $_.FullName.Substring($rookCadOutDir.Length).TrimStart('\', '/') })
        if ($leaked.Count -gt 0) {
            Fail "$rookCadOutDir contains forbidden Autodesk host DLLs: $($leaked -join ', ')"
        }
    }

    $gh2OutDir = Join-Path $repoRoot "src\Rook.Gh2\bin\$config\net8.0-windows"
    if (Test-Path -LiteralPath $gh2OutDir) {
        $gh2Leaked = @(Get-ChildItem -LiteralPath $gh2OutDir -Recurse -File -Force -Filter "*.dll" |
            Where-Object { ($forbiddenHostDlls -contains $_.Name.ToLowerInvariant()) -or ($_.Name -ieq "RookBim.dll") } |
            ForEach-Object { $_.FullName.Substring($gh2OutDir.Length).TrimStart('\', '/') })
        if ($gh2Leaked.Count -gt 0) {
            Fail "$gh2OutDir contains forbidden Autodesk host or RookBim DLLs: $($gh2Leaked -join ', ')"
        }
    }
}

$deployContent = Get-Content -LiteralPath (Join-Path $repoRoot "scripts\deploy-local-testing.ps1") -Raw
if ($deployContent -notmatch "Assert-RookCadCleanPayloadTree[^\r\n]*-ExpectedRuntimes @\('net8\.0'\)[^\r\n]*-Rhino9SingleRuntime") {
    Fail "scripts/deploy-local-testing.ps1 must guard Rhino 9 payloads with Assert-RookCadCleanPayloadTree -ExpectedRuntimes @('net8.0') -Rhino9SingleRuntime."
}

$r9PkgBase = Join-Path $env:APPDATA "McNeel\Rhinoceros\packages\9.0\Rook"
$r9Manifest = Join-Path $r9PkgBase "manifest.txt"
if (Test-Path -LiteralPath $r9Manifest -PathType Leaf) {
    $ver = (Get-Content -LiteralPath $r9Manifest -Raw -Encoding UTF8).Trim()
    if ($ver -and ($ver -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')) {
        Fail "Installed Rhino 9 manifest.txt has invalid version segment '$ver'."
    }
    if ($ver) {
        $pkgDir = Join-Path $r9PkgBase $ver
        if (Test-Path -LiteralPath $pkgDir -PathType Container) {
            foreach ($badDir in @("net7.0", "net48")) {
                if (Test-Path -LiteralPath (Join-Path $pkgDir $badDir) -PathType Container) {
                    Fail "Installed Rhino 9 package $pkgDir must not contain $badDir."
                }
            }
            $expectedR9Bim = [System.IO.Path]::GetFullPath((Join-Path $pkgDir "net8.0\RookBim.dll"))
            $r9Leaked = @(Get-ChildItem -LiteralPath $pkgDir -Recurse -File -Force -Filter "*.dll" |
                Where-Object {
                    ($forbiddenHostDlls -contains $_.Name.ToLowerInvariant()) -or
                    ($_.Name -ieq "RookBim.dll" -and [System.IO.Path]::GetFullPath($_.FullName) -ine $expectedR9Bim)
                } |
                ForEach-Object { $_.FullName.Substring($pkgDir.Length).TrimStart('\', '/') })
            if ($r9Leaked.Count -gt 0) {
                Fail "Installed Rhino 9 package $pkgDir contains forbidden DLLs: $($r9Leaked -join ', ')"
            }
        }
    }
}

Write-Host "rookcad boundary guards passed"
