"""Step 5B unit tests for installer/post_install.py."""

from __future__ import annotations

import importlib.util
import inspect
import io
import json
import os
import shutil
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


@pytest.fixture
def uninstall_profile(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    pi = _load_post_install()
    fake_home = tmp_path / "home"
    fake_appdata = tmp_path / "appdata"
    fake_temp = tmp_path / "temp"
    fake_home.mkdir(parents=True, exist_ok=True)
    fake_appdata.mkdir(parents=True, exist_ok=True)
    fake_temp.mkdir(parents=True, exist_ok=True)

    custom_root = tmp_path / "custom-local-rook"
    decoy_root = tmp_path / "decoy-local-rook"
    monkeypatch.setattr(Path, "home", classmethod(lambda cls: fake_home))
    monkeypatch.setenv("USERPROFILE", str(fake_home))
    monkeypatch.setenv("APPDATA", str(fake_appdata))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "local"))
    monkeypatch.setattr(pi.tempfile, "gettempdir", lambda: str(fake_temp))
    monkeypatch.setattr(pi.shutil, "which", lambda _cmd: None)
    monkeypatch.setattr(pi, "get_runtime_root", lambda explicit=None: Path(explicit) if explicit else decoy_root)
    monkeypatch.setattr(sys, "argv", ["post_install.py", "--uninstall", "--runtime-root", str(custom_root)])
    return pi, custom_root, decoy_root


def test_uninstall_signature_preserved_and_runtime_root_forwarded(uninstall_profile) -> None:
    pi, custom_root, decoy_root = uninstall_profile
    assert len(inspect.signature(pi.uninstall_cleanup).parameters) == 0
    fake_home = Path.home()
    fake_appdata = Path(os.environ["APPDATA"])
    fake_temp = Path(pi.tempfile.gettempdir())
    (custom_root / "venv").mkdir(parents=True, exist_ok=True)
    (custom_root / "CLAUDE.md").write_text("remove", encoding="utf-8")
    (decoy_root / "venv").mkdir(parents=True, exist_ok=True)

    temp_rook = fake_temp / "rook"
    preserved = [
        fake_appdata / "Rook" / "artifacts" / "design" / "image.png",
        fake_appdata / "Rook" / "artifacts" / "clip" / "video.mp4",
        fake_appdata / "Rook" / "settings.json",
        custom_root / "app" / "mcp_server" / ".env",
        custom_root / "app" / "chirp" / ".env",
        custom_root / "gh-media-cache.json",
        custom_root / "gh2" / "committed-executions.jsonl",
        temp_rook / "registry" / "artifacts.db",
        temp_rook / "gh-media-cache.json",
        temp_rook / "gh" / "canvas_001.png",
    ]
    for path in preserved:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(path.name.encode())
    diagnostic = temp_rook / "chat_service.log"
    diagnostic.write_bytes(b"diagnostic")
    codex = fake_home / ".codex" / "config.toml"
    codex.parent.mkdir()
    peer = '  [mcp_servers.other] # workplace server\n  command = "other"\n'
    codex.write_text('[mcp_servers.rook]\ncommand = "old"\n[mcp_servers.rook.env]\nA = "a"\n' + peer, encoding="utf-8")

    assert pi.main() == 0
    assert not (custom_root / "venv").exists()
    assert not (custom_root / "CLAUDE.md").exists()
    assert (decoy_root / "venv").exists()
    assert not diagnostic.exists()
    assert codex.read_text(encoding="utf-8") == peer
    for path in preserved:
        assert path.read_bytes() == path.name.encode()
    assert pi._UNINSTALL_RUNTIME_ROOT is None


def test_upgrade_and_repair_keep_client_overrides_and_custom_notes(uninstall_profile, tmp_path, monkeypatch):
    from rook import doctor
    from rook.gh2_knowledge import store
    from rook.runtime_paths import RuntimePaths

    pi, runtime_root, _ = uninstall_profile
    notes = tmp_path / "studio notes"
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(notes))
    store.record_user_note(note_id="facade", note_type="topic", title="Facade", summary="Keep fins")
    monkeypatch.delenv("ROOK_GH2_DATA_DIR")
    overrides = {
        "ROOK_MCP_TOOL_PROFILE": "readonly",
        "ROOK_GH2_DATA_DIR": str(notes),
        "ROOK_SPECKLE_TOKEN": "synthetic",
    }
    targets = doctor._config_targets()
    for target in (targets["claude_user"], targets["claude_desktop"]):
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps({"mcpServers": {
            "rook": {"command": "old", "env": overrides, "disabled": True},
            "other": {"command": "peer"},
        }}), encoding="utf-8")

    codex = targets["codex"]
    codex.parent.mkdir()
    peer = '[mcp_servers.other] # workplace\ncommand = "peer"\n'
    instructions = 'instructions = """\n[mcp_servers.rook]\nexample\n"""\n'
    codex.write_text(
        instructions + '[mcp_servers."rook"]\ncommand="old"\nenabled=false\ntool_timeout_sec=300\n'
        + peer + "[mcp_servers.rook.env]\n"
        + "".join(f"{k} = {json.dumps(v)}\n" for k, v in overrides.items()), encoding="utf-8",
    )
    rp = RuntimePaths(mode="release", install_root=tmp_path, data_root=runtime_root / "data",
                      runtime_root=runtime_root, logs_root=runtime_root / "logs",
                      mcp_server_dir=tmp_path / "mcp_server", repo_root=tmp_path)
    for step in ("upgrade", "repair", "reinstall"):
        python = f"C:/{step}/python.exe"
        if step == "reinstall":
            monkeypatch.delenv("ROOK_GH2_DATA_DIR")
            assert pi.main() == 0
            assert codex.read_text(encoding="utf-8") == instructions + peer
            for key in ("claude_user", "claude_desktop"):
                assert "rook" not in json.loads(targets[key].read_text(encoding="utf-8"))["mcpServers"]
            retained = list((rp.data_root / "client-settings").glob("*.bin"))
            assert len(retained) == 3
            assert all(b"synthetic" not in path.read_bytes() for path in retained)
        if step != "repair":
            for configure in (pi.configure_claude_code, pi.configure_claude_desktop, pi.configure_codex):
                assert configure(tmp_path, rp.data_root, python, rp.mcp_server_dir)
        else:
            doctor._write_claude_user_config(rp, python)
            doctor._write_claude_desktop_config(rp, python)
            doctor._write_codex_config(rp, python)

        text = codex.read_text(encoding="utf-8")
        assert peer in text and instructions in text
        entry = doctor._load_codex_toml(text)["mcp_servers"]["rook"]
        assert entry["enabled"] is False and entry["tool_timeout_sec"] == 300
        clients = [entry]
        for target in (targets["claude_user"], targets["claude_desktop"]):
            servers = json.loads(target.read_text(encoding="utf-8"))["mcpServers"]
            assert servers["other"] == {"command": "peer"}
            assert servers["rook"]["disabled"] is True
            clients.append(servers["rook"])
        for client in clients:
            assert client["command"] == python
            assert overrides.items() <= client["env"].items()
            assert Path(client["env"]["ROOK_DATA_DIR"]) == rp.data_root
        monkeypatch.setenv("ROOK_GH2_DATA_DIR", entry["env"]["ROOK_GH2_DATA_DIR"])
        assert [n.logical_note_id for n in store.load_user_notes(store.resolve_data_dir())] == ["facade"]

    # No plaintext backup or reusable token should be left for the next registration.
    assert not targets["claude_desktop"].with_suffix(".json.bak").exists()
    assert not list((rp.data_root / "client-settings").glob("*.bin"))
    for key in ("claude_user", "claude_desktop", "codex"):
        targets[key].unlink()
    doctor._write_claude_user_config(rp, python)
    doctor._write_claude_desktop_config(rp, python)
    doctor._write_codex_config(rp, python)
    for key in ("claude_user", "claude_desktop", "codex"):
        assert "ROOK_SPECKLE_TOKEN" not in targets[key].read_text(encoding="utf-8")


def test_damaged_preferences_do_not_block_install(uninstall_profile, tmp_path, capsys):
    pi, runtime_root, _ = uninstall_profile
    data = runtime_root / "data"
    folder = data / "client-settings"
    folder.mkdir(parents=True)
    for key in ("claude_user", "claude_desktop", "codex"):
        (folder / f"{key}.bin").write_bytes(b"damaged-test-data")
    (Path(os.environ["APPDATA"]) / "Claude").mkdir()
    for configure in (pi.configure_claude_code, pi.configure_claude_desktop, pi.configure_codex):
        assert configure(tmp_path, data, "C:/new/python.exe", tmp_path / "mcp")
    errors = capsys.readouterr().err
    assert errors.count("could not restore") == 3
    assert "damaged-test-data" not in errors
    assert not list(folder.glob("*.bin"))


def test_failed_client_replace_preserves_file_and_retry_settings(uninstall_profile, tmp_path, monkeypatch):
    pi, runtime_root, _ = uninstall_profile
    data = runtime_root / "data"
    pi.client_config.retain_preferences(data, "claude_user", {"env": {"CUSTOM": "synthetic"}})
    backup = data / "client-settings" / "claude_user.bin"
    original = b'{"mcpServers":{"other":{"command":"peer"}}}'
    target = Path.home() / ".claude.json"
    target.write_bytes(original)
    before = set(target.parent.iterdir())
    with monkeypatch.context() as patch:
        patch.setattr(os, "replace", mock.Mock(side_effect=PermissionError("busy")))
        with pytest.raises(PermissionError):
            pi.configure_claude_code(tmp_path, data, "C:/new/python.exe", tmp_path / "mcp")
    assert target.read_bytes() == original and set(target.parent.iterdir()) == before
    assert backup.exists()
    assert pi.configure_claude_code(tmp_path, data, "C:/new/python.exe", tmp_path / "mcp")
    assert json.loads(target.read_text(encoding="utf-8"))["mcpServers"]["rook"]["env"]["CUSTOM"] == "synthetic"
    assert not backup.exists()


def test_reopen_gh2_notes_and_speckle_history_after_cleanup(uninstall_profile, tmp_path, monkeypatch):
    from rook import runtime_paths
    from rook.gh2_knowledge import store
    from rook.speckle.lineage import (
        build_graphroots_computational_record,
        build_lineage_sidecar,
        write_lineage_sidecar,
    )
    from rook.speckle.paths import atomic_write_json, read_json_file
    from rook.speckle.principals import PrincipalStorage

    pi, runtime_root, _ = uninstall_profile
    monkeypatch.delenv("ROOK_GH2_DATA_DIR", raising=False)
    store.record_user_note(note_id="design", note_type="topic", title="Facade", summary="Keep the fins.")
    account = dict(canonical_origin="https://app.speckle.systems", user_id="designer")
    original = PrincipalStorage.for_principal(**account, data_root=runtime_root / "data")
    graph = build_graphroots_computational_record(
        gh_document_id="gh", document_hash="hash", graphroots_document_id="doc", graphroots_version_id="v1"
    )
    sidecar = build_lineage_sidecar(
        storage=original, operation_id="op-1", project_id="project", model_id="model",
        version_id="version", payload_format="parquet_v4", graphroots=graph,
    )
    write_lineage_sidecar(original, sidecar)
    pending = {"operationId": "op-2", "principalKey": original.principal_key, "state": "pending_reconciliation"}
    atomic_write_json(original.op_ledger_path("op-2"), pending, original.speckle_root)

    assert pi.main() == 0

    # A new MCP process uses the reinstall's generated environment, not the old in-memory paths.
    _, data_dir, _ = pi.get_runtime_paths(runtime_root)
    env = pi._build_mcp_env(tmp_path / "reinstalled", data_dir, "release", None)
    for name in ("ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "ROOK_MODE"):
        monkeypatch.setenv(name, env[name])
    monkeypatch.setattr(runtime_paths, "_cached_runtime_paths", None)
    reopened = PrincipalStorage.for_principal(**account)
    path = reopened.lineage_sidecar_path("project", "model", "op-1")
    assert read_json_file(path, reopened.speckle_root) == sidecar
    assert read_json_file(reopened.op_ledger_path("op-2"), reopened.speckle_root) == pending
    assert [note.logical_note_id for note in store.load_user_notes(store.resolve_data_dir())] == ["design"]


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


def test_prebuild_gh2_knowledge_index_builds_offline_sqlite_and_preserves_user_notes(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from rook import runtime_paths
    from rook.gh2_knowledge import models, service, store

    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    bundled_target = install_dir / "knowledge" / "gh2"
    shutil.copytree(REPO_ROOT / "knowledge" / "gh2", bundled_target)

    gh2_data_dir = runtime_root / "gh2"
    store.record_user_note(
        note_id="custom_facade",
        note_type="topic",
        title="Custom Facade Note",
        summary="Keep custom facade louver spacing parametric.",
        storage_root=gh2_data_dir,
    )
    live_rec = models.KnowledgeRecord(
        item_id="lib:test-io-id-1",
        logical_note_id=None,
        source_kind="live_library",
        note_type="component",
        source_priority=models.SOURCE_PRIORITY["live_library"],
        title="LiveK1TestNode",
        summary="Live K1 test component preserved across offline refresh.",
        context_text="Live K1 test component preserved across offline refresh.",
        errors=(),
        raw={},
        content_sha256=None,
        tags=("live_library",),
        component_search_text="LiveK1TestNode test-io-id-1",
    )
    store.commit_index_projection(
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
        rhino9_dir=None,
        corpus_parsed=None,
        include_examples=False,
        include_sdk_xml=False,
        include_live_library=True,
        live_records=[live_rec],
        live_plugin_hash="live-hash-1",
        force_rebuild=False,
    )

    empty_r9 = tmp_path / "empty-r9"
    empty_r9.mkdir()
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(empty_r9))

    assert pi.prebuild_gh2_knowledge_index(install_dir, runtime_root, sys.executable) is True
    assert (gh2_data_dir / "gh2-knowledge.sqlite3").is_file()

    res = store.query_knowledge(
        query="curriculum",
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert res["indexStatus"] == "indexed"
    assert res["bundledCorpusIndexed"] is True
    assert res["liveLibraryIndexed"] is True

    user_res = store.query_knowledge(
        query="louver",
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert any(item["itemId"] == "user:custom_facade" for item in user_res["items"])

    live_res = store.query_knowledge(
        query="LiveK1TestNode",
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert any(item["itemId"] == "lib:test-io-id-1" for item in live_res["items"])

    # Invalid explicit --bundled-root must fail closed and leave existing index rows intact.
    bad_bundle = subprocess.run(
        [
            sys.executable,
            "-X",
            "utf8",
            "-I",
            "-m",
            "rook.gh2_knowledge",
            "--storage-root",
            str(gh2_data_dir),
            "--bundled-root",
            str(tmp_path / "missing-bundle"),
        ],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    assert bad_bundle.returncode != 0
    assert "invalid_bundled_root" in bad_bundle.stderr
    after_bad = store.query_knowledge(
        query="LiveK1TestNode",
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert any(item["itemId"] == "lib:test-io-id-1" for item in after_bad["items"])

    # Empty explicit --bundled-root (manifest + empty notes/) must fail closed and leave existing rows intact.
    empty_bundle = tmp_path / "empty-bundle"
    (empty_bundle / "notes").mkdir(parents=True)
    (empty_bundle / "manifest.json").write_text(
        '{"schemaVersion":"rook.gh2.knowledge/1","noteCount":0,"notes":[]}',
        encoding="utf-8",
    )
    empty_res = subprocess.run(
        [
            sys.executable,
            "-X",
            "utf8",
            "-I",
            "-m",
            "rook.gh2_knowledge",
            "--storage-root",
            str(gh2_data_dir),
            "--bundled-root",
            str(empty_bundle),
        ],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    assert empty_res.returncode != 0
    assert "invalid_bundled_root" in empty_res.stderr
    after_empty_curated = store.query_knowledge(
        query="curriculum",
        source_kinds=["curated_note"],
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert any(item["itemId"].startswith("curated:") for item in after_empty_curated["items"])

    # Missing automatic fallback root must also fail closed and leave existing rows intact.
    with monkeypatch.context() as patch:
        patch.setattr(service, "resolve_bundled_gh2_knowledge_root", lambda: tmp_path / "missing-fallback")
        with pytest.raises(models.CorpusRootError) as exc_info:
            service.build_offline_knowledge_index(storage_root=gh2_data_dir)
        assert exc_info.value.error_code == "invalid_bundled_root"
    after_missing_fallback = store.query_knowledge(
        query="LiveK1TestNode",
        storage_root=gh2_data_dir,
        bundled_root=bundled_target,
    )
    assert any(item["itemId"] == "lib:test-io-id-1" for item in after_missing_fallback["items"])

    # Without external knowledge/gh2 on disk, missing _bundled fails closed without creating an empty index.
    install_no_knowledge = tmp_path / "app-no-knowledge"
    install_no_knowledge.mkdir()
    runtime_no_knowledge = tmp_path / "local-no-knowledge" / "Rook"
    empty_pkg = tmp_path / "empty_pkg" / "rook" / "gh2_knowledge"
    empty_pkg.mkdir(parents=True)
    (empty_pkg / "store.py").write_text("", encoding="utf-8")
    with monkeypatch.context() as patch:
        patch.setenv("ROOK_INSTALL_ROOT", str(install_no_knowledge))
        patch.setenv("ROOK_DATA_DIR", str(runtime_no_knowledge / "data"))
        patch.setenv("ROOK_MODE", "release")
        patch.setattr(runtime_paths, "_cached_runtime_paths", None)
        patch.setattr(store, "__file__", str(empty_pkg / "store.py"))
        with pytest.raises(models.CorpusRootError) as missing_exc:
            service.build_offline_knowledge_index(storage_root=runtime_no_knowledge / "gh2")
        assert missing_exc.value.error_code == "invalid_bundled_root"
    assert not (runtime_no_knowledge / "gh2" / "gh2-knowledge.sqlite3").exists()

    # Subprocess prebuild omits --bundled-root and matches whether the executing Python ships _bundled.
    store_pkg_dir = Path(store.__file__).resolve().parent
    has_wheel_bundled = (store_pkg_dir / "_bundled" / "manifest.json").is_file() and (
        store_pkg_dir / "_bundled" / "notes"
    ).is_dir()
    assert (
        pi.prebuild_gh2_knowledge_index(install_no_knowledge, runtime_no_knowledge, sys.executable)
        is has_wheel_bundled
    )
    assert (runtime_no_knowledge / "gh2" / "gh2-knowledge.sqlite3").is_file() is has_wheel_bundled

    seen_cmds: list[list[str]] = []
    with monkeypatch.context() as patch:
        patch.setattr(
            pi.subprocess,
            "run",
            lambda cmd, **_kw: seen_cmds.append(list(cmd))
            or subprocess.CompletedProcess(args=cmd, returncode=0, stdout="{}", stderr=""),
        )
        assert pi.prebuild_gh2_knowledge_index(install_no_knowledge, runtime_no_knowledge, sys.executable) is True
    assert len(seen_cmds) == 1
    assert "--bundled-root" not in seen_cmds[0]

    # When packaged wheel _bundled layout exists, automatic fallback indexes curated notes and curriculum units.
    runtime_wheel = tmp_path / "local-wheel-fallback" / "Rook"
    wheel_pkg = tmp_path / "wheel_site" / "rook" / "gh2_knowledge"
    shutil.copytree(REPO_ROOT / "knowledge" / "gh2", wheel_pkg / "_bundled")
    (wheel_pkg / "store.py").write_text("", encoding="utf-8")
    with monkeypatch.context() as patch:
        patch.setenv("ROOK_INSTALL_ROOT", str(install_no_knowledge))
        patch.setenv("ROOK_DATA_DIR", str(runtime_wheel / "data"))
        patch.setenv("ROOK_MODE", "release")
        patch.setattr(runtime_paths, "_cached_runtime_paths", None)
        patch.setattr(store, "__file__", str(wheel_pkg / "store.py"))
        summary = service.build_offline_knowledge_index(storage_root=runtime_wheel / "gh2")
    assert summary["countsBySource"]["curated_note"] == 27
    assert summary["countsBySource"]["curriculum_ghz"] == 7

    no_k_curated = store.query_knowledge(
        query="slider",
        source_kinds=["curated_note"],
        storage_root=runtime_wheel / "gh2",
        bundled_root=bundled_target,
    )
    assert no_k_curated["indexStatus"] == "indexed"
    assert no_k_curated["bundledCorpusIndexed"] is True
    assert any(item["itemId"].startswith("curated:") for item in no_k_curated["items"])
    no_k_curriculum = store.query_knowledge(
        query="basics",
        source_kinds=["curriculum_ghz"],
        storage_root=runtime_wheel / "gh2",
        bundled_root=bundled_target,
    )
    assert any(item["itemId"].startswith("curriculum:") for item in no_k_curriculum["items"])


def test_prebuild_gh2_knowledge_index_is_non_fatal_on_failure_and_wiring(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    pi = _load_post_install()
    install_dir = tmp_path / "app"
    runtime_root = tmp_path / "local" / "Rook"
    _seed_install_dir(install_dir, with_knowledge=True)
    managed_py = _seed_managed_venv(runtime_root)

    with monkeypatch.context() as patch:
        patch.setattr(pi.subprocess, "run", mock.Mock(side_effect=OSError("boom")))
        assert pi.prebuild_gh2_knowledge_index(install_dir, runtime_root, managed_py) is False

    with monkeypatch.context() as patch:
        patch.setattr(
            pi.subprocess,
            "run",
            mock.Mock(side_effect=subprocess.TimeoutExpired(cmd=["python"], timeout=120)),
        )
        assert pi.prebuild_gh2_knowledge_index(install_dir, runtime_root, managed_py) is False

    cp1252_buf = io.BytesIO()
    cp1252_out = io.TextIOWrapper(cp1252_buf, encoding="cp1252", errors="strict")
    with monkeypatch.context() as patch:
        patch.setattr(sys, "stdout", cp1252_out)
        patch.setattr(
            pi.subprocess,
            "run",
            mock.Mock(
                return_value=subprocess.CompletedProcess(
                    args=[],
                    returncode=1,
                    stdout="",
                    stderr="café — \u2603 \ufffd failed",
                )
            ),
        )
        assert pi.prebuild_gh2_knowledge_index(install_dir, runtime_root, managed_py) is False
    cp1252_out.flush()
    assert b"WARNING: Could not pre-build offline GH2 knowledge index" in cp1252_buf.getvalue()

    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    monkeypatch.setenv("USERPROFILE", str(tmp_path / "profile"))
    monkeypatch.setattr(pi, "install_mcp_server", lambda *_a, **_kw: managed_py)
    monkeypatch.setattr(pi, "cleanup_retired_codex_skills", lambda *_a, **_kw: [])
    monkeypatch.setattr(pi, "install_user_assets", lambda *_a, **_kw: True)
    monkeypatch.setattr(pi, "create_env_examples", lambda *_a, **_kw: None)
    monkeypatch.setattr(pi, "write_chat_service_manifest", lambda *_a, **_kw: True)

    # Inno pre-swap passes --skip-validation and MUST NOT pre-build before commit.
    prebuild_mock = mock.Mock(return_value=False)
    monkeypatch.setattr(pi, "prebuild_gh2_knowledge_index", prebuild_mock)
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
            "--knowledge",
            "--skip-chat-manifest",
            "--skip-validation",
        ],
    )
    assert pi.main() == 0
    assert prebuild_mock.call_count == 0

    # Standalone run with --rhino9-candidate-dir (and validation enabled) invokes prebuild.
    prebuild_mock.reset_mock()
    r9_stage = tmp_path / "appdata" / "McNeel" / "Rhinoceros" / "packages" / "9.0" / ".rook-stage" / "cand"
    (r9_stage / "net8.0").mkdir(parents=True, exist_ok=True)
    monkeypatch.setattr(pi, "validate", lambda *_a, **_kw: True)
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
        ],
    )
    assert pi.main() == 0
    assert prebuild_mock.call_count == 1

    # --verify-only skips prebuild.
    prebuild_mock.reset_mock()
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
            "--knowledge",
            "--verify-only",
        ],
    )
    assert pi.main() == 0
    assert prebuild_mock.call_count == 0

    # Post-commit --prebuild-gh2-index runs without --mcp-server-dir and skips summary/cache mutation.
    prebuild_mock.reset_mock()
    summary_path = pi._summary_path(runtime_root)
    summary_path.unlink(missing_ok=True)
    (runtime_root / "installer-cache").mkdir(parents=True, exist_ok=True)
    (runtime_root / "installer-cache" / "keep.txt").write_text("keep", encoding="utf-8")
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir",
            str(install_dir),
            "--runtime-root",
            str(runtime_root),
            "--prebuild-gh2-index",
        ],
    )
    assert pi._run_with_last_gasp(runtime_root) == 0
    assert prebuild_mock.call_count == 1
    assert not summary_path.exists()
    assert (runtime_root / "installer-cache" / "keep.txt").is_file()

    # Standalone failed validation must NOT run prebuild.
    prebuild_mock.reset_mock()
    monkeypatch.setattr(pi, "validate", lambda *_a, **_kw: False)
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
            "--knowledge",
        ],
    )
    assert pi.main() == 1
    assert prebuild_mock.call_count == 0

    # Conflicting mode flags (--verify-only + --prebuild-gh2-index) are rejected cleanly.
    prebuild_mock.reset_mock()
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir",
            str(install_dir),
            "--runtime-root",
            str(runtime_root),
            "--verify-only",
            "--prebuild-gh2-index",
        ],
    )
    with pytest.raises(SystemExit) as sys_exc:
        pi.main()
    assert sys_exc.value.code == 2
    assert prebuild_mock.call_count == 0
