"""Verify and launch one immutable Prime ACP runtime contract."""

from __future__ import annotations

import os
import platform
import subprocess
import sys
import threading
import time
from collections.abc import Mapping
from dataclasses import dataclass
from importlib.metadata import version
from pathlib import Path
from typing import Protocol

from acp import PROTOCOL_VERSION
from acp.schema import EnvVariable, McpServerStdio

from .acp_storage import RookBinding
from .prime_runtime_artifact import (
    ID_PATTERN,
    MAX_ROOT_SKILL_UTF8_BYTES,
    PRIME_COMMIT_V2,
    RuntimeUnavailable,
    require_direct_path,
    verify_kernel_env_manifest,
    verify_runtime_payload,
)


MAX_WINDOWS_COMMAND_LINE_UTF16_UNITS = 30_000
RUNTIME_SCHEMA_VERSION = 1
SUPPORTED_REASONING = frozenset({"off", "minimal", "low", "medium", "high", "xhigh", "max"})
# Adoption is a separate reviewed change. Never probe an older executable for support.
SUPPORTED_CONFIGURATION_COMMITS: frozenset[str] = frozenset({
    "c2055d6aff5891b918a24accf584a76852676445",
    "dacbeab26b705e7d07b55ae6f8cd3e95ceb5458b",
    "08c2610b4822af1b37350c8f03f3281a19311b59",
})
SUPPORTED_V2_CONFIGURATION_COMMITS: frozenset[str] = frozenset({PRIME_COMMIT_V2})
_SCRUBBED_ENV_KEYS: frozenset[str] = frozenset({
    "PI_OFFLINE",
    "PI_PACKAGE_DIR",
    "PRIME_AGENT_KERNEL_PYTHON",
    "PRIME_AGENT_KERNEL_VENV",
    "PRIME_AGENT_INSTALL_UV",
    "VIRTUAL_ENV",
    "PYTHONHOME",
    "PYTHONPATH",
    "PYTHONDONTWRITEBYTECODE",
    "PYTHONPYCACHEPREFIX",
    "COPILOT_GITHUB_TOKEN",
    "GH_TOKEN",
    "GITHUB_TOKEN",
    "ANTHROPIC_OAUTH_TOKEN",
    "ANTHROPIC_API_KEY",
    "GEMINI_API_KEY",
    "GEMINI_ACCESS_TOKEN",
    "OPENAI_API_KEY",
    "AZURE_OPENAI_API_KEY",
    "PRIME_API_KEY",
    "PRIME_TEAM_ID",
    "DEEPSEEK_API_KEY",
    "GOOGLE_CLOUD_API_KEY",
    "GOOGLE_CLOUD_PROJECT",
    "GCLOUD_PROJECT",
    "GOOGLE_CLOUD_LOCATION",
    "GOOGLE_APPLICATION_CREDENTIALS",
    "GOOGLE_API_KEY",
    "GROQ_API_KEY",
    "CEREBRAS_API_KEY",
    "XAI_API_KEY",
    "OPENROUTER_API_KEY",
    "AI_GATEWAY_API_KEY",
    "ZAI_API_KEY",
    "MISTRAL_API_KEY",
    "MINIMAX_API_KEY",
    "MINIMAX_CN_API_KEY",
    "MOONSHOT_API_KEY",
    "HF_TOKEN",
    "FIREWORKS_API_KEY",
    "OPENCODE_API_KEY",
    "KIMI_API_KEY",
    "CLOUDFLARE_API_KEY",
    "XIAOMI_API_KEY",
    "XIAOMI_TOKEN_PLAN_CN_API_KEY",
    "XIAOMI_TOKEN_PLAN_AMS_API_KEY",
    "XIAOMI_TOKEN_PLAN_SGP_API_KEY",
    "AWS_PROFILE",
    "AWS_ACCESS_KEY_ID",
    "AWS_SECRET_ACCESS_KEY",
    "AWS_SESSION_TOKEN",
    "AWS_BEARER_TOKEN_BEDROCK",
    "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
    "AWS_CONTAINER_CREDENTIALS_FULL_URI",
    "AWS_WEB_IDENTITY_TOKEN_FILE",
    "ROOK_SESSION_NONCE",
})
_SCRUBBED_ENV_PREFIXES: tuple[str, ...] = (
    "UV_",
    "PI_",
    "PRIME_AGENT_",
    "AZURE_",
    "AWS_",
    "GOOGLE_",
    "OPENAI_",
    "ANTHROPIC_",
    "GEMINI_",
    "XIAOMI_",
    "MINIMAX_",
    "CLOUDFLARE_",
    "COPILOT_",
)
class PrimeLaunchError(RuntimeError):
    def __init__(self, code: str) -> None:
        self.code = code
        super().__init__(code)


@dataclass(frozen=True)
class PrimeRuntimeContract:
    schema_version: int
    runtime_id: str
    platform: str
    architecture: str
    upstream_commit: str
    compatibility_patch_commit: str | None
    manifest_sha256: str
    acp_protocol_version: int
    python_acp_sdk_version: str
    executable_path: Path
    goal_skill_path: Path
    rook_skill_path: Path
    rook_skill_manifest_sha256: str
    rook_skill_system_prompt: str
    uv_version: str | None
    uv_executable_path: Path | None
    prime_agent_runtime_path: Path
    prime_agent_runtime_manifest_sha256: str
    claim_key_version: int
    kernel_env_id: str | None = None
    kernel_lock_sha256: str | None = None
    kernel_python_version: str | None = None
    kernel_python_path: Path | None = None
    grasshopper_skill_path: Path | None = None
    grasshopper_skill_system_prompt: str | None = None


def supports_configuration(contract: PrimeRuntimeContract) -> bool:
    if contract.schema_version == 2:
        return contract.compatibility_patch_commit in SUPPORTED_V2_CONFIGURATION_COMMITS
    return contract.compatibility_patch_commit in SUPPORTED_CONFIGURATION_COMMITS


class RuntimeCatalog(Protocol):
    def latest(self) -> PrimeRuntimeContract: ...

    def get(self, runtime_id: str) -> PrimeRuntimeContract: ...


_KERNEL_PROBE_LOCK = threading.Lock()
_KERNEL_PROBE_CACHE: dict[tuple[str, Path, int, int], tuple[bool, float]] = {}
_KERNEL_PROBE_INFLIGHT: dict[tuple[str, Path, int, int], threading.Event] = {}


def verify_kernel_python(
    kernel_python_path: Path,
    expected_version: str,
    *,
    timeout: float = 5.0,
) -> None:
    """Run a bounded isolated interpreter check verifying CPython version and `rlm.repl` importability."""
    clean_env = {"PYTHONDONTWRITEBYTECODE": "1"}
    for key in ("SYSTEMROOT", "WINDIR", "TEMP", "TMP"):
        value = os.environ.get(key)
        if value:
            clean_env[key] = value
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
    try:
        completed = subprocess.run(
            [
                str(kernel_python_path),
                "-I",
                "-B",
                "-c",
                "import sys, rlm.repl; print(f'{sys.version_info[0]}.{sys.version_info[1]}.{sys.version_info[2]}')",
            ],
            capture_output=True,
            text=True,
            timeout=timeout,
            env=clean_env,
            creationflags=flags,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        raise RuntimeUnavailable("kernel python verification failed") from exc
    if completed.returncode != 0 or completed.stdout.strip() != expected_version:
        raise RuntimeUnavailable("kernel python verification failed")


def verify_kernel_python_cached(
    kernel_env_id: str,
    kernel_python_path: Path,
    expected_version: str,
    *,
    failure_ttl_seconds: float = 30.0,
) -> None:
    """Verify kernel python once per identity/stat, sharing concurrent probes and caching results."""
    resolved = kernel_python_path.resolve()
    try:
        st = resolved.stat()
    except OSError as exc:
        raise RuntimeUnavailable("kernel python cannot be statted") from exc
    cache_key = (kernel_env_id, resolved, st.st_mtime_ns, st.st_size)
    while True:
        inflight_wait: threading.Event | None = None
        own_event: threading.Event | None = None
        now = time.monotonic()
        with _KERNEL_PROBE_LOCK:
            cached = _KERNEL_PROBE_CACHE.get(cache_key)
            if cached is not None:
                passed, expires_at = cached
                if passed:
                    return
                if now < expires_at:
                    raise RuntimeUnavailable("kernel python verification failed")
            existing = _KERNEL_PROBE_INFLIGHT.get(cache_key)
            if existing is not None:
                inflight_wait = existing
            else:
                own_event = threading.Event()
                _KERNEL_PROBE_INFLIGHT[cache_key] = own_event
        if inflight_wait is not None:
            inflight_wait.wait()
            continue
        assert own_event is not None
        try:
            verify_kernel_python(resolved, expected_version)
        except RuntimeUnavailable:
            with _KERNEL_PROBE_LOCK:
                _KERNEL_PROBE_CACHE[cache_key] = (False, time.monotonic() + failure_ttl_seconds)
            raise
        except BaseException:
            raise
        else:
            with _KERNEL_PROBE_LOCK:
                _KERNEL_PROBE_CACHE[cache_key] = (True, 0.0)
            return
        finally:
            with _KERNEL_PROBE_LOCK:
                if _KERNEL_PROBE_INFLIGHT.get(cache_key) is own_event:
                    _KERNEL_PROBE_INFLIGHT.pop(cache_key, None)
                own_event.set()


def load_and_verify_runtime(install_root: Path, runtime_id: str) -> PrimeRuntimeContract:
    if type(runtime_id) is not str or not ID_PATTERN.fullmatch(runtime_id):
        raise RuntimeUnavailable("runtime_id is invalid")
    verified = verify_runtime_payload(install_root / "runtimes" / runtime_id, runtime_id)
    root, manifest = verified.root, verified.manifest
    if manifest["platform"] != platform.system().lower() or manifest["architecture"] != platform.machine().lower():
        raise RuntimeUnavailable("runtime platform or architecture differs from this host")
    if manifest["acpProtocolVersion"] != PROTOCOL_VERSION or manifest["pythonAcpSdkVersion"] != version("agent-client-protocol"):
        raise RuntimeUnavailable("ACP compatibility differs from the installed client")
    schema_version = manifest["schemaVersion"]
    if schema_version == 1:
        return PrimeRuntimeContract(
            schema_version=schema_version, runtime_id=runtime_id,
            platform=manifest["platform"], architecture=manifest["architecture"],
            upstream_commit=manifest["upstreamCommit"], compatibility_patch_commit=manifest["compatibilityPatchCommit"],
            manifest_sha256=runtime_id, acp_protocol_version=manifest["acpProtocolVersion"],
            python_acp_sdk_version=manifest["pythonAcpSdkVersion"],
            executable_path=root / "pi.exe", goal_skill_path=root / "skills/goal",
            rook_skill_path=root / "skills/rook-full", rook_skill_manifest_sha256=manifest["rookSkillManifestSha256"],
            rook_skill_system_prompt=verified.rook_skill_system_prompt, uv_version=manifest["uv"]["version"],
            uv_executable_path=root / manifest["uv"]["executable"],
            prime_agent_runtime_path=root / manifest["pythonRuntime"]["root"],
            prime_agent_runtime_manifest_sha256=manifest["pythonRuntime"]["manifestSha256"],
            claim_key_version=manifest["claimKeyVersion"],
        )
    if schema_version == 2:
        kernel_env = manifest["kernelEnv"]
        kernel_env_id = kernel_env["kernelEnvId"]
        kernel_lock_sha256 = kernel_env["kernelLockSha256"]
        kernel_root = install_root / "kernel-venvs" / kernel_env_id
        verify_kernel_env_manifest(kernel_root, kernel_env_id, kernel_lock_sha256)
        kernel_python = require_direct_path(kernel_root / "Scripts/python.exe")
        return PrimeRuntimeContract(
            schema_version=schema_version, runtime_id=runtime_id,
            platform=manifest["platform"], architecture=manifest["architecture"],
            upstream_commit=manifest["upstreamCommit"], compatibility_patch_commit=manifest["compatibilityPatchCommit"],
            manifest_sha256=runtime_id, acp_protocol_version=manifest["acpProtocolVersion"],
            python_acp_sdk_version=manifest["pythonAcpSdkVersion"],
            executable_path=root / "prime-agent.exe", goal_skill_path=root / "skills/goal",
            rook_skill_path=root / "skills/rook-full", rook_skill_manifest_sha256=manifest["rookSkillManifestSha256"],
            rook_skill_system_prompt=verified.rook_skill_system_prompt, uv_version=None,
            uv_executable_path=None,
            prime_agent_runtime_path=root / manifest["pythonRuntime"]["root"],
            prime_agent_runtime_manifest_sha256=manifest["pythonRuntime"]["manifestSha256"],
            claim_key_version=manifest["claimKeyVersion"],
            kernel_env_id=kernel_env_id,
            kernel_lock_sha256=kernel_lock_sha256,
            kernel_python_version=kernel_env["kernelPythonVersion"],
            kernel_python_path=kernel_python,
            grasshopper_skill_path=(
                root / "skills/gh" if verified.grasshopper_skill_system_prompt is not None else None
            ),
            grasshopper_skill_system_prompt=verified.grasshopper_skill_system_prompt,
        )
    raise RuntimeUnavailable("runtime field schemaVersion is unsupported")


def validate_windows_launch_argv(argv: tuple[str, ...]) -> None:
    if not argv or not argv[0] or any(type(value) is not str or "\0" in value for value in argv):
        raise PrimeLaunchError("invalid_launch_argument")
    try:
        rendered = subprocess.list2cmdline(argv)
        units = len(rendered.encode("utf-16-le")) // 2 + 1
    except (TypeError, UnicodeEncodeError) as exc:
        raise PrimeLaunchError("invalid_launch_argument") from exc
    if units > MAX_WINDOWS_COMMAND_LINE_UTF16_UNITS:
        raise PrimeLaunchError("runtime_command_line_too_long")


def build_prime_argv(
    contract: PrimeRuntimeContract,
    session_path: Path,
    requested_model: str | None,
    requested_reasoning: str | None,
    reopen: bool,
    *,
    working_directory: Path | None = None,
    daemon_socket: str | None = None,
) -> tuple[str, ...]:
    if not session_path.is_absolute():
        session_path = session_path.resolve()
    if reopen and (requested_model is not None or requested_reasoning is not None):
        raise PrimeLaunchError("reopen_override_refused")
    if reopen and working_directory is None:
        raise PrimeLaunchError("working_directory_required")
    if requested_model is not None and (
        "/" not in requested_model or any(not part.strip() for part in requested_model.split("/", 1))
    ):
        raise PrimeLaunchError("invalid_model")
    if requested_reasoning is not None and requested_reasoning not in SUPPORTED_REASONING:
        raise PrimeLaunchError("invalid_reasoning")

    if contract.schema_version == 2:
        if not daemon_socket or not isinstance(daemon_socket, str):
            raise PrimeLaunchError("daemon_socket_required")
        skills = ["--skill", str(contract.goal_skill_path), "--skill", str(contract.rook_skill_path)]
        system_prompt = contract.rook_skill_system_prompt
        if contract.grasshopper_skill_path is not None:
            skills += ["--skill", str(contract.grasshopper_skill_path)]
            system_prompt += "\n" + contract.grasshopper_skill_system_prompt
        values = [
            str(contract.executable_path),
            "--mode",
            "acp",
            "--daemon-socket",
            daemon_socket,
            "--no-spawn-daemon",
            "--client-owned",
            "--no-skills",
            "--no-prompt-templates",
            "--no-context-files",
            *skills,
            "--append-system-prompt",
            system_prompt,
            "--resume",
            str(session_path),
        ]
    else:
        values = [
            str(contract.executable_path),
            "--mode",
            "acp",
            "--no-daemon",
            "--no-approve",
            "--no-skills",
            "--no-extensions",
            "--no-context-files",
            "--no-prompt-templates",
            "--tools",
            "ipython",
            "--skill",
            str(contract.goal_skill_path),
            "--skill",
            str(contract.rook_skill_path),
            "--append-system-prompt",
            contract.rook_skill_system_prompt,
            "--resume",
            str(session_path),
        ]
    if supports_configuration(contract):
        values.extend(("--configuration-policy", "rookchat"))
    if requested_model is not None:
        values.extend(("--model", requested_model))
    if requested_reasoning is not None:
        values.extend(("--thinking", requested_reasoning))
    if reopen:
        # Without it a resumed session keeps the folder stored in its session file.
        values.extend(("--cwd", str(working_directory)))
    argv = tuple(values)
    if "--api-key" in argv or "--provider" in argv:
        raise PrimeLaunchError("forbidden_launch_argument")
    validate_windows_launch_argv(argv)
    return argv


def _validate_environment_entries(base_environment: Mapping[str, str]) -> None:
    for key, value in base_environment.items():
        if (
            type(key) is not str
            or not key
            or "=" in key
            or "\0" in key
            or type(value) is not str
            or "\0" in value
        ):
            raise PrimeLaunchError("invalid_child_environment")
        try:
            key.encode("utf-16-le")
            value.encode("utf-16-le")
        except UnicodeEncodeError as exc:
            raise PrimeLaunchError("invalid_child_environment") from exc


def build_prime_child_env(
    base_environment: Mapping[str, str],
    contract: PrimeRuntimeContract,
) -> dict[str, str]:
    _validate_environment_entries(base_environment)
    blocked = {"PI_OFFLINE", "PI_PACKAGE_DIR", "PRIME_AGENT_KERNEL_PYTHON", "PRIME_AGENT_KERNEL_VENV",
               "PRIME_AGENT_INSTALL_UV", "VIRTUAL_ENV", "PYTHONHOME", "PYTHONPATH",
               "PYTHONDONTWRITEBYTECODE", "PYTHONPYCACHEPREFIX", "ROOK_SESSION_NONCE"}
    environment = {key: value for key, value in base_environment.items()
                   if key.upper() not in blocked and not key.upper().startswith("UV_")}
    data_values = [value for key, value in environment.items() if key.upper() == "ROOK_DATA_DIR"]
    if len(data_values) != 1 or not Path(data_values[0]).is_absolute():
        raise PrimeLaunchError("invalid_child_environment")
    data = Path(data_values[0]) / "rookchat/acp/v1/prime-uv"
    path_values = [value for key, value in environment.items() if key.upper() == "PATH"]
    if len(path_values) > 1:
        raise PrimeLaunchError("invalid_child_environment")
    if contract.uv_executable_path is None:
        raise PrimeLaunchError("invalid_child_environment")
    environment = {key: value for key, value in environment.items() if key.upper() != "PATH"}
    environment.update({
        "PATH": str(contract.uv_executable_path.parent) + (os.pathsep + path_values[0] if path_values and path_values[0] else ""),
        "UV_CACHE_DIR": str(data / "cache"),
        "UV_PYTHON_INSTALL_DIR": str(data / "python"),
        "UV_PYTHON_PREFERENCE": "only-managed", "UV_PYTHON_NO_REGISTRY": "1",
        "UV_PYTHON_INSTALL_REGISTRY": "0", "UV_NO_CONFIG": "1",
        "PYTHONDONTWRITEBYTECODE": "1",
    })
    return environment


def build_prime_v2_env(
    base_environment: Mapping[str, str],
    contract: PrimeRuntimeContract,
    *,
    data_root: Path,
    daemon_state_dir: Path,
    daemon_cache_dir: Path,
    daemon_socket: str | None = None,
) -> dict[str, str]:
    _validate_environment_entries(base_environment)
    if (
        contract.schema_version != 2
        or not data_root.is_absolute()
        or not daemon_state_dir.is_absolute()
        or not daemon_cache_dir.is_absolute()
        or contract.kernel_python_path is None
    ):
        raise PrimeLaunchError("invalid_child_environment")
    environment = {
        key: value
        for key, value in base_environment.items()
        if key.upper() not in _SCRUBBED_ENV_KEYS
        and not any(key.upper().startswith(prefix) for prefix in _SCRUBBED_ENV_PREFIXES)
        and key.upper() != "ROOK_DATA_DIR"
    }
    environment.update({
        "ROOK_DATA_DIR": str(data_root),
        "PRIME_AGENT_CODING_AGENT_DIR": str(data_root / "prime-config"),
        "PRIME_AGENT_DAEMON_STATE_DIR": str(daemon_state_dir),
        "PRIME_AGENT_CACHE_DIR": str(daemon_cache_dir),
        "PRIME_AGENT_AUTH_LOCK_DIR": str(data_root / "rookchat/acp/v1/prime-auth-locks"),
        "PRIME_AGENT_SESSION_LEASES_DIR": str(data_root / "rookchat/acp/v1/prime-session-leases"),
        "PRIME_AGENT_SESSION_ARTIFACTS_DIR": str(data_root / "rookchat/acp/v1/prime-session-artifacts"),
        "PRIME_AGENT_NO_PROJECT_SETTINGS": "1",
        "PRIME_AGENT_EXPLICIT_RESOURCES_ONLY": "1",
        "PRIME_AGENT_CONFIGURATION_POLICY": "rookchat",
        "PRIME_AGENT_ACP_CLIENT_OWNED": "1",
        "PRIME_AGENT_TELEMETRY": "0",
        "DO_NOT_TRACK": "1",
        "PYTHONDONTWRITEBYTECODE": "1",
        "PRIME_AGENT_KERNEL_PYTHON": str(contract.kernel_python_path),
    })
    if daemon_socket is not None:
        environment["PRIME_AGENT_DAEMON_SOCKET"] = daemon_socket
    return environment


def build_configuration_argv(contract: PrimeRuntimeContract) -> tuple[str, ...]:
    if not supports_configuration(contract):
        raise PrimeLaunchError("configuration_unavailable")
    argv = (str(contract.executable_path), "configuration", "--stdio", "--configuration-policy", "rookchat")
    validate_windows_launch_argv(argv)
    return argv


def build_configuration_env(base_environment: Mapping[str, str], contract: PrimeRuntimeContract, data_root: Path) -> dict[str, str]:
    if not data_root.is_absolute():
        raise PrimeLaunchError("invalid_child_environment")
    if contract.schema_version == 2:
        return build_prime_v2_env(
            base_environment,
            contract,
            data_root=data_root,
            daemon_state_dir=data_root / "rookchat/acp/v1/config-runtime/state",
            daemon_cache_dir=data_root / "rookchat/acp/v1/config-runtime/cache",
        )
    environment = {key: value for key, value in base_environment.items()
                   if key.upper() not in {"ROOK_DATA_DIR", "PRIME_AGENT_CODING_AGENT_DIR"}}
    environment["ROOK_DATA_DIR"] = str(data_root)
    environment = build_prime_child_env(environment, contract)
    environment["PRIME_AGENT_CODING_AGENT_DIR"] = str(data_root / "prime-config")
    return environment


def build_rook_mcp_server(binding: RookBinding) -> McpServerStdio:
    environment = {"PYTHONNOUSERSITE": "1"}
    environment.update(
        {
            "ROOK_MCP_TARGET_MODE": "panel_locked",
            "ROOK_MCP_TARGET_PROCESS_ID": str(binding.route_process_id),
            "ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER": str(binding.rhino_document_serial),
            "ROOK_MCP_TOOL_PROFILE": binding.profile,
            "ROOK_MCP_TARGET_HOST_GENERATION_ID": binding.host_generation_id,
        }
    )
    return McpServerStdio(
        name="rook",
        command=str(Path(sys.executable).resolve()),
        args=["-m", "rook"],
        env=[EnvVariable(name=key, value=value) for key, value in sorted(environment.items())],
    )
