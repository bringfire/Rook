"""Tests for Step 5A doctor.py Rhino 9 canonical checklist, steady-state 4-way agreement,
stdlib-only bundled CPython candidate execution, and post_install --skip-chat-manifest.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
from pathlib import Path

import pytest

SRC_DIR = Path(__file__).resolve().parents[1] / "src"
REPO_ROOT = Path(__file__).resolve().parents[2]
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))

from rook import doctor


def _touch(path: Path, content: str = "ok") -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")
    return path


def _populate_valid_rhino9_tree(pkg_dir: Path, version: str = "1.8.0", *, with_chat: bool = True) -> Path:
    _touch(pkg_dir / "manifest.yml", f"name: Rook\nversion: {version}\nauthors:\n- Bringfire\n")
    _touch(pkg_dir / "RookNative.rhp", "ROOK_GH_BRIDGE_ABI=19;ROOK_GH2_BRIDGE_ABI=1;")
    for rel in (
        list(doctor._RHINO9_ROOT_VC143_DLLS)
        + list(doctor._RHINO9_ROOT_OCCT_DLLS)
        + list(doctor._RHINO9_ROOT_FFMPEG_FILES)
    ):
        _touch(pkg_dir / rel, "bin")

    for rel in doctor._RHINO9_NET8_REQUIRED_FILES:
        p = pkg_dir / rel
        if rel == "net8.0/Rook.deps.json":
            _touch(p, '{"runtimeTarget": {"name": ".NETCoreApp,Version=v8.0"}}')
        elif rel == "net8.0/Rook.runtimeconfig.json":
            _touch(p, '{"runtimeOptions": {"tfm": "net8.0"}}')
        elif rel == "net8.0/vision-models/fal/catalog.json":
            _touch(p, '{"schema_version": 1, "definitions": ["flux-dev.json"]}')
            _touch(pkg_dir / "net8.0" / "vision-models" / "fal" / "flux-dev.json", '{"model_id": "flux-dev"}')
        else:
            _touch(p, "bin")

    if with_chat:
        chat_payload = json.dumps({"module": "rook.agent.chat.service_main", "pythonPath": sys.executable})
        _touch(pkg_dir / "RookChatService.json", chat_payload)
        _touch(pkg_dir / "net8.0" / "RookChatService.json", chat_payload)
    return pkg_dir


@pytest.mark.parametrize(
    "bad",
    ["", "1.8.0.", "1.8.0 ", "../1.8.0", "manifest", "manifest.txt", "manifest.yml", "CON", "con.1", "COM1", "LPT2", "a/b"],
)
def test_validate_package_version_segment_rejects_unsafe_names(tmp_path: Path, bad: str):
    with pytest.raises(ValueError):
        doctor._validate_package_version_segment(bad, container_root=tmp_path)


def test_validate_package_version_segment_accepts_semver_like(tmp_path: Path):
    assert doctor._validate_package_version_segment("1.8.0", container_root=tmp_path) == "1.8.0"
    assert doctor._validate_package_version_segment("1.9.0-rc.1", container_root=tmp_path) == "1.9.0-rc.1"


def test_rhino9_candidate_checklist_positive_and_negative_cases(tmp_path: Path, monkeypatch):
    monkeypatch.setenv("ROOK_DATA_DIR", str(tmp_path / "data"))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install"))
    (tmp_path / "install").mkdir(parents=True, exist_ok=True)

    stage_parent = tmp_path / "stage"
    valid_dir = _populate_valid_rhino9_tree(stage_parent / "1.8.0", "1.8.0", with_chat=True)
    res_ok = doctor.run_doctor(
        rhino9_candidate_dir=valid_dir,
        rhino9_candidate_version="1.8.0",
        check_chat_manifests=True,
        skip_handshake=True,
    )
    assert res_ok.ok is True, [c for c in res_ok.checks if not c.ok]

    # Negative 1: missing WebView2Loader.dll
    bad_wv2 = _populate_valid_rhino9_tree(tmp_path / "s2" / "1.8.0", "1.8.0")
    (bad_wv2 / "net8.0" / "runtimes" / "win-x64" / "native" / "WebView2Loader.dll").unlink()
    res_wv2 = doctor.run_doctor(
        rhino9_candidate_dir=bad_wv2,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_wv2.ok is False

    # Negative 2: catalog.json references missing definition JSON
    bad_fal = _populate_valid_rhino9_tree(tmp_path / "s3" / "1.8.0", "1.8.0")
    (bad_fal / "net8.0" / "vision-models" / "fal" / "flux-dev.json").unlink()
    res_fal = doctor.run_doctor(
        rhino9_candidate_dir=bad_fal,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_fal.ok is False

    # Negative 3: leaked Autodesk DLL anywhere in tree
    bad_cad = _populate_valid_rhino9_tree(tmp_path / "s4" / "1.8.0", "1.8.0")
    _touch(bad_cad / "net8.0" / "runtimes" / "acdbmgd.dll", "leak")
    res_cad = doctor.run_doctor(
        rhino9_candidate_dir=bad_cad,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_cad.ok is False

    # Negative 4: misplaced RookCad.dll outside net8.0/
    bad_cad_loc = _populate_valid_rhino9_tree(tmp_path / "s5" / "1.8.0", "1.8.0")
    _touch(bad_cad_loc / "RookCad.dll", "wrong place")
    res_cad_loc = doctor.run_doctor(
        rhino9_candidate_dir=bad_cad_loc,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_cad_loc.ok is False

    # Negative 5: leaked Revit host DLL anywhere in tree
    bad_revit = _populate_valid_rhino9_tree(tmp_path / "s6" / "1.8.0", "1.8.0")
    _touch(bad_revit / "net8.0" / "RevitAPI.dll", "leak")
    res_revit = doctor.run_doctor(
        rhino9_candidate_dir=bad_revit,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_revit.ok is False

    # Negative 6: misplaced RookBim.dll outside net8.0/
    bad_bim_loc = _populate_valid_rhino9_tree(tmp_path / "s7" / "1.8.0", "1.8.0")
    _touch(bad_bim_loc / "RookBim.dll", "wrong place")
    res_bim_loc = doctor.run_doctor(
        rhino9_candidate_dir=bad_bim_loc,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_bim_loc.ok is False

    # Negative 7: missing net8.0/RookBim.dll
    bad_bim_missing = _populate_valid_rhino9_tree(tmp_path / "s8" / "1.8.0", "1.8.0")
    (bad_bim_missing / "net8.0" / "RookBim.dll").unlink()
    res_bim_missing = doctor.run_doctor(
        rhino9_candidate_dir=bad_bim_missing,
        rhino9_candidate_version="1.8.0",
        skip_handshake=True,
    )
    assert res_bim_missing.ok is False


def test_rhino9_steady_state_4way_and_generic_plugins_dual_host_compat(tmp_path: Path, monkeypatch):
    appdata = tmp_path / "appdata"
    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("ROOK_DATA_DIR", str(tmp_path / "data"))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install"))
    (tmp_path / "install").mkdir(parents=True, exist_ok=True)

    # Set up valid Rhino 8 only, with both Rhino 8 and 9 detected in HKLM.
    r8_dir = appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    _touch(r8_dir / "RookNative.rhp", "native")
    for rt in doctor.MANAGED_COMPANION_RUNTIMES:
        _touch(r8_dir / rt / "Rook.rhp", rt)

    monkeypatch.setattr(doctor, "detect_installed_rhino_hosts", lambda: {"8": Path("r8"), "9": Path("r9")})
    monkeypatch.setattr(doctor, "_read_hkcu_plugin_state", lambda h, g: (None, None))

    # Generic --plugins passes on 8+9 machine when only 8 is deployed!
    res_generic = doctor.run_doctor(check_plugins=True, skip_handshake=True)
    assert res_generic.ok is True, [c for c in res_generic.checks if not c.ok]
    assert any(c.name == "Rhino 9 plugins" and c.value == "not_installed" for c in res_generic.checks)

    # Explicit --rhino9 fails fatally when not deployed!
    res_r9_req = doctor.run_doctor(check_rhino9=True, skip_handshake=True)
    assert res_r9_req.ok is False

    # Set up Rhino 9 steady state and verify 4-way mismatch check (wrong LoadProtection).
    pkg_base = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    active_dir = _populate_valid_rhino9_tree(pkg_base / "1.8.0", "1.8.0", with_chat=True)
    _touch(pkg_base / "manifest.txt", "1.8.0\n")

    def hkcu_lp0(host: str, guid: str):
        if host == "9.0" and guid == doctor._NATIVE_GUID:
            return str(active_dir / "RookNative.rhp"), 1
        if host == "9.0" and guid == doctor._COMPANION_GUID:
            return str(active_dir / "net8.0" / "Rook.rhp"), 0  # LoadProtection != 1!
        return None, None

    monkeypatch.setattr(doctor, "_read_hkcu_plugin_state", hkcu_lp0)
    res_bad_lp = doctor.run_doctor(check_rhino9=True, check_chat_manifests=True, skip_handshake=True)
    assert res_bad_lp.ok is False

    def hkcu_good(host: str, guid: str):
        if host == "9.0" and guid == doctor._NATIVE_GUID:
            return str(active_dir / "RookNative.rhp"), 1
        if host == "9.0" and guid == doctor._COMPANION_GUID:
            return str(active_dir / "net8.0" / "Rook.rhp"), 1
        return None, None

    monkeypatch.setattr(doctor, "_read_hkcu_plugin_state", hkcu_good)
    res_good = doctor.run_doctor(check_rhino9=True, check_chat_manifests=True, skip_handshake=True)
    assert res_good.ok is True, [c for c in res_good.checks if not c.ok]


def test_bare_bundled_cpython_runs_candidate_doctor_without_anyio_or_mcp(tmp_path: Path):
    bundled = Path(os.environ.get("LOCALAPPDATA", "")) / "Rook" / "python" / "cpython-3.11.9" / "python.exe"
    if not bundled.is_file():
        pytest.skip("Bundled CPython 3.11.9 not installed locally")

    cand_dir = _populate_valid_rhino9_tree(tmp_path / "stage" / "1.8.0", "1.8.0", with_chat=True)
    env = os.environ.copy()
    env["PYTHONPATH"] = str(SRC_DIR)
    env["ROOK_DATA_DIR"] = str(tmp_path / "data")
    env["ROOK_INSTALL_ROOT"] = str(tmp_path / "install")
    (tmp_path / "install").mkdir(parents=True, exist_ok=True)

    # Confirm bundled interpreter genuinely lacks anyio & mcp, yet candidate doctor passes!
    has_anyio = subprocess.run([str(bundled), "-c", "import anyio"], capture_output=True, text=True)
    assert has_anyio.returncode != 0

    proc = subprocess.run(
        [
            str(bundled),
            "-m",
            "rook",
            "doctor",
            "--json",
            "--skip-handshake",
            "--rhino9-candidate-dir",
            str(cand_dir),
            "--rhino9-candidate-version",
            "1.8.0",
            "--check-chat-manifests",
        ],
        env=env,
        capture_output=True,
        text=True,
        check=False,
    )
    assert proc.returncode == 0, f"stdout={proc.stdout}\nstderr={proc.stderr}"
    payload = json.loads(proc.stdout)
    assert payload["ok"] is True


def test_post_install_skip_chat_manifest_cli_flag():
    post_install_path = REPO_ROOT / "installer" / "post_install.py"
    text = post_install_path.read_text(encoding="utf-8")
    assert "--skip-chat-manifest" in text
    assert "args.skip_chat_manifest" in text


def test_doctor_plugins_fails_when_rhino9_installed_and_zero_deployed(monkeypatch, tmp_path: Path):
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData"))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "LocalAppData"))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install"))
    monkeypatch.setenv("ROOK_DATA_DIR", str(tmp_path / "data"))
    monkeypatch.setattr(doctor, "_read_hkcu_plugin_state", lambda *_args: (None, None))
    monkeypatch.setattr(doctor, "_check_ghmedia_deployed", lambda: doctor.DoctorCheck("Rook.GhMedia.gha deployed", True))

    for hosts in ({"8": tmp_path / "r8.exe", "9": tmp_path / "r9.exe"}, {"9": tmp_path / "r9.exe"}):
        monkeypatch.setattr(doctor, "detect_installed_rhino_hosts", lambda h=hosts: h)
        res = doctor.run_doctor(check_plugins=True, skip_handshake=True)
        assert res.ok is False, f"Expected failure when zero plugins deployed for hosts={list(hosts)}"
        assert any(not c.ok for c in res.checks)


def test_doctor_plugins_ignores_empty_leftover_rhino8_dir_when_only_rhino9_deployed(monkeypatch, tmp_path: Path):
    appdata = tmp_path / "AppData"
    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "LocalAppData"))
    monkeypatch.setenv("ROOK_INSTALL_ROOT", str(tmp_path / "install"))
    monkeypatch.setenv("ROOK_DATA_DIR", str(tmp_path / "data"))
    (tmp_path / "install").mkdir(parents=True, exist_ok=True)
    # Leftover empty Rhino 8 RookNative directory (no .rhp binaries)
    _touch(appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative" / "RookChatService.json", "{}")
    pkg_base = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    active_dir = _populate_valid_rhino9_tree(pkg_base / "1.8.0", "1.8.0", with_chat=True)
    _touch(pkg_base / "manifest.txt", "1.8.0\n")

    def hkcu_r9_only(host: str, guid: str):
        if host == "9.0" and guid == doctor._NATIVE_GUID:
            return str(active_dir / "RookNative.rhp"), 1
        if host == "9.0" and guid == doctor._COMPANION_GUID:
            return str(active_dir / "net8.0" / "Rook.rhp"), 1
        return None, None

    monkeypatch.setattr(doctor, "_read_hkcu_plugin_state", hkcu_r9_only)
    monkeypatch.setattr(doctor, "detect_installed_rhino_hosts", lambda: {"9": tmp_path / "r9.exe"})
    res = doctor.run_doctor(check_plugins=True, check_chat_manifests=True, skip_handshake=True)
    assert res.ok is True, [c for c in res.checks if not c.ok]
