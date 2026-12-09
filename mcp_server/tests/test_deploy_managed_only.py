"""Managed-only entrypoint with disposable files and no real build/deployment."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import time

import pytest

REPO = Path(__file__).resolve().parents[2]
DEPLOY = REPO / "scripts/deploy-local-testing.ps1"
RUNTIMES = ("net8.0", "net7.0", "net48")
NEW_COMPANION = b"new companion\x00ROOK_GH_BRIDGE_ABI=19;\x00"
OLD_COMPANION = b"old companion\x00ROOK_GH_BRIDGE_ABI=19;\x00"
NATIVE_RHP = b"unrelated installed bytes\x00ROOK_GH_BRIDGE_ABI=19;\x00"
DRIVER = r"""
$ErrorActionPreference = 'Stop'
$tokens=$null; $errors=$null
$ast=[System.Management.Automation.Language.Parser]::ParseFile($env:TEST_DEPLOY,[ref]$tokens,[ref]$errors)
if ($errors.Count) { throw 'Deployment syntax failure' }
if ($ast.ParamBlock.Parameters.Name.VariablePath.UserPath -notcontains 'ManagedOnly') { throw 'Missing ManagedOnly mode' }
foreach ($fn in $ast.EndBlock.Statements | Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] }) {
    . ([scriptblock]::Create($fn.Extent.Text))
}
$RepoRoot=$env:TEST_ROOT
$PluginDir=Join-Path $RepoRoot 'installed/plugin'
$Configuration='Release'
$ManagedCompanionRuntimes=@('net8.0','net7.0','net48')
$ManagedOnly=$true
$NativeOnly=$PayloadOnly=$AllowRunning=$SkipBuild=$SkipChirpInstall=$UseRepoVenv=$LiveSmoke=$ManifestSmokeOnly=$false
$DevPythonRuntime=$PrimeRuntimePayload=$PythonBuildRoot=$RevitInstallDir=''
if ($env:TEST_OPTION) {
    $value=if ($env:TEST_OPTION -in @('DevPythonRuntime','PrimeRuntimePayload','PythonBuildRoot','RevitInstallDir')) { 'unused-fixture' } else { $true }
    Set-Variable -Name $env:TEST_OPTION -Value $value
}
if ($env:TEST_CASE -eq 'corrupt-copy') {
    function Copy-RequiredFile { param($Source,$Destination) Set-Content -LiteralPath $Destination -Value 'corrupt fixture copy' }
}
function Get-Process {
    [CmdletBinding()]
    param([string]$Name)
    if ($Name) { return }
    Add-Content (Join-Path $RepoRoot 'calls.txt') 'rhino-check'
    $checks=@(Get-Content (Join-Path $RepoRoot 'calls.txt') | Where-Object { $_ -eq 'rhino-check' }).Count
    if ($env:TEST_CASE -eq 'running' -or ($env:TEST_CASE -eq 'started-during-build' -and $checks -gt 1)) {
        [pscustomobject]@{ProcessName='Rhino';Id=123;Path='fixture'}
    }
}
function dotnet {
    Add-Content (Join-Path $RepoRoot 'calls.txt') ('build:'+($args | ConvertTo-Json -Compress))
    $global:LASTEXITCODE=if ($env:TEST_CASE -eq 'build-failed') { 1 } else { 0 }
}
function Get-PluginProductVersion { param($Path) '1.8.0.0' }
function Get-RegisteredNativePluginState {
    if ($env:TEST_CASE -eq 'registered-mismatched-abi') {
        return [pscustomobject]@{ Exists = $true; Path = (Join-Path $RepoRoot 'external/RookNative.rhp') }
    }
    return [pscustomobject]@{ Exists = $false; Path = $null }
}
# Any escape into another deployment mode is a test failure, never a real action.
foreach ($name in @('Resolve-DeployRuntimeContract','Invoke-NativeBuild',
    'Assert-RookBimBuildPrerequisites','Get-RunningRookMcpProcesses','Deploy-PluginPayload',
    'Deploy-CompanionPayload','Register-Plugins','Sync-AppPayload','Sync-ChirpPayload',
    'Assert-PrimeRuntimePayload','Sync-ReleasePythonPayload','Invoke-PostInstallConfig')) {
    Set-Item "Function:$name" ([scriptblock]::Create("throw 'Forbidden boundary: $name'"))
}
$statements=@($ast.EndBlock.Statements)
$start=0
while ($start -lt $statements.Count -and $statements[$start].Extent.Text -cne 'Set-Location $RepoRoot') { $start++ }
if ($start -eq $statements.Count) { throw 'Entrypoint not found' }
& ([scriptblock]::Create(($statements[$start..($statements.Count-1)].Extent.Text -join "`n")))
"""


def _resolve_pwsh() -> str:
    for candidate in (
        shutil.which("pwsh"),
        "C:/Program Files/PowerShell/7/pwsh.exe",
        shutil.which("powershell"),
    ):
        if candidate and Path(candidate).exists():
            return candidate
    raise FileNotFoundError("Neither pwsh nor powershell executable was found")


def fixture(tmp_path):
    bridge_files = {
        "src/Rook/Rook.csproj": "<Project />\n",
        "src/RookCad/RookCad.csproj": "<Project />\n",
        "src/RookNative/Handlers/GrasshopperProxyHandler.cpp": "constexpr int kGhBridgeAbiVersion = 19;\n",
        "src/RookNative/Handlers/GrasshopperProxyHandler.h": "// fixture bridge header\n",
        "src/Rook/InternalBridge/NativeGhBridgeRegistrar.cs": "private const int BridgeAbiVersion = 19;\n",
    }
    earlier = time.time() - 60
    for rel_path, content in bridge_files.items():
        fpath = tmp_path / rel_path
        fpath.parent.mkdir(parents=True, exist_ok=True)
        fpath.write_text(content, encoding="utf-8")
        if rel_path.endswith((".cpp", ".h", ".cs")):
            os.utime(fpath, (earlier, earlier))

    for runtime in RUNTIMES:
        source = tmp_path / f"src/Rook/bin/Release/{runtime}"
        installed = tmp_path / f"installed/plugin/{runtime}"
        for root in (source, installed):
            root.mkdir(parents=True)
            for name in ("Rook.deps.json", "Rook.runtimeconfig.json", "Dependency.dll",
                         "runtimes/win-x64/native/WebView2Loader.dll"):
                file = root / name
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(b"unchanged dependency")
            (root / "Rook.rhp").write_bytes(NEW_COMPANION if root == source else OLD_COMPANION)
            (root / "Rook.pdb").write_bytes(b"new symbols" if root == source else b"old symbols")
            (root / "RookBim.dll").write_bytes(b"stale build BIM" if root == source else b"installed BIM")
            if runtime == "net8.0":
                (root / "RookCad.dll").write_bytes(b"unchanged rookcad")
        (installed / "RookChatService.json").write_bytes(b"preserved service identity")
    for name in ("plugin/RookNative.rhp", "plugin/ffmpeg/ffmpeg.exe", "app/prime/current.json",
                 "app/chirp/config", "venv/python.exe", "config/client.json"):
        file = tmp_path / "installed" / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(NATIVE_RHP if name == "plugin/RookNative.rhp" else b"unrelated installed bytes")


def snapshot(tmp_path):
    return {p.relative_to(tmp_path / "installed").as_posix(): p.read_bytes()
            for p in (tmp_path / "installed").rglob("*") if p.is_file()}


def run(tmp_path, case="valid", option=""):
    env = os.environ | {"TEST_DEPLOY": str(DEPLOY), "TEST_ROOT": str(tmp_path),
                        "TEST_CASE": case, "TEST_OPTION": option}
    result = subprocess.run([_resolve_pwsh(), "-NoProfile", "-Command", DRIVER],
                            env=env, capture_output=True, text=True, timeout=30)
    calls = tmp_path / "calls.txt"
    return result, calls.read_text().splitlines() if calls.exists() else []


@pytest.mark.parametrize("skip", [False, True])
def test_managed_entrypoint_changes_only_companion_and_symbols(tmp_path, skip):
    fixture(tmp_path)
    before = snapshot(tmp_path)
    result, calls = run(tmp_path, option="SkipBuild" if skip else "")
    assert result.returncode == 0, result.stdout + result.stderr
    after = snapshot(tmp_path)
    expected = dict(before)
    for runtime in RUNTIMES:
        expected[f"plugin/{runtime}/Rook.rhp"] = NEW_COMPANION
        expected[f"plugin/{runtime}/Rook.pdb"] = b"new symbols"
    assert after == expected
    builds = [json.loads(c.removeprefix("build:")) for c in calls if c.startswith("build:")]
    if skip:
        assert builds == []
    else:
        assert len(builds) == 1
        assert Path(builds[0][1]) == tmp_path / "src/Rook/Rook.csproj"
        assert builds[0][0] == "build"
        assert "--no-restore" in builds[0]
        assert "-p:RhinoPluginDir=" in builds[0]
    assert calls[0] == calls[-1] == "rhino-check"
    assert "SHA256" in result.stdout


@pytest.mark.parametrize("case", ["running", "started-during-build", "build-failed",
                                  "missing-source", "missing-installed", "changed-dependency",
                                  "missing-dependency", "changed-runtime-asset", "mismatched-abi",
                                  "registered-mismatched-abi"])
def test_refusal_precedes_any_installed_write(tmp_path, case):
    fixture(tmp_path)
    source = tmp_path / "src/Rook/bin/Release/net48"
    installed = tmp_path / "installed/plugin/net48"
    if case == "missing-source":
        (source / "Rook.rhp").unlink()
    elif case == "missing-installed":
        (installed / "Rook.rhp").unlink()
    elif case == "changed-dependency":
        (source / "Dependency.dll").write_bytes(b"new incompatible dependency")
    elif case == "missing-dependency":
        (installed / "Dependency.dll").unlink()
    elif case == "changed-runtime-asset":
        (source / "runtimes/win-x64/native/WebView2Loader.dll").write_bytes(b"changed")
    elif case == "mismatched-abi":
        (tmp_path / "installed/plugin/RookNative.rhp").write_bytes(b"abi18 native\x00ROOK_GH_BRIDGE_ABI=18;\x00")
    elif case == "registered-mismatched-abi":
        ext_rhp = tmp_path / "external/RookNative.rhp"
        ext_rhp.parent.mkdir(parents=True, exist_ok=True)
        ext_rhp.write_bytes(b"abi18 registered\x00ROOK_GH_BRIDGE_ABI=18;\x00")
    before = snapshot(tmp_path)
    result, calls = run(tmp_path, case)
    assert result.returncode != 0
    expected_error = {
        "running": "Refusing plugin deploy while Rhino is running",
        "started-during-build": "Refusing plugin deploy while Rhino is running",
        "build-failed": "Managed build failed",
        "missing-source": "Managed-only requires existing build and installed companions",
        "missing-installed": "Managed-only requires existing build and installed companions",
        "changed-dependency": "Managed-only dependency differs",
        "missing-dependency": "Managed-only dependency differs",
        "changed-runtime-asset": "Managed-only dependency differs",
        "mismatched-abi": "Managed-only bridge ABI mismatch",
        "registered-mismatched-abi": "Managed-only bridge ABI mismatch",
    }[case]
    assert expected_error in result.stderr, result.stderr
    assert snapshot(tmp_path) == before
    if case == "running":
        assert not any(c.startswith("build:") for c in calls)


@pytest.mark.parametrize("option", ["NativeOnly", "PayloadOnly", "AllowRunning", "LiveSmoke",
                                    "UseRepoVenv", "ManifestSmokeOnly", "SkipChirpInstall",
                                    "DevPythonRuntime", "PrimeRuntimePayload", "PythonBuildRoot", "RevitInstallDir"])
def test_conflicting_modes_refuse_before_build_or_copy(tmp_path, option):
    fixture(tmp_path)
    before = snapshot(tmp_path)
    result, calls = run(tmp_path, option=option)
    assert result.returncode != 0
    assert "-ManagedOnly" in result.stderr
    assert calls == []
    assert snapshot(tmp_path) == before


def test_installed_byte_mismatch_cannot_report_success(tmp_path):
    fixture(tmp_path)
    result, _ = run(tmp_path, "corrupt-copy")
    assert result.returncode != 0
    assert "Managed-only installed byte verification failed" in result.stderr
    assert "Managed-only deploy complete" not in result.stdout
    assert (tmp_path / "installed/plugin/net7.0/Rook.rhp").read_bytes() == OLD_COMPANION


def test_existing_msbuild_autodeploy_respects_explicit_empty_location():
    from xml.etree import ElementTree
    project = ElementTree.parse(REPO / "src/Rook/Rook.csproj")
    target = project.find(".//Target[@Name='DeployToRhino']")
    assert "Exists('$(RhinoPluginDir)')" in target.attrib["Condition"]
    # Evaluate properties only: no target, build, restore or installed file copy.
    result = subprocess.run([
        "C:/Program Files/dotnet/dotnet.exe", "msbuild", str(REPO / "src/Rook/Rook.csproj"),
        "-p:Configuration=Release", "-p:TargetFramework=net8.0", "-p:RhinoPluginDir=",
        "-getProperty:RhinoPluginDir",
    ], capture_output=True, text=True, timeout=30)
    assert result.returncode == 0, result.stdout + result.stderr
    assert result.stdout.strip() == ""
