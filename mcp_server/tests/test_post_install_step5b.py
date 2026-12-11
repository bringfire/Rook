"""Step 5B unit tests for installer/post_install.py."""

from __future__ import annotations

import importlib.util
import inspect
import json
import os
import subprocess
import sys
from pathlib import Path
from unittest import mock

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
INSTALLER_DIR = REPO_ROOT / "installer"
POST_INSTALL_PATH = INSTALLER_DIR / "post_install.py"
BUNDLED_CPYTHON = (
    Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    / "Rook"
    / "python"
    / "cpython-3.11.9"
    / "python.exe"
)


def _load_post_install():
    if str(INSTALLER_DIR) not in sys.path:
        sys.path.insert(0, str(INSTALLER_DIR))
    spec = importlib.util.spec_from_file_location("post_install_step5b", POST_INSTALL_PATH)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _seed_install_dir(install_dir: Path, *, with_knowledge: bool = True) -> None:
    (install_dir / "mcp_server" / "src" / "rook").mkdir(parents=True, exist_ok=True)
    (install_dir / "mcp_server" / "src" / "rook" / "__init__.py").write_text("", encoding="utf-8")
    (install_dir / "mcp_server" / "pyproject.toml").write_text('name = "rook"\n', encoding="utf-8")
    (install_dir / "mcp_server" / "README.md").write_text("# Rook\n", encoding="utf-8")
    if with_knowledge:
        (install_dir / "knowledge" / "commands").mkdir(parents=True, exist_ok=True)
        (install_dir / "knowledge" / "gh").mkdir(parents=True, exist_ok=True)
        (install_dir / "knowledge" / "gh2").mkdir(parents=True, exist_ok=True)
        (install_dir / "knowledge" / "gh2" / "manifest.json").write_text(
            '{"schemaVersion":1}\n', encoding="utf-8"
        )


def _seed_managed_venv(runtime_root: Path) -> Path:
    venv_dir = runtime_root / "venv"
    py = venv_dir / ("Scripts" if os.name == "nt" else "bin") / ("python.exe" if os.name == "nt" else "python")
    py.parent.mkdir(parents=True, exist_ok=True)
    py.write_text("stub-python", encoding="utf-8")
    (runtime_root / "data").mkdir(parents=True, exist_ok=True)
    (runtime_root / "logs").mkdir(parents=True, exist_ok=True)
    return py


def test_candidate_chat_manifests_written_without_live_r8_or_stage_summary(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    appdata = tmp_path / "appdata"
    r8_stage = appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / ".rook-stage" / "cand"
    r9_stage = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / ".rook-stage" / "cand"
    _seed_install_dir(install_dir)
    managed_py = _seed_managed_venv(runtime_root)
    for rt in ("net8.0", "net7.0", "net48"):
        (r8_stage / rt).mkdir(parents=True, exist_ok=True)
    (r9_stage / "net8.0").mkdir(parents=True, exist_ok=True)

    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("USERPROFILE", str(tmp_path / "profile"))
    monkeypatch.setattr(pi, "install_mcp_server", lambda *_a, **_kw: managed_py)
    monkeypatch.setattr(pi, "cleanup_retired_codex_skills", lambda *_a, **_kw: [])
    monkeypatch.setattr(pi, "install_user_assets", lambda *_a, **_kw: True)
    monkeypatch.setattr(pi, "create_env_examples", lambda *_a, **_kw: None)

    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir",
            str(install_dir),
            "--mcp-server-dir",
            str(install_dir / "mcp_server"),
            "--runtime-root",
            str(runtime_root),
            "--rhino8-candidate-dir",
            str(r8_stage),
            "--rhino9-candidate-dir",
            str(r9_stage),
            "--rhino9-candidate-version",
            "1.9.0",
            "--skip-validation",
        ],
    )
    assert pi.main() == 0

    for rel in (
        r8_stage / "RookChatService.json",
        r8_stage / "net8.0" / "RookChatService.json",
        r8_stage / "net7.0" / "RookChatService.json",
        r8_stage / "net48" / "RookChatService.json",
        r9_stage / "RookChatService.json",
        r9_stage / "net8.0" / "RookChatService.json",
    ):
        assert rel.is_file(), f"Missing candidate manifest: {rel}"
        payload = json.loads(rel.read_text(encoding="utf-8"))
        assert payload["module"] == "rook.agent.chat.service_main"

    # Live R8 dir must not have been created
    assert not (appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative").exists()

    summary_file = pi._summary_path(runtime_root)
    if summary_file.is_file():
        assert ".rook-stage" not in summary_file.read_text(encoding="utf-8")


def test_rhino9_only_candidate_chat_manifest_succeeds_without_rhino8_dir(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    appdata = tmp_path / "appdata"
    r9_stage = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / ".rook-stage" / "cand"
    _seed_install_dir(install_dir)
    managed_py = _seed_managed_venv(runtime_root)
    (r9_stage / "net8.0").mkdir(parents=True, exist_ok=True)

    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("USERPROFILE", str(tmp_path / "profile"))
    monkeypatch.setattr(pi, "install_mcp_server", lambda *_a, **_kw: managed_py)
    monkeypatch.setattr(pi, "cleanup_retired_codex_skills", lambda *_a, **_kw: [])
    monkeypatch.setattr(pi, "install_user_assets", lambda *_a, **_kw: True)
    monkeypatch.setattr(pi, "create_env_examples", lambda *_a, **_kw: None)

    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir",
            str(install_dir),
            "--mcp-server-dir",
            str(install_dir / "mcp_server"),
            "--runtime-root",
            str(runtime_root),
            "--rhino9-candidate-dir",
            str(r9_stage),
            "--rhino9-candidate-version",
            "1.9.0",
            "--skip-validation",
        ],
    )
    assert pi.main() == 0
    assert (r9_stage / "RookChatService.json").is_file()
    assert (r9_stage / "net8.0" / "RookChatService.json").is_file()


def test_verify_only_validates_without_mutation_and_records_active_manifests(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    appdata = tmp_path / "appdata"
    _seed_install_dir(install_dir, with_knowledge=True)
    managed_py = _seed_managed_venv(runtime_root)

    # Live R8 + R9 payloads & manifests
    r8_live = appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    for rt in ("net8.0", "net7.0", "net48"):
        (r8_live / rt).mkdir(parents=True, exist_ok=True)
        (r8_live / rt / "Rook.rhp").write_text("rhp", encoding="utf-8")
        (r8_live / rt / "RookChatService.json").write_text(
            json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
        )
    (r8_live / "RookNative.rhp").write_text("native", encoding="utf-8")
    (r8_live / "RookChatService.json").write_text(
        json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
    )

    r9_base = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    r9_live = r9_base / "1.9.0"
    (r9_live / "net8.0").mkdir(parents=True, exist_ok=True)
    (r9_base / "manifest.txt").write_text("1.9.0\n", encoding="utf-8")
    (r9_live / "RookChatService.json").write_text(
        json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
    )
    (r9_live / "net8.0" / "RookChatService.json").write_text(
        json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
    )

    monkeypatch.setenv("APPDATA", str(appdata))
    monkeypatch.setenv("USERPROFILE", str(tmp_path / "profile"))

    captured_cmds: list[list[str]] = []

    def _fake_run(cmd, **_kwargs):
        captured_cmds.append(list(cmd))
        payload = {
            "checks": [
                {"name": "Claude Code config", "ok": False},
                {"name": "Codex config", "ok": False},
                {"name": "Rhino 9 payload", "ok": True},
            ],
            "warnings": [],
        }
        return subprocess.CompletedProcess(cmd, 0, stdout=json.dumps(payload), stderr="")

    monkeypatch.setattr(pi, "install_mcp_server", mock.Mock(side_effect=AssertionError("must not mutate")))
    monkeypatch.setattr(pi.subprocess, "run", _fake_run)
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--verify-only",
            "--install-dir",
            str(install_dir),
            "--mcp-server-dir",
            str(install_dir / "mcp_server"),
            "--runtime-root",
            str(runtime_root),
            "--rhino8",
            "--rhino9",
            "--ghmedia",
            "--knowledge",
            "--check-chat-manifests",
        ],
    )
    assert pi.main() == 0
    assert len(captured_cmds) == 1
    cmd = captured_cmds[0]
    assert "--rhino8" in cmd
    assert "--rhino9" in cmd
    assert "--ghmedia" in cmd
    assert "--check-chat-manifests" in cmd
    assert "--knowledge" not in cmd
    assert "--fix" not in cmd
    assert str(managed_py).replace("\\", "/") in cmd

    summary = json.loads(pi._summary_path(runtime_root).read_text(encoding="utf-8"))
    manifest_paths = summary["chat_service_manifest_paths"]
    assert any("1.9.0" in p for p in manifest_paths)
    assert not any(".rook-stage" in p for p in manifest_paths)


def test_verify_only_knowledge_failure_and_pr238_unreadable_claude_warning(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    profile = tmp_path / "profile"
    profile.mkdir(parents=True, exist_ok=True)
    (profile / ".claude.json").write_text("{corrupt-json", encoding="utf-8")

    _seed_install_dir(install_dir, with_knowledge=False)
    managed_py = _seed_managed_venv(runtime_root)
    monkeypatch.setenv("USERPROFILE", str(profile))
    monkeypatch.setenv("HOME", str(profile))
    monkeypatch.setattr(Path, "home", classmethod(lambda cls: profile))
    monkeypatch.setattr(pi, "install_mcp_server", mock.Mock(side_effect=AssertionError("must not mutate")))

    monkeypatch.setattr(
        pi.subprocess,
        "run",
        lambda cmd, **_kw: subprocess.CompletedProcess(
            cmd,
            1,
            stdout=json.dumps(
                {
                    "checks": [
                        {"name": "Claude Code config", "ok": False},
                    ],
                    "warnings": [],
                }
            ),
            stderr="",
        ),
    )

    # First: without knowledge -> PR #238 unreadable .claude.json with fix_clients=False is a warning, not fatal
    ok = pi.validate(
        install_dir,
        runtime_root,
        str(managed_py).replace("\\", "/"),
        install_plugins=False,
        install_claude=True,
        install_codex=False,
        install_knowledge=False,
        fix_clients=False,
    )
    assert ok is True

    # Second: with install_knowledge=True and missing knowledge/gh2/manifest.json -> fails validate
    ok_missing_knowledge = pi.validate(
        install_dir,
        runtime_root,
        str(managed_py).replace("\\", "/"),
        install_plugins=False,
        install_claude=True,
        install_codex=False,
        install_knowledge=True,
        fix_clients=False,
    )
    assert ok_missing_knowledge is False


def test_verify_only_fails_when_r8_chat_manifest_invalid_or_python_missing(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    appdata = tmp_path / "appdata"
    _seed_install_dir(install_dir)
    monkeypatch.setenv("APPDATA", str(appdata))

    # Missing managed python
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--verify-only",
            "--install-dir",
            str(install_dir),
            "--mcp-server-dir",
            str(install_dir / "mcp_server"),
            "--runtime-root",
            str(runtime_root),
        ],
    )
    assert pi.main() == 1

    # With managed python, but missing R8 RookChatService.json
    managed_py = _seed_managed_venv(runtime_root)
    r8_live = appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    (r8_live / "net8.0").mkdir(parents=True, exist_ok=True)
    (r8_live / "RookNative.rhp").write_text("native", encoding="utf-8")
    (r8_live / "net8.0" / "Rook.rhp").write_text("comp", encoding="utf-8")
    monkeypatch.setattr(
        pi.subprocess,
        "run",
        lambda cmd, **_kw: subprocess.CompletedProcess(
            cmd, 0, stdout=json.dumps({"checks": [], "warnings": []}), stderr=""
        ),
    )
    assert (
        pi.validate(
            install_dir,
            runtime_root,
            str(managed_py).replace("\\", "/"),
            install_plugins=False,
            install_claude=False,
            install_codex=False,
            install_rhino8=True,
            check_chat_manifests=True,
            fix_clients=False,
        )
        is False
    )


def test_tx_backup_id_reuses_healthy_venv_and_snapshots_only_on_recreate_preserving_retry_and_prime(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    runtime_root = tmp_path / "local" / "Rook"
    chirp_dir = tmp_path / "app" / "chirp"
    chirp_dir.mkdir(parents=True, exist_ok=True)
    layout = pi.python_runtime_install.RuntimeLayout.from_rook_root(runtime_root, pi.PRIVATE_PYTHON_VERSION)
    rook_py = _seed_managed_venv(runtime_root)
    lock = tmp_path / "requirements-rook-lock.txt"
    lock.write_text("mcp==1.0.0\n", encoding="utf-8")

    # Case 1: Healthy existing venv + _ACTIVE_TX_BACKUP_ID -> reuse without mutation
    monkeypatch.setattr(pi, "_ACTIVE_TX_BACKUP_ID", "tx123")
    monkeypatch.setattr(pi.python_runtime_install, "read_install_state", lambda _p: {})
    monkeypatch.setattr(pi.python_runtime_install, "needs_venv_recreate", lambda *_a, **_kw: False)
    monkeypatch.setattr(pi, "_is_existing_venv_healthy", lambda *_a, **_kw: True)
    create_mock = mock.Mock(side_effect=AssertionError("healthy venv must not be recreated"))
    monkeypatch.setattr(pi, "_create_venv", create_mock)

    py_out, stage = pi._install_from_wheelhouse_once(
        "Rook MCP", layout, layout.rook_venv, lock, "rook", "idhash", "lockhash"
    )
    assert py_out == rook_py
    assert stage is None
    assert not (runtime_root / ".tx-backup-tx123").exists()

    # Scoped strictly to rook and chirp
    assert pi._tx_venv_backup_dir(layout, "rook") == runtime_root / ".tx-backup-tx123" / "venv"
    assert pi._tx_venv_backup_dir(layout, "chirp") == chirp_dir / ".venv.tx-backup-tx123" if layout.chirp_venv == chirp_dir / ".venv" else layout.chirp_venv.parent / ".venv.tx-backup-tx123"
    assert pi._tx_venv_backup_dir(layout, "prime_kernel_123") is None

    # Case 2: Unhealthy venv snapshots to .tx-backup-tx123\venv, and retry keeps original backup
    monkeypatch.setattr(pi, "_is_existing_venv_healthy", lambda *_a, **_kw: False)
    new_py_holder: list[Path] = []

    def _fake_create(_layout, venv_dir: Path) -> Path:
        py = pi.get_venv_python(venv_dir)
        py.parent.mkdir(parents=True, exist_ok=True)
        py.write_text("attempt-new-venv", encoding="utf-8")
        new_py_holder.append(py)
        return py

    monkeypatch.setattr(pi, "_create_venv", _fake_create)
    monkeypatch.setattr(pi, "_bundled_uv", lambda _l: None)

    py1, err1 = pi._install_from_wheelhouse_once(
        "Rook MCP", layout, layout.rook_venv, lock, "rook", "idhash", "lockhash"
    )
    assert py1 is None and err1 == "tools"
    backup_py = runtime_root / ".tx-backup-tx123" / "venv" / rook_py.relative_to(layout.rook_venv)
    assert backup_py.read_text(encoding="utf-8") == "stub-python"

    # Simulate partial attempt-2 overwrite of live venv then retry
    new_py_holder[-1].write_text("partial-attempt-1", encoding="utf-8")
    monkeypatch.setattr(pi, "_remove_stale_venv", lambda _lbl, d: (pi.shutil.rmtree(d), True)[1])
    pi._install_from_wheelhouse_once(
        "Rook MCP", layout, layout.rook_venv, lock, "rook", "idhash", "lockhash"
    )
    assert backup_py.read_text(encoding="utf-8") == "stub-python"


@pytest.mark.parametrize("with_prior", [True, False])
@pytest.mark.parametrize("fail_mode", ["return_1", "raise"])
def test_prime_pointer_rollback_is_exception_safe(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, with_prior: bool, fail_mode: str
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    prime_dir = install_dir / "prime"
    incoming_dir = prime_dir / ".incoming" / "abc"
    _seed_install_dir(install_dir)
    managed_py = _seed_managed_venv(runtime_root)
    incoming_dir.mkdir(parents=True, exist_ok=True)
    (incoming_dir / "runtime-manifest.json").write_text('{"schemaVersion":1}', encoding="utf-8")

    pointer = prime_dir / "current.json"
    if with_prior:
        pointer.write_text('{"runtimeId":"prior-180"}', encoding="utf-8")

    monkeypatch.setattr(pi, "install_mcp_server", lambda *_a, **_kw: managed_py)
    monkeypatch.setattr(pi, "cleanup_retired_codex_skills", lambda *_a, **_kw: [])
    monkeypatch.setattr(pi, "_incoming_v2_kernel_spec", lambda _p: None)

    def _fake_promote(cmd, **_kw):
        if "promote" in cmd:
            pointer.write_text('{"runtimeId":"new-190"}', encoding="utf-8")
        return subprocess.CompletedProcess(cmd, 0)

    monkeypatch.setattr(pi.subprocess, "run", _fake_promote)
    if fail_mode == "return_1":
        monkeypatch.setattr(pi, "install_user_assets", lambda *_a, **_kw: False)
    else:
        monkeypatch.setattr(pi, "install_user_assets", mock.Mock(side_effect=RuntimeError("boom")))

    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir",
            str(install_dir),
            "--mcp-server-dir",
            str(install_dir / "mcp_server"),
            "--runtime-root",
            str(runtime_root),
            "--prime-incoming-dir",
            str(incoming_dir),
            "--skip-chat-manifest",
        ],
    )
    if fail_mode == "return_1":
        assert pi.main() == 1
    else:
        with pytest.raises(RuntimeError, match="boom"):
            pi.main()

    if with_prior:
        assert pointer.read_text(encoding="utf-8") == '{"runtimeId":"prior-180"}'
    else:
        assert not pointer.exists()


def test_uninstall_signature_preserved_and_runtime_root_forwarded(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    sig = inspect.signature(pi.uninstall_cleanup)
    assert len(sig.parameters) == 0

    fake_home = tmp_path / "home"
    fake_appdata = tmp_path / "appdata"
    fake_temp = tmp_path / "temp"
    fake_home.mkdir(parents=True, exist_ok=True)
    fake_appdata.mkdir(parents=True, exist_ok=True)
    fake_temp.mkdir(parents=True, exist_ok=True)

    custom_root = tmp_path / "custom-local-rook"
    decoy_root = tmp_path / "decoy-local-rook"
    (custom_root / "venv").mkdir(parents=True, exist_ok=True)
    (custom_root / "CLAUDE.md").write_text("remove", encoding="utf-8")
    (decoy_root / "venv").mkdir(parents=True, exist_ok=True)

    monkeypatch.setattr(Path, "home", classmethod(lambda cls: fake_home))
    monkeypatch.setenv("USERPROFILE", str(fake_home))
    monkeypatch.setenv("APPDATA", str(fake_appdata))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "local"))
    monkeypatch.setattr(pi.tempfile, "gettempdir", lambda: str(fake_temp))
    monkeypatch.setattr(pi.shutil, "which", lambda _cmd: None)
    monkeypatch.setattr(pi, "get_runtime_root", lambda explicit=None: Path(explicit) if explicit else decoy_root)

    monkeypatch.setattr(
        sys,
        "argv",
        ["post_install.py", "--uninstall", "--runtime-root", str(custom_root)],
    )
    assert pi.main() == 0
    assert not (custom_root / "venv").exists()
    assert not (custom_root / "CLAUDE.md").exists()
    assert (decoy_root / "venv").exists()
    assert pi._UNINSTALL_RUNTIME_ROOT is None


@pytest.mark.skipif(
    not BUNDLED_CPYTHON.is_file(),
    reason="Bundled CPython 3.11.9 not present on machine",
)
def test_bare_bundled_cpython_runs_candidate_doctor_without_anyio_or_mcp(
    tmp_path: Path,
) -> None:
    appdata = tmp_path / "appdata"
    r9_stage = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / ".rook-stage" / "cand"
    (r9_stage / "net8.0").mkdir(parents=True, exist_ok=True)
    for name in ("RookNative.rhp", "RookCad.dll", "Rook.Gh2.gha", "Rook.Gh2.deps.json"):
        (r9_stage / name).write_text("stub", encoding="utf-8")
    (r9_stage / "manifest.yml").write_text("name: Rook\nversion: 1.9.0\n", encoding="utf-8")
    (r9_stage / "RookChatService.json").write_text(
        json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
    )
    (r9_stage / "net8.0" / "Rook.rhp").write_text("comp", encoding="utf-8")
    (r9_stage / "net8.0" / "RookChatService.json").write_text(
        json.dumps({"module": "rook.agent.chat.service_main"}), encoding="utf-8"
    )
    for sub in (
        "gh2-contracts/manifest.json",
        "notices/occt/LICENSE",
        "notices/cpp-httplib/LICENSE",
        "notices/nlohmann-json/LICENSE.MIT",
        "notices/fonts/LICENSE.txt",
        "ffmpeg/ffmpeg.exe",
    ):
        p = r9_stage / sub
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text("ok", encoding="utf-8")

    env = os.environ.copy()
    env["PYTHONPATH"] = str(REPO_ROOT / "mcp_server" / "src")
    env["APPDATA"] = str(appdata)
    result = subprocess.run(
        [
            str(BUNDLED_CPYTHON),
            "-I",
            "-S",
            "-c",
            (
                "import sys; sys.path.insert(0, r'"
                + str(REPO_ROOT / "mcp_server" / "src")
                + "'); from rook.doctor import main; raise SystemExit(main())"
            ),
            "--json",
            "--skip-handshake",
            "--rhino9-candidate-dir",
            str(r9_stage),
            "--rhino9-candidate-version",
            "1.9.0",
            "--check-chat-manifests",
        ],
        capture_output=True,
        text=True,
        env=env,
        timeout=30,
    )
    assert result.returncode in (0, 1), result.stderr
    payload = json.loads(result.stdout)
    assert isinstance(payload.get("checks"), list)
