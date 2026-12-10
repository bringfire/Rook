from __future__ import annotations

import importlib.util
import subprocess
import sys
import re
import shutil
from pathlib import Path

import pytest

from rook.agent.chat import prime_runtime_artifact as artifact
from .test_prime_runtime_artifact import PAYLOAD, digest, materialize_v2, metadata, write_payload


REPO = Path(__file__).resolve().parents[2]


def load_post_install(monkeypatch):
    monkeypatch.syspath_prepend(str(REPO / "installer"))
    spec = importlib.util.spec_from_file_location("task10_post_install", REPO / "installer/post_install.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


@pytest.mark.parametrize("exit_code", [0, 1])
def test_real_post_install_main_promotes_with_installed_wheel_before_chat_publication(tmp_path, monkeypatch, exit_code):
    module = load_post_install(monkeypatch)
    install = tmp_path / "app"
    install.mkdir()
    runtime = tmp_path / "runtime"
    incoming = install / "prime/.incoming/attempt"
    incoming.mkdir(parents=True)
    python = runtime / "venv/Scripts/python.exe"
    events = []
    monkeypatch.setattr(module, "_configure_install_logging", lambda *a: None)
    monkeypatch.setattr(module, "_update_install_summary", lambda *a, **k: None)
    monkeypatch.setattr(module, "cleanup_retired_codex_skills", lambda *a: None)
    monkeypatch.setattr(module, "get_runtime_paths", lambda root: (install, runtime / "data", runtime / "logs"))
    monkeypatch.setattr(module, "install_mcp_server", lambda *a: events.append("wheel") or python)
    monkeypatch.setattr(module, "install_user_assets", lambda *a, **k: True)
    monkeypatch.setattr(module, "create_env_examples", lambda *a: None)
    monkeypatch.setattr(module, "write_chat_service_manifest", lambda *a: events.append("chat") or True)

    def run(argv, **kwargs):
        assert events == ["wheel"]
        assert argv == [str(python), "-I", "-m", "rook.agent.chat.prime_runtime_artifact", "promote",
                        "--incoming-root", str(incoming), "--prime-root", str(install / "prime")]
        assert kwargs["shell"] is False and kwargs["check"] is False
        events.append("promote")
        return subprocess.CompletedProcess(argv, exit_code)

    monkeypatch.setattr(module.subprocess, "run", run)
    monkeypatch.setattr(sys, "argv", ["post_install.py", "--install-dir", str(install), "--mcp-server-dir", str(install / "mcp_server"),
                                    "--runtime-root", str(runtime), "--prime-incoming-dir", str(incoming), "--skip-validation"])
    assert module.main() == exit_code
    assert events == (["wheel", "promote", "chat"] if exit_code == 0 else ["wheel", "promote"])


def test_install_upgrade_repair_rollback_and_uninstall_preserve_durable_data(tmp_path, monkeypatch):
    local = tmp_path / "Local"
    roaming = tmp_path / "Roaming"
    install = local / "Rook/app"
    data = local / "Rook/data/rookchat/acp/v1"
    retained = {"sessions/session.jsonl": b"Prime-owned\n", "presentation/00000001.json": b"UI-only\n",
                "claims/session.open.claim": b"", "conversations/session.json": b"association\n"}
    write_payload(data, retained)
    iss = (REPO / "installer/RookSetup.iss").read_text(encoding="utf-8")
    deletion = re.search(r"(?ms)^\[InstallDelete\](.*?)(?=^\[)", iss).group(1)

    def apply_install_delete():
        for line in deletion.splitlines():
            if not line.startswith("Type:"): continue
            name = re.search(r'Name: "([^"]+)"', line).group(1)
            path = Path(name.replace("{app}", str(install)).replace("{localappdata}", str(local))
                        .replace("{userappdata}", str(roaming)).replace("\\", "/"))
            assert path.is_relative_to(tmp_path)
            if path.is_dir(): shutil.rmtree(path)
            else: path.unlink(missing_ok=True)

    history = {}
    versions = []
    for phase in ("install", "upgrade", "repair", "rollback"):
        apply_install_delete()
        for relative, content in retained.items(): assert (data / relative).read_bytes() == content
        for runtime_id, files in history.items():
            root = install / "prime/runtimes" / runtime_id
            assert {p.relative_to(root).as_posix(): p.read_bytes() for p in root.rglob("*") if p.is_file()} == files
        incoming = install / "prime/.incoming" / phase
        files = {**PAYLOAD, "pi.exe": b"version2" if phase in {"upgrade", "repair"} else b"version1"}
        write_payload(incoming, files)
        runtime_id = artifact.create_runtime_manifest(incoming, metadata(files))
        pointer = install / "prime/current.json"
        if versions: assert artifact.read_current_runtime_id(install / "prime") == versions[-1]
        else: assert not pointer.exists()
        artifact.promote_incoming_runtime(incoming, install / "prime")
        assert artifact.read_current_runtime_id(install / "prime") == runtime_id
        versions.append(runtime_id)
        root = install / "prime/runtimes" / runtime_id
        history[runtime_id] = {p.relative_to(root).as_posix(): p.read_bytes() for p in root.rglob("*") if p.is_file()}
    assert versions[0] == versions[3] and versions[1] == versions[2] and len(history) == 2

    module = load_post_install(monkeypatch)
    monkeypatch.setenv("LOCALAPPDATA", str(local))
    monkeypatch.setenv("APPDATA", str(roaming))
    monkeypatch.setattr(Path, "home", classmethod(lambda cls: tmp_path / "Home"))
    monkeypatch.setattr(module, "__file__", str(install / "post_install.py"))
    monkeypatch.setattr(module.shutil, "which", lambda name: None)
    monkeypatch.setattr(module.tempfile, "gettempdir", lambda: str(tmp_path / "Temp"))
    monkeypatch.setattr(module.subprocess, "run", lambda *a, **k: pytest.fail("uninstall fixture cannot launch a process"))
    monkeypatch.setattr(sys, "argv", ["post_install.py", "--uninstall"])
    assert module.main() == 0
    assert not install.exists()
    assert {p.relative_to(data).as_posix(): p.read_bytes() for p in data.rglob("*") if p.is_file()} == retained


def _setup_v2_post_install_fixture(tmp_path: Path, monkeypatch):
    module = load_post_install(monkeypatch)
    runtime_root = tmp_path / "runtime"
    install = runtime_root / "app"
    install.mkdir(parents=True)
    lock_file = install / "requirements-prime-kernel-lock.txt"
    lock_file.write_bytes(b"prime-agent-runtime==0.10.8\nmcp==2.2.0\n")
    lock_sha = digest(lock_file.read_bytes())
    kernel_env_id = "F" * 64

    # Materialize minimal private-runtime inputs expected by _ensure_private_runtime_inputs
    layout = module.python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, module.PRIVATE_PYTHON_VERSION
    )
    layout.private_python.parent.mkdir(parents=True, exist_ok=True)
    layout.private_python.write_bytes(b"python")
    layout.wheelhouse.mkdir(parents=True, exist_ok=True)
    layout.bootstrap_lock.write_text("", encoding="utf-8")
    layout.installer_tools_lock.write_text("", encoding="utf-8")
    layout.runtime_manifest.write_bytes(b'{"version":"3.11.9"}')

    incoming, runtime_id = materialize_v2(
        install / "prime/.incoming/v2",
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=lock_sha,
    )
    rook_python = runtime_root / "venv/Scripts/python.exe"
    rook_python.parent.mkdir(parents=True, exist_ok=True)
    rook_python.write_bytes(b"rook-python")
    return module, runtime_root, install, lock_file, lock_sha, kernel_env_id, incoming, runtime_id, rook_python


def test_post_install_v2_promotion_provisions_kernel_env_before_chat_manifest(tmp_path, monkeypatch):
    (
        module, runtime_root, install, _lock_file, lock_sha, kernel_env_id,
        incoming, runtime_id, rook_python,
    ) = _setup_v2_post_install_fixture(tmp_path, monkeypatch)
    events = []

    monkeypatch.setattr(module, "_configure_install_logging", lambda *a: None)
    monkeypatch.setattr(module, "_update_install_summary", lambda *a, **k: None)
    monkeypatch.setattr(module, "cleanup_retired_codex_skills", lambda *a: None)
    monkeypatch.setattr(module, "install_mcp_server", lambda *a: events.append("wheel") or rook_python)
    monkeypatch.setattr(module, "install_user_assets", lambda *a, **k: True)
    monkeypatch.setattr(module, "create_env_examples", lambda *a: None)
    monkeypatch.setattr(module, "write_chat_service_manifest", lambda *a: events.append("chat") or True)

    def fake_install_from_wheelhouse(label, layout, venv_dir, lock, runtime_name):
        assert label == "prime-kernel"
        assert runtime_name == "prime_kernel"
        assert venv_dir == install / "prime" / "kernel-venvs" / kernel_env_id
        venv_dir.mkdir(parents=True, exist_ok=True)
        py = venv_dir / "Scripts/python.exe"
        py.parent.mkdir(parents=True, exist_ok=True)
        py.write_bytes(b"kernel-python")
        events.append("kernel_wheels")
        return py

    monkeypatch.setattr(module, "_install_from_wheelhouse", fake_install_from_wheelhouse)

    def fake_probe(argv, *, env, timeout=0):
        assert argv[1:3] == ["-I", "-c"]
        assert "rlm.repl" in argv[3]
        events.append("kernel_probe")
        return subprocess.CompletedProcess(argv, 0, stdout="ok\n", stderr="")

    monkeypatch.setattr(module, "_run_install_command", fake_probe)

    def fake_run(argv, **kwargs):
        assert "--incoming-root" in argv
        events.append("promote")
        artifact.promote_incoming_runtime(incoming, install / "prime")
        return subprocess.CompletedProcess(argv, 0)

    monkeypatch.setattr(module.subprocess, "run", fake_run)
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir", str(install),
            "--mcp-server-dir", str(install / "mcp_server"),
            "--runtime-root", str(runtime_root),
            "--prime-incoming-dir", str(incoming),
            "--skip-validation",
        ],
    )
    assert module.main() == 0
    assert events == ["wheel", "promote", "kernel_wheels", "kernel_probe", "chat"]
    verified = artifact.verify_kernel_env_manifest(
        install / "prime/kernel-venvs" / kernel_env_id, kernel_env_id, lock_sha
    )
    assert verified["kernelPythonVersion"] == "3.11.9"
    assert artifact.read_current_runtime_id(install / "prime") == runtime_id


@pytest.mark.parametrize("failure_mode", ["lock_sha_mismatch", "probe_failed"])
def test_post_install_v2_kernel_provisioning_fails_closed(tmp_path, monkeypatch, failure_mode):
    (
        module, runtime_root, install, lock_file, _lock_sha, kernel_env_id,
        incoming, _runtime_id, rook_python,
    ) = _setup_v2_post_install_fixture(tmp_path, monkeypatch)
    chat_called = []

    monkeypatch.setattr(module, "_configure_install_logging", lambda *a: None)
    monkeypatch.setattr(module, "_update_install_summary", lambda *a, **k: None)
    monkeypatch.setattr(module, "cleanup_retired_codex_skills", lambda *a: None)
    monkeypatch.setattr(module, "install_mcp_server", lambda *a: rook_python)
    monkeypatch.setattr(module, "install_user_assets", lambda *a, **k: True)
    monkeypatch.setattr(module, "create_env_examples", lambda *a: None)
    monkeypatch.setattr(module, "write_chat_service_manifest", lambda *a: chat_called.append(True) or True)

    if failure_mode == "lock_sha_mismatch":
        lock_file.write_bytes(b"tampered lock\n")
    else:
        def fake_wheelhouse(label, layout, venv_dir, lock, runtime_name):
            venv_dir.mkdir(parents=True, exist_ok=True)
            py = venv_dir / "Scripts/python.exe"
            py.parent.mkdir(parents=True, exist_ok=True)
            py.write_bytes(b"kernel-python")
            return py

        monkeypatch.setattr(module, "_install_from_wheelhouse", fake_wheelhouse)
        monkeypatch.setattr(
            module,
            "_run_install_command",
            lambda argv, **kwargs: subprocess.CompletedProcess(argv, 1, stdout="", stderr="ModuleNotFoundError"),
        )

    def fake_run(argv, **kwargs):
        artifact.promote_incoming_runtime(incoming, install / "prime")
        return subprocess.CompletedProcess(argv, 0)

    monkeypatch.setattr(module.subprocess, "run", fake_run)
    monkeypatch.setattr(
        sys,
        "argv",
        [
            "post_install.py",
            "--install-dir", str(install),
            "--mcp-server-dir", str(install / "mcp_server"),
            "--runtime-root", str(runtime_root),
            "--prime-incoming-dir", str(incoming),
            "--skip-validation",
        ],
    )
    assert module.main() == 1
    assert not chat_called
    assert not (install / "prime/kernel-venvs" / kernel_env_id / artifact.KERNEL_MANIFEST_FILENAME).exists()
