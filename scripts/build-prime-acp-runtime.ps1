[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$PrimeWorktree,

    [Parameter(Mandatory)]
    [string]$BuildRecord,

    [string]$ExpectedPrimeCommit = "6ddc30e21680fe34a53099b0b7fbb13535242c27",

    [string]$ExpectedPrimeParent = "821925f705ce9f20ac8a9d5a0ff1ec834d89d01c",

    [string]$Version = "0.10.8",

    [string]$Target = "x86_64-pc-windows-msvc",

    [string]$OutDir = "",

    [string]$PythonExe = "",

    [string]$CatalogDir = "",

    [string]$CatalogRef = "",

    [switch]$SkipBuild,

    [switch]$AllowFixtureCatalog
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Fail([string]$Message) {
    [Console]::Error.WriteLine("build_refused: $Message")
    exit 1
}

if ($ExpectedPrimeCommit -notmatch "^[0-9a-f]{40}$" -or $ExpectedPrimeParent -notmatch "^[0-9a-f]{40}$") {
    Fail "invalid Git commit identity"
}

if (-not (Test-Path -LiteralPath $PrimeWorktree -PathType Container)) {
    Fail "missing PrimeWorktree directory: $PrimeWorktree"
}
$WorktreePath = (Resolve-Path -LiteralPath $PrimeWorktree).Path
$RecordParent = Split-Path -Parent $BuildRecord
if (-not $RecordParent) {
    Fail "BuildRecord must specify a parent directory: $BuildRecord"
}
if (-not (Test-Path -LiteralPath $RecordParent -PathType Container)) {
    New-Item -ItemType Directory -Path $RecordParent -Force | Out-Null
}
$RecordParentPath = (Resolve-Path -LiteralPath $RecordParent).Path
$RecordPath = Join-Path $RecordParentPath (Split-Path -Leaf $BuildRecord)
if (Test-Path -LiteralPath $RecordPath) {
    Fail "BuildRecord already exists: $RecordPath"
}
if ($RecordPath.StartsWith($WorktreePath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    Fail "BuildRecord must live outside PrimeWorktree"
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if (-not $PythonExe) {
    $DefaultVenvPython = Join-Path $RepoRoot "mcp_server\.venv\Scripts\python.exe"
    if (Test-Path -LiteralPath $DefaultVenvPython -PathType Leaf) {
        $PythonExe = $DefaultVenvPython
    }
    else {
        $PythonExe = "python"
    }
}

foreach ($Tool in @("git", "cargo", "rustc", "cargo-about")) {
    if (-not (Get-Command $Tool -ErrorAction SilentlyContinue)) {
        Fail "missing prerequisite on PATH: $Tool"
    }
}
if (-not (Get-Command $PythonExe -ErrorAction SilentlyContinue)) {
    Fail "missing Python executable: $PythonExe"
}

$ActualHead = (& git -C $WorktreePath rev-parse HEAD 2>$null | Out-String).Trim()
& git -C $WorktreePath merge-base --is-ancestor $ExpectedPrimeParent $ActualHead 2>$null
$AncestorExit = $LASTEXITCODE
if (-not $ActualHead -or $ActualHead -ne $ExpectedPrimeCommit -or $AncestorExit -ne 0) {
    Fail "Prime worktree commit mismatch (got HEAD=$ActualHead, expected ancestor=$ExpectedPrimeParent)"
}
$Dirty = (& git -C $WorktreePath status --porcelain --untracked-files=no | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $Dirty) {
    Fail "Prime worktree has uncommitted tracked modifications"
}

$ResolvedOutDir = if ($OutDir) { $OutDir } else { Join-Path $RecordParentPath "dist" }
New-Item -ItemType Directory -Path $ResolvedOutDir -Force | Out-Null
$ResolvedOutDir = (Resolve-Path -LiteralPath $ResolvedOutDir).Path

$BinaryPath = Join-Path $WorktreePath "target\$Target\release\prime-agent.exe"
if (-not $SkipBuild) {
    $PreviousDebug = $env:CARGO_PROFILE_RELEASE_DEBUG
    try {
        $env:CARGO_PROFILE_RELEASE_DEBUG = "0"
        & cargo build --locked --release --target $Target -p pa-cli --bin prime-agent --manifest-path (Join-Path $WorktreePath "Cargo.toml")
        if ($LASTEXITCODE -ne 0) {
            Fail "cargo build --locked --release failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        $env:CARGO_PROFILE_RELEASE_DEBUG = $PreviousDebug
    }
}
if (-not (Test-Path -LiteralPath $BinaryPath -PathType Leaf)) {
    Fail "built prime-agent.exe missing at $BinaryPath"
}

$Scratch = Join-Path $RecordParentPath ("prime-build-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $Scratch -Force | Out-Null
try {
    $CatalogAssets = Join-Path $Scratch "catalog-assets"
    $BundleScript = Join-Path $WorktreePath "scripts\release\bundle_catalog.py"
    $AssembleScript = Join-Path $WorktreePath "scripts\release\assemble_artifacts.py"

    $CatalogArgs = @($BundleScript, "generate", "--out", $CatalogAssets)
    $CatalogMode = "network"
    if ($CatalogDir) {
        $CatalogMode = "catalog-dir"
        $CatalogArgs += @("--catalog-dir", $CatalogDir)
    }
    elseif ($AllowFixtureCatalog) {
        $CatalogMode = "fixture"
        $CatalogArgs += "--fixture"
    }
    else {
        $CatalogArgs += "--network"
        if ($CatalogRef) {
            $CatalogArgs += @("--catalog-ref", $CatalogRef)
        }
    }
    & $PythonExe @CatalogArgs
    if ($LASTEXITCODE -ne 0) {
        Fail "bundle_catalog.py generate failed ($CatalogMode)"
    }
    & $PythonExe $BundleScript verify --out $CatalogAssets
    if ($LASTEXITCODE -ne 0) {
        Fail "bundle_catalog.py verify failed"
    }

    & $PythonExe $AssembleScript `
        --repo-root $WorktreePath `
        --version $Version `
        --target $Target `
        --binary $BinaryPath `
        --out-dir $ResolvedOutDir `
        --catalog-assets $CatalogAssets
    if ($LASTEXITCODE -ne 0) {
        Fail "assemble_artifacts.py failed"
    }
}
finally {
    if (Test-Path -LiteralPath $Scratch) {
        Remove-Item -LiteralPath $Scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$ArchivePath = Join-Path $ResolvedOutDir "prime-agent-$Version-win32-x64.tar.gz"
if (-not (Test-Path -LiteralPath $ArchivePath -PathType Leaf)) {
    Fail "expected archive not produced: $ArchivePath"
}

$ArchiveHash = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToUpperInvariant()
$ExecutableHash = (Get-FileHash -LiteralPath $BinaryPath -Algorithm SHA256).Hash.ToUpperInvariant()
$Record = [ordered]@{
    schemaVersion = 2
    expectedPrimeCommit = $ExpectedPrimeCommit
    expectedPrimeParent = $ExpectedPrimeParent
    version = $Version
    target = $Target
    catalogMode = $CatalogMode
    archivePath = $ArchivePath
    archiveSha256 = $ArchiveHash
    executablePath = $BinaryPath
    executableSha256 = $ExecutableHash
    cargoVersion = (& cargo --version | Out-String).Trim()
    rustcVersion = (& rustc --version | Out-String).Trim()
    cargoAboutVersion = (& cargo-about --version | Out-String).Trim()
    builtAtUtc = [DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
}
$Record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $RecordPath -Encoding UTF8
Write-Output $RecordPath
