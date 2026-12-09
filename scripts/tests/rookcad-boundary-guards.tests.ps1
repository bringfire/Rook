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
    "adwindows.dll"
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
}

Write-Host "rookcad boundary guards passed"
