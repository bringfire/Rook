from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import re
import shutil
from pathlib import Path

import pytest

from rook.agent.chat import prime_runtime_artifact as artifact
from .test_prime_runtime_artifact import PAYLOAD, digest, materialize, materialize_v2, metadata, write_payload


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
    incoming, _ = materialize(install / "prime/.incoming/attempt")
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
    lock_file.write_bytes(
        b"prime-agent-runtime==0.10.8 --hash=sha256:" + b"a" * 64 + b"\n"
        b"mcp==2.3.0 --hash=sha256:" + b"b" * 64 + b"\n"
    )
    lock_sha = digest(lock_file.read_bytes())
    kernel_env_id = "F" * 64

    # Materialize minimal private-runtime inputs expected by _ensure_private_runtime_inputs
    layout = module.python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, module.PRIVATE_PYTHON_VERSION
    )
    layout.private_python.parent.mkdir(parents=True, exist_ok=True)
    layout.private_python.write_bytes(b"python")
    layout.wheelhouse.mkdir(parents=True, exist_ok=True)
    (install / "kernel-wheelhouse").mkdir(parents=True, exist_ok=True)
    layout.bootstrap_lock.write_text(
        "pip==26.2.2 --hash=sha256:" + "c" * 64 + "\n",
        encoding="utf-8",
    )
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

    def fake_install_from_wheelhouse(label, layout, venv_dir, lock, runtime_name, *, wheelhouse=None):
        assert label == "prime-kernel"
        assert runtime_name == f"prime_kernel_{kernel_env_id}"
        assert wheelhouse == install / "kernel-wheelhouse"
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
        assert "sys.implementation.name == 'cpython'" in argv[3]
        events.append("kernel_probe")
        return subprocess.CompletedProcess(argv, 0, stdout="3.11.9\n", stderr="")

    monkeypatch.setattr(module, "_run_install_command", fake_probe)

    def fake_run(argv, **kwargs):
        if "verify" in argv:
            events.append("verify")
            artifact.verify_runtime_payload(incoming, runtime_id)
            return subprocess.CompletedProcess(argv, 0)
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
    assert events == ["wheel", "verify", "kernel_wheels", "kernel_probe", "promote", "chat"]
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
    promote_called = []

    prior_incoming, prior_v1_id = materialize(install / "prime/.incoming/prior")
    artifact.promote_incoming_runtime(prior_incoming, install / "prime")
    assert artifact.read_current_runtime_id(install / "prime") == prior_v1_id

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
        def fake_wheelhouse(label, layout, venv_dir, lock, runtime_name, **_kwargs):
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
        if "verify" in argv:
            artifact.verify_runtime_payload(incoming, _runtime_id)
            return subprocess.CompletedProcess(argv, 0)
        promote_called.append(True)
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
    assert not promote_called
    assert not chat_called
    assert artifact.read_current_runtime_id(install / "prime") == prior_v1_id
    assert not (install / "prime/kernel-venvs" / kernel_env_id / artifact.KERNEL_MANIFEST_FILENAME).exists()


def test_post_install_kernel_install_state_is_keyed_per_kernel_env_id(tmp_path, monkeypatch):
    module, runtime_root, install, lock_file, lock_sha, kernel_env_id, _, _, _ = _setup_v2_post_install_fixture(
        tmp_path, monkeypatch
    )
    recorded_names = []

    def fake_install_from_wheelhouse(label, layout, venv_dir, lock, runtime_name, *, wheelhouse=None):
        del label, lock, wheelhouse
        recorded_names.append(runtime_name)
        state = module.python_runtime_install.read_install_state(layout.install_state)
        state[runtime_name] = {"lockfile_sha256": digest(lock_file.read_bytes())}
        module.python_runtime_install.write_install_state(layout.install_state, state)
        venv_dir.mkdir(parents=True, exist_ok=True)
        py = venv_dir / "Scripts/python.exe"
        py.parent.mkdir(parents=True, exist_ok=True)
        py.write_bytes(b"kernel-python")
        return py

    monkeypatch.setattr(module, "_install_from_wheelhouse", fake_install_from_wheelhouse)
    monkeypatch.setattr(
        module,
        "_run_install_command",
        lambda argv, **kwargs: subprocess.CompletedProcess(argv, 0, stdout="3.11.9\n", stderr=""),
    )

    alt_id = "1" * 64
    assert module.install_prime_kernel_env(
        install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha
    )
    assert module.install_prime_kernel_env(
        install, runtime_root, kernel_env_id=alt_id, expected_lock_sha256=lock_sha
    )
    assert recorded_names == [f"prime_kernel_{kernel_env_id}", f"prime_kernel_{alt_id}"]
    state = module.python_runtime_install.read_install_state(runtime_root / "data/install-state.json")
    assert set(state) >= {f"prime_kernel_{kernel_env_id}", f"prime_kernel_{alt_id}"}


def test_post_install_v2_upgrade_preserves_working_shared_kernel_on_legacy_state_and_failure(tmp_path, monkeypatch):
    module, runtime_root, install, lock_file, lock_sha, kernel_env_id, _, _, _ = _setup_v2_post_install_fixture(
        tmp_path, monkeypatch
    )
    venv_dir = install / "prime" / "kernel-venvs" / kernel_env_id
    py = venv_dir / "Scripts/python.exe"
    py.parent.mkdir(parents=True, exist_ok=True)
    py.write_bytes(b"working-kernel-python")
    sentinel = venv_dir / "working-sentinel.txt"
    sentinel.write_text("intact", encoding="utf-8")
    artifact.write_kernel_env_manifest(
        venv_dir,
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=lock_sha,
        kernel_python_version=module.PRIVATE_PYTHON_VERSION,
    )
    # Seed legacy install-state keyed under old "prime_kernel" (no per-ID entry yet).
    module.python_runtime_install.write_install_state(
        runtime_root / "data/install-state.json",
        {"prime_kernel": {"lockfile_sha256": digest(lock_file.read_bytes())}},
    )

    def run_reuse_checks(argv, **kwargs):
        if "-c" in argv:
            return subprocess.CompletedProcess(argv, 0, stdout="3.11.9\n", stderr="")
        if "freeze" in argv:
            return subprocess.CompletedProcess(
                argv, 0, stdout="pip==26.2.2\nprime-agent-runtime==0.10.8\nmcp==2.3.0\n", stderr=""
            )
        raise AssertionError(f"unexpected command: {argv}")

    monkeypatch.setattr(module, "_run_install_command", run_reuse_checks)
    monkeypatch.setattr(
        module,
        "_install_from_wheelhouse",
        lambda *a, **k: pytest.fail("working shared kernel must not be deleted or rebuilt"),
    )

    reused = module.install_prime_kernel_env(
        install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha
    )
    assert reused == py
    assert sentinel.read_text(encoding="utf-8") == "intact"
    migrated = module.python_runtime_install.read_install_state(runtime_root / "data/install-state.json")
    assert f"prime_kernel_{kernel_env_id}" in migrated

    # Reuse must reject non-canonical manifest bytes, freeze mismatch, and unlaunchable interpreter.
    rebuild_triggers = []

    def track_rebuild(label, layout, target_venv, lock, runtime_name, *, wheelhouse=None):
        rebuild_triggers.append("rebuilt")
        return None

    monkeypatch.setattr(module, "_install_from_wheelhouse", track_rebuild)

    # 1) Non-canonical pretty-printed manifest JSON -> rejected & triggers rebuild (backup restores after).
    manifest_file = venv_dir / "prime-kernel-manifest.json"
    manifest_file.write_text(json.dumps(json.loads(manifest_file.read_text("utf-8")), indent=2), encoding="utf-8")
    assert module.install_prime_kernel_env(install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha) is None
    assert rebuild_triggers == ["rebuilt"]
    artifact.write_kernel_env_manifest(
        venv_dir, kernel_env_id=kernel_env_id, kernel_lock_sha256=lock_sha, kernel_python_version=module.PRIVATE_PYTHON_VERSION
    )

    # 2) Freeze mismatch (missing locked mcp package) -> rejected & triggers rebuild.
    monkeypatch.setattr(
        module,
        "_run_install_command",
        lambda argv, **kwargs: subprocess.CompletedProcess(
            argv, 0, stdout=("3.11.9\n" if "-c" in argv else "pip==26.2.2\nprime-agent-runtime==0.10.8\n"), stderr=""
        ),
    )
    assert module.install_prime_kernel_env(install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha) is None
    assert rebuild_triggers == ["rebuilt", "rebuilt"]

    # 3) Unlaunchable interpreter (OSError during probe) -> rejected cleanly as failed reuse & triggers rebuild.
    def raise_oserror(argv, **kwargs):
        raise OSError("cannot launch")

    monkeypatch.setattr(module, "_run_install_command", raise_oserror)
    assert module.install_prime_kernel_env(install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha) is None
    assert rebuild_triggers == ["rebuilt", "rebuilt", "rebuilt"]

    # Part B: force rebuild (missing manifest) and inject failure -> backup kernel restores intact.
    (venv_dir / "prime-kernel-manifest.json").unlink()

    def failing_wheelhouse(label, layout, target_venv, lock, runtime_name, *, wheelhouse=None):
        target_venv.mkdir(parents=True, exist_ok=True)
        (target_venv / "partial.txt").write_text("broken", encoding="utf-8")
        return None

    monkeypatch.setattr(module, "_install_from_wheelhouse", failing_wheelhouse)
    failed = module.install_prime_kernel_env(
        install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha
    )
    assert failed is None
    assert sentinel.read_text(encoding="utf-8") == "intact"
    assert not (venv_dir / "partial.txt").exists()


def test_post_install_v2_kernel_rebuild_restores_backup_on_probe_timeout_exception(tmp_path, monkeypatch):
    module, runtime_root, install, _, lock_sha, kernel_env_id, _, _, _ = _setup_v2_post_install_fixture(
        tmp_path, monkeypatch
    )
    venv_dir = install / "prime" / "kernel-venvs" / kernel_env_id
    venv_dir.mkdir(parents=True, exist_ok=True)
    sentinel = venv_dir / "working-sentinel.txt"
    sentinel.write_text("original-intact", encoding="utf-8")

    def fake_wheelhouse(label, layout, target_venv, lock, runtime_name, *, wheelhouse=None):
        target_venv.mkdir(parents=True, exist_ok=True)
        py = target_venv / "Scripts/python.exe"
        py.parent.mkdir(parents=True, exist_ok=True)
        py.write_bytes(b"new-python")
        return py

    def raise_timeout(argv, **kwargs):
        raise subprocess.TimeoutExpired(argv, 120)

    monkeypatch.setattr(module, "_install_from_wheelhouse", fake_wheelhouse)
    monkeypatch.setattr(module, "_run_install_command", raise_timeout)

    with pytest.raises(subprocess.TimeoutExpired):
        module.install_prime_kernel_env(
            install, runtime_root, kernel_env_id=kernel_env_id, expected_lock_sha256=lock_sha
        )

    assert sentinel.read_text(encoding="utf-8") == "original-intact"
    assert not any(p.name.startswith(f".{kernel_env_id}.bak-") for p in (install / "prime/kernel-venvs").iterdir())


def test_post_install_rejects_malformed_kernel_env_id_traversal(tmp_path, monkeypatch):
    module, runtime_root, install, _, lock_sha, _, _, _, _ = _setup_v2_post_install_fixture(tmp_path, monkeypatch)
    outside = install / "escape-target"
    outside.mkdir(parents=True)
    sentinel = outside / "keep.txt"
    sentinel.write_text("safe", encoding="utf-8")

    bad_manifest = install / "bad-manifest.json"
    bad_manifest.write_text(
        f'{{"schemaVersion": 2, "kernelEnv": {{"kernelEnvId": "../../escape-target", "kernelLockSha256": "{lock_sha}"}}}}',
        encoding="utf-8",
    )
    with pytest.raises(ValueError, match="invalid"):
        module._parse_v2_kernel_spec(bad_manifest)

    assert (
        module.install_prime_kernel_env(
            install, runtime_root, kernel_env_id="../../escape-target", expected_lock_sha256=lock_sha
        )
        is None
    )
    assert sentinel.read_text(encoding="utf-8") == "safe"


def test_post_install_rejects_wrong_cpython_patch_in_both_reuse_and_fresh_probes(tmp_path, monkeypatch):
    module, runtime_root, install, _, lock_sha, kernel_env_id, incoming, runtime_id, rook_python = (
        _setup_v2_post_install_fixture(tmp_path, monkeypatch)
    )
    venv_dir = install / "prime" / "kernel-venvs" / kernel_env_id
    py = venv_dir / "Scripts/python.exe"
    py.parent.mkdir(parents=True, exist_ok=True)
    py.write_bytes(b"wrong-patch-python")
    artifact.write_kernel_env_manifest(
        venv_dir,
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=lock_sha,
        kernel_python_version=module.PRIVATE_PYTHON_VERSION,
    )

    monkeypatch.setattr(module, "_configure_install_logging", lambda *a: None)
    monkeypatch.setattr(module, "_update_install_summary", lambda *a, **k: None)
    monkeypatch.setattr(module, "cleanup_retired_codex_skills", lambda *a: None)
    monkeypatch.setattr(module, "install_mcp_server", lambda *a: rook_python)
    monkeypatch.setattr(module, "install_user_assets", lambda *a, **k: True)
    monkeypatch.setattr(module, "create_env_examples", lambda *a: None)

    rebuilds = []
    promote_called = []

    def fake_wheelhouse(label, layout, target_venv, lock, runtime_name, *, wheelhouse=None):
        rebuilds.append("rebuilt")
        target_venv.mkdir(parents=True, exist_ok=True)
        out_py = target_venv / "Scripts/python.exe"
        out_py.parent.mkdir(parents=True, exist_ok=True)
        out_py.write_bytes(b"rebuilt-wrong-patch")
        return out_py

    monkeypatch.setattr(module, "_install_from_wheelhouse", fake_wheelhouse)
    monkeypatch.setattr(
        module,
        "_run_install_command",
        lambda argv, **kwargs: subprocess.CompletedProcess(argv, 0, stdout="3.11.8\n", stderr=""),
    )

    def fake_run(argv, **kwargs):
        if "verify" in argv:
            artifact.verify_runtime_payload(incoming, runtime_id)
            return subprocess.CompletedProcess(argv, 0)
        promote_called.append(True)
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
    assert rebuilds == ["rebuilt"]
    assert not promote_called
    assert not (install / "prime/current.json").exists()
