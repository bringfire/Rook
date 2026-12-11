[CmdletBinding()]
param(
    [string]$PrimeRuntimeSource = 'C:\repos\prime-agent\prime-agent-runtime',
    [string]$PythonExe = '',
    [string]$ThirdPartyLock = '',
    [string]$OutputLock = '',
    [string]$WheelhouseOut = '',
    [string]$MetadataOut = '',
    [string]$SeedWheelhouse = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Fail([string]$Message) {
    [Console]::Error.WriteLine("kernel_wheelhouse_error: $Message")
    exit 1
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $PythonExe) {
    $PythonExe = Join-Path $env:LOCALAPPDATA 'Rook\python\cpython-3.11.9\python.exe'
}
if (-not $ThirdPartyLock) {
    $ThirdPartyLock = Join-Path $RepoRoot 'installer\python-runtime\requirements-third-party-lock.txt'
}
if (-not $OutputLock) {
    $OutputLock = Join-Path $RepoRoot 'installer\python-runtime\requirements-prime-kernel-lock.txt'
}
if (-not $WheelhouseOut) {
    $WheelhouseOut = Join-Path $RepoRoot 'installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse'
}
if (-not $MetadataOut) {
    $MetadataOut = Join-Path $RepoRoot 'installer\runtime\prime\staging\v0.10.8-kernel-metadata.json'
}
if (-not $SeedWheelhouse) {
    $DefaultSeed = Join-Path $env:LOCALAPPDATA 'Rook\app\python-wheelhouse'
    if (Test-Path -LiteralPath $DefaultSeed -PathType Container) {
        $SeedWheelhouse = $DefaultSeed
    }
}

if (-not (Test-Path -LiteralPath $PythonExe -PathType Leaf)) {
    Fail "CPython 3.11.9 interpreter not found at $PythonExe"
}
if (-not (Test-Path -LiteralPath (Join-Path $PrimeRuntimeSource 'pyproject.toml') -PathType Leaf)) {
    Fail "prime-agent-runtime pyproject.toml not found under $PrimeRuntimeSource"
}
if (-not (Test-Path -LiteralPath $ThirdPartyLock -PathType Leaf)) {
    Fail "Third-party lock file not found at $ThirdPartyLock"
}

$PyVer = (& $PythonExe -c "import sys; print('.'.join(map(str, sys.version_info[:3])))" | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $PyVer -ne '3.11.9') {
    Fail "Expected CPython 3.11.9, got $PyVer from $PythonExe"
}

$RunId = [Guid]::NewGuid().ToString('N')
$Scratch = Join-Path ([IO.Path]::GetTempPath()) ('rook-prime-kernel-' + $RunId)
$WheelhouseTargetAbs = [IO.Path]::GetFullPath($WheelhouseOut)
$OutputLockAbs = [IO.Path]::GetFullPath($OutputLock)
$MetadataOutAbs = [IO.Path]::GetFullPath($MetadataOut)
$WheelhouseParent = Split-Path -Parent $WheelhouseTargetAbs
$OutputLockParent = Split-Path -Parent $OutputLockAbs
$MetadataParent = Split-Path -Parent $MetadataOutAbs
New-Item -ItemType Directory -Path $Scratch -Force | Out-Null
New-Item -ItemType Directory -Path $WheelhouseParent -Force | Out-Null
$StagingWheelhouse = Join-Path $WheelhouseParent ('.kernel-wheelhouse-stage-' + $RunId)
$StagingLockDest = Join-Path $OutputLockParent ('.kernel-lock-stage-' + $RunId + '.txt')
$StagingMeta = Join-Path $MetadataParent ('.kernel-meta-stage-' + $RunId + '.json')

try {
    New-Item -ItemType Directory -Path $StagingWheelhouse -Force | Out-Null
    $WheelhouseAbs = (Resolve-Path -LiteralPath $StagingWheelhouse).Path

    # Copy prime-agent-runtime cleanly without touching the git worktree.
    $SrcCopy = Join-Path $Scratch 'prime-agent-runtime'
    New-Item -ItemType Directory -Path $SrcCopy -Force | Out-Null
    & $PythonExe -c "
import shutil, sys
src, dst = sys.argv[1], sys.argv[2]
def ignore(d, names):
    return {n for n in names if n in {'.venv', '__pycache__', '.pytest_cache', '.mypy_cache', '.ruff_cache', '.git', 'dist', 'build'} or n.endswith(('.pyc', '.egg-info'))}
shutil.copytree(src, dst, ignore=ignore, dirs_exist_ok=True)
" $PrimeRuntimeSource $SrcCopy
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed copying prime-agent-runtime source into scratch"
    }

    # Build prime-agent-runtime pure-Python wheel cleanly into WheelhouseOut.
    & $PythonExe -I -m pip wheel --no-deps --wheel-dir $WheelhouseAbs $SrcCopy
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed building prime-agent-runtime wheel"
    }

    # Build constraints file from requirements-third-party-lock.txt excluding mcp and installer tools.
    $ConstraintsFile = Join-Path $Scratch 'constraints.txt'
    $LockInfoFile = Join-Path $Scratch 'third_party_pins.json'
    & $PythonExe -c "
import json, re, sys
from pathlib import Path
src, c_out, j_out = Path(sys.argv[1]), Path(sys.argv[2]), Path(sys.argv[3])
excluded = {'mcp', 'pip', 'setuptools', 'uv'}
pins = {}
constraints = []
for raw in src.read_text(encoding='utf-8').splitlines():
    line = raw.strip()
    if not line or line.startswith('#'):
        continue
    m = re.fullmatch(r'([A-Za-z0-9][A-Za-z0-9._-]*)==([A-Za-z0-9.!+_-]+)\s+--hash=sha256:([a-fA-F0-9]{64})', line)
    if not m:
        raise SystemExit(f'Unsupported lock line: {line}')
    canon = re.sub(r'[-_.]+', '-', m.group(1)).lower()
    pins[canon] = {'version': m.group(2), 'sha256': m.group(3).lower()}
    if canon not in excluded:
        constraints.append(f'{canon}=={m.group(2)}')
c_out.write_text('\n'.join(constraints) + '\n', encoding='utf-8')
j_out.write_text(json.dumps(pins), encoding='utf-8')
" $ThirdPartyLock $ConstraintsFile $LockInfoFile
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed deriving constraints from $ThirdPartyLock"
    }

    $ReqsFile = Join-Path $Scratch 'kernel-requirements.txt'
    @(
        'mcp>=2.2,<3'
        'pyjwt>=2.15,<3'
        'opentelemetry-api>=1.45.1,<2'
        'tyro'
        'dill'
        'requests'
        'httpx'
        'pyyaml'
        'tomli'
        'python-dotenv'
        'pandas'
        'numpy'
        'scipy'
        'beautifulsoup4'
        'lxml'
        'pydantic'
        'pillow'
    ) | Set-Content -LiteralPath $ReqsFile -Encoding UTF8

    $DownloadArgs = @(
        '-I', '-m', 'pip', '--isolated', '--disable-pip-version-check', '--no-cache-dir',
        'download', '--only-binary=:all:',
        '--dest', $WheelhouseAbs,
        '-c', $ConstraintsFile,
        '-r', $ReqsFile
    )
    if ($SeedWheelhouse -and (Test-Path -LiteralPath $SeedWheelhouse -PathType Container)) {
        $DownloadArgs += @('--find-links', $SeedWheelhouse)
    }
    & $PythonExe @DownloadArgs
    if ($LASTEXITCODE -ne 0) {
        Fail "pip download failed (exit $LASTEXITCODE) resolving CPython 3.11 kernel closure against Rook constraints"
    }

    # Generate canonical hash lock in scratch + verify offline installation & probe before publishing.
    $VerifyVenv = Join-Path $Scratch 'verify-venv'
    & $PythonExe -m venv $VerifyVenv
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed creating verification venv"
    }
    $VerifyPython = Join-Path $VerifyVenv 'Scripts\python.exe'
    $StagingLock = Join-Path $Scratch 'requirements-prime-kernel-lock.txt'

    $MetaJson = & $PythonExe -c "
import hashlib, json, re, sys
from pathlib import Path

wheelhouse = Path(sys.argv[1])
third_party = json.loads(Path(sys.argv[2]).read_text(encoding='utf-8'))
lock_out = Path(sys.argv[3])

rows = []
runtime_wheel_sha = None
seen = {}
total_bytes = 0
delta_wheels = 0
delta_bytes = 0
delta_names = []

for whl in sorted(wheelhouse.glob('*.whl'), key=lambda p: p.name.lower()):
    parts = whl.name.split('-')
    if len(parts) < 5:
        raise SystemExit(f'Unexpected wheel filename: {whl.name}')
    canon = re.sub(r'[-_.]+', '-', parts[0]).lower()
    ver = parts[1].replace('_', '-')
    if canon in seen:
        raise SystemExit(f'Duplicate wheel for package {canon}: {seen[canon]} vs {whl.name}')
    seen[canon] = whl.name
    data = whl.read_bytes()
    sha_lower = hashlib.sha256(data).hexdigest().lower()
    sha_upper = sha_lower.upper()
    total_bytes += len(data)
    if canon == 'prime-agent-runtime':
        runtime_wheel_sha = sha_upper
    tp = third_party.get(canon)
    if tp is None or tp['version'] != ver or tp['sha256'] != sha_lower:
        delta_wheels += 1
        delta_bytes += len(data)
        delta_names.append(f'{canon}=={ver} ({whl.name}, {len(data)} bytes)')
    rows.append((canon, ver, sha_lower))

if not runtime_wheel_sha:
    raise SystemExit('prime-agent-runtime wheel missing from wheelhouse')

rows.sort(key=lambda r: r[0])
header = [
    '# Hash-locked CPython 3.11.9 / Windows x64 Prime Agent v0.10.8 kernel requirements.',
    '# Generated by scripts/python-runtime/build-prime-kernel-wheelhouse.ps1.',
    '# Aligned with installer/python-runtime/requirements-third-party-lock.txt.',
]
lines = header + [f'{n}=={v} --hash=sha256:{h}' for n, v, h in rows]
lock_bytes = ('\n'.join(lines) + '\n').encode('utf-8')
lock_out.write_bytes(lock_bytes)
kernel_lock_sha = hashlib.sha256(lock_bytes).hexdigest().upper()
kernel_env_id = hashlib.sha256(
    (json.dumps({
        'kernelLockSha256': kernel_lock_sha,
        'kernelPythonVersion': '3.11.9',
        'primeAgentRuntimeWheelSha256': runtime_wheel_sha,
    }, sort_keys=True, separators=(',', ':'), ensure_ascii=False) + '\n').encode('utf-8')
).hexdigest().upper()

print(json.dumps({
    'kernelEnvId': kernel_env_id,
    'kernelLockSha256': kernel_lock_sha,
    'primeAgentRuntimeWheelSha256': runtime_wheel_sha,
    'kernelPythonVersion': '3.11.9',
    'totalWheels': len(rows),
    'totalWheelhouseBytes': total_bytes,
    'deltaWheels': delta_wheels,
    'deltaWheelhouseBytes': delta_bytes,
    'deltaWheelNames': delta_names,
}))
" $WheelhouseAbs $LockInfoFile $StagingLock
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed emitting requirements-prime-kernel-lock.txt"
    }

    & $VerifyPython -I -m pip --isolated --disable-pip-version-check --no-cache-dir install `
        --no-index --find-links $WheelhouseAbs --require-hashes --no-deps -r $StagingLock
    if ($LASTEXITCODE -ne 0) {
        Fail "Offline verification install into scratch venv failed"
    }
    & $VerifyPython -I -m pip --isolated --disable-pip-version-check check
    if ($LASTEXITCODE -ne 0) {
        Fail "pip check failed on offline kernel venv"
    }

    $ProbeFile = Join-Path $Scratch 'probe_kernel.py'
    @'
import inspect
import rlm
from rlm import McpIntegration
import rlm.mcp as mcp
from rlm.harness import HarnessEntry

_harness_methods = [
    "create_memory", "update_memory", "delete_memory",
    "create_skill", "update_skill", "delete_skill",
    "create_subagent", "update_subagent", "delete_subagent",
    "create_prompt_note", "update_prompt_note", "delete_prompt_note",
    "record_refinement",
]
_mcp_discovery_methods = [
    "list_plugins", "search_plugins", "list_connections", "search_tools", "describe_tool",
]
assert callable(mcp.list_tools)
assert callable(mcp.call_tool)
assert all(callable(getattr(mcp, _m, None)) for _m in _mcp_discovery_methods)
assert callable(rlm.spawn) and hasattr(rlm, "rlm") and callable(rlm.rlm.spawn)
assert inspect.signature(rlm.spawn).parameters["name"].default is inspect.Parameter.empty
assert not hasattr(rlm, "run") and not hasattr(rlm.rlm, "run")
assert callable(rlm.end_turn) and callable(rlm.rlm.end_turn)
assert callable(rlm.host_request)
assert callable(rlm.find_models) and callable(rlm.rlm.find_models)
assert callable(rlm.create_session) and callable(rlm.rlm.create_session)
assert callable(rlm.progress_note) and callable(rlm.rlm.progress_note)
assert callable(rlm.rename) and callable(rlm.rlm.rename)
assert hasattr(rlm, "harness") and hasattr(rlm, "get_harness_state")
assert hasattr(rlm.rlm, "harness") and hasattr(rlm.rlm, "get_harness_state")
assert all(
    callable(getattr(_harness, _method, None))
    for _harness in (rlm.harness, rlm.rlm.harness)
    for _method in _harness_methods
)
assert "reference" in HarnessEntry.__dataclass_fields__
assert "scope" in HarnessEntry.__dataclass_fields__
assert "reference" in inspect.signature(rlm.harness.create_skill).parameters
assert "reference" in inspect.signature(rlm.harness.update_skill).parameters
assert "global_" in inspect.signature(rlm.harness.create_memory).parameters
assert "global_" in inspect.signature(rlm.get_harness_state).parameters
assert not hasattr(rlm, "background") and not hasattr(rlm.rlm, "background")
from rlm.bash import BashHandle, BashResult
assert callable(rlm.bash)
assert list(inspect.signature(rlm.bash).parameters) == ["command", "persistent", "unknown"]
assert callable(rlm.persistent_shells)
assert callable(rlm._set_completion_notices_wired)
assert all(callable(getattr(BashHandle, _m, None)) for _m in ("tail", "output", "poll", "kill"))
assert {"exit_code", "output", "duration"} <= set(BashResult.__dataclass_fields__)
import rlm.repl as _repl
assert callable(_repl.main) and callable(_repl.emit) and callable(_repl.host_request) and callable(_repl.is_active)
assert _repl.PROTOCOL_VERSION == 3
assert callable(rlm.emit)
assert not hasattr(rlm, "HOST_COMM_TARGET")
assert not hasattr(mcp, "install_shutdown_hook")

for mod in (
    "dill", "mcp", "jwt", "opentelemetry",
    "requests", "httpx", "yaml", "tomli", "dotenv",
    "pandas", "numpy", "scipy", "bs4", "lxml", "pydantic", "tyro", "PIL",
):
    __import__(mod)
print("KERNEL_READY_OK")
'@ | Set-Content -LiteralPath $ProbeFile -Encoding UTF8

    $SavedPyPath = $env:PYTHONPATH
    $SavedPyHome = $env:PYTHONHOME
    $SavedNoByte = $env:PYTHONDONTWRITEBYTECODE
    try {
        Remove-Item Env:PYTHONPATH -ErrorAction SilentlyContinue
        Remove-Item Env:PYTHONHOME -ErrorAction SilentlyContinue
        $env:PYTHONDONTWRITEBYTECODE = '1'
        $ProbeOut = (& $VerifyPython -P -s $ProbeFile | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $ProbeOut -ne 'KERNEL_READY_OK') {
            Fail "Kernel readiness probe failed: $ProbeOut"
        }
    }
    finally {
        $env:PYTHONPATH = $SavedPyPath
        $env:PYTHONHOME = $SavedPyHome
        $env:PYTHONDONTWRITEBYTECODE = $SavedNoByte
    }

    $ExpandedSiteBytes = ((Get-ChildItem -LiteralPath (Join-Path $VerifyVenv 'Lib\site-packages') -Recurse -File | Measure-Object Length -Sum).Sum)
    $ExpandedVenvBytes = ((Get-ChildItem -LiteralPath $VerifyVenv -Recurse -File | Measure-Object Length -Sum).Sum)

    New-Item -ItemType Directory -Path $OutputLockParent -Force | Out-Null
    New-Item -ItemType Directory -Path $MetadataParent -Force | Out-Null
    [IO.File]::WriteAllBytes($StagingLockDest, [IO.File]::ReadAllBytes($StagingLock))

    $Meta = $MetaJson | ConvertFrom-Json
    $Meta | Add-Member -NotePropertyName expandedSitePackagesBytes -NotePropertyValue ([int64]$ExpandedSiteBytes)
    $Meta | Add-Member -NotePropertyName expandedVenvBytes -NotePropertyValue ([int64]$ExpandedVenvBytes)
    $Meta | Add-Member -NotePropertyName lockFilePath -NotePropertyValue $OutputLockAbs
    $Meta | Add-Member -NotePropertyName wheelhousePath -NotePropertyValue $WheelhouseTargetAbs
    $Meta | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $StagingMeta -Encoding UTF8

    $BackupWheelhouse = $null
    $BackupLock = $null
    $BackupMeta = $null
    $PublishedWheelhouse = $false
    $PublishedLock = $false
    $PublishedMeta = $false
    try {
        if (Test-Path -LiteralPath $WheelhouseTargetAbs) {
            $BackupWheelhouse = Join-Path $WheelhouseParent ('.kernel-wheelhouse-bak-' + $RunId)
            [IO.Directory]::Move($WheelhouseTargetAbs, $BackupWheelhouse)
        }
        [IO.Directory]::Move($WheelhouseAbs, $WheelhouseTargetAbs)
        $PublishedWheelhouse = $true

        if (Test-Path -LiteralPath $OutputLockAbs) {
            $BackupLock = Join-Path $OutputLockParent ('.kernel-lock-bak-' + $RunId + '.txt')
            [IO.File]::Move($OutputLockAbs, $BackupLock)
        }
        [IO.File]::Move($StagingLockDest, $OutputLockAbs)
        $PublishedLock = $true

        if (Test-Path -LiteralPath $MetadataOutAbs) {
            $BackupMeta = Join-Path $MetadataParent ('.kernel-meta-bak-' + $RunId + '.json')
            [IO.File]::Move($MetadataOutAbs, $BackupMeta)
        }
        [IO.File]::Move($StagingMeta, $MetadataOutAbs)
        $PublishedMeta = $true
    }
    catch {
        if ($PublishedMeta -and (Test-Path -LiteralPath $MetadataOutAbs)) {
            Remove-Item -LiteralPath $MetadataOutAbs -Force -ErrorAction SilentlyContinue
        }
        if ($BackupMeta -and (Test-Path -LiteralPath $BackupMeta) -and -not (Test-Path -LiteralPath $MetadataOutAbs)) {
            [IO.File]::Move($BackupMeta, $MetadataOutAbs)
        }

        if ($PublishedLock -and (Test-Path -LiteralPath $OutputLockAbs)) {
            Remove-Item -LiteralPath $OutputLockAbs -Force -ErrorAction SilentlyContinue
        }
        if ($BackupLock -and (Test-Path -LiteralPath $BackupLock) -and -not (Test-Path -LiteralPath $OutputLockAbs)) {
            [IO.File]::Move($BackupLock, $OutputLockAbs)
        }

        if ($PublishedWheelhouse -and (Test-Path -LiteralPath $WheelhouseTargetAbs)) {
            Remove-Item -LiteralPath $WheelhouseTargetAbs -Recurse -Force -ErrorAction SilentlyContinue
        }
        if ($BackupWheelhouse -and (Test-Path -LiteralPath $BackupWheelhouse) -and -not (Test-Path -LiteralPath $WheelhouseTargetAbs)) {
            [IO.Directory]::Move($BackupWheelhouse, $WheelhouseTargetAbs)
        }
        throw
    }

    if ($BackupWheelhouse -and (Test-Path -LiteralPath $BackupWheelhouse)) {
        Remove-Item -LiteralPath $BackupWheelhouse -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($BackupLock -and (Test-Path -LiteralPath $BackupLock)) {
        Remove-Item -LiteralPath $BackupLock -Force -ErrorAction SilentlyContinue
    }
    if ($BackupMeta -and (Test-Path -LiteralPath $BackupMeta)) {
        Remove-Item -LiteralPath $BackupMeta -Force -ErrorAction SilentlyContinue
    }
    Write-Output ($Meta | ConvertTo-Json -Depth 4)
}
finally {
    foreach ($tempDir in @($Scratch, $StagingWheelhouse)) {
        if (Test-Path -LiteralPath $tempDir) {
            Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    foreach ($tempFile in @($StagingLockDest, $StagingMeta)) {
        if (Test-Path -LiteralPath $tempFile) {
            Remove-Item -LiteralPath $tempFile -Force -ErrorAction SilentlyContinue
        }
    }
}
