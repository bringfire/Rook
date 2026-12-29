"""Rook post-install setup - called by the Inno Setup installer.

This script runs after the installer copies files. It handles:
  1. Create a managed Rook runtime under %LOCALAPPDATA%\\Rook
  2. Install the rook-mcp Python package from the bundled wheelhouse
  3. Set up Chirp adapter service from the bundled wheelhouse
  4. Register rook MCP server in documented user-scope client config
  5. Merge Rook config into Claude Desktop config (if installed)
  6. Generate user-level config.toml for OpenAI Codex CLI
  7. Copy curated Codex skills to ~/.codex/skills (Claude Code gets skills via the marketplace plugin)
  8. Validate the installation

Uses only stdlib so it can run before dependencies are installed.
"""

import argparse
import importlib.metadata
import json
import logging
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import traceback
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

try:
    import tomllib
except ModuleNotFoundError:  # Python 3.10 fallback
    tomllib = None  # type: ignore[assignment]

import process_rebuild_guard
import python_runtime_install

# The standalone installer ships this module alongside post_install.py.
if Path(__file__).with_name("rook_client_config.py").is_file():
    import rook_client_config as client_config
else:  # Source checkout
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "mcp_server" / "src"))
    try:
        from rook import rook_client_config as client_config
    finally:
        sys.path.pop(0)


MANAGED_COMPANION_RUNTIMES = ("net8.0", "net7.0", "net48")
PRIVATE_PYTHON_VERSION = "3.11.9"
PROFILE_ENV_VAR = "ROOK_MCP_TOOL_PROFILE"
TARGET_MODE_ENV_VAR = "ROOK_MCP_TARGET_MODE"
SHARED_CLIENT_TARGET_MODE = "shared_client"
ANTIGRAVITY_MANAGED_MARKER = ".rook-managed.json"
CURATED_AGENT_SKILLS = (
    "capture-convention",
    "chirp",
    "chirp-cascade",
    "clean-layers",
    "design-grasshopper",
    "execute-grasshopper",
    "grasshopper2",
    "plan-grasshopper",
    "project-setup",
    "twisted-column",
)
INSTALL_COMMAND_TIMEOUT_SECONDS = 1800
_INSTALL_LOGGER = logging.getLogger("rook.post_install")
_INSTALL_LOGGING_CONFIGURED = False
_INSTALL_LOG_PATH: Path | None = None
_SHA256_UPPER_RE = re.compile(r"^[0-9A-F]{64}$")
_FILE_ATTRIBUTE_REPARSE_POINT = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
_UNINSTALL_RUNTIME_ROOT: Path | None = None
_ACTIVE_TX_BACKUP_ID: str | None = None


def _is_reparse_or_symlink(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        info = path.lstat()
    except OSError:
        return False
    return bool(stat.S_ISLNK(info.st_mode) or (getattr(info, "st_file_attributes", 0) & _FILE_ATTRIBUTE_REPARSE_POINT))


def _verify_existing_prime_kernel(
    venv_dir: Path,
    kernel_env_id: str,
    expected_lock_sha256: str,
    *,
    layout: python_runtime_install.RuntimeLayout,
    lock: Path,
) -> Path | None:
    if not venv_dir.exists() or _is_reparse_or_symlink(venv_dir) or not venv_dir.is_dir():
        return None
    py = get_venv_python(venv_dir)
    manifest_file = venv_dir / "prime-kernel-manifest.json"
    if _is_reparse_or_symlink(py.parent) or _is_reparse_or_symlink(py) or not py.is_file():
        return None
    if _is_reparse_or_symlink(manifest_file) or not manifest_file.is_file():
        return None
    if _is_reparse_or_symlink(layout.bootstrap_lock) or not layout.bootstrap_lock.is_file():
        return None
    try:
        raw_bytes = manifest_file.read_bytes()
        manifest = json.loads(raw_bytes.decode("utf-8", errors="strict"))
    except (OSError, UnicodeError, json.JSONDecodeError):
        return None
    if (
        not isinstance(manifest, dict)
        or set(manifest) != {"schemaVersion", "kernelEnvId", "kernelLockSha256", "kernelPythonVersion"}
        or manifest.get("schemaVersion") != 1
        or manifest.get("kernelEnvId") != kernel_env_id
        or manifest.get("kernelLockSha256") != expected_lock_sha256
        or manifest.get("kernelPythonVersion") != PRIVATE_PYTHON_VERSION
    ):
        return None
    canonical = (
        json.dumps(manifest, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("utf-8") + b"\n"
    )
    if raw_bytes != canonical:
        return None
    env = python_runtime_install.build_sanitized_python_env(require_virtualenv=True)
    try:
        if not _probe_prime_kernel_python(py, env):
            return None
        freeze = _run_install_command(
            [str(py), "-m", "pip", "freeze", "--all"],
            env=env,
            timeout=300,
        )
        if freeze.returncode != 0:
            return None
        if python_runtime_install.freeze_mismatches(freeze.stdout or "", [layout.bootstrap_lock, lock]):
            return None
    except (OSError, subprocess.SubprocessError, ValueError):
        return None
    return py


def _probe_prime_kernel_python(py: Path, env: dict[str, str]) -> bool:
    probe = _run_install_command(
        [
            str(py),
            "-I",
            "-c",
            "import sys, rlm.repl, mcp, jwt, dill; "
            "assert sys.implementation.name == 'cpython'; "
            "print(f'{sys.version_info[0]}.{sys.version_info[1]}.{sys.version_info[2]}')",
        ],
        env=env,
        timeout=120,
    )
    return probe.returncode == 0 and (probe.stdout or "").strip() == PRIVATE_PYTHON_VERSION


def _codex_on_path() -> bool:
    """Check if the Codex CLI is available on PATH."""
    return shutil.which("codex") is not None


def find_python() -> str:
    """Return the bootstrap Python executable path."""
    return sys.executable


def get_runtime_root(explicit_root: str | None = None) -> Path:
    if explicit_root:
        return Path(explicit_root)
    local_appdata = os.environ.get("LOCALAPPDATA")
    if local_appdata:
        return Path(local_appdata) / "Rook"
    return Path.home() / "AppData" / "Local" / "Rook"


def get_runtime_paths(runtime_root: Path) -> tuple[Path, Path, Path]:
    return runtime_root / "venv", runtime_root / "data", runtime_root / "logs"


def _summary_path(runtime_root: Path) -> Path:
    return runtime_root / "logs" / "post_install_summary.json"


def _post_install_log_path(runtime_root: Path) -> Path:
    return runtime_root / "logs" / "post_install.log"


def _configure_install_logging(runtime_root: Path) -> None:
    global _INSTALL_LOGGING_CONFIGURED, _INSTALL_LOG_PATH
    log_path = _post_install_log_path(runtime_root)
    if _INSTALL_LOGGING_CONFIGURED and _INSTALL_LOG_PATH == log_path:
        return

    log_path.parent.mkdir(parents=True, exist_ok=True)
    _close_install_logging()

    handler = logging.FileHandler(log_path, mode="a", encoding="utf-8")
    formatter = logging.Formatter("%(asctime)sZ %(levelname)s %(message)s")
    formatter.converter = time.gmtime
    handler.setFormatter(formatter)
    _INSTALL_LOGGER.setLevel(logging.INFO)
    _INSTALL_LOGGER.addHandler(handler)
    _INSTALL_LOGGER.propagate = False
    _INSTALL_LOGGING_CONFIGURED = True
    _INSTALL_LOG_PATH = log_path
    _INSTALL_LOGGER.info("post_install logging configured")


def _close_install_logging() -> None:
    global _INSTALL_LOGGING_CONFIGURED, _INSTALL_LOG_PATH
    for existing in list(_INSTALL_LOGGER.handlers):
        _INSTALL_LOGGER.removeHandler(existing)
        existing.close()
    _INSTALL_LOGGING_CONFIGURED = False
    _INSTALL_LOG_PATH = None


def _read_install_summary(runtime_root: Path) -> dict:
    path = _summary_path(runtime_root)
    if not path.exists():
        return {"schema_version": 1}
    try:
        payload = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {"schema_version": 1}
    return payload if isinstance(payload, dict) else {"schema_version": 1}


def _write_install_summary(runtime_root: Path, payload: dict) -> None:
    payload = {**payload, "schema_version": 1}
    path = _summary_path(runtime_root)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2), encoding="utf-8")


def _update_install_summary(runtime_root: Path, **updates) -> None:
    payload = _read_install_summary(runtime_root)
    payload.update({key: value for key, value in updates.items() if value is not None})
    _write_install_summary(runtime_root, payload)


def _append_install_summary_warnings(payload: dict, warnings: list[str]) -> None:
    if not warnings:
        return
    existing = payload.get("warnings")
    if not isinstance(existing, list):
        existing = []
    seen = {str(item) for item in existing}
    for warning in warnings:
        if warning not in seen:
            existing.append(warning)
            seen.add(warning)
    payload["warnings"] = existing


def get_venv_python(venv_dir: Path) -> Path:
    if os.name == "nt":
        return venv_dir / "Scripts" / "python.exe"
    return venv_dir / "bin" / "python"


def _make_rebuild_guard(label: str, runtime_root: Path):
    return process_rebuild_guard.RebuildGuard(
        label=label,
        rook_root=str(runtime_root),
        current_pid=os.getpid(),
    )


def _combined_output(result: subprocess.CompletedProcess[str]) -> str:
    return "\n".join(part for part in (result.stdout, result.stderr) if part)


def _run_install_command(
    command: list[str],
    *,
    env: dict[str, str],
    timeout: int = INSTALL_COMMAND_TIMEOUT_SECONDS,
) -> subprocess.CompletedProcess[str]:
    command_text = " ".join(command)
    print(f"Running: {command_text}")
    _INSTALL_LOGGER.info("Running: %s", command_text)
    result = subprocess.run(
        command,
        capture_output=True,
        text=True,
        timeout=timeout,
        env=env,
    )
    if result.stdout:
        print(result.stdout)
        _INSTALL_LOGGER.info("stdout:\n%s", result.stdout)
    if result.stderr:
        print(result.stderr)
        _INSTALL_LOGGER.info("stderr:\n%s", result.stderr)
    return result


def _ensure_private_runtime_inputs(
    layout: python_runtime_install.RuntimeLayout,
    lock: Path,
    *,
    wheelhouse: Path | None = None,
) -> bool:
    required = [
        (layout.private_python, "private Python runtime"),
        (layout.wheelhouse, "Python wheelhouse"),
        (layout.bootstrap_lock, "bootstrap requirements lock"),
        (layout.installer_tools_lock, "installer tools lock"),
        (layout.runtime_manifest, "Python runtime manifest"),
        (lock, "requirements lock"),
    ]
    if wheelhouse is not None and wheelhouse != layout.wheelhouse:
        required.append((wheelhouse, "Prime kernel wheelhouse"))
    for path, label in required:
        if not path.exists():
            print(f"Missing {label}: {path}")
            return False
    return True


_BUNDLED_UV: dict[Path, python_runtime_install.BundledTool] = {}


def _bundled_uv(
    layout: python_runtime_install.RuntimeLayout,
) -> python_runtime_install.BundledTool | None:
    """uv.exe from the hash-locked wheelhouse wheel, extracted once per finalizer run."""
    if layout.rook_root in _BUNDLED_UV:
        return _BUNDLED_UV[layout.rook_root]
    try:
        tool = python_runtime_install.extract_bundled_uv(
            layout.wheelhouse,
            layout.installer_tools_lock,
            layout.installer_cache / "tools",
        )
    except (OSError, ValueError, KeyError) as exc:
        print(f"Could not prepare the bundled uv installer tool: {exc}")
        _INSTALL_LOGGER.error("bundled uv extraction failed: %r", exc)
        return None
    _INSTALL_LOGGER.info("bundled uv ready: %s", tool.evidence())
    _BUNDLED_UV[layout.rook_root] = tool
    return tool


def _remove_uv_cache(label: str, cache_dir: Path) -> None:
    try:
        if cache_dir.exists():
            shutil.rmtree(cache_dir)
    except OSError as exc:
        # Not fatal: the venv does not depend on the cache (hardlinks survive it),
        # and the finalizer removes the whole installer-cache root at exit.
        _INSTALL_LOGGER.warning("%s uv cache cleanup failed at %s: %r", label, cache_dir, exc)


def _remove_installer_cache(runtime_root: Path) -> None:
    """Drop uv caches and the extracted uv.exe; runs on every finalizer exit."""
    installer_cache = python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, PRIVATE_PYTHON_VERSION
    ).installer_cache
    _BUNDLED_UV.pop(runtime_root, None)
    try:
        if installer_cache.exists():
            shutil.rmtree(installer_cache)
    except OSError as exc:
        _INSTALL_LOGGER.warning("installer cache cleanup failed at %s: %r", installer_cache, exc)


def _create_venv(layout: python_runtime_install.RuntimeLayout, venv_dir: Path) -> Path | None:
    venv_python = get_venv_python(venv_dir)
    if venv_python.exists():
        return venv_python

    print(f"Creating virtual environment at {venv_dir}...")
    # --without-pip: ensurepip costs ~15 s per venv; uv installs the pinned pip +
    # setuptools from the bootstrap lock instead.
    result = _run_install_command(
        [str(layout.private_python), "-m", "venv", "--without-pip", str(venv_dir)],
        env=python_runtime_install.build_sanitized_python_env(require_virtualenv=False),
        timeout=600,
    )
    if result.returncode != 0:
        print(f"venv creation failed with exit code {result.returncode}")
        return None
    if not venv_python.exists():
        print(f"venv Python not found at {venv_python}")
        return None
    return venv_python


def _remove_stale_venv(label: str, venv_dir: Path) -> bool:
    try:
        shutil.rmtree(venv_dir)
    except OSError as exc:
        print(
            f"Could not remove stale {label} virtual environment at {venv_dir}: {exc}. "
            "Close Rhino/Revit and any Rook Python processes, then rerun the installer. "
            "If the directory is still locked, reboot and repair the installation."
        )
        return False
    if venv_dir.exists():
        print(
            f"Could not remove stale {label} virtual environment at {venv_dir}. "
            "Close Rhino/Revit and any Rook Python processes, then rerun the installer. "
            "If the directory is still locked, reboot and repair the installation."
        )
        return False
    return True


def _utc_now() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def _record_install_state(
    layout: python_runtime_install.RuntimeLayout,
    runtime_name: str,
    venv_dir: Path,
    venv_python: Path,
    lock: Path,
    python_identity_hash: str,
    lockfile_sha256: str,
    pip_check_output: str,
    installer_tool: dict[str, str],
) -> None:
    state = python_runtime_install.read_install_state(layout.install_state)
    state.pop("schema_version", None)
    state["python"] = {
        "path": str(layout.private_python),
        "version": PRIVATE_PYTHON_VERSION,
        "identity_hash": python_identity_hash,
        "runtime_manifest_path": str(layout.runtime_manifest),
        "runtime_manifest_sha256": python_identity_hash,
    }
    state[runtime_name] = {
        "venv_path": str(venv_dir),
        "python_path": str(venv_python),
        "python_identity_hash": python_identity_hash,
        "lockfile_path": str(lock),
        "lockfile_sha256": lockfile_sha256,
        "installed_utc": _utc_now(),
        "pip_check": pip_check_output.strip(),
        # The tool that installed this venv, and proof it installed exactly the locks.
        "installer_tool": installer_tool,
        "freeze_matches_locks": True,
    }
    python_runtime_install.write_install_state(layout.install_state, state)


def _record_venv_rebuild_summary(
    runtime_root: Path,
    runtime_name: str,
    label: str,
    retry_count: int,
    outcome: str,
    failure_stage: str | None = None,
    guard_close_failures: list[str] | None = None,
    guard_thread_died_unexpectedly: bool = False,
) -> None:
    payload = _read_install_summary(runtime_root)
    rebuilds = payload.get("venv_rebuilds")
    if not isinstance(rebuilds, dict):
        rebuilds = {}
    entry = {
        "guard_label": label,
        "retry_count": retry_count,
        "outcome": outcome,
        "updated_utc": _utc_now(),
    }
    if failure_stage is not None:
        entry["failure_stage"] = failure_stage
    if guard_close_failures:
        entry["guard_close_failures"] = guard_close_failures
    if guard_thread_died_unexpectedly:
        entry["guard_thread_died_unexpectedly"] = True
    rebuilds[runtime_name] = entry
    payload["venv_rebuilds"] = rebuilds
    warnings = [
        f"{label} rebuild guard close failure: {failure}"
        for failure in (guard_close_failures or [])
    ]
    if guard_thread_died_unexpectedly:
        warnings.append(f"{label} rebuild guard sweep thread died unexpectedly")
    _append_install_summary_warnings(payload, warnings)
    _write_install_summary(runtime_root, payload)


def _collect_rebuild_guard_health(label: str, guard) -> tuple[list[str], bool]:
    close_failures = [str(failure) for failure in getattr(guard, "close_failures", [])]
    for failure in close_failures:
        _INSTALL_LOGGER.error("%s rebuild guard close failure: %s", label, failure)

    thread_died = bool(getattr(guard, "thread_died_unexpectedly", False))
    if thread_died:
        _INSTALL_LOGGER.error("%s rebuild guard sweep thread died unexpectedly", label)

    return close_failures, thread_died


def _tx_venv_backup_dir(
    layout: python_runtime_install.RuntimeLayout, runtime_name: str
) -> Path | None:
    if not _ACTIVE_TX_BACKUP_ID:
        return None
    if runtime_name == "rook":
        return layout.rook_root / f".tx-backup-{_ACTIVE_TX_BACKUP_ID}" / "venv"
    if runtime_name == "chirp":
        return layout.chirp_venv.parent / f".venv.tx-backup-{_ACTIVE_TX_BACKUP_ID}"
    return None


def _is_existing_venv_healthy(
    layout: python_runtime_install.RuntimeLayout,
    venv_dir: Path,
    lock: Path,
) -> bool:
    venv_python = get_venv_python(venv_dir)
    if not _venv_python_is_usable(venv_python):
        return False
    env = python_runtime_install.build_sanitized_python_env(require_virtualenv=True)
    try:
        check = _run_install_command([str(venv_python), "-m", "pip", "check"], env=env, timeout=300)
        if check.returncode != 0:
            return False
        freeze = _run_install_command(
            [str(venv_python), "-m", "pip", "freeze", "--all"], env=env, timeout=300
        )
        if freeze.returncode != 0:
            return False
        if python_runtime_install.freeze_mismatches(
            freeze.stdout, [layout.bootstrap_lock, lock]
        ):
            return False
    except (OSError, subprocess.SubprocessError, ValueError):
        return False
    return True


def _install_from_wheelhouse_once(
    label: str,
    layout: python_runtime_install.RuntimeLayout,
    venv_dir: Path,
    lock: Path,
    runtime_name: str,
    python_identity_hash: str,
    lockfile_sha256: str,
    *,
    wheelhouse: Path | None = None,
    force_recreate: bool = False,
) -> tuple[Path | None, str | None]:
    install_state = python_runtime_install.read_install_state(layout.install_state)
    recreate_needed = (
        python_runtime_install.needs_venv_recreate(
            install_state,
            runtime_name,
            python_identity_hash,
            lockfile_sha256,
        )
        or force_recreate
    )
    tx_backup_dir = _tx_venv_backup_dir(layout, runtime_name)
    if tx_backup_dir is not None and (not recreate_needed) and venv_dir.exists():
        if _is_existing_venv_healthy(layout, venv_dir, lock):
            print(f"{label} virtual environment at {venv_dir} already matches locks; reusing without mutation.")
            return get_venv_python(venv_dir), None
        recreate_needed = True

    if venv_dir.exists() and (recreate_needed or tx_backup_dir is not None):
        if tx_backup_dir is not None and not tx_backup_dir.exists():
            print(f"Snapshotting {label} virtual environment before update -> {tx_backup_dir}")
            try:
                tx_backup_dir.parent.mkdir(parents=True, exist_ok=True)
                os.replace(venv_dir, tx_backup_dir)
            except OSError as exc:
                print(f"Could not snapshot {label} virtual environment at {venv_dir}: {exc}")
                return None, "remove"
        elif recreate_needed:
            print(
                f"Recreating {label} virtual environment because Python runtime "
                "identity or lockfile changed..."
            )
            if not _remove_stale_venv(label, venv_dir):
                return None, "remove"

    venv_python = _create_venv(layout, venv_dir)
    if not venv_python:
        return None, "create"

    uv = _bundled_uv(layout)
    if uv is None:
        return None, "tools"

    cache_dir = layout.uv_cache_dir(runtime_name)
    _remove_uv_cache(label, cache_dir)
    install_wheelhouse = wheelhouse if wheelhouse is not None else layout.wheelhouse
    try:
        # Bootstrap (pip + setuptools) first, then the runtime lock: the venv ends
        # up with the same distributions the pip-based installer produced.
        for stage, source_wheelhouse, requirements, description in (
            ("bootstrap", layout.wheelhouse, layout.bootstrap_lock, "pip bootstrap tools"),
            ("install", install_wheelhouse, lock, "runtime packages"),
        ):
            print(
                f"Installing {label} {description} from bundled wheelhouse into {venv_dir} "
                "(offline; no internet download required)..."
            )
            command = python_runtime_install.build_offline_uv_install_command(
                uv.executable, venv_python, source_wheelhouse, requirements, cache_dir
            )
            python_runtime_install.assert_offline_uv_command(command)
            result = _run_install_command(
                command, env=python_runtime_install.build_sanitized_uv_env()
            )
            if result.returncode != 0:
                print(f"{label} {description} install failed with exit code {result.returncode}")
                return None, stage
            try:
                python_runtime_install.assert_uv_install_output(_combined_output(result))
            except ValueError as exc:
                print(f"{label} {description} failed release validation: {exc}")
                return None, "validation"
    finally:
        # Hardlinked files survive the cache; everything after this point (pip
        # check, freeze, validation imports) proves the venv stands on its own.
        _remove_uv_cache(label, cache_dir)

    return venv_python, None


def _venv_python_is_usable(venv_python: Path) -> bool:
    """Minimal liveness probe for degraded reuse (#300).

    An existing venv interpreter is only reusable if it actually runs. This
    guards against reusing a corrupt/half-deleted venv, which would otherwise
    let post_install continue and fail later with a confusing error.
    """
    if not venv_python.exists():
        return False
    try:
        result = _run_install_command(
            [str(venv_python), "-c", "import sys; sys.exit(0)"],
            env=python_runtime_install.build_sanitized_python_env(
                require_virtualenv=False
            ),
            timeout=60,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        _INSTALL_LOGGER.warning("venv liveness probe could not run %s: %r", venv_python, exc)
        return False
    return result.returncode == 0


def _install_from_wheelhouse(
    label: str,
    layout: python_runtime_install.RuntimeLayout,
    venv_dir: Path,
    lock: Path,
    runtime_name: str,
    *,
    wheelhouse: Path | None = None,
) -> Path | None:
    if not _ensure_private_runtime_inputs(layout, lock, wheelhouse=wheelhouse):
        existing_python = get_venv_python(venv_dir)
        if _venv_python_is_usable(existing_python):
            _INSTALL_LOGGER.warning(
                "%s: DEGRADED local-deploy reuse -- bundled private runtime/"
                "wheelhouse inputs are missing; reusing the existing venv at %s "
                "WITHOUT rebuild or wheelhouse install. This is NOT a clean "
                "install. The downstream source mirror and runtime verification "
                "(Test-EffectiveRuntime) must still prove the deployed "
                "site-packages imports the current rook.server. See #300.",
                label,
                existing_python,
            )
            print(
                f"{label}: DEGRADED reuse of existing venv at {existing_python} "
                f"(bundled private runtime inputs incomplete; no rebuild, no "
                f"wheelhouse install). Source mirror + runtime verification still "
                f"required downstream. See #300."
            )
            _record_venv_rebuild_summary(
                layout.rook_root, runtime_name, label, 0, "reused_existing", "inputs"
            )
            return existing_python
        _record_venv_rebuild_summary(
            layout.rook_root, runtime_name, label, 0, "failed", "inputs"
        )
        return None

    python_identity_hash = python_runtime_install.sha256_file(layout.runtime_manifest)
    lockfile_sha256 = python_runtime_install.sha256_file(lock)

    retry_count = 0
    guard_close_failures: list[str] = []
    guard_thread_died_unexpectedly = False

    with _make_rebuild_guard(label, layout.rook_root) as guard:
        venv_python, failure_stage = _install_from_wheelhouse_once(
            label,
            layout,
            venv_dir,
            lock,
            runtime_name,
            python_identity_hash,
            lockfile_sha256,
            wheelhouse=wheelhouse,
        )
    close_failures, thread_died = _collect_rebuild_guard_health(label, guard)
    guard_close_failures.extend(close_failures)
    guard_thread_died_unexpectedly = guard_thread_died_unexpectedly or thread_died

    if failure_stage in {"remove", "create", "bootstrap", "install"}:
        retry_count = 1
        _INSTALL_LOGGER.warning(
            "%s install failed at %s; retrying one full venv rebuild",
            label,
            failure_stage,
        )
        with _make_rebuild_guard(label, layout.rook_root) as guard:
            venv_python, failure_stage = _install_from_wheelhouse_once(
                label,
                layout,
                venv_dir,
                lock,
                runtime_name,
                python_identity_hash,
                lockfile_sha256,
                wheelhouse=wheelhouse,
                force_recreate=True,
            )
        close_failures, thread_died = _collect_rebuild_guard_health(label, guard)
        guard_close_failures.extend(close_failures)
        guard_thread_died_unexpectedly = guard_thread_died_unexpectedly or thread_died

    if not venv_python:
        _INSTALL_LOGGER.error("%s install failed at %s", label, failure_stage)
        _record_venv_rebuild_summary(
            layout.rook_root,
            runtime_name,
            label,
            retry_count,
            "failed",
            failure_stage,
            guard_close_failures,
            guard_thread_died_unexpectedly,
        )
        return None

    check = _run_install_command(
        [str(venv_python), "-m", "pip", "check"],
        env=python_runtime_install.build_sanitized_python_env(require_virtualenv=True),
        timeout=300,
    )
    if check.returncode != 0:
        print(f"{label} pip check failed with exit code {check.returncode}")
        _INSTALL_LOGGER.error("%s pip check failed with exit code %s", label, check.returncode)
        _record_venv_rebuild_summary(
            layout.rook_root,
            runtime_name,
            label,
            retry_count,
            "failed",
            "pip-check",
            guard_close_failures,
            guard_thread_died_unexpectedly,
        )
        return None

    uv = _bundled_uv(layout)  # memoised: the tool that just installed this venv
    freeze = _run_install_command(
        [str(venv_python), "-m", "pip", "freeze", "--all"],
        env=python_runtime_install.build_sanitized_python_env(require_virtualenv=True),
        timeout=300,
    )
    mismatches = (
        python_runtime_install.freeze_mismatches(freeze.stdout, [layout.bootstrap_lock, lock])
        if freeze.returncode == 0
        else [f"pip freeze exited {freeze.returncode}"]
    )
    if uv is None:
        mismatches.append("bundled uv evidence unavailable")
    if mismatches:
        print(f"{label} installed packages differ from the locks: {mismatches}")
        _INSTALL_LOGGER.error("%s freeze differs from locks: %s", label, mismatches)
        _record_venv_rebuild_summary(
            layout.rook_root,
            runtime_name,
            label,
            retry_count,
            "failed",
            "freeze",
            guard_close_failures,
            guard_thread_died_unexpectedly,
        )
        return None

    _record_install_state(
        layout,
        runtime_name,
        venv_dir,
        venv_python,
        lock,
        python_identity_hash,
        lockfile_sha256,
        _combined_output(check),
        uv.evidence(),
    )
    _record_venv_rebuild_summary(
        layout.rook_root,
        runtime_name,
        label,
        retry_count,
        "success",
        guard_close_failures=guard_close_failures,
        guard_thread_died_unexpectedly=guard_thread_died_unexpectedly,
    )
    print(f"{label} installed successfully in {venv_dir}.")
    return venv_python


def install_mcp_server(mcp_server_dir: Path, runtime_root: Path) -> Path | None:
    """Create a managed venv and install rook-mcp from the bundled wheelhouse."""
    del mcp_server_dir
    layout = python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, PRIVATE_PYTHON_VERSION
    )
    _, data_dir, logs_dir = get_runtime_paths(runtime_root)

    data_dir.mkdir(parents=True, exist_ok=True)
    logs_dir.mkdir(parents=True, exist_ok=True)
    (runtime_root / "discovery").mkdir(parents=True, exist_ok=True)

    return _install_from_wheelhouse(
        "rook-mcp",
        layout,
        layout.rook_venv,
        layout.rook_lock,
        "rook",
    )


def install_chirp(chirp_dir: Path, runtime_root: Path) -> bool:
    """Set up Chirp: create venv and install the package.

    Chirp needs its own venv because chirp_manager.py discovers it via
    {CHIRP_HOME}/.venv/Scripts/python.exe. Keeping Chirp's heavyweight
    dependencies isolated from the Rook MCP/chat venv.
    """
    layout = python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, PRIVATE_PYTHON_VERSION
    )
    if layout.chirp_venv.parent != chirp_dir:
        print(f"Chirp home must be {layout.chirp_venv.parent}; got {chirp_dir}")
        return False

    return (
        _install_from_wheelhouse(
            "Chirp",
            layout,
            layout.chirp_venv,
            layout.chirp_lock,
            "chirp",
        )
        is not None
    )


def install_prime_kernel_env(
    install_dir: Path,
    runtime_root: Path,
    *,
    kernel_env_id: str,
    expected_lock_sha256: str,
    lock_path: Path | None = None,
    wheelhouse_path: Path | None = None,
) -> Path | None:
    """Provision the isolated CPython 3.11.9 kernel venv required by a v2 Prime runtime."""
    if (
        not isinstance(kernel_env_id, str)
        or _SHA256_UPPER_RE.fullmatch(kernel_env_id) is None
        or not isinstance(expected_lock_sha256, str)
        or _SHA256_UPPER_RE.fullmatch(expected_lock_sha256) is None
    ):
        print("ERROR: Prime kernel identifier or lock digest is invalid.")
        _INSTALL_LOGGER.error("invalid prime kernel identifier or lock sha256")
        return None

    prime_root = install_dir / "prime"
    kernel_venvs_root = prime_root / "kernel-venvs"
    venv_dir = kernel_venvs_root / kernel_env_id
    if venv_dir.parent != kernel_venvs_root or venv_dir.name != kernel_env_id:
        print("ERROR: Prime kernel venv path escaped kernel-venvs root.")
        return None
    for guarded_path in (install_dir, prime_root, kernel_venvs_root, venv_dir):
        if guarded_path.exists() and _is_reparse_or_symlink(guarded_path):
            print(f"ERROR: Prime kernel directory chain contains an unsafe symlink/reparse point: {guarded_path}")
            _INSTALL_LOGGER.error("unsafe symlink/reparse in kernel path: %s", guarded_path)
            return None

    layout = python_runtime_install.RuntimeLayout.from_rook_root(
        runtime_root, PRIVATE_PYTHON_VERSION
    )
    if lock_path is not None:
        lock = lock_path
    elif (install_dir / "requirements-prime-kernel-lock.txt").exists():
        lock = install_dir / "requirements-prime-kernel-lock.txt"
    else:
        lock = layout.prime_kernel_lock
    if lock is None or lock.is_symlink() or not lock.is_file():
        print(f"ERROR: Prime kernel requirements lock is unavailable: {lock}")
        _INSTALL_LOGGER.error("prime kernel lock missing or symlink: %s", lock)
        return None
    actual_sha = python_runtime_install.sha256_file(lock).upper()
    if actual_sha != expected_lock_sha256:
        print(
            f"ERROR: Prime kernel lock SHA-256 mismatch "
            f"(expected {expected_lock_sha256}, got {actual_sha})."
        )
        _INSTALL_LOGGER.error(
            "prime kernel lock SHA-256 mismatch: expected %s got %s",
            expected_lock_sha256,
            actual_sha,
        )
        return None

    runtime_name = f"prime_kernel_{kernel_env_id}"
    existing_kernel = _verify_existing_prime_kernel(
        venv_dir,
        kernel_env_id,
        expected_lock_sha256,
        layout=layout,
        lock=lock,
    )
    if existing_kernel is not None:
        if (
            not _is_reparse_or_symlink(layout.runtime_manifest)
            and layout.runtime_manifest.is_file()
        ):
            state = python_runtime_install.read_install_state(layout.install_state)
            state.pop("schema_version", None)
            if runtime_name not in state:
                state[runtime_name] = {
                    "venv_path": str(venv_dir),
                    "python_path": str(existing_kernel),
                    "python_identity_hash": python_runtime_install.sha256_file(layout.runtime_manifest),
                    "lockfile_path": str(lock),
                    "lockfile_sha256": python_runtime_install.sha256_file(lock),
                    "verified_at_utc": _utc_now(),
                }
                python_runtime_install.write_install_state(layout.install_state, state)
        return existing_kernel

    if wheelhouse_path is not None:
        kernel_wheelhouse = wheelhouse_path
    elif (install_dir / "kernel-wheelhouse").exists():
        kernel_wheelhouse = install_dir / "kernel-wheelhouse"
    else:
        kernel_wheelhouse = layout.prime_kernel_wheelhouse
    if not _ensure_private_runtime_inputs(layout, lock, wheelhouse=kernel_wheelhouse):
        print("ERROR: Private runtime/wheelhouse inputs incomplete for Prime kernel venv.")
        _INSTALL_LOGGER.error("prime kernel runtime inputs incomplete")
        return None

    backup_dir: Path | None = None
    if venv_dir.exists():
        backup_dir = kernel_venvs_root / f".{kernel_env_id}.bak-{uuid.uuid4().hex[:8]}"
        os.replace(venv_dir, backup_dir)

    def _restore_backup() -> None:
        if backup_dir is not None and backup_dir.exists():
            if venv_dir.exists():
                shutil.rmtree(venv_dir, ignore_errors=True)
            if not venv_dir.exists():
                os.replace(backup_dir, venv_dir)

    try:
        venv_python = _install_from_wheelhouse(
            "prime-kernel",
            layout,
            venv_dir,
            lock,
            runtime_name,
            wheelhouse=kernel_wheelhouse,
        )
        if venv_python is None:
            _restore_backup()
            return None

        if not _probe_prime_kernel_python(
            venv_python,
            python_runtime_install.build_sanitized_python_env(require_virtualenv=True),
        ):
            print(
                f"ERROR: Prime kernel environment CPython {PRIVATE_PYTHON_VERSION}/import probe failed."
            )
            _INSTALL_LOGGER.error("prime kernel import/version probe failed")
            _restore_backup()
            return None

        python_runtime_install.write_prime_kernel_manifest(
            venv_dir,
            kernel_env_id=kernel_env_id,
            kernel_lock_sha256=expected_lock_sha256,
            kernel_python_version=PRIVATE_PYTHON_VERSION,
        )
    except BaseException:
        _restore_backup()
        raise
    if backup_dir is not None and backup_dir.exists():
        shutil.rmtree(backup_dir, ignore_errors=True)
    return venv_python


def _parse_v2_kernel_spec(manifest_path: Path) -> tuple[str, str] | None:
    if _is_reparse_or_symlink(manifest_path.parent) or _is_reparse_or_symlink(manifest_path) or not manifest_path.is_file():
        raise ValueError(f"Prime runtime manifest missing or unsafe: {manifest_path}")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if not isinstance(manifest, dict):
        raise ValueError("Prime runtime manifest is not a JSON object")
    schema = manifest.get("schemaVersion")
    if schema == 1:
        return None
    if schema != 2:
        raise ValueError(f"unsupported Prime runtime schemaVersion: {schema!r}")
    kernel_env = manifest.get("kernelEnv")
    if not isinstance(kernel_env, dict):
        raise ValueError("v2 Prime manifest lacks kernelEnv")
    kernel_env_id = kernel_env.get("kernelEnvId")
    kernel_lock_sha256 = kernel_env.get("kernelLockSha256")
    if (
        not isinstance(kernel_env_id, str)
        or _SHA256_UPPER_RE.fullmatch(kernel_env_id) is None
        or not isinstance(kernel_lock_sha256, str)
        or _SHA256_UPPER_RE.fullmatch(kernel_lock_sha256) is None
    ):
        raise ValueError("v2 Prime manifest kernelEnv fields are invalid")
    return kernel_env_id, kernel_lock_sha256


def _incoming_v2_kernel_spec(incoming_dir: Path) -> tuple[str, str] | None:
    """Return (kernelEnvId, kernelLockSha256) from an unpromoted incoming v2 runtime payload."""
    return _parse_v2_kernel_spec(incoming_dir / "runtime-manifest.json")


def _promoted_v2_kernel_spec(prime_root: Path) -> tuple[str, str] | None:
    """Return (kernelEnvId, kernelLockSha256) if current.json points to a v2 runtime."""
    pointer_path = prime_root / "current.json"
    if not pointer_path.exists():
        return None
    if pointer_path.is_symlink() or not pointer_path.is_file():
        raise ValueError(f"invalid Prime current.json pointer: {pointer_path}")
    pointer = json.loads(pointer_path.read_text(encoding="utf-8"))
    if not isinstance(pointer, dict) or not isinstance(pointer.get("runtimeId"), str):
        raise ValueError("Prime current.json lacks valid runtimeId")
    runtime_id = pointer["runtimeId"]
    return _parse_v2_kernel_spec(prime_root / "runtimes" / runtime_id / "runtime-manifest.json")


def _build_mcp_env(
    install_dir: Path,
    data_dir: Path,
    mode: str,
    chirp_dir: Path | None,
) -> dict[str, str]:
    """Build deterministic env vars for generated MCP entries."""
    if mode != "release":
        raise ValueError(f"unsupported installer MCP mode: {mode}")
    return python_runtime_install.build_release_mcp_env(install_dir, data_dir, chirp_dir)


def _write_text_utf8_atomic(path: Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = path.with_name(f".{path.name}.tmp-{uuid.uuid4().hex[:8]}")
    try:
        tmp_path.write_text(content, encoding="utf-8")
        os.replace(tmp_path, path)
    finally:
        tmp_path.unlink(missing_ok=True)


def _read_json_mcp_config(path: Path, *, allow_empty: bool = False) -> tuple[dict[str, Any] | None, str]:
    """Shape-aware JSON config reader returning (data, status) in ('missing', 'ok', 'unreadable')."""
    if not path.exists():
        return None, "missing"
    raw = None
    try:
        raw = path.read_text(encoding="utf-8-sig")
    except UnicodeDecodeError:
        try:
            raw = path.read_text(encoding="cp1252")
        except (UnicodeDecodeError, OSError):
            return None, "unreadable"
    except OSError:
        return None, "unreadable"
    if allow_empty and not raw.strip():
        return {}, "ok"
    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError:
        return None, "unreadable"
    if not isinstance(parsed, dict):
        return None, "unreadable"
    if "mcpServers" in parsed and not isinstance(parsed["mcpServers"], dict):
        return None, "unreadable"
    return parsed, "ok"


def _client_ownership_path(runtime_root: Path) -> Path:
    return runtime_root / "data" / "client-assets-ownership.json"


def _read_client_ownership_state(runtime_root: Path) -> tuple[dict[str, Any] | None, str]:
    path = _client_ownership_path(runtime_root)
    if not path.exists():
        return None, "missing"
    try:
        parsed = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError):
        return None, "unreadable"
    if not isinstance(parsed, dict):
        return None, "unreadable"
    sv = parsed.get("schema_version", 1)
    if isinstance(sv, bool) or not isinstance(sv, int):
        return None, "unreadable"
    for bool_key in (
        "claude_code_registered",
        "claude_desktop_registered",
        "codex_registered",
        "antigravity_plugin",
    ):
        if bool_key in parsed and not isinstance(parsed[bool_key], bool):
            return None, "unreadable"
    if "codex_skills" in parsed:
        skills_val = parsed["codex_skills"]
        if not isinstance(skills_val, list) or not all(isinstance(s, str) for s in skills_val):
            return None, "unreadable"
    return parsed, "ok"


def _read_client_ownership(runtime_root: Path) -> dict[str, Any] | None:
    parsed, status = _read_client_ownership_state(runtime_root)
    return parsed if status == "ok" else None


def _ensure_client_ownership_initialized(runtime_root: Path) -> None:
    _, status = _read_client_ownership_state(runtime_root)
    if status == "missing":
        _record_client_ownership(runtime_root)


def _record_client_ownership(
    runtime_root: Path,
    *,
    claude_code_registered: bool | None = None,
    claude_desktop_registered: bool | None = None,
    codex_registered: bool | None = None,
    codex_skills: list[str] | None = None,
    antigravity_plugin: bool | None = None,
) -> None:
    path = _client_ownership_path(runtime_root)
    existing, status = _read_client_ownership_state(runtime_root)
    if status == "unreadable":
        _INSTALL_LOGGER.warning("Preserved unreadable client ownership ledger at %s", path)
        return
    current = dict(existing) if existing is not None else {
        "schema_version": 1,
        "claude_code_registered": False,
        "claude_desktop_registered": False,
        "codex_registered": False,
        "codex_skills": [],
        "antigravity_plugin": False,
    }
    current["schema_version"] = 1
    if claude_code_registered is not None:
        current["claude_code_registered"] = bool(current.get("claude_code_registered")) or claude_code_registered
    if claude_desktop_registered is not None:
        current["claude_desktop_registered"] = bool(current.get("claude_desktop_registered")) or claude_desktop_registered
    if codex_registered is not None:
        current["codex_registered"] = bool(current.get("codex_registered")) or codex_registered
    if codex_skills is not None:
        current["codex_skills"] = sorted(set(codex_skills) & set(CURATED_AGENT_SKILLS))
    if antigravity_plugin is not None:
        current["antigravity_plugin"] = bool(antigravity_plugin)
    _write_text_utf8_atomic(path, json.dumps(current, indent=2) + "\n")


def _register_mcp_via_file(
    python_path: str, mcp_dir: str, env_vars: dict[str, str]
) -> bool:
    """Fallback: write rook MCP config directly to ~/.claude.json."""
    rook_entry = {
        "type": "stdio",
        "command": python_path,
        "args": ["-m", "rook"],
        "cwd": mcp_dir,
        "env": env_vars,
    }

    user_config_path = Path.home() / ".claude.json"
    user_config_path = Path.home() / ".claude.json"
    existing, status = _read_json_mcp_config(user_config_path)
    if status == "unreadable" or (status == "ok" and not client_config.valid_claude_config(existing)):
        # NEVER overwrite a config we could not read: that destroys the
        # user's projects and other MCP servers. Leave the file untouched,
        # skip Rook registration, and let the install complete.
        print(
            f"WARNING: could not read existing {user_config_path}; "
            "leaving it untouched. Rook was NOT registered for Claude "
            "Code. Repair or remove that file and rerun the installer, "
            "or add the rook MCP server manually (see AGENT_SETUP.md)."
        )
        return True
    if existing is None:
        existing = {}

    if "mcpServers" not in existing:
        existing["mcpServers"] = {}

    servers = existing["mcpServers"]
    servers["rook"] = client_config.merge_registration(servers.get("rook"), rook_entry, "claude_user")
    data_dir = Path(env_vars["ROOK_DATA_DIR"]) if env_vars.get("ROOK_DATA_DIR") else None
    client_config.write_config(user_config_path, json.dumps(existing, indent=2), data_dir=data_dir, client="claude_user")
    print(f"Wrote rook MCP config to {user_config_path}")
    return True


def configure_claude_code(
    install_dir: Path,
    data_dir: Path,
    python_path: str,
    mcp_server_dir: Path,
    chirp_dir: Path | None = None,
    runtime_root: Path | None = None,
) -> bool:
    """Register rook MCP server for Claude Code in ~/.claude.json."""
    mcp_dir = str(mcp_server_dir).replace("\\", "/")
    env_vars = _build_mcp_env(install_dir, data_dir, "release", chirp_dir)
    user_config_path = Path.home() / ".claude.json"
    _, prior_status = _read_json_mcp_config(user_config_path)
    ok = _register_mcp_via_file(python_path, mcp_dir, env_vars)
    if ok and runtime_root is not None and prior_status != "unreadable":
        _record_client_ownership(runtime_root, claude_code_registered=True)
    return ok


def _write_chat_manifests_to_dir(
    plugin_dir: Path,
    mcp_server_dir: Path,
    python_path: str,
    runtimes: tuple[str, ...],
    *,
    record_summary: bool,
) -> list[str] | None:
    if not plugin_dir.exists():
        print(f"Plugin directory not found: {plugin_dir} - skipping chat manifest")
        return None

    manifest = python_runtime_install.build_chat_service_manifest(
        mcp_server_dir=mcp_server_dir,
        rook_venv_python=Path(python_path),
        release_mode=True,
    )

    payload = json.dumps(manifest, indent=2)
    targets = [plugin_dir / "RookChatService.json"]
    known_children = set(runtimes)
    for runtime in runtimes:
        child_dir = plugin_dir / runtime
        if child_dir.is_dir():
            targets.append(child_dir / "RookChatService.json")
    for child in plugin_dir.iterdir():
        if child.is_dir() and child.name.startswith("net") and child.name not in known_children:
            print(f"WARNING: unknown managed runtime child directory: {child}")
            _INSTALL_LOGGER.warning("unknown managed runtime child directory: %s", child)
    for manifest_path in targets:
        try:
            manifest_path.write_text(payload, encoding="utf-8")
        except OSError as exc:
            print(f"Failed to write chat service manifest: {manifest_path}: {exc}")
            _INSTALL_LOGGER.error(
                "failed to write chat service manifest: %s: %s",
                manifest_path,
                exc,
            )
            return None
        print(f"Wrote chat service manifest: {manifest_path}")
        _INSTALL_LOGGER.info("wrote chat service manifest: %s", manifest_path)
    written_paths = [str(manifest_path) for manifest_path in targets]
    if record_summary:
        # python_path is the managed venv's Scripts/python.exe; climb to the
        # Rook runtime root for the summary sidecar.
        runtime_root = Path(python_path).parent.parent.parent
        _update_install_summary(
            runtime_root,
            chat_service_manifest_paths=written_paths,
        )
    return written_paths


def write_chat_service_manifest(mcp_server_dir: Path, python_path: str) -> bool:
    """Write RookChatService.json to the Rhino plugin directory.

    The C# companion plugin needs this manifest to launch the Python chat
    service from the Rhino panel. Without it, the chat panel shows
    'Chat service unavailable'.
    """
    plugin_dir = (
        Path(os.environ.get("APPDATA", ""))
        / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    )
    return (
        _write_chat_manifests_to_dir(
            plugin_dir,
            mcp_server_dir,
            python_path,
            MANAGED_COMPANION_RUNTIMES,
            record_summary=True,
        )
        is not None
    )


def configure_claude_desktop(
    install_dir: Path,
    data_dir: Path,
    python_path: str,
    mcp_server_dir: Path,
    chirp_dir: Path | None = None,
    runtime_root: Path | None = None,
) -> bool:
    """Merge Rook config into Claude Desktop's config if installed."""
    mcp_dir = str(mcp_server_dir).replace("\\", "/")

    config_path = Path(os.environ.get("APPDATA", "")) / "Claude" / "claude_desktop_config.json"

    if not config_path.parent.exists():
        print("Claude Desktop not detected - skipping Desktop config.")
        return True

    existing, status = _read_json_mcp_config(config_path)
    if status == "unreadable" or (status == "ok" and not client_config.valid_claude_config(existing)):
        print(
            f"WARNING: could not read existing {config_path}; "
            "leaving it untouched. Rook was NOT registered for Claude Desktop."
        )
        return True

    env_vars = _build_mcp_env(install_dir, data_dir, "release", chirp_dir)
    env_vars[TARGET_MODE_ENV_VAR] = SHARED_CLIENT_TARGET_MODE

    rook_entry = {
        "type": "stdio",
        "command": python_path,
        "args": ["-m", "rook"],
        "cwd": mcp_dir,
        "env": env_vars,
    }

    if status != "ok" or existing is None:
        existing = {"mcpServers": {}}

    if "mcpServers" not in existing:
        existing["mcpServers"] = {}

    servers = existing["mcpServers"]
    servers["rook"] = client_config.merge_registration(servers.get("rook"), rook_entry, "claude_desktop")
    client_config.write_config(config_path, json.dumps(existing, indent=2), data_dir=data_dir, client="claude_desktop")
    if runtime_root is not None:
        _record_client_ownership(runtime_root, claude_desktop_registered=True)
    print(f"Updated {config_path}")

    return True


def configure_codex(
    install_dir: Path,
    data_dir: Path,
    python_path: str,
    mcp_server_dir: Path,
    chirp_dir: Path | None = None,
    runtime_root: Path | None = None,
) -> bool:
    """Generate user-level Codex CLI config."""
    mcp_dir = str(mcp_server_dir).replace("\\", "/")

    env_vars = _build_mcp_env(install_dir, data_dir, "release", chirp_dir)
    toml_content = client_config.codex_defaults(python_path, mcp_dir, env_vars)

    user_codex_dir = Path.home() / ".codex"
    user_codex_dir.mkdir(exist_ok=True)
    user_config = user_codex_dir / "config.toml"

    try:
        existing = user_config.read_text(encoding="utf-8") if user_config.exists() else ""
        updated = client_config.edit_codex(existing, toml_content)
    except (ValueError, OSError):
        print(f"WARNING: could not safely update {user_config}; leaving it untouched.")
        return False
    client_config.write_config(user_config, updated, data_dir=data_dir, client="codex")

    if runtime_root is not None:
        _record_client_ownership(runtime_root, codex_registered=True)
    print(f"Updated {user_config}")
    return True


def _resolve_rook_version(mcp_server_dir: Path) -> str:
    pyproject = mcp_server_dir / "pyproject.toml"
    if pyproject.is_file():
        try:
            raw = pyproject.read_text(encoding="utf-8")
            if tomllib is not None:
                data = tomllib.loads(raw)
                ver = str(((data.get("project") or {}).get("version")) or "").strip()
                if ver:
                    return ver
            else:
                m = re.search(r'(?m)^version\s*=\s*"([^"]+)"', raw)
                if m:
                    return m.group(1).strip()
        except (OSError, UnicodeDecodeError, ValueError):
            pass
    try:
        return importlib.metadata.version("rook-mcp")
    except importlib.metadata.PackageNotFoundError:
        return "0.0.0"


def _normalize_cmp_path(value: Any) -> str:
    if not isinstance(value, str):
        return ""
    return os.path.normcase(value.replace("\\", "/").rstrip("/"))


def _is_exact_legacy_rook_global_entry(
    entry: Any,
    *,
    install_dir: Path,
    data_dir: Path,
    python_path: str,
    mcp_server_dir: Path,
    chirp_dir: Path | None,
) -> bool:
    if not isinstance(entry, dict):
        return False
    if not set(entry.keys()).issubset({"command", "args", "cwd", "env", "type"}):
        return False
    if "type" in entry and entry["type"] != "stdio":
        return False
    if entry.get("args") != ["-m", "rook"]:
        return False
    if _normalize_cmp_path(entry.get("command")) != _normalize_cmp_path(python_path):
        return False
    if _normalize_cmp_path(entry.get("cwd")) != _normalize_cmp_path(str(mcp_server_dir)):
        return False

    actual_env = entry.get("env")
    if not isinstance(actual_env, dict):
        return False
    expected_env = _build_mcp_env(install_dir, data_dir, "release", chirp_dir)
    path_keys = {"ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "DSPY_CACHEDIR", "CHIRP_HOME"}
    allowed_extra = {PROFILE_ENV_VAR, TARGET_MODE_ENV_VAR}
    if not set(actual_env.keys()).issubset(set(expected_env.keys()) | allowed_extra):
        return False
    for key, exp_val in expected_env.items():
        act_val = actual_env.get(key)
        if key in path_keys:
            if _normalize_cmp_path(act_val) != _normalize_cmp_path(exp_val):
                return False
        elif act_val != exp_val:
            return False
    if PROFILE_ENV_VAR in actual_env and actual_env[PROFILE_ENV_VAR] not in ("", "full"):
        return False
    if TARGET_MODE_ENV_VAR in actual_env and actual_env[TARGET_MODE_ENV_VAR] not in ("", "default"):
        return False
    return True


def _antigravity_plugin_paths() -> dict[str, Path]:
    gemini_config = Path.home() / ".gemini" / "config"
    plugin_dir = gemini_config / "plugins" / "rook"
    return {
        "gemini_config": gemini_config,
        "global_mcp": gemini_config / "mcp_config.json",
        "plugin_dir": plugin_dir,
        "manifest": plugin_dir / "plugin.json",
        "mcp_config": plugin_dir / "mcp_config.json",
        "skills": plugin_dir / "skills",
        "marker": plugin_dir / ANTIGRAVITY_MANAGED_MARKER,
    }


def _remove_antigravity_plugin(paths: dict[str, Path], skills_source: Path) -> None:
    """Remove the files Rook installed. Files the user added, and skills they edited, stay."""
    plugin_dir = paths["plugin_dir"]
    for name in CURATED_AGENT_SKILLS:
        skill = paths["skills"] / name
        if client_config.can_remove_skill(skills_source / name, skill):
            _remove_tree(skill, "Antigravity plugin skill")
    try:
        for path in (paths["manifest"], paths["mcp_config"]):
            path.unlink(missing_ok=True)
        is_link = client_config._is_reparse_or_symlink
        if paths["skills"].is_dir() and not is_link(paths["skills"]) and not any(paths["skills"].iterdir()):
            paths["skills"].rmdir()
        if is_link(plugin_dir) or any(entry != paths["marker"] for entry in plugin_dir.iterdir()):
            # The marker stays too, or the next install would take the folder for someone else's plugin.
            print(f"Removed Antigravity plugin; kept {plugin_dir} because it is a link or holds your own files")
            return
        paths["marker"].unlink()
        plugin_dir.rmdir()
        print(f"Removed Antigravity plugin: {plugin_dir}")
    except OSError as e:
        print(f"Warning: could not remove Antigravity plugin {plugin_dir}: {e}")


def configure_antigravity(
    install_dir: Path,
    data_dir: Path,
    python_path: str,
    mcp_server_dir: Path,
    chirp_dir: Path | None = None,
    runtime_root: Path | None = None,
) -> bool:
    """Install the Rook Antigravity plugin (~/.gemini/config/plugins/rook/) safely."""
    paths = _antigravity_plugin_paths()
    plugin_dir = paths["plugin_dir"]
    marker_path = paths["marker"]
    global_mcp_path = paths["global_mcp"]

    # Unified ownership rule: never overwrite an existing unmanaged user plugin.
    if plugin_dir.exists() and not marker_path.is_file():
        print(
            f"WARNING: Existing unmanaged Antigravity plugin at {plugin_dir} "
            "(missing .rook-managed.json); leaving it untouched."
        )
        _INSTALL_LOGGER.warning("Preserved unmanaged Antigravity plugin at %s", plugin_dir)
        return True

    global_data, global_status = _read_json_mcp_config(global_mcp_path, allow_empty=True)
    global_state = "none"
    if global_status == "unreadable":
        global_state = "unreadable"
    elif global_status == "ok" and isinstance(global_data, dict):
        servers = global_data.get("mcpServers")
        if isinstance(servers, dict) and "rook" in servers:
            if _is_exact_legacy_rook_global_entry(
                servers["rook"],
                install_dir=install_dir,
                data_dir=data_dir,
                python_path=python_path,
                mcp_server_dir=mcp_server_dir,
                chirp_dir=chirp_dir,
            ):
                global_state = "exact_legacy"
            else:
                global_state = "custom"

    # Fail-safe FIRST: remove any existing Rook-managed plugin MCP config BEFORE
    # mutating marker/ledger/manifest or copying skills whenever a custom or
    # unreadable global rook config exists.
    suppressed_flag = (runtime_root / "logs" / "ag_mcp_suppressed.flag") if runtime_root is not None else None
    if global_state in ("custom", "unreadable"):
        if paths["mcp_config"].exists():
            try:
                paths["mcp_config"].unlink()
            except OSError as exc:
                print(f"ERROR: Could not suppress {paths['mcp_config']} ({exc})")
                _INSTALL_LOGGER.error("Failed to remove suppressed plugin MCP config %s: %s", paths["mcp_config"], exc)
                return False
        if suppressed_flag is not None:
            suppressed_flag.parent.mkdir(parents=True, exist_ok=True)
            _write_text_utf8_atomic(suppressed_flag, "1\n")
    elif suppressed_flag is not None:
        suppressed_flag.unlink(missing_ok=True)

    skills_src = install_dir / ".agents" / "skills"
    if not skills_src.exists():
        print(f"ERROR: Antigravity curated skills directory missing: {skills_src}")
        return False

    created_fresh = not plugin_dir.exists()
    plugin_dir.mkdir(parents=True, exist_ok=True)
    # Establish ownership immediately for newly created plugin dirs so a failed copy
    # remains recoverable as Rook-managed rather than stranding an "unmanaged" orphan.
    try:
        if not marker_path.is_file():
            _write_text_utf8_atomic(
                marker_path,
                json.dumps({"schema_version": 1, "managed_by": "rook-installer"}, indent=2) + "\n",
            )
    except Exception:
        if created_fresh and not marker_path.exists():
            shutil.rmtree(plugin_dir, ignore_errors=True)
        raise
    if runtime_root is not None:
        _record_client_ownership(runtime_root, antigravity_plugin=True)

    version = _resolve_rook_version(mcp_server_dir)
    manifest_payload = {
        "name": "rook",
        "displayName": "Rook for Rhino & Grasshopper",
        "description": (
            "Connects Antigravity to Rhino 3D and Grasshopper for geometry modeling, "
            "parametric scripting, Grasshopper 2, and multi-session Rhino workflows."
        ),
        "version": version,
        "suggestedPrompts": [
            "Check my open Rhino sessions and inspect the active document",
            "Inspect my open Grasshopper canvas and report any component errors",
            "Help me set up this workspace for Rook Rhino and Grasshopper workflows",
        ],
    }
    _write_text_utf8_atomic(paths["manifest"], json.dumps(manifest_payload, indent=2) + "\n")

    # Copies over Rook's own files only, so anything the user keeps in the plugin survives.
    # Links the user made are left alone too, which means the skills behind them are not updated.
    for path in (paths["skills"], *(paths["skills"] / name for name in CURATED_AGENT_SKILLS)):
        if client_config._is_reparse_or_symlink(path):
            print(f"WARNING: {path} is a link; leaving it untouched, so Rook's skills there are not updated.")
            _INSTALL_LOGGER.warning("Left linked Antigravity skills path untouched: %s", path)
            if path == paths["skills"]:
                break
    if not client_config._is_reparse_or_symlink(paths["skills"]):
        copied_ok, _ = client_config.copy_skill_tree_with_names(
            skills_src, paths["skills"], allowed_names=CURATED_AGENT_SKILLS
        )
        if not copied_ok:
            print(f"ERROR: Could not install Antigravity plugin skills to {paths['skills']}")
            return False

    if global_state in ("none", "exact_legacy"):
        mcp_dir = str(mcp_server_dir).replace("\\", "/")
        env_vars = _build_mcp_env(install_dir, data_dir, "release", chirp_dir)
        env_vars[PROFILE_ENV_VAR] = "lean"
        env_vars[TARGET_MODE_ENV_VAR] = SHARED_CLIENT_TARGET_MODE
        plugin_mcp_payload = {
            "mcpServers": {
                "rook": {
                    "command": python_path,
                    "args": ["-m", "rook"],
                    "cwd": mcp_dir,
                    "env": env_vars,
                }
            }
        }
        _write_text_utf8_atomic(paths["mcp_config"], json.dumps(plugin_mcp_payload, indent=2) + "\n")
    else:
        reason = (
            f"unreadable {global_mcp_path}"
            if global_state == "unreadable"
            else f"customized global 'rook' entry in {global_mcp_path}"
        )
        print(
            f"WARNING: Preserved {reason}; omitted {paths['mcp_config']} "
            "to avoid duplicate or elevated Rook MCP servers."
        )
        _INSTALL_LOGGER.warning(
            "Preserved %s and omitted Antigravity plugin mcp_config.json",
            reason,
        )

    # Migrate recognized legacy Rook entry only AFTER plugin files are written and validated.
    if global_state == "exact_legacy" and isinstance(global_data, dict):
        if (
            paths["manifest"].is_file()
            and paths["mcp_config"].is_file()
            and all((paths["skills"] / name / "SKILL.md").is_file() for name in CURATED_AGENT_SKILLS)
        ):
            updated_global = dict(global_data)
            updated_servers = dict(updated_global.get("mcpServers") or {})
            updated_servers.pop("rook", None)
            updated_global["mcpServers"] = updated_servers
            _write_text_utf8_atomic(global_mcp_path, json.dumps(updated_global, indent=2) + "\n")
            print(f"Migrated legacy Rook entry from {global_mcp_path}")

    print(f"Installed Antigravity plugin to {plugin_dir}")
    return True


def create_env_examples(install_dir: Path, chirp_dir: Path | None = None) -> None:
    """Create .env.example templates (never overwrites existing .env)."""
    # Rook MCP server
    mcp_example = install_dir / "mcp_server" / ".env.example"
    if not mcp_example.exists():
        mcp_example.write_text(
            "# Rook MCP Server Configuration\n"
            "# Copy this file to .env and fill in your values.\n"
            "\n"
            "# Required for AI-powered features (chat, agents, consolidation)\n"
            "ANTHROPIC_API_KEY=your-key-here\n"
            "\n"
            "# Optional overrides\n"
            "# ROOK_LOG_LEVEL=INFO\n",
            encoding="utf-8",
        )
        print(f"Created {mcp_example}")

    # Chirp adapter
    if chirp_dir and chirp_dir.exists():
        chirp_example = chirp_dir / ".env.example"
        if not chirp_example.exists():
            chirp_example.write_text(
                "# Chirp Adapter Configuration\n"
                "# Copy this file to .env and fill in your values.\n"
                "\n"
                "# The key for your model's provider. Without one, Chirp components\n"
                "# still run and return typed defaults with a warning.\n"
                "#   anthropic/...  ANTHROPIC_API_KEY    openai/...  OPENAI_API_KEY\n"
                "#   openrouter/... OPENROUTER_API_KEY   gemini/...  GEMINI_API_KEY\n"
                "ANTHROPIC_API_KEY=your-key-here\n"
                "\n"
                "# Optional overrides\n"
                "CHIRP_INFERENCE_TIMEOUT_SECONDS=300\n"
                "# Defaults: anthropic/claude-opus-5 for planners, anthropic/claude-sonnet-5\n"
                "# for the other categories. CHIRP_MODEL replaces both:\n"
                "# CHIRP_MODEL=anthropic/claude-sonnet-5\n"
                "# Other OpenAI-compatible endpoints (model -> api_base + key variable):\n"
                "# CHIRP_PROVIDERS={\"openai/my-model\": {\"api_base\": \"https://example.invalid/v1\", \"api_key_env\": \"MY_KEY\"}}\n"
                "# CHIRP_PORT=0\n"
                "# CHIRP_TRACE_DIR=./traces\n",
                encoding="utf-8",
            )
            print(f"Created {chirp_example}")


def _safe_print(msg: str) -> None:
    encoding = getattr(sys.stdout, "encoding", None) or "utf-8"
    safe = msg.encode(encoding, errors="replace").decode(encoding, errors="replace")
    print(safe)


def prebuild_gh2_knowledge_index(
    install_dir: Path,
    runtime_root: Path,
    managed_python: str | Path,
) -> bool:
    """Best-effort offline build of the default install-managed GH2 store (<runtime_root>/gh2/gh2-knowledge.sqlite3).

    Custom ROOK_GH2_DATA_DIR stores preserved in client configs are indexed on demand via gh2_knowledge_index.
    """
    bundled_root = install_dir / "knowledge" / "gh2"

    _, data_dir, _ = get_runtime_paths(runtime_root)
    gh2_data_dir = runtime_root / "gh2"
    env = os.environ.copy()
    env["ROOK_INSTALL_ROOT"] = str(install_dir)
    env["ROOK_DATA_DIR"] = str(data_dir)
    env["ROOK_GH2_DATA_DIR"] = str(gh2_data_dir)
    env["ROOK_MODE"] = "release"

    cmd = [
        str(managed_python),
        "-X",
        "utf8",
        "-I",
        "-m",
        "rook.gh2_knowledge",
        "--storage-root",
        str(gh2_data_dir),
    ]
    if (bundled_root / "manifest.json").is_file() and (bundled_root / "notes").is_dir():
        cmd.extend(["--bundled-root", str(bundled_root)])

    try:
        result = subprocess.run(
            cmd,
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=120,
            shell=False,
            check=False,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        _INSTALL_LOGGER.warning("prebuild_gh2_knowledge_index failed to run: %r", exc)
        _safe_print(
            f"WARNING: Could not pre-build offline GH2 knowledge index ({exc}); "
            "run gh2_knowledge_index later."
        )
        return False

    if result.returncode != 0:
        detail = (result.stderr or result.stdout or f"exit code {result.returncode}").strip()
        if len(detail) > 400:
            detail = detail[:400] + "..."
        _INSTALL_LOGGER.warning(
            "prebuild_gh2_knowledge_index exited %s: %s", result.returncode, detail
        )
        _safe_print(
            f"WARNING: Could not pre-build offline GH2 knowledge index ({detail}); "
            "run gh2_knowledge_index later."
        )
        return False

    _INSTALL_LOGGER.info("GH2 offline knowledge index built at %s", gh2_data_dir)
    _safe_print("GH2 offline knowledge index built.")
    return True


RETIRED_CODEX_SKILL_NAMES = ("design-road", "masterplan-roads", "consolidate")
_REPARSE_POINT_ATTRIBUTE = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)


def _is_reparse_point(metadata: os.stat_result) -> bool:
    return stat.S_ISLNK(metadata.st_mode) or bool(
        getattr(metadata, "st_file_attributes", 0) & _REPARSE_POINT_ATTRIBUTE
    )


def _remove_retired_codex_skill(target: Path) -> dict[str, str]:
    result = {"name": target.name, "outcome": "absent"}
    try:
        metadata = target.lstat()
    except FileNotFoundError:
        return result
    except OSError as exc:
        return {
            "name": target.name,
            "outcome": "failed",
            "error": str(exc)[:500],
        }

    try:
        if _is_reparse_point(metadata):
            if stat.S_ISDIR(metadata.st_mode):
                os.rmdir(target)
            else:
                target.unlink()
            result["outcome"] = "unlinked_reparse_point"
        elif stat.S_ISDIR(metadata.st_mode):
            shutil.rmtree(target)
            result["outcome"] = "removed_directory"
        else:
            target.unlink()
            result["outcome"] = "removed_file"
    except OSError as exc:
        result["outcome"] = "failed"
        result["error"] = str(exc)[:500]
    return result


def cleanup_retired_codex_skills(runtime_root: Path) -> list[dict[str, str]]:
    try:
        skills_root = (Path.home() / ".codex" / "skills").resolve(strict=False)
    except OSError as exc:
        outcomes = [
            {"name": name, "outcome": "failed", "error": str(exc)[:500]}
            for name in RETIRED_CODEX_SKILL_NAMES
        ]
    else:
        outcomes = []
        for name in RETIRED_CODEX_SKILL_NAMES:
            target = skills_root / name
            if target.parent != skills_root or target.name != name:
                outcomes.append({
                    "name": name,
                    "outcome": "failed",
                    "error": "target is not a direct child of the canonical Codex skills root",
                })
                continue
            outcomes.append(_remove_retired_codex_skill(target))

    failed = [item for item in outcomes if item["outcome"] == "failed"]
    payload = _read_install_summary(runtime_root)
    payload["retired_codex_skill_cleanup"] = {
        "complete": not failed,
        "targets": outcomes,
    }
    if failed:
        warning = (
            "Retired-skill containment is incomplete: "
            + ", ".join(item["name"] for item in failed)
        )
        _append_install_summary_warnings(payload, [warning])
        print(f"WARNING: {warning}")
        _INSTALL_LOGGER.warning("%s outcomes=%s", warning, outcomes)
    else:
        print(f"Retired Codex skill migration: {outcomes}")
        _INSTALL_LOGGER.info("Retired Codex skill migration outcomes=%s", outcomes)
    _write_install_summary(runtime_root, payload)
    return outcomes


def install_user_assets(
    install_dir: Path,
    install_claude: bool,
    install_codex: bool,
    runtime_root: Path | None = None,
) -> bool:
    """Copy curated Codex skills to the user-level Codex home.

    Claude Code skills and hooks are delivered via the marketplace plugin,
    not by this installer.  This function only copies Codex skills.
    Returns True when there is nothing to do (Codex not selected).
    """
    if not install_codex:
        # Nothing for this installer to copy; Claude Code skills come from the marketplace plugin.
        return True

    source_root = install_dir / ".agents" / "skills"
    # A mixed skill directory must never be claimed for whole-directory uninstall.
    ok, copied = client_config.copy_skill_tree_with_names(
        source_root,
        Path.home() / ".codex" / "skills",
        allowed_names=CURATED_AGENT_SKILLS,
    )
    if ok and runtime_root is not None:
        _record_client_ownership(runtime_root, codex_skills=copied)
    return ok


def managed_companion_payloads(plugin_dir: Path) -> list[tuple[str, Path]]:
    return [(runtime, plugin_dir / runtime / "Rook.rhp") for runtime in MANAGED_COMPANION_RUNTIMES]


def _is_unreadable_json_config(path: Path, *, allow_empty: bool = False) -> bool:
    """Return True if an existing config file cannot be decoded as a valid MCP JSON object."""
    parsed, status = _read_json_mcp_config(path, allow_empty=allow_empty)
    if status == "missing":
        return False
    if status == "unreadable" or parsed is None:
        return True
    return not client_config.valid_claude_config(parsed)


def _validate_chat_manifest_file(path: Path) -> tuple[bool, str | None]:
    if not path.is_file():
        return False, f"missing {path}"
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, ValueError) as exc:
        return False, f"{path}: {exc}"
    if not isinstance(data, dict) or data.get("module") != "rook.agent.chat.service_main":
        return False, f"{path}: invalid module"
    return True, None


def _collect_active_chat_manifest_paths(*, rhino8: bool, rhino9: bool) -> list[str]:
    appdata = Path(os.environ.get("APPDATA", ""))
    paths: list[str] = []
    if rhino8:
        r8_dir = appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
        root_manifest = r8_dir / "RookChatService.json"
        if root_manifest.is_file():
            paths.append(str(root_manifest))
        for runtime in MANAGED_COMPANION_RUNTIMES:
            child_manifest = r8_dir / runtime / "RookChatService.json"
            if child_manifest.is_file():
                paths.append(str(child_manifest))
    if rhino9:
        r9_base = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
        manifest_txt = r9_base / "manifest.txt"
        if manifest_txt.is_file():
            ver = manifest_txt.read_text(encoding="utf-8").strip()
            if (
                ver
                and re.match(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", ver)
                and not ver.endswith((".", " "))
                and ver.lower() not in {"manifest", "manifest.txt", "manifest.yml"}
            ):
                active_dir = (r9_base / ver).resolve(strict=False)
                base_resolved = r9_base.resolve(strict=False)
                if active_dir.parent == base_resolved:
                    for rel in (active_dir / "RookChatService.json", active_dir / "net8.0" / "RookChatService.json"):
                        if rel.is_file():
                            paths.append(str(rel))
    return paths


def _consume_doctor_payload(payload: dict) -> tuple[list[tuple[str, bool]], list[str]]:
    """Split doctor checks into fatal validation entries and warnings.

    Doctor checks carry a severity field; warning-severity failures (e.g.
    "--fix left an unreadable config untouched") must surface as warnings,
    not fail the installer — doctor's own exit code already treats them
    as non-fatal (DoctorResult.ok ignores warning severity)."""
    checks: list[tuple[str, bool]] = []
    warnings: list[str] = []
    for check in payload.get("checks", []):
        name = check.get("name", "rook doctor check")
        ok = bool(check.get("ok"))
        if not ok and check.get("severity") == "warning":
            warnings.append(f"{name}: {check.get('detail') or 'warning (non-fatal)'}")
            continue
        checks.append((name, ok))
    for warning in payload.get("warnings", []):
        warnings.append(str(warning))
    return checks, warnings


def _filter_doctor_client_checks(
    doctor_checks: list[tuple[str, bool]],
    doctor_warnings: list[str],
    *,
    install_claude: bool,
    install_codex: bool,
    install_antigravity: bool = False,
    fix_clients: bool,
) -> tuple[list[tuple[str, bool]], list[str]]:
    filtered_checks: list[tuple[str, bool]] = []
    warnings = list(doctor_warnings)
    claude_names = {"Claude Code config", "Claude Desktop config"}
    codex_names = {"Codex config", "Codex skills installed"}
    antigravity_names = {
        "Antigravity plugin",
        "Antigravity plugin manifest",
        "Antigravity plugin skills",
        "Antigravity MCP config",
        "Antigravity global MCP config",
    }
    for name, ok in doctor_checks:
        if not ok:
            if name in claude_names and not install_claude:
                warnings.append(f"{name}: skipped (Claude integration not selected)")
                continue
            if name in codex_names and not install_codex:
                warnings.append(f"{name}: skipped (Codex integration not selected)")
                continue
            if name in antigravity_names and not install_antigravity:
                warnings.append(f"{name}: skipped (Antigravity integration not selected)")
                continue
            if install_claude and not fix_clients and name in claude_names:
                target = (
                    Path.home() / ".claude.json"
                    if name == "Claude Code config"
                    else Path(os.environ.get("APPDATA", "")) / "Claude" / "claude_desktop_config.json"
                )
                if _is_unreadable_json_config(target):
                    warnings.append(f"{name}: existing config unreadable; left untouched")
                    continue
            if install_antigravity and not fix_clients and name == "Antigravity global MCP config":
                ag_paths = _antigravity_plugin_paths()
                if _is_unreadable_json_config(ag_paths["global_mcp"], allow_empty=True):
                    warnings.append(f"{name}: existing config unreadable; left untouched")
                    continue
            if install_codex and not fix_clients and name == "Codex config":
                codex_path = Path.home() / ".codex" / "config.toml"
                if codex_path.exists():
                    try:
                        codex_text = codex_path.read_text(encoding="utf-8")
                        if tomllib is not None:
                            tomllib.loads(codex_text)
                    except (OSError, UnicodeDecodeError, ValueError):
                        warnings.append(f"{name}: existing config unreadable; left untouched")
                        continue
        filtered_checks.append((name, ok))
    return filtered_checks, warnings


def validate(
    install_dir: Path,
    runtime_root: Path,
    python_path: str,
    install_plugins: bool,
    install_claude: bool,
    install_codex: bool,
    chirp_dir: Path | None = None,
    *,
    install_antigravity: bool = False,
    install_rhino8: bool = False,
    install_rhino9: bool = False,
    install_ghmedia: bool = False,
    install_knowledge: bool = False,
    rhino9_candidate_dir: Path | None = None,
    rhino9_candidate_version: str | None = None,
    ghmedia_candidate_dir: Path | None = None,
    check_chat_manifests: bool = False,
    fix_clients: bool = True,
) -> bool:
    """Run basic validation checks."""
    checks = []
    warnings: list[str] = []
    venv_dir, data_dir, logs_dir = get_runtime_paths(runtime_root)

    if install_plugins or install_rhino8:
        plugin_dir = Path(os.environ.get("APPDATA", "")) / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
        native = plugin_dir / "RookNative.rhp"
        checks.append(("RookNative.rhp deployed", native.exists()))
        for runtime, companion in managed_companion_payloads(plugin_dir):
            checks.append((f"Rook.rhp {runtime} deployed", companion.exists()))
        if install_rhino8 and check_chat_manifests:
            ok_root, detail_root = _validate_chat_manifest_file(plugin_dir / "RookChatService.json")
            checks.append(("Rhino 8 root RookChatService.json", ok_root))
            if not ok_root and detail_root:
                warnings.append(detail_root)
            for runtime in MANAGED_COMPANION_RUNTIMES:
                rt_dir = plugin_dir / runtime
                if rt_dir.is_dir():
                    ok_rt, detail_rt = _validate_chat_manifest_file(rt_dir / "RookChatService.json")
                    checks.append((f"Rhino 8 {runtime} RookChatService.json", ok_rt))
                    if not ok_rt and detail_rt:
                        warnings.append(detail_rt)

    if ghmedia_candidate_dir is not None:
        checks.append(("Rook.GhMedia.gha candidate", (ghmedia_candidate_dir / "Rook.GhMedia.gha").is_file()))
        checks.append(("Rook.GhMedia.deps.json candidate", (ghmedia_candidate_dir / "Rook.GhMedia.deps.json").is_file()))

    if install_knowledge:
        checks.append(("Knowledge commands dir", (install_dir / "knowledge" / "commands").is_dir()))
        checks.append(("Knowledge gh dir", (install_dir / "knowledge" / "gh").is_dir()))
        checks.append(("Knowledge gh2 manifest.json", (install_dir / "knowledge" / "gh2" / "manifest.json").is_file()))

    checks.append(("Managed runtime venv", venv_dir.exists()))
    checks.append(("Managed runtime data dir", data_dir.exists()))
    checks.append(("Managed runtime logs dir", logs_dir.exists()))

    # Check Chirp venv
    if chirp_dir:
        if os.name == "nt":
            chirp_python = chirp_dir / ".venv" / "Scripts" / "python.exe"
        else:
            chirp_python = chirp_dir / ".venv" / "bin" / "python"
        checks.append(("Chirp venv", chirp_python.exists()))

        if chirp_python.exists():
            try:
                result = subprocess.run(
                    [str(chirp_python), "-c", "import chirp; print('ok')"],
                    capture_output=True, text=True, timeout=10,
                )
                checks.append(("Chirp importable", result.returncode == 0))
            except Exception:
                checks.append(("Chirp importable", False))

    doctor_env = os.environ.copy()
    doctor_env.update(_build_mcp_env(install_dir, data_dir, "release", chirp_dir))
    doctor_cwd = install_dir / "mcp_server"
    doctor_cmd = [
        python_path,
        "-m",
        "rook",
        "doctor",
        "--json",
        "--skip-handshake",
        "--explicit-clients",
        "--python-path",
        python_path,
    ]
    if install_claude:
        doctor_cmd.append("--claude")
    if install_codex:
        doctor_cmd.append("--codex")
    if install_antigravity:
        doctor_cmd.append("--antigravity")
    if fix_clients and (install_claude or install_codex or install_antigravity):
        doctor_cmd.append("--fix")

    if rhino9_candidate_dir is not None:
        doctor_cmd.extend(["--rhino9-candidate-dir", str(rhino9_candidate_dir)])
        if rhino9_candidate_version:
            doctor_cmd.extend(["--rhino9-candidate-version", rhino9_candidate_version])
        if check_chat_manifests:
            doctor_cmd.append("--check-chat-manifests")
    else:
        if install_rhino8:
            doctor_cmd.append("--rhino8")
        if install_rhino9:
            doctor_cmd.append("--rhino9")
        if install_ghmedia:
            doctor_cmd.append("--ghmedia")
        if check_chat_manifests and (install_rhino9 or install_plugins):
            doctor_cmd.append("--check-chat-manifests")
        if install_plugins and not (install_rhino8 or install_rhino9):
            doctor_cmd.append("--plugins")

    if not doctor_cwd.exists():
        checks.append(("rook doctor payload cwd", False))
        warnings.append(f"Expected MCP payload directory is missing: {doctor_cwd}")
    else:
        try:
            doctor_result = subprocess.run(
                doctor_cmd,
                capture_output=True,
                text=True,
                timeout=90,
                env=doctor_env,
                cwd=doctor_cwd,
            )
            if doctor_result.returncode not in (0, 1):
                checks.append(("rook doctor execution", False))
                warnings.append(f"rook doctor exited unexpectedly: {doctor_result.returncode}")
            else:
                payload = json.loads(doctor_result.stdout)
                doctor_checks, doctor_warnings = _consume_doctor_payload(payload)
                doctor_checks, doctor_warnings = _filter_doctor_client_checks(
                    doctor_checks,
                    doctor_warnings,
                    install_claude=install_claude,
                    install_codex=install_codex,
                    install_antigravity=install_antigravity,
                    fix_clients=fix_clients,
                )
                checks.extend(doctor_checks)
                warnings.extend(doctor_warnings)
        except Exception as exc:
            checks.append(("rook doctor execution", False))
            warnings.append(f"rook doctor failed: {exc}")

    legacy_claude = Path.home() / ".claude" / ".mcp.json"
    if legacy_claude.exists():
        warnings.append(f"Legacy Claude MCP path still exists: {legacy_claude}")

    print("\n--- Validation ---")
    all_ok = True
    for name, ok in checks:
        status = "OK" if ok else "MISSING"
        print(f"  [{status}] {name}")
        if not ok:
            all_ok = False
    for warning in warnings:
        print(f"  [WARN] {warning}")

    return all_ok


def _remove_tree(path: Path, label: str) -> None:
    try:
        if path.exists():
            shutil.rmtree(path)
            print(f"Removed {label}: {path}")
    except Exception as e:
        print(f"Warning: could not remove {label} {path}: {e}")


def uninstall_cleanup() -> None:
    """Remove installed runtime files while preserving user data and artifacts."""
    runtime_root = _UNINSTALL_RUNTIME_ROOT or get_runtime_root()
    _, data_dir, _ = get_runtime_paths(runtime_root)
    ownership, ownership_status = _read_client_ownership_state(runtime_root)

    if ownership_status == "unreadable":
        print(
            f"WARNING: Unreadable client ownership ledger at {_client_ownership_path(runtime_root)}; "
            "preserving client registrations and skills."
        )
        clean_claude_code = False
        clean_claude_desktop = False
        clean_codex_reg = False
        owned_codex_skills: list[str] | None = []
        clean_antigravity = False
        clean_agents_md = False
    elif ownership_status == "missing" or ownership is None:
        # Legacy pre-ownership install fallback: clean Claude/Codex as before, never touch Antigravity.
        clean_claude_code = True
        clean_claude_desktop = True
        clean_codex_reg = True
        owned_codex_skills = None
        clean_antigravity = False
        clean_agents_md = True
    else:
        clean_claude_code = ownership.get("claude_code_registered") is True
        clean_claude_desktop = ownership.get("claude_desktop_registered") is True
        clean_codex_reg = ownership.get("codex_registered") is True
        owned_codex_skills = [
            str(s) for s in (ownership.get("codex_skills") or [])
            if isinstance(s, str) and s in CURATED_AGENT_SKILLS
        ]
        clean_antigravity = ownership.get("antigravity_plugin") is True
        clean_agents_md = clean_codex_reg or clean_antigravity

    # Read before unregistering so custom client settings survive reinstall.
    claude_cleanup_targets = [
        ("claude_user", clean_claude_code, Path.home() / ".claude.json"),
        ("claude_desktop", clean_claude_desktop, Path(os.environ.get("APPDATA", "")) / "Claude" / "claude_desktop_config.json"),
        ("legacy", clean_claude_code and ownership_status == "missing", Path.home() / ".claude" / ".mcp.json"),
    ]
    for client, enabled, config in claude_cleanup_targets:
        if not enabled or not config.exists():
            continue
        try:
            data = json.loads(config.read_text(encoding="utf-8"))
            if not client_config.valid_claude_config(data) or "rook" not in data.get("mcpServers", {}):
                continue
            entry = data["mcpServers"].pop("rook")
            client_config.retain_preferences(data_dir, client, entry)
            client_config.write_config(config, json.dumps(data, indent=2))
            print(f"Removed rook from {config}")
        except (OSError, ValueError):
            print(f"Warning: could not safely unregister Rook from {config}")

    install_dir = Path(__file__).resolve().parent

    if ownership_status == "missing":
        skill_cleanup_roots = [
            (install_dir / ".claude" / "skills", Path.home() / ".claude" / "skills", "Claude skill"),
            (install_dir / ".claude" / "agents", Path.home() / ".claude" / "agents", "Claude agent"),
            (install_dir / ".agents" / "skills", Path.home() / ".codex" / "skills", "Codex skill"),
        ]
        for source_root, target_root, label in skill_cleanup_roots:
            if not source_root.exists() or not target_root.exists():
                continue
            for child in source_root.iterdir():
                destination = target_root / child.name
                try:
                    if destination.is_dir():
                        if not client_config.can_remove_skill(child, destination):
                            continue
                        shutil.rmtree(destination)
                        print(f"Removed {label} directory {destination}")
                    elif destination.exists():
                        destination.unlink()
                        print(f"Removed {label} file {destination}")
                except Exception as e:
                    print(f"Warning: could not remove {destination}: {e}")
    elif ownership_status == "ok":
        codex_skills_root = Path.home() / ".codex" / "skills"
        if owned_codex_skills and codex_skills_root.exists():
            try:
                resolved_root = codex_skills_root.resolve(strict=False)
            except OSError as e:
                print(f"Warning: could not resolve Codex skills root {codex_skills_root}: {e}")
                resolved_root = None
            if resolved_root is not None:
                for skill_name in owned_codex_skills:
                    target = resolved_root / skill_name
                    if target.parent != resolved_root or target.name != skill_name:
                        print(f"Warning: skipped non-child Codex skill path {skill_name}")
                        continue
                    source = install_dir / ".agents" / "skills" / skill_name
                    if not client_config.can_remove_skill(source, codex_skills_root / skill_name):
                        continue
                    outcome = _remove_retired_codex_skill(target)
                    if outcome["outcome"] == "removed_directory":
                        print(f"Removed Codex skill directory {target}")
                    elif outcome["outcome"] == "failed":
                        print(f"Warning: could not remove {target}: {outcome.get('error', 'unknown error')}")

    if clean_codex_reg:
        # Remove from Codex CLI config (~/.codex/config.toml)
        codex_config = Path.home() / ".codex" / "config.toml"
        if codex_config.exists():
            try:
                content = codex_config.read_text(encoding="utf-8")
                cleaned = client_config.edit_codex(content, None, uninstall_data_dir=data_dir)
                if cleaned != content:
                    client_config.write_config(codex_config, cleaned)
                    print(f"Removed rook from {codex_config}")
            except Exception as e:
                print(f"Warning: could not clean {codex_config}: {e}")

    if clean_antigravity:
        ag_paths = _antigravity_plugin_paths()
        if ag_paths["plugin_dir"].exists() and ag_paths["marker"].is_file():
            _remove_antigravity_plugin(ag_paths, install_dir / ".agents" / "skills")

    temp_root = Path(tempfile.gettempdir()) / "rook"

    for path, label in [
        (runtime_root / "app" / "prime", "Prime runtimes"),
        (runtime_root / "app" / "chirp" / ".venv", "Chirp Python venv"),
        (runtime_root / "python", "private Python runtime"),
        (runtime_root / "venv", "managed Python venv"),
        (runtime_root / "logs", "runtime logs"),
        (runtime_root / "discovery", "runtime discovery metadata"),
        (runtime_root / "docs", "runtime docs"),
    ]:
        _remove_tree(path, label)

    removable_files = [
        # TEMP/rook can also hold the fallback registry, GH Media recipes and captures.
        (temp_root / "chat_service.log", "chat diagnostic log"),
        (temp_root / "webview-focus.log", "WebView diagnostic log"),
        (runtime_root / "CLAUDE.md", "Claude instruction file"),
        (runtime_root / "ROOK_ANTIGRAVITY_POST_INSTALL.md", "Antigravity post-install doc"),
        (_client_ownership_path(runtime_root), "client ownership ledger"),
    ]
    if clean_agents_md:
        removable_files.append((runtime_root / "AGENTS.md", "Codex/Antigravity instruction file"))

    for path, label in removable_files:
        try:
            if path.exists():
                path.unlink()
                print(f"Removed {label}: {path}")
        except Exception as e:
            print(f"Warning: could not remove {label} {path}: {e}")

    # The app and its MCP / Chirp subdirectories can contain user-authored .env files.
    try:
        (runtime_root / "app").rmdir()
    except OSError:
        pass
    print("Uninstall cleanup complete.")


def main() -> int:
    global _UNINSTALL_RUNTIME_ROOT, _ACTIVE_TX_BACKUP_ID
    parser = argparse.ArgumentParser(description="Rook post-install setup")
    parser.add_argument("--install-dir", required=False, help="Rook install directory")
    parser.add_argument("--mcp-server-dir", required=False, help="MCP server directory")
    parser.add_argument("--runtime-root", required=False, help="Managed Rook runtime root")
    parser.add_argument("--chirp-dir", default=None, help="Chirp adapter directory")
    parser.add_argument("--prime-incoming-dir", help="Verified Prime payload staged beneath the installed prime/.incoming root")
    parser.add_argument("--prime-kernel-lock", default=None, help="Optional Prime CPython kernel requirements lock file override")
    parser.add_argument("--claude", action="store_true", help="Configure Claude Code/Desktop MCP registration (skills/hooks come from the marketplace plugin, not this installer)")
    parser.add_argument("--codex", action="store_true", help="Configure OpenAI Codex CLI")
    parser.add_argument("--antigravity", action="store_true", help="Configure Antigravity plugin (~/.gemini/config/plugins/rook)")
    parser.add_argument("--plugins", action="store_true", help="Validate Rhino plugin deployment")
    parser.add_argument("--rhino8", action="store_true", help="Validate Rhino 8 plugin deployment")
    parser.add_argument("--rhino9", action="store_true", help="Validate Rhino 9 plugin + GH2 deployment")
    parser.add_argument("--rhino8-candidate-dir", default=None, help="Staged Rhino 8 candidate dir for chat manifest generation")
    parser.add_argument("--rhino9-candidate-dir", default=None, help="Staged Rhino 9 candidate dir for chat manifest/doctor validation")
    parser.add_argument("--rhino9-candidate-version", default=None, help="Expected version of Rhino 9 staged candidate")
    parser.add_argument("--ghmedia", action="store_true", help="Validate Rook.GhMedia.gha deployment")
    parser.add_argument("--ghmedia-candidate-dir", default=None, help="Staged GhMedia candidate dir")
    parser.add_argument("--knowledge", action="store_true", help="Validate knowledge stores deployment")
    parser.add_argument("--check-chat-manifests", action="store_true", help="Validate live RookChatService.json manifests")
    parser.add_argument("--tx-backup-id", default=None, help="Transaction backup identifier for safe venv rollback")
    mode_group = parser.add_mutually_exclusive_group()
    mode_group.add_argument("--verify-only", action="store_true", help="Run steady-state validation only without mutating venvs/Prime/configs")
    mode_group.add_argument("--uninstall", action="store_true", help="Run uninstall cleanup")
    mode_group.add_argument("--prebuild-gh2-index", action="store_true", help="Best-effort offline build of the default GH2 knowledge SQLite index")
    parser.add_argument("--skip-chirp-install", action="store_true", help="Skip Chirp venv refresh while still using the supplied Chirp directory in generated config")
    parser.add_argument("--skip-validation", action="store_true", help="Skip post-install validation checks")
    parser.add_argument("--skip-chat-manifest", action="store_true", help="Skip writing Rhino chat service manifest (caller manages host manifests)")
    args = parser.parse_args()

    if args.uninstall:
        _close_install_logging()
        prev_uninstall_root = _UNINSTALL_RUNTIME_ROOT
        _UNINSTALL_RUNTIME_ROOT = get_runtime_root(args.runtime_root) if args.runtime_root else None
        try:
            uninstall_cleanup()
        finally:
            _UNINSTALL_RUNTIME_ROOT = prev_uninstall_root
        return 0

    if args.prebuild_gh2_index:
        if not args.install_dir:
            parser.error("--install-dir is required for --prebuild-gh2-index")
        install_dir = Path(args.install_dir)
        runtime_root = get_runtime_root(args.runtime_root)
        _configure_install_logging(runtime_root)
        layout = python_runtime_install.RuntimeLayout.from_rook_root(
            runtime_root, PRIVATE_PYTHON_VERSION
        )
        managed_python = get_venv_python(layout.rook_venv)
        if not managed_python.is_file():
            _INSTALL_LOGGER.warning(
                "Skipping post-commit GH2 knowledge prebuild; managed Python missing: %s",
                managed_python,
            )
            _safe_print(
                f"WARNING: Skipping offline GH2 knowledge index prebuild (managed Python missing: {managed_python}); "
                "run gh2_knowledge_index later."
            )
            return 0
        prebuild_gh2_knowledge_index(install_dir, runtime_root, managed_python)
        return 0

    if not args.install_dir or not args.mcp_server_dir:
        parser.error("--install-dir and --mcp-server-dir are required for install")

    install_dir = Path(args.install_dir)
    mcp_server_dir = Path(args.mcp_server_dir)
    runtime_root = get_runtime_root(args.runtime_root)
    chirp_dir = Path(args.chirp_dir) if args.chirp_dir else None
    rhino8_candidate_dir = Path(args.rhino8_candidate_dir) if args.rhino8_candidate_dir else None
    rhino9_candidate_dir = Path(args.rhino9_candidate_dir) if args.rhino9_candidate_dir else None
    ghmedia_candidate_dir = Path(args.ghmedia_candidate_dir) if args.ghmedia_candidate_dir else None
    _configure_install_logging(runtime_root)

    if args.verify_only:
        layout = python_runtime_install.RuntimeLayout.from_rook_root(
            runtime_root, PRIVATE_PYTHON_VERSION
        )
        managed_python = get_venv_python(layout.rook_venv)
        if not managed_python.is_file():
            print(f"\nERROR: Managed Python interpreter missing for verification: {managed_python}")
            _INSTALL_LOGGER.error("verify-only missing managed python: %s", managed_python)
            return 1
        managed_python_path = str(managed_python).replace("\\", "/")
        check_manifests = bool(
            (args.check_chat_manifests or args.rhino8 or args.rhino9)
            and not args.skip_chat_manifest
        )
        all_ok = validate(
            install_dir,
            runtime_root,
            managed_python_path,
            install_plugins=args.plugins,
            install_claude=args.claude,
            install_codex=args.codex,
            install_antigravity=args.antigravity,
            chirp_dir=chirp_dir,
            install_rhino8=args.rhino8,
            install_rhino9=args.rhino9,
            install_ghmedia=args.ghmedia,
            install_knowledge=args.knowledge,
            check_chat_manifests=check_manifests,
            fix_clients=False,
        )
        if not all_ok:
            print("\nSetup failed steady-state verification.")
            return 1
        if check_manifests:
            active_paths = _collect_active_chat_manifest_paths(
                rhino8=args.rhino8, rhino9=args.rhino9
            )
            if active_paths:
                _update_install_summary(
                    runtime_root, chat_service_manifest_paths=active_paths
                )
        return 0

    _update_install_summary(
        runtime_root, phase_reached="finalizer-started", final_outcome="running"
    )

    print("=" * 50)
    print("Rook Post-Install Setup")
    print("=" * 50)
    print(f"Install root:  {install_dir}")
    print(f"Runtime root:  {runtime_root}")

    prev_tx_backup_id = _ACTIVE_TX_BACKUP_ID
    _ACTIVE_TX_BACKUP_ID = args.tx_backup_id or None
    prime_pointer = install_dir / "prime" / "current.json"
    prime_had_prior = False
    prime_prior_bytes: bytes | None = None
    prime_promoted = False
    completed_ok = False
    suppressed_flag_path = runtime_root / "logs" / "ag_mcp_suppressed.flag"
    suppressed_flag_path.unlink(missing_ok=True)
    try:
        cleanup_retired_codex_skills(runtime_root)

        # Step 1: Install MCP server
        managed_python = install_mcp_server(mcp_server_dir, runtime_root)
        if not managed_python:
            print("\nWARNING: MCP server installation failed.")
            print("You can install manually later by creating a venv under %LOCALAPPDATA%\\Rook\\venv")
            return 1
        managed_python_path = str(managed_python).replace("\\", "/")

        if args.prime_incoming_dir:
            incoming_root = Path(args.prime_incoming_dir)
            # Provision and probe any v2 kernel environment BEFORE switching current.json
            # so a missing wheel, hash mismatch, or failed probe preserves any existing runtime.
            try:
                v2_kernel = _incoming_v2_kernel_spec(incoming_root)
            except (OSError, ValueError) as exc:
                print(f"\nERROR: Incoming Prime runtime metadata check failed: {exc}")
                _INSTALL_LOGGER.error("incoming v2 kernel spec error: %r", exc)
                return 1
            if v2_kernel is not None:
                expected_runtime_id = python_runtime_install.sha256_file(incoming_root / "runtime-manifest.json").upper()
                verify_result = subprocess.run(
                    [str(managed_python), "-I", "-m", "rook.agent.chat.prime_runtime_artifact", "verify",
                     "--runtime-root", str(incoming_root), "--expected-runtime-id", expected_runtime_id],
                    shell=False,
                    check=False,
                )
                if verify_result.returncode != 0:
                    print("\nERROR: Incoming Prime v2 runtime verification failed; kernel and current runtime were not changed.")
                    return 1
                kernel_env_id, kernel_lock_sha256 = v2_kernel
                lock_override = Path(args.prime_kernel_lock) if args.prime_kernel_lock else None
                if not install_prime_kernel_env(
                    install_dir,
                    runtime_root,
                    kernel_env_id=kernel_env_id,
                    expected_lock_sha256=kernel_lock_sha256,
                    lock_path=lock_override,
                ):
                    print("\nERROR: Prime kernel venv installation failed; current runtime and chat service manifest were not changed.")
                    return 1
            prime_had_prior = prime_pointer.exists()
            if prime_had_prior:
                try:
                    prime_prior_bytes = prime_pointer.read_bytes()
                except OSError as exc:
                    print(f"\nERROR: Could not snapshot existing Prime pointer {prime_pointer}: {exc}")
                    return 1
            result = subprocess.run(
                [str(managed_python), "-I", "-m", "rook.agent.chat.prime_runtime_artifact", "promote",
                 "--incoming-root", str(incoming_root), "--prime-root", str(install_dir / "prime")],
                shell=False,
                check=False,
            )
            if result.returncode != 0:
                print("\nERROR: Prime runtime promotion failed; chat service manifest was not published.")
                return 1
            prime_promoted = True

        # Step 2: Install Chirp (if selected)
        if chirp_dir:
            if not chirp_dir.exists():
                print(f"\nERROR: Selected Chirp install directory is missing: {chirp_dir}")
                return 1
            if args.skip_chirp_install:
                print("Skipping Chirp venv refresh.")
            elif not install_chirp(chirp_dir, runtime_root):
                print("\nERROR: Chirp installation failed.")
                print("Re-run the installer repair flow after verifying the bundled runtime payload.")
                return 1

        # Step 3: Generate user-level MCP config (includes CHIRP_HOME if Chirp installed)
        _, data_dir, _ = get_runtime_paths(runtime_root)
        if args.claude:
            if not configure_claude_code(install_dir, data_dir, managed_python_path, mcp_server_dir, chirp_dir, runtime_root=runtime_root):
                print("\nERROR: Failed to configure Claude Code MCP registration.")
                return 1
        else:
            print("Claude Code/Desktop not selected - skipping Claude config.")

        # Step 4: Configure Claude Desktop
        if args.claude:
            if not configure_claude_desktop(install_dir, data_dir, managed_python_path, mcp_server_dir, chirp_dir, runtime_root=runtime_root):
                print("\nERROR: Failed to configure Claude Desktop MCP registration.")
                return 1

        # Step 5: Configure OpenAI Codex CLI (if requested or detected)
        if args.codex:
            if not configure_codex(install_dir, data_dir, managed_python_path, mcp_server_dir, chirp_dir, runtime_root=runtime_root):
                print("\nERROR: Failed to configure Codex MCP registration.")
                return 1
        else:
            print("Codex not selected - skipping Codex config.")

        # Step 6: Copy curated Codex skills to ~/.codex/skills (Claude Code skills/hooks come from the marketplace plugin)
        if not install_user_assets(install_dir, install_claude=args.claude, install_codex=args.codex, runtime_root=runtime_root):
            print("\nERROR: Failed to copy selected user agent assets.")
            return 1

        # Step 6b: Configure Antigravity plugin (~/.gemini/config/plugins/rook)
        if args.antigravity:
            if not configure_antigravity(install_dir, data_dir, managed_python_path, mcp_server_dir, chirp_dir, runtime_root=runtime_root):
                print("\nERROR: Failed to configure Antigravity plugin.")
                return 1
        else:
            print("Antigravity not selected - skipping Antigravity plugin.")

        _ensure_client_ownership_initialized(runtime_root)

        # Step 7: Write chat service manifest for Rhino panel
        if args.skip_chat_manifest:
            print("Skipping Rhino chat service manifest write (--skip-chat-manifest).")
        elif rhino8_candidate_dir is not None or rhino9_candidate_dir is not None:
            if rhino8_candidate_dir is not None:
                if (
                    _write_chat_manifests_to_dir(
                        rhino8_candidate_dir,
                        mcp_server_dir,
                        managed_python_path,
                        MANAGED_COMPANION_RUNTIMES,
                        record_summary=False,
                    )
                    is None
                ):
                    print("\nERROR: Failed to write Rhino 8 candidate chat service manifest.")
                    return 1
            if rhino9_candidate_dir is not None:
                if (
                    _write_chat_manifests_to_dir(
                        rhino9_candidate_dir,
                        mcp_server_dir,
                        managed_python_path,
                        ("net8.0",),
                        record_summary=False,
                    )
                    is None
                ):
                    print("\nERROR: Failed to write Rhino 9 candidate chat service manifest.")
                    return 1
        elif not write_chat_service_manifest(mcp_server_dir, managed_python_path):
            print("\nERROR: Failed to write the Rhino chat service manifest.")
            print("Re-run the installer repair flow after verifying the RookNative plugin directory.")
            return 1

        # Step 8: Create .env.example templates
        create_env_examples(install_dir, chirp_dir)

        # Step 9: Validate
        if args.skip_validation:
            print("\nValidation skipped by request.")
        else:
            all_ok = validate(
                install_dir,
                runtime_root,
                managed_python_path,
                install_plugins=args.plugins,
                install_claude=args.claude,
                install_codex=args.codex,
                install_antigravity=args.antigravity,
                chirp_dir=chirp_dir,
                install_rhino8=args.rhino8,
                install_rhino9=args.rhino9,
                install_ghmedia=args.ghmedia,
                install_knowledge=args.knowledge,
                rhino9_candidate_dir=rhino9_candidate_dir,
                rhino9_candidate_version=args.rhino9_candidate_version,
                ghmedia_candidate_dir=ghmedia_candidate_dir,
                check_chat_manifests=(
                    args.check_chat_manifests or (rhino9_candidate_dir is not None and not args.skip_chat_manifest)
                ),
            )

            if not all_ok:
                print("\nSetup failed validation.")
                return 1

            # Step 9b: Pre-build offline GH2 knowledge SQLite index on standalone runs after validation passes
            # (Inno pre-swap passes --skip-validation and invokes --prebuild-gh2-index post-commit)
            if args.knowledge or args.rhino9 or rhino9_candidate_dir is not None:
                prebuild_gh2_knowledge_index(install_dir, runtime_root, managed_python)

        print("\nSetup complete!")
        print("Next steps:")
        print("  1. Open (or restart) Rhino 8")
        print("  2. Open Claude Code and type: rhino_ping")
        print("  3. You're connected!")
        if chirp_dir:
            print("  4. Ask Claude to create a Chirp component on the GH canvas!")
        completed_ok = True
        return 0
    finally:
        _ACTIVE_TX_BACKUP_ID = prev_tx_backup_id
        if completed_ok:
            suppressed_flag_path.unlink(missing_ok=True)
        if prime_promoted and not completed_ok:
            try:
                if prime_had_prior and prime_prior_bytes is not None:
                    tmp_pointer = prime_pointer.with_name(f"current.json.restore-{uuid.uuid4().hex[:8]}")
                    tmp_pointer.write_bytes(prime_prior_bytes)
                    os.replace(tmp_pointer, prime_pointer)
                else:
                    prime_pointer.unlink(missing_ok=True)
            except OSError as exc:
                _INSTALL_LOGGER.error("Prime pointer rollback failed at %s: %r", prime_pointer, exc)


def _last_gasp_args_from_argv(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--runtime-root", required=False)
    parser.add_argument("--uninstall", action="store_true")
    parser.add_argument("--prebuild-gh2-index", action="store_true")
    args, _ = parser.parse_known_args(argv)
    return args


def _last_gasp_runtime_root_from_argv(argv: list[str]) -> Path:
    args = _last_gasp_args_from_argv(argv)
    return get_runtime_root(args.runtime_root)


def _run_with_last_gasp(runtime_root: Path | None = None) -> int:
    argv = sys.argv[1:]
    args = _last_gasp_args_from_argv(argv)
    root = runtime_root or get_runtime_root(args.runtime_root)
    skip_summary_and_cache = args.uninstall or args.prebuild_gh2_index
    try:
        if not args.uninstall:
            _configure_install_logging(root)
        result = main()
        if not skip_summary_and_cache:
            if result == 0:
                _update_install_summary(
                    root,
                    phase_reached="finalizer-complete",
                    final_outcome="success",
                )
            else:
                _update_install_summary(
                    root,
                    phase_reached="finalizer-failed",
                    final_outcome="failed",
                )
        return result
    except SystemExit:
        raise
    except Exception:
        _configure_install_logging(root)
        _INSTALL_LOGGER.error("post_install crashed:\n%s", traceback.format_exc())
        if not skip_summary_and_cache:
            _update_install_summary(
                root, phase_reached="finalizer-crashed", final_outcome="failed"
            )
        return 1
    finally:
        if not skip_summary_and_cache:
            _remove_installer_cache(root)


if __name__ == "__main__":
    sys.exit(_run_with_last_gasp())
