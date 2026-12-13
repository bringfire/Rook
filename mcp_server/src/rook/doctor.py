"""Operational validation and repair tooling for Rook runtimes."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

try:
    import winreg
except ImportError:  # pragma: no cover - non-Windows
    winreg = None  # type: ignore[assignment]

try:
    import tomllib
    TOMLDecodeError = tomllib.TOMLDecodeError
except ModuleNotFoundError:
    tomllib = None  # type: ignore[assignment]
    TOMLDecodeError = ValueError

from . import rook_client_config as client_config
from .rhino_host_detect import detect_installed_rhino_hosts
from .runtime_paths import RuntimePaths, resolve_runtime_paths

REQUIRED_MCP_ENV_KEYS = client_config.MANAGED_ENV
PATH_LIKE_ENV_KEYS = {"ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "CHIRP_HOME"}
MANAGED_COMPANION_RUNTIMES = ("net8.0", "net7.0", "net48")


def _managed_companion_payloads(plugin_dir: Path) -> list[tuple[str, Path]]:
    return [(runtime, plugin_dir / runtime / "Rook.rhp") for runtime in MANAGED_COMPANION_RUNTIMES]


def _normalize_path_string(value: str | Path) -> str:
    return str(value).replace("\\", "/")


def _build_expected_env(runtime_paths: RuntimePaths, chirp_home: str | None = None) -> dict[str, str]:
    env = {
        "PYTHONPATH": "",
        "PYTHONHOME": "",
        "ROOK_INSTALL_ROOT": _normalize_path_string(runtime_paths.install_root),
        "ROOK_DATA_DIR": _normalize_path_string(runtime_paths.data_root),
        "ROOK_MODE": runtime_paths.mode,
        "DSPY_CACHEDIR": _normalize_path_string(runtime_paths.data_root / "dspy-cache"),
        "ROOK_DSPY_RESTRICT_PICKLE": "1",
    }
    chirp_home = chirp_home if chirp_home is not None else os.environ.get("CHIRP_HOME")
    if chirp_home and Path(chirp_home).exists():
        env["CHIRP_HOME"] = _normalize_path_string(Path(chirp_home))
    return env


def _build_expected_mcp_entry(runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None = None) -> dict[str, Any]:
    return {
        "type": "stdio",
        "command": _normalize_path_string(python_path),
        "args": ["-m", "rook"],
        "cwd": _normalize_path_string(runtime_paths.mcp_server_dir),
        "env": _build_expected_env(runtime_paths, chirp_home=chirp_home),
    }


def _generate_codex_toml(runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None = None) -> str:
    mcp_dir = _normalize_path_string(runtime_paths.mcp_server_dir)
    env_vars = _build_expected_env(runtime_paths, chirp_home=chirp_home)
    return client_config.codex_defaults(_normalize_path_string(python_path), mcp_dir, env_vars)


def _config_targets() -> dict[str, Path]:
    return {
        "claude_user": Path.home() / ".claude.json",
        "claude_desktop": Path(os.environ.get("APPDATA", "")) / "Claude" / "claude_desktop_config.json",
        "codex": Path.home() / ".codex" / "config.toml",
        "claude_skill_root": Path.home() / ".claude" / "skills",
        "codex_skill_root": Path.home() / ".codex" / "skills",
        "legacy_claude": Path.home() / ".claude" / ".mcp.json",
    }


def _codex_skill_source_root(runtime_paths: RuntimePaths) -> Path:
    return runtime_paths.install_root / ".agents" / "skills"


def _should_check_claude(force: bool) -> bool:
    targets = _config_targets()
    if force:
        return True
    for target in ("claude_user", "claude_desktop"):
        data = _read_json(targets[target])
        if client_config.valid_claude_config(data) and "rook" in data.get("mcpServers", {}):
            return True
    return False


def _should_check_codex(force: bool) -> bool:
    targets = _config_targets()
    if force:
        return True
    return _codex_has_rook_section(targets["codex"]) or targets["codex_skill_root"].exists()


def _read_json(path: Path) -> dict[str, Any] | None:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError, UnicodeDecodeError):
        return None


class _UnreadableConfigError(Exception):
    """An EXISTING config file could not be decoded/parsed as a JSON object.

    Raised by read-modify-write paths so callers skip the write: a config we
    could not read must never be overwritten (that destroys the user's
    projects and other MCP server entries)."""


def _read_json_for_update(path: Path) -> dict[str, Any]:
    """Read an existing config for read-modify-write. Missing file -> {}.

    UTF-8 first; cp1252 fallback for legacy locale-written configs. An
    existing file that still cannot be decoded, parsed, or is not a JSON
    object raises _UnreadableConfigError — callers must leave it untouched.
    """
    if not path.exists():
        return {}
    try:
        raw = path.read_text(encoding="utf-8")
    except UnicodeDecodeError:
        try:
            raw = path.read_text(encoding="cp1252")
        except (UnicodeDecodeError, OSError) as exc:
            raise _UnreadableConfigError(f"{path}: {exc}") from exc
    except OSError as exc:
        raise _UnreadableConfigError(f"{path}: {exc}") from exc
    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise _UnreadableConfigError(f"{path}: {exc}") from exc
    if not client_config.valid_claude_config(parsed):
        raise _UnreadableConfigError(f"{path}: invalid Claude config or MCP server table")
    return parsed


def _validate_mcp_entry(
    actual: dict[str, Any] | None,
    runtime_paths: RuntimePaths,
    expected_python_path: str | None = None,
) -> tuple[bool, str | None]:
    if not isinstance(actual, dict):
        return False, "missing rook entry"
    if actual.get("type") != "stdio":
        return False, "entry type is not stdio"
    command = actual.get("command", "")
    if not isinstance(command, str) or not command:
        return False, "entry command is missing"
    if not Path(command).exists():
        return False, f"registered interpreter missing: {command}"
    if expected_python_path and _normalize_path_string(command) != _normalize_path_string(expected_python_path):
        return False, f"expected command {expected_python_path}, found {command}"
    if actual.get("args") != ["-m", "rook"]:
        return False, "entry args do not match ['-m', 'rook']"
    expected_cwd = _normalize_path_string(runtime_paths.mcp_server_dir)
    if _normalize_path_string(actual.get("cwd", "")) != expected_cwd:
        return False, f"entry cwd does not match {expected_cwd}"

    actual_env = actual.get("env", {})
    if not isinstance(actual_env, dict):
        return False, "entry env is missing"
    expected_env = _build_expected_env(runtime_paths)
    for key in REQUIRED_MCP_ENV_KEYS:
        expected_value = expected_env[key]
        actual_value = actual_env.get(key)
        if key in PATH_LIKE_ENV_KEYS:
            expected_value = _normalize_path_string(expected_value)
            actual_value = _normalize_path_string(actual_value or "")
        if actual_value != expected_value:
            return False, f"env {key} does not match expected value"
    return True, None


def _codex_has_rook_section(path: Path) -> bool:
    if not path.exists():
        return False
    try:
        data = _load_codex_toml(path.read_text(encoding="utf-8"))
    except (OSError, TOMLDecodeError, ValueError):
        return False
    return "rook" in data.get("mcp_servers", {})


def _parse_toml_value(value: str) -> Any:
    value = value.strip()
    if not value:
        return ""
    try:
        return json.loads(value)
    except json.JSONDecodeError:
        if value.isdigit():
            return int(value)
        return value


def _parse_codex_rook_toml_fallback(text: str) -> dict[str, Any]:
    """Parse the generated Codex MCP TOML subset on Python 3.10.

    Rook's public installer supports Python 3.10+, but stdlib tomllib only
    exists on Python 3.11+. The installer-generated Codex config only needs
    basic strings, integers, and string arrays under two known sections.
    """
    entry: dict[str, Any] = {}
    env: dict[str, Any] = {}
    section: str | None = None
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("["):
            if not line.endswith("]"):
                raise ValueError(f"invalid TOML section header: {line}")
            section = line[1:-1].strip()
            continue
        if section not in {"mcp_servers.rook", "mcp_servers.rook.env"}:
            continue
        if "=" not in line:
            raise ValueError(f"invalid TOML assignment: {line}")
        key, raw_value = line.split("=", 1)
        target = env if section == "mcp_servers.rook.env" else entry
        target[key.strip()] = _parse_toml_value(raw_value)
    if env:
        entry["env"] = env
    return {"mcp_servers": {"rook": entry}}


def _load_codex_toml(text: str) -> dict[str, Any]:
    if tomllib is not None:
        return tomllib.loads(text)
    return _parse_codex_rook_toml_fallback(text)


def _validate_codex_config(
    path: Path,
    runtime_paths: RuntimePaths,
    expected_python_path: str | None = None,
) -> tuple[bool, str | None]:
    if not path.exists():
        return False, "config file is missing"
    try:
        data = _load_codex_toml(path.read_text(encoding="utf-8"))
    except (OSError, TOMLDecodeError, ValueError) as exc:
        return False, f"invalid TOML: {exc}"

    rook = data.get("mcp_servers", {}).get("rook")
    if not isinstance(rook, dict):
        return False, "missing [mcp_servers.rook] section"

    command = rook.get("command", "")
    if not isinstance(command, str) or not command:
        return False, "command is missing"
    if not Path(command).exists():
        return False, f"registered interpreter missing: {command}"
    if expected_python_path and _normalize_path_string(command) != _normalize_path_string(expected_python_path):
        return False, f"expected command {expected_python_path}, found {command}"
    if rook.get("args") != ["-m", "rook"]:
        return False, "args do not match ['-m', 'rook']"
    if _normalize_path_string(rook.get("cwd", "")) != _normalize_path_string(runtime_paths.mcp_server_dir):
        return False, "cwd does not match runtime mcp_server_dir"

    env = rook.get("env", {})
    if not isinstance(env, dict):
        return False, "env table is missing"
    expected_env = _build_expected_env(runtime_paths)
    for key in REQUIRED_MCP_ENV_KEYS:
        actual_value = env.get(key)
        expected_value = expected_env[key]
        if key in PATH_LIKE_ENV_KEYS:
            actual_value = _normalize_path_string(actual_value or "")
            expected_value = _normalize_path_string(expected_value)
        if actual_value != expected_value:
            return False, f"env {key} does not match expected value"
    return True, None


def _write_claude_config(key: str, runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None) -> Path:
    target = _config_targets()[key]
    existing = _read_json_for_update(target)
    servers = existing.setdefault("mcpServers", {})
    generated = _build_expected_mcp_entry(runtime_paths, python_path, chirp_home=chirp_home)
    servers["rook"] = client_config.merge_registration(servers.get("rook"), generated, key)
    data_dir = runtime_paths.data_root if runtime_paths.mode == "release" else None
    client_config.write_config(target, json.dumps(existing, indent=2), data_dir=data_dir, client=key)
    return target


def _write_claude_user_config(runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None = None) -> Path:
    return _write_claude_config("claude_user", runtime_paths, python_path, chirp_home)


def _write_claude_desktop_config(runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None = None) -> Path | None:
    if not _config_targets()["claude_desktop"].parent.exists():
        return None
    return _write_claude_config("claude_desktop", runtime_paths, python_path, chirp_home)


def _write_codex_config(runtime_paths: RuntimePaths, python_path: str, chirp_home: str | None = None) -> Path:
    target = _config_targets()["codex"]
    target.parent.mkdir(parents=True, exist_ok=True)
    block = _generate_codex_toml(runtime_paths, python_path, chirp_home=chirp_home)
    existing = target.read_text(encoding="utf-8") if target.exists() else ""
    data_dir = runtime_paths.data_root if runtime_paths.mode == "release" else None
    client_config.write_config(target, client_config.edit_codex(existing, block), data_dir=data_dir, client="codex")
    return target


def _copy_skill_tree(source_root: Path, target_root: Path) -> bool:
    if not source_root.exists():
        return False
    target_root.mkdir(parents=True, exist_ok=True)
    for child in source_root.iterdir():
        destination = target_root / child.name
        if child.is_dir():
            shutil.copytree(child, destination, dirs_exist_ok=True)
        else:
            shutil.copy2(child, destination)
    return True


def _skill_sentinel(root: Path) -> Path:
    return root / "design-grasshopper" / "SKILL.md"


@dataclass
class DoctorCheck:
    name: str
    ok: bool
    detail: str | None = None
    severity: str = "error"
    value: Any = None


@dataclass
class DoctorResult:
    ok: bool
    runtime: dict[str, Any]
    checks: list[DoctorCheck] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    fixes_applied: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return {
            "ok": self.ok,
            "runtime": self.runtime,
            "checks": [asdict(check) for check in self.checks],
            "warnings": self.warnings,
            "fixes_applied": self.fixes_applied,
        }


async def _probe_mcp(runtime_paths: RuntimePaths, python_path: str) -> dict[str, Any]:
    import anyio
    from mcp import ClientSession
    from mcp.client.stdio import stdio_client

    env = os.environ.copy()
    expected_env = _build_expected_env(runtime_paths)
    env.update(expected_env)

    server = _build_probe_server_parameters(runtime_paths, python_path, env=env)
    t0 = time.perf_counter()
    with _probe_stderr_buffer() as stderr_buffer:
        with anyio.fail_after(30):
            async with stdio_client(server, errlog=stderr_buffer) as (read_stream, write_stream):
                async with ClientSession(read_stream, write_stream) as session:
                    initialize_result = await session.initialize()
                    tools_result = await session.list_tools()
        stderr_buffer.seek(0)
        stderr_text = stderr_buffer.read()
    elapsed = time.perf_counter() - t0
    return {
        "elapsed_seconds": elapsed,
        "server_name": initialize_result.serverInfo.name,
        "tool_count": len(tools_result.tools),
        "stderr": stderr_text,
    }


def _build_probe_server_parameters(
    runtime_paths: RuntimePaths,
    python_path: str,
    *,
    env: dict[str, str] | None = None,
) -> "StdioServerParameters":
    from mcp.client.stdio import StdioServerParameters

    return StdioServerParameters(
        command=python_path,
        args=["-m", "rook"],
        env=env,
        cwd=str(runtime_paths.mcp_server_dir),
        encoding_error_handler="replace",
    )


def _probe_stderr_buffer():
    return tempfile.TemporaryFile(mode="w+", encoding="utf-8", errors="replace")


def _run_handshake_checks(runtime_paths: RuntimePaths, python_path: str) -> list[DoctorCheck]:
    import anyio

    cold = anyio.run(_probe_mcp, runtime_paths, python_path)
    warm = anyio.run(_probe_mcp, runtime_paths, python_path)

    checks = [
        DoctorCheck(
            name="MCP initialize + list_tools (cold)",
            ok=(
                cold["server_name"] == "rook"
                and cold["tool_count"] > 0
                and cold["elapsed_seconds"] <= 3.0
            ),
            detail=f"server={cold['server_name']} tools={cold['tool_count']}",
            value=round(cold["elapsed_seconds"], 3),
        ),
        DoctorCheck(
            name="MCP initialize + list_tools (warm)",
            ok=(
                warm["server_name"] == "rook"
                and warm["tool_count"] > 0
                and warm["elapsed_seconds"] <= 1.0
            ),
            detail=f"server={warm['server_name']} tools={warm['tool_count']}",
            value=round(warm["elapsed_seconds"], 3),
        ),
    ]
    return checks


_PACKAGE_VERSION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
_CONTROL_FILENAMES = {"manifest", "manifest.txt", "manifest.yml"}
_RESERVED_DEVICE_NAMES = (
    {"con", "prn", "aux", "nul"}
    | {f"com{i}" for i in range(1, 10)}
    | {f"lpt{i}" for i in range(1, 10)}
)

_NATIVE_GUID = "A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906"
_COMPANION_GUID = "B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B"

_RHINO9_ROOT_VC143_DLLS = (
    "concrt140.dll",
    "msvcp140.dll",
    "vcruntime140.dll",
    "vcruntime140_1.dll",
    "mfc140.dll",
    "mfc140u.dll",
)
_RHINO9_ROOT_OCCT_DLLS = (
    "TKernel.dll",
    "TKMath.dll",
    "TKG2d.dll",
    "TKG3d.dll",
    "TKGeomBase.dll",
    "TKGeomAlgo.dll",
    "TKBRep.dll",
    "TKTopAlgo.dll",
    "TKPrim.dll",
    "TKBO.dll",
    "TKShHealing.dll",
)
_RHINO9_ROOT_FFMPEG_FILES = (
    "ffmpeg/ffmpeg.exe",
    "ffmpeg/ffmpeg-provenance.json",
    "ffmpeg/LICENSE.FFmpeg.txt",
    "ffmpeg/LICENSE.zlib.txt",
    "ffmpeg/NOTICE.FFmpeg.txt",
    "ffmpeg/SOURCE.FFmpeg.txt",
    "ffmpeg/README.md",
)
_RHINO9_NET8_REQUIRED_FILES = (
    "net8.0/Rook.rhp",
    "net8.0/Rook.deps.json",
    "net8.0/Rook.runtimeconfig.json",
    "net8.0/Microsoft.Web.WebView2.Core.dll",
    "net8.0/Microsoft.Web.WebView2.WinForms.dll",
    "net8.0/Microsoft.Web.WebView2.Wpf.dll",
    "net8.0/System.Drawing.Common.dll",
    "net8.0/System.Security.Cryptography.ProtectedData.dll",
    "net8.0/runtimes/win-x64/native/WebView2Loader.dll",
    "net8.0/RookCad.dll",
    "net8.0/Rook.Gh2.dll",
    "net8.0/Rook.Gh2.deps.json",
    "net8.0/Rook.Gh2.Reader.dll",
    "net8.0/Rook.Gh2.Support.dll",
    "net8.0/Rook.Gh2.GraphRoots.dll",
    "net8.0/vision-models/fal/catalog.json",
    "net8.0/gh2-contracts/examined-types-table.json",
    "net8.0/gh2-contracts/limits.json",
    "net8.0/gh2-contracts/refusal-codes.json",
)
_FORBIDDEN_AUTOCAD_DLLS = {
    "accoremgd.dll",
    "acdbmgd.dll",
    "acdbmgdbrep.dll",
    "acmgd.dll",
    "accui.dll",
    "acdx.dll",
    "acmr.dll",
    "acseamless.dll",
    "actcmgd.dll",
    "acwindows.dll",
    "aduimgd.dll",
    "aduipalettes.dll",
    "adwindows.dll",
}


def _validate_package_version_segment(ver: str, *, container_root: Path | None = None) -> str:
    """Validate a Rhino 9 Yak package version directory segment for Windows safety."""
    if not isinstance(ver, str) or not ver:
        raise ValueError("Package version segment must be a non-empty string.")
    if ver.endswith((".", " ")):
        raise ValueError(f"Package version segment cannot end with a dot or space: {ver!r}")
    if not _PACKAGE_VERSION_RE.match(ver):
        raise ValueError(f"Package version segment contains invalid characters: {ver!r}")
    low = ver.lower()
    if low in _CONTROL_FILENAMES or low.split(".", 1)[0] in _RESERVED_DEVICE_NAMES:
        raise ValueError(f"Package version segment uses a reserved name: {ver!r}")
    if container_root is not None:
        base_resolved = container_root.resolve(strict=False)
        target_resolved = (base_resolved / ver).resolve(strict=False)
        if target_resolved.parent != base_resolved or not target_resolved.is_relative_to(base_resolved):
            raise ValueError(f"Package version segment escapes container root: {ver!r}")
    return ver


def _parse_yak_manifest_yml(path: Path) -> dict[str, str]:
    parsed: dict[str, str] = {}
    for raw_line in path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or ":" not in line:
            continue
        k, v = line.split(":", 1)
        val = v.strip()
        if len(val) >= 2 and val[0] == val[-1] and val[0] in ('"', "'"):
            val = val[1:-1]
        parsed[k.strip()] = val
    return parsed


def _read_hkcu_plugin_state(host_version: str, guid: str) -> tuple[str | None, int | None]:
    """Return (PlugIn\\FileName, LoadProtection) from HKCU\\Software\\McNeel\\Rhinoceros\\<host>\\Plug-Ins\\<guid>."""
    if winreg is None:
        return None, None
    reg_root = r"Software\McNeel\Rhinoceros"
    override_root = os.environ.get("ROOK_DEPLOY_REGISTRY_ROOT", "").strip().replace("/", "\\")
    if override_root and override_root.lower().startswith("hkcu:\\software\\"):
        candidate_subkey = override_root[6:].strip("\\")
        parts = [p for p in candidate_subkey.split("\\") if p]
        if ".." not in parts and len(parts) >= 2:
            reg_root = "\\".join(parts)
    base_key = rf"{reg_root}\{host_version}\Plug-Ins\{guid}"
    file_name: str | None = None
    load_protection: int | None = None
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, base_key, 0, winreg.KEY_READ) as key:
            try:
                lp_val, _ = winreg.QueryValueEx(key, "LoadProtection")
                if isinstance(lp_val, int):
                    load_protection = lp_val
            except OSError:
                pass
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, base_key + r"\PlugIn", 0, winreg.KEY_READ) as pkey:
            fn_val, _ = winreg.QueryValueEx(pkey, "FileName")
            if isinstance(fn_val, str) and fn_val.strip():
                file_name = fn_val.strip()
    except OSError:
        return None, load_protection
    return file_name, load_protection


def _normalize_win_path(p: str | Path) -> str:
    return os.path.normcase(str(Path(p).resolve(strict=False)))


def _check_rhino9_payload_dir(
    pkg_dir: Path,
    *,
    expected_version: str,
    container_root: Path,
    check_chat_manifests: bool = False,
) -> list[DoctorCheck]:
    """Validate canonical Rhino 9 payload checklist + recursive purity inside container_root."""
    checks: list[DoctorCheck] = []
    container_resolved = container_root.resolve(strict=False)
    pkg_resolved = pkg_dir.resolve(strict=False)

    contained = pkg_resolved == container_resolved or pkg_resolved.is_relative_to(container_resolved)
    checks.append(
        DoctorCheck(
            name="Rhino 9 package dir contained",
            ok=contained and pkg_dir.is_dir(),
            detail=None if (contained and pkg_dir.is_dir()) else f"Invalid or outside container: {pkg_dir}",
            value=str(pkg_dir),
        )
    )
    if not (contained and pkg_dir.is_dir()):
        return checks

    manifest_yml = pkg_dir / "manifest.yml"
    manifest_ok = False
    manifest_detail: str | None = None
    if manifest_yml.is_file():
        try:
            yml_data = _parse_yak_manifest_yml(manifest_yml)
            if yml_data.get("name") == "Rook" and yml_data.get("version") == expected_version:
                manifest_ok = True
            else:
                manifest_detail = f"Expected name='Rook', version={expected_version!r}, got {yml_data!r}"
        except OSError as exc:
            manifest_detail = str(exc)
    else:
        manifest_detail = f"Missing {manifest_yml}"
    checks.append(DoctorCheck(name="Rhino 9 manifest.yml matches version", ok=manifest_ok, detail=manifest_detail, value=str(manifest_yml)))

    required_rel = (
        ["RookNative.rhp"]
        + list(_RHINO9_ROOT_VC143_DLLS)
        + list(_RHINO9_ROOT_OCCT_DLLS)
        + list(_RHINO9_ROOT_FFMPEG_FILES)
        + list(_RHINO9_NET8_REQUIRED_FILES)
    )
    missing_files = [rel for rel in required_rel if not (pkg_dir / rel).is_file()]
    checks.append(
        DoctorCheck(
            name="Rhino 9 canonical payload files",
            ok=len(missing_files) == 0,
            detail=f"Missing: {', '.join(missing_files[:8])}" if missing_files else None,
            value=str(pkg_dir),
        )
    )

    json_errors: list[str] = []
    for rel in ("net8.0/Rook.deps.json", "net8.0/Rook.runtimeconfig.json"):
        target = pkg_dir / rel
        if target.is_file():
            try:
                json.loads(target.read_text(encoding="utf-8"))
            except (OSError, ValueError) as exc:
                json_errors.append(f"{rel}: {exc}")
    catalog_path = pkg_dir / "net8.0" / "vision-models" / "fal" / "catalog.json"
    if catalog_path.is_file():
        fal_dir = catalog_path.parent.resolve(strict=False)
        try:
            cat = json.loads(catalog_path.read_text(encoding="utf-8"))
            defs = cat.get("definitions") if isinstance(cat, dict) else None
            if not isinstance(defs, list) or len(defs) == 0:
                json_errors.append("vision-models/fal/catalog.json missing non-empty 'definitions' list")
            else:
                for entry in defs:
                    if not isinstance(entry, str) or not entry.strip():
                        json_errors.append(f"invalid catalog definition entry: {entry!r}")
                        continue
                    def_path = (fal_dir / entry).resolve(strict=False)
                    if not def_path.is_relative_to(fal_dir) or not def_path.is_file():
                        json_errors.append(f"missing referenced fal definition: {entry}")
        except (OSError, ValueError) as exc:
            json_errors.append(f"vision-models/fal/catalog.json: {exc}")
    checks.append(
        DoctorCheck(
            name="Rhino 9 JSON & fal catalog integrity",
            ok=len(json_errors) == 0,
            detail="; ".join(json_errors[:5]) if json_errors else None,
            value=str(catalog_path),
        )
    )

    purity_violations: list[str] = []
    net8_cad = _normalize_win_path(pkg_dir / "net8.0" / "RookCad.dll")
    for item in pkg_dir.rglob("*"):
        low_name = item.name.lower()
        if item.is_dir() and low_name in ("net7.0", "net48"):
            purity_violations.append(f"forbidden runtime dir {item.relative_to(pkg_dir)}")
        elif item.is_file():
            if low_name == "rookbim.dll":
                purity_violations.append(f"forbidden RookBim.dll at {item.relative_to(pkg_dir)}")
            elif low_name in _FORBIDDEN_AUTOCAD_DLLS:
                purity_violations.append(f"leaked Autodesk DLL {item.relative_to(pkg_dir)}")
            elif low_name == "rookcad.dll" and _normalize_win_path(item) != net8_cad:
                purity_violations.append(f"misplaced RookCad.dll at {item.relative_to(pkg_dir)}")
    checks.append(
        DoctorCheck(
            name="Rhino 9 payload purity",
            ok=len(purity_violations) == 0,
            detail="; ".join(purity_violations[:5]) if purity_violations else None,
            value=str(pkg_dir),
        )
    )

    root_chat = pkg_dir / "RookChatService.json"
    net8_chat = pkg_dir / "net8.0" / "RookChatService.json"
    if check_chat_manifests or root_chat.exists() or net8_chat.exists():
        chat_errs: list[str] = []
        for label, cpath in (("root RookChatService.json", root_chat), ("net8.0/RookChatService.json", net8_chat)):
            if not cpath.is_file():
                chat_errs.append(f"missing {label}")
            else:
                try:
                    data = json.loads(cpath.read_text(encoding="utf-8"))
                    if data.get("module") != "rook.agent.chat.service_main":
                        chat_errs.append(f"{label} invalid module {data.get('module')!r}")
                except (OSError, ValueError) as exc:
                    chat_errs.append(f"{label}: {exc}")
        checks.append(
            DoctorCheck(
                name="Rhino 9 chat service manifests",
                ok=len(chat_errs) == 0,
                detail="; ".join(chat_errs) if chat_errs else None,
                value=str(net8_chat),
            )
        )

    return checks


def _check_rhino9_steady_state(*, check_chat_manifests: bool = False) -> list[DoctorCheck]:
    appdata = Path(os.environ.get("APPDATA", ""))
    pkg_base = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    manifest_txt = pkg_base / "manifest.txt"
    if not manifest_txt.is_file():
        return [
            DoctorCheck(
                name="Rhino 9 manifest.txt present",
                ok=False,
                detail=f"Missing active version pointer: {manifest_txt}",
                value=str(manifest_txt),
            )
        ]

    raw_ver = manifest_txt.read_text(encoding="utf-8").strip()
    try:
        ver = _validate_package_version_segment(raw_ver, container_root=pkg_base)
    except ValueError as exc:
        return [DoctorCheck(name="Rhino 9 manifest.txt valid", ok=False, detail=str(exc), value=str(manifest_txt))]

    active_dir = pkg_base / ver
    checks = _check_rhino9_payload_dir(
        active_dir,
        expected_version=ver,
        container_root=pkg_base,
        check_chat_manifests=check_chat_manifests,
    )

    native_fn, _ = _read_hkcu_plugin_state("9.0", _NATIVE_GUID)
    comp_fn, comp_lp = _read_hkcu_plugin_state("9.0", _COMPANION_GUID)
    expected_native = _normalize_win_path(active_dir / "RookNative.rhp")
    expected_comp = _normalize_win_path(active_dir / "net8.0" / "Rook.rhp")

    checks.append(
        DoctorCheck(
            name="Rhino 9 HKCU RookNative registration",
            ok=bool(native_fn) and _normalize_win_path(native_fn) == expected_native,
            detail=None if (native_fn and _normalize_win_path(native_fn) == expected_native) else f"Expected {active_dir / 'RookNative.rhp'}, got {native_fn!r}",
            value=native_fn,
        )
    )
    comp_ok = bool(comp_fn) and _normalize_win_path(comp_fn) == expected_comp and comp_lp == 1
    checks.append(
        DoctorCheck(
            name="Rhino 9 HKCU Companion registration & LoadProtection",
            ok=comp_ok,
            detail=None if comp_ok else f"Expected FileName={active_dir / 'net8.0' / 'Rook.rhp'} & LoadProtection=1, got FileName={comp_fn!r}, LoadProtection={comp_lp!r}",
            value=comp_fn,
        )
    )
    return checks


def _check_rhino8_steady_state() -> list[DoctorCheck]:
    plugin_dir = Path(os.environ.get("APPDATA", "")) / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    checks = [
        DoctorCheck(
            name="RookNative.rhp deployed",
            ok=(plugin_dir / "RookNative.rhp").exists(),
            value=str(plugin_dir / "RookNative.rhp"),
        )
    ]
    for runtime, companion in _managed_companion_payloads(plugin_dir):
        checks.append(
            DoctorCheck(
                name=f"Rook.rhp {runtime} deployed",
                ok=companion.exists(),
                value=str(companion),
            )
        )
    return checks


def _check_ghmedia_deployed() -> DoctorCheck:
    ghmedia_dir = Path(os.environ.get("APPDATA", "")) / "Grasshopper" / "Libraries" / "Rook.GhMedia"
    gha = ghmedia_dir / "Rook.GhMedia.gha"
    deps = ghmedia_dir / "Rook.GhMedia.deps.json"
    ok = gha.is_file() and deps.is_file()
    return DoctorCheck(
        name="Rook.GhMedia.gha deployed",
        ok=ok,
        detail=None if ok else f"Expected {gha} and {deps}",
        value=str(gha),
    )


def _rhino8_has_any_deployment() -> bool:
    plugin_dir = Path(os.environ.get("APPDATA", "")) / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
    n_fn, _ = _read_hkcu_plugin_state("8.0", _NATIVE_GUID)
    c_fn, _ = _read_hkcu_plugin_state("8.0", _COMPANION_GUID)
    has_binaries = any(
        (plugin_dir / rel).exists()
        for rel in ("RookNative.rhp", "net8.0/Rook.rhp", "net7.0/Rook.rhp", "net48/Rook.rhp")
    )
    return has_binaries or bool(n_fn) or bool(c_fn)


def _rhino9_has_any_deployment() -> bool:
    pkg_base = Path(os.environ.get("APPDATA", "")) / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    n_fn, _ = _read_hkcu_plugin_state("9.0", _NATIVE_GUID)
    c_fn, _ = _read_hkcu_plugin_state("9.0", _COMPANION_GUID)
    return pkg_base.exists() or bool(n_fn) or bool(c_fn)


def run_doctor(
    *,
    fix: bool = False,
    check_claude: bool = False,
    check_codex: bool = False,
    check_plugins: bool = False,
    check_rhino8: bool = False,
    check_rhino9: bool = False,
    check_ghmedia: bool = False,
    rhino9_candidate_dir: str | Path | None = None,
    rhino9_candidate_version: str | None = None,
    check_chat_manifests: bool = False,
    skip_handshake: bool = False,
    expected_python_path: str | None = None,
) -> DoctorResult:
    runtime_paths = resolve_runtime_paths()
    python_path = expected_python_path or sys.executable
    targets = _config_targets()

    if runtime_paths.mode != "dev":
        check_claude = _should_check_claude(check_claude)
        check_codex = _should_check_codex(check_codex)

    result = DoctorResult(
        ok=True,
        runtime={
            "mode": runtime_paths.mode,
            "install_root": str(runtime_paths.install_root),
            "data_root": str(runtime_paths.data_root),
            "logs_root": str(runtime_paths.logs_root),
            "mcp_server_dir": str(runtime_paths.mcp_server_dir),
            "python": python_path,
        },
    )

    skipped_unreadable: set[str] = set()
    if fix:
        codex_source_root = _codex_skill_source_root(runtime_paths)
        chirp_home = os.environ.get("CHIRP_HOME")
        if check_claude:
            try:
                fixed_path = _write_claude_user_config(runtime_paths, python_path, chirp_home=chirp_home)
                result.fixes_applied.append(f"updated {fixed_path}")
            except _UnreadableConfigError as exc:
                skipped_unreadable.add("claude_user")
                result.checks.append(
                    DoctorCheck(
                        name="--fix Claude integration",
                        ok=False,
                        detail=f"existing config unreadable; left untouched: {exc}",
                        severity="warning",
                    )
                )
            except Exception as exc:
                result.checks.append(
                    DoctorCheck(name="--fix Claude integration", ok=False, detail=str(exc), severity="warning")
                )
            try:
                desktop_fixed = _write_claude_desktop_config(runtime_paths, python_path, chirp_home=chirp_home)
                if desktop_fixed is not None:
                    result.fixes_applied.append(f"updated {desktop_fixed}")
            except _UnreadableConfigError as exc:
                skipped_unreadable.add("claude_desktop")
                result.checks.append(
                    DoctorCheck(
                        name="--fix Claude Desktop integration",
                        ok=False,
                        detail=f"existing config unreadable; left untouched: {exc}",
                        severity="warning",
                    )
                )
            except Exception as exc:
                result.checks.append(
                    DoctorCheck(name="--fix Claude Desktop integration", ok=False, detail=str(exc), severity="warning")
                )
        if check_codex:
            try:
                fixed_path = _write_codex_config(runtime_paths, python_path, chirp_home=chirp_home)
                result.fixes_applied.append(f"updated {fixed_path}")
                if _copy_skill_tree(codex_source_root, targets["codex_skill_root"]):
                    result.fixes_applied.append(f"synced {targets['codex_skill_root']}")
            except Exception as exc:
                result.checks.append(
                    DoctorCheck(name="--fix Codex integration", ok=False, detail=str(exc), severity="warning")
                )

    result.checks.append(
        DoctorCheck(
            name="Target interpreter exists",
            ok=Path(python_path).exists(),
            value=python_path,
        )
    )

    try:
        import_result = subprocess.run(
            [python_path, "-c", "import rook; print('ok')"],
            capture_output=True,
            text=True,
            timeout=30,
        )
        result.checks.append(
            DoctorCheck(
                name="import rook",
                ok=import_result.returncode == 0 and import_result.stdout.strip().endswith("ok"),
                detail=import_result.stderr.strip() if import_result.returncode != 0 else None,
            )
        )
    except Exception as exc:
        result.checks.append(DoctorCheck(name="import rook", ok=False, detail=str(exc)))

    runtime_paths.data_root.mkdir(parents=True, exist_ok=True)
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            dir=runtime_paths.data_root,
            prefix="rook-doctor-",
            suffix=".tmp",
            delete=False,
        ) as handle:
            handle.write("ok")
            temp_path = Path(handle.name)
        temp_path.unlink(missing_ok=True)
        result.checks.append(
            DoctorCheck(
                name="ROOK_DATA_DIR writable",
                ok=True,
                value=str(runtime_paths.data_root),
            )
        )
    except Exception as exc:
        result.checks.append(
            DoctorCheck(
                name="ROOK_DATA_DIR writable",
                ok=False,
                detail=str(exc),
                value=str(runtime_paths.data_root),
            )
        )

    if check_claude:
        for key, name in (("claude_user", "Claude Code config"), ("claude_desktop", "Claude Desktop config")):
            path = targets[key]
            if key == "claude_desktop" and not path.parent.exists():
                continue
            data = _read_json(path)
            if key in skipped_unreadable or (path.exists() and not client_config.valid_claude_config(data)):
                result.checks.append(DoctorCheck(
                    name=name, ok=False, value=str(path), severity="warning",
                    detail="existing config unreadable; left untouched",
                ))
                continue
            entry = (data or {}).get("mcpServers", {}).get("rook")
            ok, detail = _validate_mcp_entry(entry, runtime_paths, expected_python_path=expected_python_path)
            result.checks.append(DoctorCheck(name=name, ok=ok, detail=detail, value=str(path)))

    if check_codex:
        codex_ok, codex_detail = _validate_codex_config(
            targets["codex"],
            runtime_paths,
            expected_python_path=expected_python_path,
        )
        result.checks.append(
            DoctorCheck(
                name="Codex config",
                ok=codex_ok,
                detail=codex_detail,
                value=str(targets["codex"]),
            )
        )
        result.checks.append(
            DoctorCheck(
                name="Codex skills installed",
                ok=_skill_sentinel(targets["codex_skill_root"]).exists(),
                value=str(targets["codex_skill_root"]),
            )
        )

    if rhino9_candidate_dir is not None:
        cand_path = Path(rhino9_candidate_dir)
        ver_str = rhino9_candidate_version or cand_path.name
        try:
            ver_clean = _validate_package_version_segment(ver_str, container_root=cand_path.parent)
        except ValueError as exc:
            result.checks.append(
                DoctorCheck(
                    name="Rhino 9 candidate version valid",
                    ok=False,
                    detail=str(exc),
                    value=str(cand_path),
                )
            )
        else:
            result.checks.extend(
                _check_rhino9_payload_dir(
                    cand_path,
                    expected_version=ver_clean,
                    container_root=cand_path.parent,
                    check_chat_manifests=check_chat_manifests,
                )
            )

    if check_rhino8:
        result.checks.extend(_check_rhino8_steady_state())
    if check_rhino9:
        result.checks.extend(_check_rhino9_steady_state(check_chat_manifests=check_chat_manifests))
    if check_ghmedia:
        result.checks.append(_check_ghmedia_deployed())

    if check_plugins and not (check_rhino8 or check_rhino9 or rhino9_candidate_dir is not None):
        installed_hosts = detect_installed_rhino_hosts()
        r8_deployed = _rhino8_has_any_deployment()
        r9_deployed = _rhino9_has_any_deployment()
        check_r8_full = r8_deployed or (not r9_deployed and ("8" in installed_hosts or not installed_hosts))
        check_r9_full = r9_deployed or (not r8_deployed and "9" in installed_hosts)

        if "8" in installed_hosts or r8_deployed or check_r8_full:
            if check_r8_full:
                result.checks.extend(_check_rhino8_steady_state())
            else:
                result.checks.append(DoctorCheck(name="Rhino 8 plugins", ok=True, value="not_installed"))

        if "9" in installed_hosts or r9_deployed or check_r9_full:
            if check_r9_full:
                result.checks.extend(_check_rhino9_steady_state(check_chat_manifests=check_chat_manifests))
            else:
                result.checks.append(DoctorCheck(name="Rhino 9 plugins", ok=True, value="not_installed"))

    if targets["legacy_claude"].exists():
        result.warnings.append(f"Legacy Claude MCP path still exists: {targets['legacy_claude']}")

    if not skip_handshake:
        try:
            result.checks.extend(_run_handshake_checks(runtime_paths, python_path))
        except Exception as exc:
            result.checks.append(
                DoctorCheck(
                    name="MCP initialize + list_tools",
                    ok=False,
                    detail=str(exc),
                )
            )

    result.ok = all(check.ok for check in result.checks if check.severity == "error")
    return result


def _print_human(result: DoctorResult) -> None:
    print("Rook Doctor")
    print("=" * 40)
    print(f"Mode:         {result.runtime['mode']}")
    print(f"Interpreter:  {result.runtime['python']}")
    print(f"Install root: {result.runtime['install_root']}")
    print(f"Data root:    {result.runtime['data_root']}")
    print("")
    for check in result.checks:
        status = "OK" if check.ok else "FAIL"
        suffix = f" ({check.value})" if check.value is not None else ""
        print(f"[{status}] {check.name}{suffix}")
        if check.detail and not check.ok:
            print(f"  {check.detail}")
    for warning in result.warnings:
        print(f"[WARN] {warning}")
    for fix in result.fixes_applied:
        print(f"[FIXED] {fix}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate and repair the active Rook runtime.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON output.")
    parser.add_argument("--fix", action="store_true", help="Rewrite config entries and resync skills where possible.")
    parser.add_argument("--claude", action="store_true", help="Force Claude config and skill checks.")
    parser.add_argument("--codex", action="store_true", help="Force Codex config and skill checks.")
    parser.add_argument("--plugins", action="store_true", help="Check Rhino plugin deployment.")
    parser.add_argument("--rhino8", action="store_true", help="Require verified Rhino 8 plugin deployment.")
    parser.add_argument("--rhino9", action="store_true", help="Require verified Rhino 9 plugin + GH2 deployment.")
    parser.add_argument("--ghmedia", action="store_true", help="Require verified Rook.GhMedia.gha deployment.")
    parser.add_argument("--rhino9-candidate-dir", default=None, help="Offline Rhino 9 staged candidate directory.")
    parser.add_argument("--rhino9-candidate-version", default=None, help="Expected version of Rhino 9 staged candidate.")
    parser.add_argument("--check-chat-manifests", action="store_true", help="Require root and net8.0 RookChatService.json.")
    parser.add_argument("--python-path", help="Expected interpreter path for exact config validation.")
    parser.add_argument("--skip-handshake", action="store_true", help="Skip the MCP initialize + list_tools probe.")
    args = parser.parse_args(argv)

    result = run_doctor(
        fix=args.fix,
        check_claude=args.claude,
        check_codex=args.codex,
        check_plugins=args.plugins,
        check_rhino8=args.rhino8,
        check_rhino9=args.rhino9,
        check_ghmedia=args.ghmedia,
        rhino9_candidate_dir=args.rhino9_candidate_dir,
        rhino9_candidate_version=args.rhino9_candidate_version,
        check_chat_manifests=args.check_chat_manifests,
        skip_handshake=args.skip_handshake,
        expected_python_path=args.python_path,
    )

    if args.json:
        print(json.dumps(result.to_dict(), indent=2))
    else:
        _print_human(result)
    return 0 if result.ok else 1


if __name__ == "__main__":
    sys.exit(main())
