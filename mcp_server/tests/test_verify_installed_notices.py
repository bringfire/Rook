"""The release-smoke check of installed notices (scripts/verify_installed_notices.py, #598).

Uses independent per-host expectations (never derived circularly from THIRD_PARTY_NOTICES.txt)
to exercise MCP-only, Rhino 8-only, Rhino 9-only, dual-host, and isolated CPython execution.
"""

from __future__ import annotations

import importlib.util
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
STAGED_CPYTHON = REPO / "installer" / "runtime" / "python" / "cpython-3.11.9" / "python.exe"
BUNDLED_CPYTHON = (
    STAGED_CPYTHON
    if STAGED_CPYTHON.exists()
    else Path(os.environ.get("LOCALAPPDATA", "")) / "Rook" / "python" / "cpython-3.11.9" / "python.exe"
)

# Independent 15-file per-host notice table (relative dest under host root -> repo relative source).
EXPECTED_HOST_NOTICE_FILES: tuple[tuple[str, str], ...] = (
    ("notices/occt/LICENSE_LGPL_21.txt", "third_party/occt/LICENSE_LGPL_21.txt"),
    ("notices/occt/OCCT_LGPL_EXCEPTION.txt", "third_party/occt/OCCT_LGPL_EXCEPTION.txt"),
    ("notices/occt/NOTICE.OCCT.txt", "third_party/occt/NOTICE.OCCT.txt"),
    ("notices/occt/SOURCE.OCCT.txt", "third_party/occt/SOURCE.OCCT.txt"),
    ("notices/cpp-httplib/LICENSE", "src/RookNative/vendor/httplib/LICENSE"),
    ("notices/nlohmann-json/LICENSE.MIT", "src/RookNative/vendor/nlohmann/LICENSE.MIT"),
    ("notices/fonts/OFL-Archivo.txt", "src/Rook/UI/Vision/Resources/fonts/OFL-Archivo.txt"),
    ("notices/fonts/OFL-CormorantGaramond.txt", "src/Rook/UI/Vision/Resources/fonts/OFL-CormorantGaramond.txt"),
    ("notices/fonts/OFL-EBGaramond.txt", "src/Rook/UI/Vision/Resources/fonts/OFL-EBGaramond.txt"),
    ("notices/fonts/OFL-JetBrainsMono.txt", "src/Rook/UI/Vision/Resources/fonts/OFL-JetBrainsMono.txt"),
    ("notices/fonts/SOURCES.md", "src/Rook/UI/Vision/Resources/fonts/SOURCES.md"),
    ("ffmpeg/LICENSE.FFmpeg.txt", "third_party/ffmpeg/LICENSE.FFmpeg.txt"),
    ("ffmpeg/LICENSE.zlib.txt", "third_party/ffmpeg/LICENSE.zlib.txt"),
    ("ffmpeg/NOTICE.FFmpeg.txt", "third_party/ffmpeg/NOTICE.FFmpeg.txt"),
    ("ffmpeg/SOURCE.FFmpeg.txt", "third_party/ffmpeg/SOURCE.FFmpeg.txt"),
)


def load_checker():
    spec = importlib.util.spec_from_file_location("verify_installed_notices", REPO / "scripts/verify_installed_notices.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def _write_fake_prime_runtime(runtimes_root: Path, schema: int, runtime_id: str) -> Path:
    runtime = runtimes_root / runtime_id
    runtime.mkdir(parents=True, exist_ok=True)
    (runtime / "runtime-manifest.json").write_text(
        json.dumps({"schemaVersion": schema}), encoding="utf-8"
    )
    relatives = ["notices/prime-agent/LICENSE"]
    if schema == 1:
        relatives.extend(["tools/uv/LICENSE-MIT", "tools/uv/LICENSE-APACHE"])
    else:
        relatives.append("notices/prime-agent/THIRD-PARTY-NOTICES.txt")
    for relative in relatives:
        (runtime / relative).parent.mkdir(parents=True, exist_ok=True)
        (runtime / relative).write_text("licence\n", encoding="utf-8")
    return runtime


def _copy_host_notices(host_root: Path) -> None:
    host_root.mkdir(parents=True, exist_ok=True)
    (host_root / "RookNative.rhp").write_bytes(b"MZ")
    for rel_dest, rel_src in EXPECTED_HOST_NOTICE_FILES:
        dst = host_root / rel_dest
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(REPO / rel_src, dst)


def fake_install(
    tmp_path: Path,
    *,
    rhino8: bool = True,
    rhino9: bool = True,
    rhino9_version: str = "1.8.0",
    inactive_rhino9_version: str | None = None,
    mcp: bool = True,
    prime_schemas: tuple[int, ...] = (2,),
) -> tuple[Path, Path]:
    """Lay out installed notices using independent expectations."""
    appdata, localappdata = tmp_path / "Roaming", tmp_path / "Local"
    app_dir = localappdata / "Rook" / "app"
    app_dir.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(REPO / "LICENSE", app_dir / "LICENSE")
    shutil.copyfile(REPO / "installer/THIRD_PARTY_NOTICES.txt", app_dir / "THIRD_PARTY_NOTICES.txt")

    if rhino8:
        _copy_host_notices(appdata / "McNeel/Rhinoceros/8.0/Plug-ins/RookNative")

    if rhino9:
        r9_root = appdata / "McNeel/Rhinoceros/packages/9.0/Rook"
        r9_root.mkdir(parents=True, exist_ok=True)
        (r9_root / "manifest.txt").write_text(f"{rhino9_version}\n", encoding="utf-8")
        _copy_host_notices(r9_root / rhino9_version)
        if inactive_rhino9_version:
            inactive_dir = r9_root / inactive_rhino9_version
            inactive_dir.mkdir(parents=True, exist_ok=True)
            (inactive_dir / "RookNative.rhp").write_bytes(b"OLD")

    if mcp:
        runtimes_root = app_dir / "prime/runtimes"
        for idx, schema in enumerate(prime_schemas, start=1):
            fill = "A" if schema == 1 else "B" if schema == 2 else str(idx)
            _write_fake_prime_runtime(runtimes_root, schema, fill * 63 + str(idx))
        python = localappdata / "Rook/python/cpython-3.11.9"
        python.mkdir(parents=True)
        (python / "python.exe").write_bytes(b"MZ")
        (python / "LICENSE.txt").write_text("PSF\n", encoding="utf-8")
        (app_dir / "python-runtime-manifest.json").write_text("{}", encoding="utf-8")

    return appdata, localappdata


@pytest.mark.parametrize(
    ("rhino8", "rhino9", "mcp", "prime_schemas", "inactive_r9"),
    [
        (False, False, True, (2,), None),
        (True, False, True, (2,), None),
        (False, True, True, (2,), None),
        (True, True, False, (), None),
        (True, True, True, (2,), "1.7.9"),
        (True, True, True, (1,), None),
        (True, True, True, (1, 2), None),
    ],
    ids=[
        "mcp-only",
        "rhino8-only",
        "rhino9-only",
        "pluginsonly-dual-host",
        "dual-host-v2-with-inactive-r9",
        "dual-host-v1-only",
        "dual-host-upgrade-v1-and-v2",
    ],
)
def test_a_complete_installation_verifies(
    tmp_path: Path,
    rhino8: bool,
    rhino9: bool,
    mcp: bool,
    prime_schemas: tuple[int, ...],
    inactive_r9: str | None,
) -> None:
    checker = load_checker()
    appdata, localappdata = fake_install(
        tmp_path,
        rhino8=rhino8,
        rhino9=rhino9,
        inactive_rhino9_version=inactive_r9,
        mcp=mcp,
        prime_schemas=prime_schemas,
    )
    evidence = checker.verify(REPO, appdata, localappdata)
    assert evidence["ok"], [r for r in evidence["results"] if r["status"] != "ok"]

    direct = [r for r in evidence["results"] if not r["label"].startswith("when installed")]
    assert len(direct) == 2 and all(r["installed_sha256"] == r["expected_sha256"] for r in direct)

    r8_rows = [r for r in evidence["results"] if r["label"] == "when installed: Rhino 8 plugins"]
    r9_rows = [r for r in evidence["results"] if r["label"] == "when installed: Rhino 9 plugins"]
    assert len(r8_rows) == 15 and all(r["payload_present"] is rhino8 for r in r8_rows)
    assert len(r9_rows) == 15 and all(r["payload_present"] is rhino9 for r in r9_rows)
    if rhino8:
        assert all(r["installed_sha256"] == r["expected_sha256"] for r in r8_rows)
    if rhino9:
        assert all(r["installed_sha256"] == r["expected_sha256"] and r["active_version"] == "1.8.0" for r in r9_rows)

    prime = [r for r in evidence["results"] if "Prime" in r["label"]]
    for r in prime:
        mechanism = r["label"].split(":", 1)[1].strip()
        expected_present = mcp and (
            mechanism == "Prime runtime payload"
            or (mechanism == "Prime runtime payload v1" and 1 in prime_schemas)
            or (mechanism == "Prime runtime payload v2" and 2 in prime_schemas)
        )
        assert r["payload_present"] is expected_present


def test_inactive_rhino9_manifest_pointer_without_rhino9_native_skips_r9_notices(tmp_path: Path) -> None:
    checker = load_checker()
    appdata, localappdata = fake_install(tmp_path, rhino8=False, rhino9=False, mcp=True)
    r9_root = appdata / "McNeel/Rhinoceros/packages/9.0/Rook"
    (r9_root / "1.8.0").mkdir(parents=True)
    (r9_root / "manifest.txt").write_text("1.8.0\n", encoding="utf-8")

    evidence = checker.verify(REPO, appdata, localappdata)
    assert evidence["ok"]
    r9_rows = [r for r in evidence["results"] if r["label"] == "when installed: Rhino 9 plugins"]
    assert len(r9_rows) == 15 and all(r["payload_present"] is False and r["status"] == "ok" for r in r9_rows)


@pytest.mark.parametrize(
    ("host", "damage"),
    [
        ("rhino8", "missing"),
        ("rhino8", "differs"),
        ("rhino9", "missing"),
        ("rhino9", "differs"),
    ],
)
def test_missing_or_altered_host_notice_fails(tmp_path: Path, host: str, damage: str) -> None:
    checker = load_checker()
    appdata, localappdata = fake_install(tmp_path, rhino8=True, rhino9=True, mcp=True)
    if host == "rhino8":
        target = appdata / "McNeel/Rhinoceros/8.0/Plug-ins/RookNative/notices/occt/LICENSE_LGPL_21.txt"
    else:
        target = appdata / "McNeel/Rhinoceros/packages/9.0/Rook/1.8.0/notices/cpp-httplib/LICENSE"

    if damage == "missing":
        target.unlink()
    else:
        target.write_bytes(target.read_bytes().replace(b"\n", b"\r\n"))

    output = tmp_path / "evidence.json"
    exit_code = checker.main(["--output", str(output), "--appdata", str(appdata), "--localappdata", str(localappdata)])
    evidence = json.loads(output.read_text(encoding="utf-8"))
    assert exit_code == 1 and evidence["ok"] is False
    assert any(r["status"] == damage and r["payload_present"] is True for r in evidence["results"])


@pytest.mark.parametrize(
    "bad_manifest_bytes",
    [
        b"1.8.0 \n",
        b"../escape\n",
        b"CON\n",
        b"\xff\xfeinvalid\n",
        None,  # directory instead of regular file
    ],
    ids=["trailing-space", "traversal", "reserved-device-name", "malformed-utf8", "non-file-dir"],
)
def test_invalid_rhino9_manifest_pointer_fails(tmp_path: Path, bad_manifest_bytes: bytes | None) -> None:
    checker = load_checker()
    appdata, localappdata = fake_install(tmp_path, rhino8=False, rhino9=False, mcp=True)
    r9_root = appdata / "McNeel/Rhinoceros/packages/9.0/Rook"
    r9_root.mkdir(parents=True, exist_ok=True)
    manifest_path = r9_root / "manifest.txt"
    if bad_manifest_bytes is None:
        manifest_path.mkdir()
    else:
        manifest_path.write_bytes(bad_manifest_bytes)

    evidence = checker.verify(REPO, appdata, localappdata)
    assert evidence["ok"] is False
    r9_rows = [r for r in evidence["results"] if r["label"] == "when installed: Rhino 9 plugins"]
    assert len(r9_rows) == 15 and all(r["status"] == "invalid-manifest" for r in r9_rows)


def test_missing_iss_mapping_fails_even_when_host_absent(tmp_path: Path) -> None:
    checker = load_checker()
    repo_copy = tmp_path / "repo"
    shutil.copytree(REPO / "installer", repo_copy / "installer", dirs_exist_ok=True)
    shutil.copytree(REPO / "third_party/occt", repo_copy / "third_party/occt", dirs_exist_ok=True)
    shutil.copytree(REPO / "third_party/ffmpeg", repo_copy / "third_party/ffmpeg", dirs_exist_ok=True)
    shutil.copytree(REPO / "src/RookNative/vendor", repo_copy / "src/RookNative/vendor", dirs_exist_ok=True)
    shutil.copytree(REPO / "src/Rook/UI/Vision/Resources/fonts", repo_copy / "src/Rook/UI/Vision/Resources/fonts", dirs_exist_ok=True)
    shutil.copyfile(REPO / "LICENSE", repo_copy / "LICENSE")

    # Drop one Rhino 9 font notice from the repo copy's .iss while Rhino 9 is NOT installed on disk.
    iss_path = repo_copy / "installer/RookSetup.iss"
    iss_lines = [
        line for line in iss_path.read_text(encoding="utf-8-sig").splitlines()
        if not (r"OFL-Archivo.txt" in line and r"packages\9.0\.rook-stage" in line)
    ]
    iss_path.write_text("\n".join(iss_lines) + "\n", encoding="utf-8-sig")

    appdata, localappdata = fake_install(tmp_path / "disk", rhino8=False, rhino9=False, mcp=True)
    evidence = checker.verify(repo_copy, appdata, localappdata)
    assert evidence["ok"] is False
    bad = [r for r in evidence["results"] if r["status"] == "not-in-iss"]
    assert len(bad) == 1 and "OFL-Archivo.txt" in bad[0]["installed"]


@pytest.mark.parametrize(
    ("damage", "prime_schemas"),
    [
        ("prime-notice-missing", (2,)),
        ("v2-consolidated-missing", (2,)),
        ("v2-consolidated-missing-even-with-v1", (1, 2)),
        ("v1-uv-missing-even-with-v2", (1, 2)),
    ],
)
def test_a_missing_prime_notice_fails(
    tmp_path: Path, damage: str, prime_schemas: tuple[int, ...]
) -> None:
    checker = load_checker()
    appdata, localappdata = fake_install(tmp_path, rhino8=True, rhino9=False, mcp=True, prime_schemas=prime_schemas)
    runtimes = localappdata / "Rook/app/prime/runtimes"
    if damage == "prime-notice-missing":
        next(runtimes.glob("*/notices/prime-agent/LICENSE")).unlink()
    elif damage in {"v2-consolidated-missing", "v2-consolidated-missing-even-with-v1"}:
        next(runtimes.glob("*/notices/prime-agent/THIRD-PARTY-NOTICES.txt")).unlink()
    else:
        next(runtimes.glob("*/tools/uv/LICENSE-MIT")).unlink()
    output = tmp_path / "evidence.json"
    exit_code = checker.main(["--output", str(output), "--appdata", str(appdata), "--localappdata", str(localappdata)])
    evidence = json.loads(output.read_text(encoding="utf-8"))
    assert exit_code == 1 and evidence["ok"] is False
    assert any(r["status"] == "missing" for r in evidence["results"])


def test_isolated_bundled_cpython_runs_verify_installed_notices(tmp_path: Path) -> None:
    if not BUNDLED_CPYTHON.is_file():
        pytest.skip(f"Bundled stdlib CPython not found at {BUNDLED_CPYTHON}")
    appdata, localappdata = fake_install(tmp_path, rhino8=True, rhino9=True, mcp=True)
    output = tmp_path / "isolated-evidence.json"
    env = {k: v for k, v in os.environ.items() if k not in {"PYTHONPATH", "PYTHONHOME"}}
    proc = subprocess.run(
        [
            str(BUNDLED_CPYTHON),
            "-I",
            str(REPO / "scripts/verify_installed_notices.py"),
            "--appdata",
            str(appdata),
            "--localappdata",
            str(localappdata),
            "--output",
            str(output),
        ],
        env=env,
        capture_output=True,
        text=True,
        check=False,
    )
    assert proc.returncode == 0, proc.stderr + proc.stdout
    evidence = json.loads(output.read_text(encoding="utf-8"))
    assert evidence["ok"] is True


def test_release_skill_runs_the_installed_notice_check_in_step_8() -> None:
    for skill in (REPO / ".claude/skills/build-release/SKILL.md", REPO / ".agents/skills/build-release/SKILL.md"):
        text = skill.read_text(encoding="utf-8")
        step8 = text.split("## Step 8", 1)[1].split("## Step 9", 1)[0]
        assert "scripts\\verify_installed_notices.py --output installer\\output\\installed-notices-" in step8
        assert "installed-notices-" in text.split("## Step 9", 1)[1], "the evidence must be kept with the release record"
