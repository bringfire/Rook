"""Milestone 4 live acceptance suite for Prime v0.10.8 Rust backend & offline v2 kernel."""

from __future__ import annotations

import asyncio
import contextlib
import hashlib
import importlib.metadata
import importlib.util
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import uuid
from collections.abc import Callable
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any

import pytest
from aiohttp import web
from aiohttp.test_utils import TestClient, TestServer

from rook.agent.chat import (
    prime_runtime,
    prime_runtime_artifact as artifact,
    server as chat_server,
)
from rook.agent.chat.acp_conversation import (
    REBOUND_DOCUMENT_NOTICE,
    AcpConversationManager,
    CreateConversationRequest,
    DirectAcpProcessFactory,
    PromptInput,
    ReopenConversationRequest,
)
from rook.agent.chat.acp_presentation import PresentationCache, ProjectedEvent
from rook.agent.chat.acp_storage import AssociationStore, RookBinding, SessionRecoveryRequired
from rook.agent.chat.configuration_http import ConfigurationHttp
from rook.agent.chat.configuration_storage import admit_configuration_storage, repair_configuration_storage
from rook.agent.chat.prime_daemon import PrimeDaemonManager
from rook.agent.chat.service_main import InstalledRuntimeCatalog
from rook.agent.chat.win32_job_launcher import close_handle, wait_process_pid_gone
from rook.runtime_paths import AcpDataPaths
from .test_prime_runtime_artifact import materialize as materialize_v1


pytestmark = [
    pytest.mark.skipif(os.name != "nt", reason="Windows-only RookChat v2 runtime acceptance suite"),
    pytest.mark.filterwarnings("ignore::pytest.PytestUnraisableExceptionWarning"),
]

REPO_ROOT = Path(__file__).resolve().parents[2]
STAGED_V2_META = REPO_ROOT / "installer/runtime/prime/staging/v0.10.8-kernel-metadata.json"
STAGED_V2_RUNTIMES = REPO_ROOT / "installer/runtime/prime/staging/rook-acp-v2-6ddc30e2/runtimes"
STAGED_V2_KERNEL_WHEELHOUSE = REPO_ROOT / "installer/runtime/prime/staging/v0.10.8-kernel-wheelhouse"
STAGED_V2_KERNEL_LOCK = REPO_ROOT / "installer/python-runtime/requirements-prime-kernel-lock.txt"
INSTALLER_SCRIPT = REPO_ROOT / "installer/RookSetup.iss"


@dataclass(frozen=True)
class ProvisionedV2Runtime:
    rook_root: Path
    install_dir: Path
    prime_root: Path
    runtime_id: str
    kernel_env_id: str
    kernel_lock_sha256: str
    kernel_python: Path
    historical_v1_runtime_dir: Path | None = None


class CollectingPresentationSink:
    def __init__(self) -> None:
        self.events: list[ProjectedEvent] = []

    async def write(self, event: ProjectedEvent) -> None:
        self.events.append(event)

    async def drain(self, deadline_seconds: float) -> bool:
        del deadline_seconds
        return True

    def assistant_text(self) -> str:
        return "".join(
            event.text or ""
            for event in self.events
            if event.kind == "agent_message_chunk"
        )


class MockOpenAiProvider:
    """Local OpenAI-compatible SSE server recording inbound chat/completions calls."""

    def __init__(
        self,
        responder: Callable[[int, dict[str, Any], dict[str, str]], dict[str, Any]],
    ) -> None:
        self._responder = responder
        self._lock = asyncio.Lock()
        self.requests: list[dict[str, Any]] = []
        self._runner: web.AppRunner | None = None
        self.port: int = 0

    @property
    def base_url(self) -> str:
        return f"http://127.0.0.1:{self.port}/v1"

    def models_json_dict(self) -> dict[str, Any]:
        model_entry = {
            "id": "mock-v2",
            "name": "Mock V2",
            "reasoning": False,
            "input": ["text"],
            "contextWindow": 32768,
            "maxTokens": 4096,
        }
        return {
            "providers": {
                "local-gw": {
                    "baseUrl": self.base_url,
                    "api": "openai-completions",
                    "apiKey": "local-test-nonsecret",
                    "authHeader": False,
                    "models": [model_entry],
                },
                "openai": {
                    "baseUrl": self.base_url,
                    "api": "openai-completions",
                    "models": [dict(model_entry)],
                },
            }
        }

    async def start(self) -> None:
        app = web.Application()
        app.router.add_post("/v1/chat/completions", self._handle_completions)
        self._runner = web.AppRunner(app)
        await self._runner.setup()
        site = web.TCPSite(self._runner, "127.0.0.1", 0)
        await site.start()
        sockets = site._server.sockets  # type: ignore[union-attr]
        self.port = int(sockets[0].getsockname()[1])

    async def stop(self) -> None:
        if self._runner is not None:
            await self._runner.cleanup()
            self._runner = None

    async def _handle_completions(self, request: web.Request) -> web.StreamResponse:
        body = await request.json()
        headers = {k.lower(): v for k, v in request.headers.items()}
        async with self._lock:
            index = len(self.requests)
            self.requests.append({"headers": headers, "body": body})
        action = self._responder(index, body, headers)
        if action["type"] == "refuse":
            return web.json_response({"error": {"message": action["message"]}}, status=400)
        if action["type"] == "hold":
            response = web.StreamResponse(
                status=200,
                headers={
                    "Content-Type": "text/event-stream",
                    "Cache-Control": "no-cache",
                },
            )
            await response.prepare(request)
            with contextlib.suppress(ConnectionResetError, asyncio.CancelledError):
                await response.write(b": holding\n\n")
                action["started"].set()
                await action["release"].wait()
            return response
        chunks = _sse_chunks_for_action(action)
        response = web.StreamResponse(
            status=200,
            headers={
                "Content-Type": "text/event-stream",
                "Cache-Control": "no-cache",
            },
        )
        await response.prepare(request)
        for chunk in chunks:
            await response.write(chunk.encode("utf-8"))
        await response.write_eof()
        return response


def _sse_chunks_for_action(action: dict[str, Any]) -> list[str]:
    kind = action["type"]
    if kind == "tool_call":
        args_json = json.dumps(action["arguments"])
        first = {
            "id": f"chatcmpl-{action['id']}",
            "object": "chat.completion.chunk",
            "created": 1,
            "model": "mock-v2",
            "choices": [
                {
                    "index": 0,
                    "delta": {
                        "role": "assistant",
                        "tool_calls": [
                            {
                                "index": 0,
                                "id": action["id"],
                                "type": "function",
                                "function": {
                                    "name": action["name"],
                                    "arguments": args_json,
                                },
                            }
                        ],
                    },
                    "finish_reason": None,
                }
            ],
        }
        end = {
            "id": f"chatcmpl-{action['id']}",
            "object": "chat.completion.chunk",
            "created": 1,
            "model": "mock-v2",
            "choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}],
            "usage": {"prompt_tokens": 12, "completion_tokens": 8, "total_tokens": 20},
        }
    elif kind == "text":
        first = {
            "id": "chatcmpl-text",
            "object": "chat.completion.chunk",
            "created": 1,
            "model": "mock-v2",
            "choices": [
                {
                    "index": 0,
                    "delta": {"role": "assistant", "content": action["content"]},
                    "finish_reason": None,
                }
            ],
        }
        end = {
            "id": "chatcmpl-text",
            "object": "chat.completion.chunk",
            "created": 1,
            "model": "mock-v2",
            "choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}],
            "usage": {"prompt_tokens": 12, "completion_tokens": 6, "total_tokens": 18},
        }
    elif kind == "reasoning_cut_off":
        base = {"id": "chatcmpl-cut", "object": "chat.completion.chunk", "created": 1, "model": "mock-v2"}
        first = {
            **base,
            "choices": [{"index": 0, "delta": {"role": "assistant", "reasoning": action["content"]}, "finish_reason": None}],
        }
        end = {
            **base,
            "choices": [{"index": 0, "delta": {}, "finish_reason": "length"}],
            "usage": {"prompt_tokens": 12, "completion_tokens": 4096, "total_tokens": 4108},
        }
    else:
        raise ValueError(f"Unsupported mock action type: {kind!r}")
    return [
        f"data: {json.dumps(first)}\n\n",
        f"data: {json.dumps(end)}\n\n",
        "data: [DONE]\n\n",
    ]


def _load_post_install():
    installer_dir = str(REPO_ROOT / "installer")
    added = False
    if installer_dir not in sys.path:
        sys.path.insert(0, installer_dir)
        added = True
    try:
        spec = importlib.util.spec_from_file_location("m4_post_install", REPO_ROOT / "installer/post_install.py")
        assert spec is not None and spec.loader is not None
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module
    finally:
        if added and installer_dir in sys.path:
            sys.path.remove(installer_dir)


def _create_directory_junction(link_path: Path, target_path: Path) -> None:
    if link_path.exists():
        raise AssertionError(f"Junction path already exists: {link_path}")
    completed = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(link_path), str(target_path)],
        capture_output=True,
        text=True,
        check=False,
    )
    if completed.returncode != 0:
        raise RuntimeError(f"mklink /J failed: {completed.stdout} {completed.stderr}")


def _remove_directory_junction(link_path: Path) -> None:
    if link_path.exists():
        # Never call shutil.rmtree on an NTFS junction; os.rmdir removes only the reparse point.
        os.rmdir(link_path)


def _acp_paths_for(data_dir: Path) -> AcpDataPaths:
    root = data_dir.resolve(strict=False) / "rookchat" / "acp" / "v1"
    paths = AcpDataPaths(
        root=root,
        conversations_root=root / "conversations",
        sessions_root=root / "sessions",
        presentation_root=root / "presentation",
        claims_root=root / "claims",
        workspaces_root=root / "workspaces",
    )
    paths.create_roots()
    return paths


def _isolated_base_env(
    isolation_root: Path,
    install_dir: Path,
    data_dir: Path,
) -> dict[str, str]:
    user_profile = isolation_root / "profile"
    appdata = isolation_root / "appdata_roaming"
    local_appdata = isolation_root / "appdata_local"
    temp_dir = isolation_root / "temp"
    for directory in (user_profile, appdata, local_appdata, temp_dir):
        directory.mkdir(parents=True, exist_ok=True)
    env: dict[str, str] = {}
    for key in ("SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "PATH", "OS", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE"):
        value = os.environ.get(key)
        if value is not None:
            env[key] = value
    env.update(
        {
            "USERPROFILE": str(user_profile),
            "HOME": str(user_profile),
            "APPDATA": str(appdata),
            "LOCALAPPDATA": str(local_appdata),
            "TEMP": str(temp_dir),
            "TMP": str(temp_dir),
            "ROOK_INSTALL_ROOT": str(install_dir),
            "ROOK_DATA_DIR": str(data_dir),
            "ROOK_MODE": "release",
        }
    )
    return env


def _build_stack(
    prime_root: Path,
    data_dir: Path,
    base_env: dict[str, str],
    *,
    rhino_pid: int,
    service_instance_id: str,
) -> tuple[PrimeDaemonManager, AcpConversationManager, InstalledRuntimeCatalog]:
    catalog = InstalledRuntimeCatalog(prime_root)
    daemon_manager = PrimeDaemonManager(
        data_root=data_dir,
        base_environment=base_env,
        service_instance_id=service_instance_id,
        rhino_pid=rhino_pid,
    )
    paths = _acp_paths_for(data_dir)
    factory = DirectAcpProcessFactory(base_env, daemon_manager=daemon_manager)
    manager = AcpConversationManager(
        AssociationStore(paths),
        catalog,
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=daemon_manager,
    )
    return daemon_manager, manager, catalog


def _binding(profile: str = "full", route_pid: int | None = None) -> RookBinding:
    return RookBinding(
        profile=profile,  # type: ignore[arg-type]
        host_generation_id=str(uuid.uuid4()),
        rhino_document_serial=1,
        route_process_id=route_pid or os.getpid(),
    )


def _reopen(binding: RookBinding) -> ReopenConversationRequest:
    return ReopenConversationRequest(
        host_generation_id=binding.host_generation_id,
        rhino_document_serial=binding.rhino_document_serial,
        route_process_id=binding.route_process_id,
        saved_document_directory=None,
    )


def _write_local_gw_config(data_dir: Path, provider: MockOpenAiProvider, *, set_default: bool = True) -> Path:
    data_dir.mkdir(parents=True, exist_ok=True)
    prime_config = data_dir / "prime-config"
    if not prime_config.exists():
        admit_configuration_storage(prime_config)
    (prime_config / "models.json").write_text(
        json.dumps(provider.models_json_dict(), indent=2),
        encoding="utf-8",
    )
    (prime_config / "auth.json").write_text(
        json.dumps({"openai": {"type": "api_key", "key": "test-local-key"}}),
        encoding="utf-8",
    )
    if set_default:
        (prime_config / "settings.json").write_text(
            json.dumps(
                {
                    "defaultProvider": "local-gw",
                    "defaultModel": "mock-v2",
                    "defaultThinkingLevel": "off",
                },
                indent=2,
            ),
            encoding="utf-8",
        )
    repair = repair_configuration_storage(prime_config)
    assert repair["admission"] == "passed", f"prime-config protection failed: {repair}"
    return prime_config


async def _run_turn_with_timeout(
    manager: AcpConversationManager,
    conversation_id: str,
    text: str,
    *,
    timeout: float = 45.0,
):
    sink = CollectingPresentationSink()
    supervisor = await manager.start_prompt(
        conversation_id,
        PromptInput(text=text, images=()),
        sink,
    )
    result = await asyncio.wait_for(supervisor.result_task, timeout=timeout)
    return result, sink


def _messages_text(messages: list[dict[str, Any]]) -> str:
    parts: list[str] = []
    for msg in messages:
        content = msg.get("content")
        if isinstance(content, str):
            parts.append(content)
        elif isinstance(content, list):
            for block in content:
                if isinstance(block, dict):
                    for key in ("text", "content", "thinking"):
                        if isinstance(block.get(key), str):
                            parts.append(block[key])
    return "\n".join(parts)


async def _read_ndjson(response) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    while True:
        line = await asyncio.wait_for(response.content.readline(), timeout=20.0)
        if not line:
            return rows
        rows.append(json.loads(line))


@pytest.fixture(scope="module")
def provisioned_v2_runtime(tmp_path_factory: pytest.TempPathFactory):
    candidates: list[Path] = []
    if env_root := os.environ.get("ROOK_ACCEPTANCE_RUNTIME_ROOT"):
        candidates.append(Path(env_root))
    if local_appdata := os.environ.get("LOCALAPPDATA"):
        candidates.append(Path(local_appdata) / "Rook")
    candidates.append(REPO_ROOT / "installer/runtime")

    local_python_root: Path | None = None
    local_app: Path | None = None
    for candidate in candidates:
        cand_python_root = candidate / "python"
        cand_python = cand_python_root / "cpython-3.11.9/python.exe"
        if not cand_python.is_file():
            continue
        # Support both installed layout (`<root>/app/...`) and staged wheelhouse builder layout (`<root>/...`).
        for app_dir in (candidate / "app", candidate):
            req = [
                app_dir / "requirements-bootstrap-lock.txt",
                app_dir / "requirements-installer-tools-lock.txt",
                app_dir / "python-runtime-manifest.json",
            ]
            if all(path.is_file() for path in req) and (app_dir / "python-wheelhouse").is_dir():
                local_python_root = cand_python_root
                local_app = app_dir
                break
        if local_app is not None:
            break

    if local_python_root is None or local_app is None:
        msg = "Bundled CPython 3.11.9 runtime / wheelhouse is not present in ROOK_ACCEPTANCE_RUNTIME_ROOT, LOCALAPPDATA/Rook, or installer/runtime"
        if os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
            pytest.fail(msg)
        pytest.skip(msg)

    local_wheelhouse = local_app / "python-wheelhouse"
    historical_v1_dir: Path | None = None
    candidate_prime = local_app / "prime"
    if (candidate_prime / "runtimes").is_dir():
        for runtime_dir in sorted((candidate_prime / "runtimes").iterdir()):
            if not runtime_dir.is_dir():
                continue
            try:
                if prime_runtime.load_and_verify_runtime(candidate_prime, runtime_dir.name).schema_version == 1:
                    historical_v1_dir = runtime_dir
                    break
            except Exception:
                continue

    if not STAGED_V2_META.is_file() or not STAGED_V2_RUNTIMES.is_dir() or not STAGED_V2_KERNEL_WHEELHOUSE.is_dir():
        msg = "Staged v0.10.8 runtime/wheelhouse assets missing from repo"
        if os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
            pytest.fail(msg)
        pytest.skip(msg)

    meta = json.loads(STAGED_V2_META.read_text(encoding="utf-8-sig"))
    runtime_dirs = [p for p in STAGED_V2_RUNTIMES.iterdir() if p.is_dir()]
    assert len(runtime_dirs) == 1
    source_runtime_dir = runtime_dirs[0]

    fake_rook_root = tmp_path_factory.mktemp("m4_v2_rook")
    install_dir = fake_rook_root / "app"
    (fake_rook_root / "data").mkdir(parents=True, exist_ok=True)
    (fake_rook_root / "logs").mkdir(parents=True, exist_ok=True)
    install_dir.mkdir(parents=True, exist_ok=True)

    python_junction = fake_rook_root / "python"
    _create_directory_junction(python_junction, local_python_root)
    try:
        # Copy only bootstrap / installer tool wheels & locks so kernel provisioning proves offline install.
        target_python_wh = install_dir / "python-wheelhouse"
        target_python_wh.mkdir(parents=True, exist_ok=True)
        for pattern in ("pip-*.whl", "setuptools-*.whl", "uv-*.whl"):
            for wheel in local_wheelhouse.glob(pattern):
                shutil.copy2(wheel, target_python_wh / wheel.name)
        for name in (
            "requirements-bootstrap-lock.txt",
            "requirements-installer-tools-lock.txt",
            "python-runtime-manifest.json",
        ):
            shutil.copy2(local_app / name, install_dir / name)

        shutil.copy2(STAGED_V2_KERNEL_LOCK, install_dir / "requirements-prime-kernel-lock.txt")
        shutil.copytree(STAGED_V2_KERNEL_WHEELHOUSE, install_dir / "kernel-wheelhouse")

        prime_root = install_dir / "prime"
        incoming = prime_root / ".incoming" / "m4"
        incoming.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(source_runtime_dir, incoming)
        promoted_runtime_id = artifact.promote_incoming_runtime(incoming, prime_root)
        assert promoted_runtime_id == source_runtime_dir.name

        post_install = _load_post_install()
        venv_python = post_install.install_prime_kernel_env(
            install_dir,
            fake_rook_root,
            kernel_env_id=meta["kernelEnvId"],
            expected_lock_sha256=meta["kernelLockSha256"],
        )
        assert venv_python is not None and venv_python.is_file()

        verified_kernel = artifact.verify_kernel_env_manifest(
            install_dir / "prime" / "kernel-venvs" / meta["kernelEnvId"],
            meta["kernelEnvId"],
            meta["kernelLockSha256"],
        )
        assert verified_kernel["kernelPythonVersion"] == "3.11.9"

        catalog = InstalledRuntimeCatalog(prime_root)
        contract = catalog.latest()
        assert contract.schema_version == 2
        assert contract.kernel_python_path == venv_python

        yield ProvisionedV2Runtime(
            rook_root=fake_rook_root,
            install_dir=install_dir,
            prime_root=prime_root,
            runtime_id=promoted_runtime_id,
            kernel_env_id=meta["kernelEnvId"],
            kernel_lock_sha256=meta["kernelLockSha256"],
            kernel_python=venv_python,
            historical_v1_runtime_dir=historical_v1_dir,
        )
    finally:
        _remove_directory_junction(python_junction)


@pytest.mark.asyncio
async def test_m4_offline_clean_profile_kernel_goal_mcp_and_zero_drift(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    assert importlib.metadata.version("mcp").startswith("1.")
    data_dir = tmp_path / "data"
    isolation = tmp_path / "isolated"
    base_env = _isolated_base_env(isolation, provisioned_v2_runtime.install_dir, data_dir)

    probe_code = (
        "import importlib.metadata, json, os, sys\n"
        "import rlm.repl\n"
        "goal_state = await goal.get()\n"
        "search_raw = await mcp.call_tool('rook', 'rook_tools_search', {'query': 'scene', 'limit': 5})\n"
        "read_raw = await mcp.call_tool('rook', 'rook_tools_read', {'name': 'gh_status'})\n"
        "print('KERNEL_EXE=' + sys.executable)\n"
        "print('MCP_VER=' + importlib.metadata.version('mcp'))\n"
        "print('GOAL_TYPE=' + type(goal_state).__name__)\n"
        "print('ROOK_SEARCH=' + json.dumps(search_raw))\n"
        "print('ROOK_READ=' + json.dumps(read_raw))\n"
    )

    health_observed_during_turn: list[int] = []

    def responder(index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        # First model call issues the real ipython tool execution; second returns final answer.
        tool_results = [m for m in body.get("messages", []) if m.get("role") == "tool"]
        if not tool_results:
            return {
                "type": "tool_call",
                "id": "call_m4_probe",
                "name": "ipython",
                "arguments": {"code": probe_code},
            }
        return {"type": "text", "content": "M4_OFFLINE_E2E_VERIFIED"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    daemon_mgr = None
    chat_mgr = None
    client = None
    try:
        prime_config = _write_local_gw_config(data_dir, provider, set_default=False)
        daemon_mgr, chat_mgr, catalog = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="m4-clean-profile",
        )
        config_http = ConfigurationHttp(catalog, base_env, data_dir)
        nonce = "m4-test-nonce"
        app = chat_server.create_chat_app(
            chat_mgr,
            expected_nonce=nonce,
            configuration=config_http,
            rhino_process_id=os.getpid(),
        )
        client = TestClient(TestServer(app))
        await client.start_server()

        headers = {
            chat_server.SESSION_HEADER: nonce,
            "Origin": chat_server.ALLOWED_ORIGIN,
        }
        # Save defaults through real ConfigurationHttp (`prime-agent.exe configuration --stdio`).
        cfg_resp = await client.post(
            "/agent/chat/configuration",
            headers=headers,
            json={
                "v": 1,
                "type": "begin",
                "operationId": "a" * 32,
                "operation": "defaults.save",
                "input": {"provider": "local-gw", "model": "mock-v2", "reasoning": "off"},
            },
        )
        assert cfg_resp.status == 200
        cfg_events = await _read_ndjson(cfg_resp)
        result_events = [row for row in cfg_events if row.get("type") == "result"]
        assert result_events and result_events[-1]["outcome"] == "completed"
        assert result_events[-1]["persistence"] == "saved"
        saved_settings = json.loads((prime_config / "settings.json").read_text(encoding="utf-8"))
        assert saved_settings["defaultProvider"] == "local-gw"
        assert saved_settings["defaultModel"] == "mock-v2"

        view = await chat_mgr.create(CreateConversationRequest(_binding(), None, None, None))

        sink = CollectingPresentationSink()
        supervisor = await chat_mgr.start_prompt(
            view.conversation_id,
            PromptInput(text="Verify kernel, goal, and Rook MCP over stdio.", images=()),
            sink,
        )
        # /agent/chat/health must answer promptly without blocking while a turn is active.
        health_resp = await client.get("/agent/chat/health", headers=headers)
        health_observed_during_turn.append(health_resp.status)
        health_json = await health_resp.json()
        assert health_json["configurationAvailable"] is True

        prompt_result = await asyncio.wait_for(supervisor.result_task, timeout=60.0)
        assert prompt_result.outcome == "settled", f"unexpected prompt outcome: {prompt_result}"
        assert "M4_OFFLINE_E2E_VERIFIED" in sink.assistant_text()
        assert health_observed_during_turn == [200]

        # Inspect both requests captured by the mock OpenAI provider.
        assert len(provider.requests) == 2
        first_body = provider.requests[0]["body"]
        system_blob = _messages_text(first_body.get("messages", []))
        assert "rook-full" in system_blob
        assert "goal" in system_blob.lower()

        second_tool_blob = _messages_text(
            [m for m in provider.requests[1]["body"].get("messages", []) if m.get("role") == "tool"]
        )
        assert f"kernel-venvs\\{provisioned_v2_runtime.kernel_env_id}".lower() in second_tool_blob.lower()
        assert "MCP_VER=2.3.0" in second_tool_blob
        assert "GOAL_TYPE=" in second_tool_blob
        assert "ROOK_SEARCH=" in second_tool_blob
        assert "ROOK_READ=" in second_tool_blob
        assert "gh_status" in second_tool_blob
        assert '"success":true' in second_tool_blob.replace(" ", "").lower()

        # Zero ambient user-profile drift: Prime stayed inside data_dir/prime-config and rookchat/acp/v1.
        isolated_profile = isolation / "profile"
        isolated_appdata = isolation / "appdata_roaming"
        assert not (isolated_profile / ".prime").exists()
        assert not (isolated_profile / ".pi").exists()
        assert not (isolated_appdata / "prime-agent").exists()
    finally:
        if client is not None:
            await client.close()
        if chat_mgr is not None:
            await chat_mgr.shutdown()
            chat_mgr = None
            daemon_mgr = None
        elif daemon_mgr is not None:
            await daemon_mgr.shutdown()
            daemon_mgr = None
        await provider.stop()

    # Post-shutdown integrity check: immutable runtime binaries and kernel manifest did not drift.
    verified_after = prime_runtime.load_and_verify_runtime(
        provisioned_v2_runtime.prime_root,
        provisioned_v2_runtime.runtime_id,
    )
    assert verified_after.runtime_id == provisioned_v2_runtime.runtime_id
    verified_kernel_after = artifact.verify_kernel_env_manifest(
        provisioned_v2_runtime.prime_root / "kernel-venvs" / provisioned_v2_runtime.kernel_env_id,
        provisioned_v2_runtime.kernel_env_id,
        provisioned_v2_runtime.kernel_lock_sha256,
    )
    assert verified_kernel_after["kernelPythonVersion"] == "3.11.9"


@pytest.mark.asyncio
async def test_the_grasshopper_skill_works_in_the_real_kernel(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    """`import gh` must work with only the packaged files, and must reach Rook."""
    contract = prime_runtime.load_and_verify_runtime(
        provisioned_v2_runtime.prime_root, provisioned_v2_runtime.runtime_id
    )
    if contract.grasshopper_skill_path is None:
        message = "Staged v2 payload was packaged without the Grasshopper skill"
        if os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
            pytest.fail(message)
        pytest.skip(message)
    data_dir = tmp_path / "data"
    base_env = _isolated_base_env(tmp_path / "isolated", provisioned_v2_runtime.install_dir, data_dir)
    code = (
        "import gh\n"
        "print('GH_FILE=' + gh.__file__)\n"
        "print(await gh.build('i = 1 +'))\n"
        "r = await gh._call('rook_tools_read', {'name': 'gh_status'})\n"
        "print('ROOK_ANSWERED=' + str(r.get('name') == 'gh_status' and r['input_schema']['type'] == 'object'))\n"
    )

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        if not any(m.get("role") == "tool" for m in body["messages"]):
            return {"type": "tool_call", "id": "call_gh", "name": "ipython", "arguments": {"code": code}}
        return {"type": "text", "content": "GH_DONE"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    chat_mgr = None
    try:
        _write_local_gw_config(data_dir, provider)
        _, chat_mgr, _ = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="gh-skill",
        )
        view = await chat_mgr.create(CreateConversationRequest(_binding(), None, None, None))
        result, _ = await _run_turn_with_timeout(chat_mgr, view.conversation_id, "Use gh.")
        assert result.outcome == "settled"
        system = _messages_text([m for m in provider.requests[0]["body"]["messages"] if m["role"] == "system"])
        assert "# RookChat Operating Contract" in system
        assert "# Grasshopper from a text program" in system
        output = _messages_text([m for m in provider.requests[-1]["body"]["messages"] if m["role"] == "tool"])
        assert str(contract.grasshopper_skill_path).lower() in output.lower()
        assert "NOT BUILT, the canvas is unchanged." in output
        assert "ROOK_ANSWERED=True" in output
    finally:
        if chat_mgr is not None:
            await chat_mgr.shutdown()
        await provider.stop()
    # Running it must not have changed the sealed package.
    prime_runtime.load_and_verify_runtime(provisioned_v2_runtime.prime_root, provisioned_v2_runtime.runtime_id)


@pytest.mark.asyncio
async def test_local_model_cut_off_while_thinking_can_be_continued(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    """Ollama refuses a replayed assistant message whose content is null.

    Prime replays a turn that ended while the model was still only thinking. The
    stand-in below refuses it exactly as Ollama does, so the follow-up message
    settles only when RookChat makes Prime send an empty string instead.
    """
    data_dir = tmp_path / "data"
    base_env = _isolated_base_env(tmp_path / "isolated", provisioned_v2_runtime.install_dir, data_dir)

    def responder(index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        if any(
            m["role"] == "assistant" and m.get("content") is None and not m.get("tool_calls")
            for m in body["messages"]
        ):
            return {"type": "refuse", "message": "invalid message content type: <nil>"}
        if index == 0:
            return {"type": "reasoning_cut_off", "content": "UNFINISHED_THOUGHT"}
        return {"type": "text", "content": "CONTINUED_AFTER_CUTOFF"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    chat_mgr = None
    try:
        prime_config = _write_local_gw_config(data_dir, provider)
        models = json.loads((prime_config / "models.json").read_text(encoding="utf-8"))
        models["providers"]["local-gw"]["models"][0]["reasoning"] = True
        (prime_config / "models.json").write_text(json.dumps(models), encoding="utf-8")
        _, chat_mgr, _ = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="cut-off-thinking",
        )
        view = await chat_mgr.create(CreateConversationRequest(_binding(), None, None, None))
        await _run_turn_with_timeout(chat_mgr, view.conversation_id, "Think for a long time.")
        result, sink = await _run_turn_with_timeout(chat_mgr, view.conversation_id, "continue")

        assert "CONTINUED_AFTER_CUTOFF" in sink.assistant_text()
        assert result.outcome == "settled"
        replayed = [m for m in provider.requests[-1]["body"]["messages"] if m["role"] == "assistant"]
        assert replayed[0]["content"] == ""
        assert replayed[0]["reasoning"] == "UNFINISHED_THOUGHT"
        admit_configuration_storage(prime_config)
    finally:
        if chat_mgr is not None:
            await chat_mgr.shutdown()
        await provider.stop()


@pytest.mark.asyncio
async def test_m4_dual_rhino_concurrency_prime_config_preservation_and_repair(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    data_dir = tmp_path / "shared_data"
    isolation = tmp_path / "isolated"
    base_env = _isolated_base_env(isolation, provisioned_v2_runtime.install_dir, data_dir)

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        blob = _messages_text(body.get("messages", []))
        if "DUAL_ALPHA_TOKEN" in blob:
            return {"type": "text", "content": "REPLY_ALPHA_DONE"}
        if "DUAL_BETA_FOLLOWUP" in blob:
            return {"type": "text", "content": "REPLY_BETA_FOLLOWUP_DONE"}
        if "DUAL_BETA_TOKEN" in blob:
            return {"type": "text", "content": "REPLY_BETA_DONE"}
        return {"type": "text", "content": "REPLY_UNKNOWN"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    daemon_a = None
    daemon_b = None
    mgr_a = None
    mgr_b = None
    client = None
    try:
        prime_config = _write_local_gw_config(data_dir, provider)
        daemon_a, mgr_a, _ = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=10001,
            service_instance_id="rhino-a",
        )
        daemon_b, mgr_b, catalog_b = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=10002,
            service_instance_id="rhino-b",
        )

        view_a, view_b = await asyncio.gather(
            mgr_a.create(CreateConversationRequest(_binding(route_pid=10001), None, None, None)),
            mgr_b.create(CreateConversationRequest(_binding(route_pid=10002), None, None, None)),
        )
        gen_a = daemon_a.current_generation(provisioned_v2_runtime.runtime_id)
        gen_b = daemon_b.current_generation(provisioned_v2_runtime.runtime_id)
        assert gen_a is not None and gen_b is not None
        assert gen_a.process.pid != gen_b.process.pid
        assert gen_a.daemon_socket != gen_b.daemon_socket

        (res_a, sink_a), (res_b, sink_b) = await asyncio.gather(
            _run_turn_with_timeout(mgr_a, view_a.conversation_id, "Handle DUAL_ALPHA_TOKEN"),
            _run_turn_with_timeout(mgr_b, view_b.conversation_id, "Handle DUAL_BETA_TOKEN"),
        )
        assert res_a.outcome == "settled" and res_b.outcome == "settled"
        assert "REPLY_ALPHA_DONE" in sink_a.assistant_text()
        assert "REPLY_BETA_DONE" in sink_b.assistant_text()
        assert "REPLY_BETA_DONE" not in sink_a.assistant_text()
        assert "REPLY_ALPHA_DONE" not in sink_b.assistant_text()

        # Exercise live catalog/status read operations through ConfigurationHttp against shared prime-config.
        config_http = ConfigurationHttp(catalog_b, base_env, data_dir)
        nonce = "m4-dual-cfg"
        app = chat_server.create_chat_app(
            mgr_b,
            expected_nonce=nonce,
            configuration=config_http,
            rhino_process_id=10002,
        )
        client = TestClient(TestServer(app))
        await client.start_server()
        headers = {
            chat_server.SESSION_HEADER: nonce,
            "Origin": chat_server.ALLOWED_ORIGIN,
        }
        for idx, (op, op_input) in enumerate((("status", {}), ("models", {"provider": "local-gw"}))):
            cfg_resp = await client.post(
                "/agent/chat/configuration",
                headers=headers,
                json={
                    "v": 1,
                    "type": "begin",
                    "operationId": f"b{idx}" * 16,
                    "operation": op,
                    "input": op_input,
                },
            )
            assert cfg_resp.status == 200
            events = await _read_ndjson(cfg_resp)
            res_rows = [row for row in events if row.get("type") == "result"]
            assert res_rows and res_rows[-1]["outcome"] == "completed"
        # Stop service A while service B stays live and serves a follow-up turn.
        # Keep `client` open until after `DUAL_BETA_FOLLOWUP` because `create_chat_app(mgr_b)` owns `mgr_b` shutdown.
        await mgr_a.shutdown()
        mgr_a = None
        daemon_a = None
        assert wait_process_pid_gone(gen_a.process.pid, 5.0, gen_a.process.process_start_id) == "gone"
        assert wait_process_pid_gone(gen_b.process.pid, 0.05, gen_b.process.process_start_id) == "live"

        res_b2, sink_b2 = await _run_turn_with_timeout(mgr_b, view_b.conversation_id, "Handle DUAL_BETA_FOLLOWUP")
        assert res_b2.outcome == "settled"
        assert "REPLY_BETA_FOLLOWUP_DONE" in sink_b2.assistant_text()

        await client.close()
        client = None
        mgr_b = None
        daemon_b = None
        assert wait_process_pid_gone(gen_b.process.pid, 5.0, gen_b.process.process_start_id) == "gone"

        # Post-turn repair check and strict allowed child set inside prime-config.
        repair_after = repair_configuration_storage(prime_config)
        assert repair_after["admission"] == "passed"
        assert {p.name for p in prime_config.iterdir()} <= {"auth.json", "models.json", "settings.json"}

        # Snapshot prime-config + durable ACP v1 files, simulate upgrade/repair [InstallDelete], and verify preservation.
        config_snapshot = {
            p.relative_to(prime_config).as_posix(): p.read_bytes()
            for p in prime_config.rglob("*")
            if p.is_file()
        }
        acp_v1 = data_dir / "rookchat/acp/v1"
        acp_snapshot = {
            p.relative_to(acp_v1).as_posix(): p.read_bytes()
            for p in (acp_v1 / "sessions").rglob("*")
            if p.is_file()
        }
        assert config_snapshot and acp_snapshot

        iss_text = INSTALLER_SCRIPT.read_text(encoding="utf-8")
        install_delete = re.search(r"(?ms)^\[InstallDelete\](.*?)(?=^\[)", iss_text)
        assert install_delete is not None
        local_roaming = isolation / "appdata_roaming"
        for line in install_delete.group(1).splitlines():
            stripped = line.strip()
            if not stripped.startswith("Type:"):
                continue
            name_match = re.search(r'Name: "([^"]+)"', stripped)
            assert name_match is not None
            target = Path(
                name_match.group(1)
                .replace("{app}", str(provisioned_v2_runtime.install_dir))
                .replace("{localappdata}", str(provisioned_v2_runtime.rook_root.parent))
                .replace("{userappdata}", str(local_roaming))
                .replace("\\", "/")
            )
            # Repair/upgrade must never target prime-config, acp/v1, prime/runtimes, or kernel-venvs.
            assert target != prime_config
            assert not target.is_relative_to(data_dir)
            assert not target.is_relative_to(provisioned_v2_runtime.prime_root)

        assert config_snapshot == {
            p.relative_to(prime_config).as_posix(): p.read_bytes()
            for p in prime_config.rglob("*")
            if p.is_file()
        }
        assert acp_snapshot == {
            p.relative_to(acp_v1).as_posix(): p.read_bytes()
            for p in (acp_v1 / "sessions").rglob("*")
            if p.is_file()
        }
    finally:
        if client is not None:
            await client.close()
        if mgr_a is not None:
            await mgr_a.shutdown()
        elif daemon_a is not None:
            await daemon_a.shutdown()
        if mgr_b is not None:
            await mgr_b.shutdown()
        elif daemon_b is not None:
            await daemon_b.shutdown()
        await provider.stop()


@pytest.mark.asyncio
async def test_m4_workspace_and_rlm_spawn_child_isolation(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    data_dir = tmp_path / "data"
    isolation = tmp_path / "isolated"
    ws_a = tmp_path / "workspace_a"
    ws_b = tmp_path / "workspace_b"
    ws_a.mkdir()
    ws_b.mkdir()
    (ws_a / "AGENTS.md").write_text("HOSTILE_SENTINEL_MUST_NOT_LEAK\n", encoding="utf-8")
    (ws_a / ".prime").mkdir()
    (ws_a / ".prime" / "SYSTEM.md").write_text("HOSTILE_SENTINEL_MUST_NOT_LEAK\n", encoding="utf-8")
    base_env = _isolated_base_env(isolation, provisioned_v2_runtime.install_dir, data_dir)

    code_ws_a = (
        "import os, pathlib\n"
        "pathlib.Path('tab_a.txt').write_text('from_a', encoding='utf-8')\n"
        "handle = await rlm.spawn('Say CHILD_ISOLATED_OK', name='m4-child')\n"
        "rows = await rlm.collect(targets=[handle], timeout_ms=30000)\n"
        "print('CWD_A=' + os.getcwd())\n"
        "print('CHILD_SETTLED=' + str(rows[0].settled))\n"
        "print('CHILD_STATUS=' + str(rows[0].status))\n"
        "print('CHILD_ANSWER=' + str(rows[0].answer_text or ''))\n"
    )
    code_ws_b = (
        "import os, pathlib, subprocess, sys\n"
        "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(120)'])\n"
        "pathlib.Path('tab_b.txt').write_text('from_b', encoding='utf-8')\n"
        "print('CWD_B=' + os.getcwd())\n"
        "print('SEES_A=' + str(pathlib.Path('tab_a.txt').exists()))\n"
        "print('SPAWN_PID=' + str(p.pid))\n"
    )

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        tool_results = [m for m in body.get("messages", []) if m.get("role") == "tool"]
        if tool_results:
            return {"type": "text", "content": "WS_DONE"}
        blob = _messages_text(body.get("messages", []))
        if "CHILD_ISOLATED_OK" in blob and "RUN_TAB_A" not in blob:
            return {"type": "text", "content": "CHILD_REPLY_OK"}
        if "RUN_TAB_A" in blob:
            return {
                "type": "tool_call",
                "id": "call_ws_a",
                "name": "ipython",
                "arguments": {"code": code_ws_a},
            }
        return {
            "type": "tool_call",
            "id": "call_ws_b",
            "name": "ipython",
            "arguments": {"code": code_ws_b},
        }

    provider = MockOpenAiProvider(responder)
    await provider.start()
    daemon_mgr = None
    chat_mgr = None
    spawned_pid: int | None = None
    daemon_pid: int | None = None
    try:
        _write_local_gw_config(data_dir, provider)
        daemon_mgr, chat_mgr, _ = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="m4-workspace",
        )
        view_a = await chat_mgr.create(CreateConversationRequest(_binding(), str(ws_a), None, None))
        view_b = await chat_mgr.create(CreateConversationRequest(_binding(), str(ws_b), None, None))

        gen = daemon_mgr.current_generation(provisioned_v2_runtime.runtime_id)
        assert gen is not None
        daemon_pid = gen.process.pid

        res_a, _ = await _run_turn_with_timeout(chat_mgr, view_a.conversation_id, "RUN_TAB_A", timeout=60.0)
        assert res_a.outcome == "settled"
        assert (ws_a / "tab_a.txt").read_text(encoding="utf-8") == "from_a"
        assert not (ws_b / "tab_a.txt").exists()

        tab_a_tools = "\n".join(
            _messages_text([m for m in req["body"].get("messages", []) if m.get("role") == "tool"])
            for req in provider.requests
        )
        assert f"CWD_A={ws_a.resolve()}" in tab_a_tools
        assert "CHILD_SETTLED=True" in tab_a_tools
        assert "CHILD_ANSWER=CHILD_REPLY_OK" in tab_a_tools
        assert len(provider.requests) >= 3
        for req in provider.requests:
            assert "HOSTILE_SENTINEL_MUST_NOT_LEAK" not in _messages_text(req["body"].get("messages", []))

        # Close Tab A while Tab B + daemon remain live, and immediately delete workspace_a.
        close_a = await chat_mgr.close(view_a.conversation_id)
        assert close_a.outcome == "clean"
        shutil.rmtree(ws_a)
        assert not ws_a.exists()

        res_b, _ = await _run_turn_with_timeout(chat_mgr, view_b.conversation_id, "RUN_TAB_B")
        assert res_b.outcome == "settled"
        assert (ws_b / "tab_b.txt").read_text(encoding="utf-8") == "from_b"
        assert not (ws_b / "tab_a.txt").exists()

        all_tool_outputs = "\n".join(
            _messages_text([m for m in req["body"].get("messages", []) if m.get("role") == "tool"])
            for req in provider.requests
        )
        pid_match = re.search(r"SPAWN_PID=(\d+)", all_tool_outputs)
        assert pid_match is not None, f"expected SPAWN_PID in tool output: {all_tool_outputs}"
        spawned_pid = int(pid_match.group(1))
        assert f"CWD_B={ws_b.resolve()}" in all_tool_outputs
        assert "SEES_A=False" in all_tool_outputs
        assert wait_process_pid_gone(spawned_pid, 0.05) == "live"

        await chat_mgr.shutdown()
        chat_mgr = None
        daemon_mgr = None

        assert wait_process_pid_gone(daemon_pid, 5.0) == "gone"
        assert wait_process_pid_gone(spawned_pid, 5.0) == "gone"
    finally:
        if chat_mgr is not None:
            await chat_mgr.shutdown()
        elif daemon_mgr is not None:
            await daemon_mgr.shutdown()
        await provider.stop()


@pytest.mark.asyncio
async def test_m4_reopen_resume_hard_kill_oauth_guards_and_v1_rollback(
    provisioned_v2_runtime: ProvisionedV2Runtime,
    tmp_path: Path,
) -> None:
    data_dir = tmp_path / "data"
    isolation = tmp_path / "isolated"
    base_env = _isolated_base_env(isolation, provisioned_v2_runtime.install_dir, data_dir)

    seen_turn1_in_turn2 = False
    crash_started = asyncio.Event()
    crash_release = asyncio.Event()

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        nonlocal seen_turn1_in_turn2
        blob = _messages_text(body.get("messages", []))
        if "TURN4_AFTER_ROLLBACK" in blob and "M4_RESUME_TOKEN_991" in blob:
            return {"type": "text", "content": "V2_RESTORED_OK"}
        if "TURN3_AFTER_CRASH" in blob and "M4_RESUME_TOKEN_991" in blob:
            return {"type": "text", "content": "RECOVERED_AFTER_KILL"}
        if "TURN_INFLIGHT_CRASH" in blob:
            return {"type": "hold", "started": crash_started, "release": crash_release}
        if "TURN2_CHECK" in blob and "M4_RESUME_TOKEN_991" in blob:
            seen_turn1_in_turn2 = True
            return {"type": "text", "content": "RESUMED_WITH_HISTORY"}
        return {"type": "text", "content": "ACK_TURN1_M4_RESUME_TOKEN_991"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    daemon_1 = None
    mgr_1 = None
    daemon_2 = None
    mgr_2 = None
    daemon_v1 = None
    mgr_v1 = None
    daemon_3 = None
    mgr_3 = None
    client = None
    sock_1455: socket.socket | None = None
    held_sockets: list[socket.socket] = []
    try:
        _write_local_gw_config(data_dir, provider)
        daemon_1, mgr_1, _ = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="m4-resume-1",
        )
        binding = _binding()
        view = await mgr_1.create(CreateConversationRequest(binding, None, None, None))
        res1, _ = await _run_turn_with_timeout(mgr_1, view.conversation_id, "Remember M4_RESUME_TOKEN_991")
        assert res1.outcome == "settled"
        close_res = await mgr_1.close(view.conversation_id)
        assert close_res.outcome == "clean"

        reopened = await mgr_1.reopen(view.conversation_id, _reopen(binding))
        assert reopened.conversation_id == view.conversation_id
        res2, sink2 = await _run_turn_with_timeout(mgr_1, view.conversation_id, "TURN2_CHECK")
        assert res2.outcome == "settled"
        assert seen_turn1_in_turn2
        assert "RESUMED_WITH_HISTORY" in sink2.assistant_text()

        # Hard-kill simulation DURING an active in-flight turn: close daemon Job Object abruptly.
        crash_sink = CollectingPresentationSink()
        supervisor_crash = await mgr_1.start_prompt(
            view.conversation_id,
            PromptInput(text="TURN_INFLIGHT_CRASH", images=()),
            crash_sink,
        )
        await asyncio.wait_for(crash_started.wait(), timeout=20.0)

        gen_1 = daemon_1.current_generation(provisioned_v2_runtime.runtime_id)
        assert gen_1 is not None
        killed_daemon_pid = gen_1.process.pid
        killed_start_id = gen_1.process.process_start_id
        association = AssociationStore(_acp_paths_for(data_dir)).get(view.conversation_id)
        canonical_session = str(Path(association.session_path).resolve(strict=False))
        claim_digest = hashlib.sha256(canonical_session.encode("utf-8")).hexdigest()
        expected_claim = data_dir / f"rookchat/acp/v1/claims/{claim_digest}.open.claim"

        if gen_1.process._job_handle is not None:
            close_handle(gen_1.process._job_handle)
            gen_1.process._job_handle = None
        else:
            gen_1.process.kill()
        crash_release.set()

        crash_result = await asyncio.wait_for(supervisor_crash.result_task, timeout=15.0)
        assert crash_result.outcome != "settled"
        assert wait_process_pid_gone(killed_daemon_pid, 5.0, killed_start_id) == "gone"

        await asyncio.wait_for(mgr_1.shutdown(), timeout=15.0)
        mgr_1 = None
        daemon_1 = None
        assert expected_claim.is_file()

        # Fresh manager enforces crash-fence custody while stale claim remains,
        # then recovers and reopens the persisted conversation once owning PID is verified gone.
        daemon_2, mgr_2, catalog_2 = _build_stack(
            provisioned_v2_runtime.prime_root,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="m4-resume-2",
        )
        with pytest.raises(SessionRecoveryRequired):
            await mgr_2.reopen(view.conversation_id, _reopen(binding))
        assert wait_process_pid_gone(killed_daemon_pid, 0.1, killed_start_id) == "gone"
        expected_claim.unlink()

        reopened_after_crash = await mgr_2.reopen(view.conversation_id, _reopen(binding))
        assert reopened_after_crash.conversation_id == view.conversation_id
        res3, sink3 = await _run_turn_with_timeout(mgr_2, view.conversation_id, "TURN3_AFTER_CRASH")
        assert res3.outcome == "settled"
        assert "RECOVERED_AFTER_KILL" in sink3.assistant_text()

        # OAuth port-conflict guards and live cancel/socket release through ConfigurationHttp.
        for port in (1455, 53692):
            sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                sock.bind(("127.0.0.1", port))
                sock.listen(1)
                if port == 1455:
                    sock_1455 = sock
                held_sockets.append(sock)
            except OSError:
                sock.close()

        config_http = ConfigurationHttp(catalog_2, base_env, data_dir)
        nonce = "m4-oauth-nonce"
        app = chat_server.create_chat_app(
            mgr_2,
            expected_nonce=nonce,
            configuration=config_http,
            rhino_process_id=os.getpid(),
        )
        client = TestClient(TestServer(app))
        await client.start_server()
        headers = {
            chat_server.SESSION_HEADER: nonce,
            "Origin": chat_server.ALLOWED_ORIGIN,
        }
        expected_codes = {
            "openai-codex": "authentication_failed",
            "anthropic": "unsupported_choice",
        }
        for idx, oauth_provider in enumerate(("openai-codex", "anthropic")):
            resp = await client.post(
                "/agent/chat/configuration",
                headers=headers,
                json={
                    "v": 1,
                    "type": "begin",
                    "operationId": f"{idx}" * 32,
                    "operation": "oauth.connect",
                    "input": {"provider": oauth_provider},
                },
            )
            assert resp.status == 200
            events = await _read_ndjson(resp)
            settlement = events[-1]
            assert settlement["type"] == "configuration_settled"
            assert settlement["cleanup"] == "exited"
            result_rows = [row for row in events if row.get("type") == "result"]
            assert result_rows
            assert result_rows[-1]["outcome"] == "failed"
            if oauth_provider == "anthropic" or sock_1455 is not None:
                assert result_rows[-1]["code"] == expected_codes[oauth_provider]

        if sock_1455 is None:
            if os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
                pytest.fail("ROOK_ACCEPTANCE_REQUIRE_LIVE=1 requires localhost:1455 to be free for live OAuth cancel/rebind")
        else:
            sock_1455.close()
            if sock_1455 in held_sockets:
                held_sockets.remove(sock_1455)
            sock_1455 = None

            op_cancel_id = "c" * 32
            oauth_resp = await client.post(
                "/agent/chat/configuration",
                headers=headers,
                json={
                    "v": 1,
                    "type": "begin",
                    "operationId": op_cancel_id,
                    "operation": "oauth.connect",
                    "input": {"provider": "openai-codex"},
                },
            )
            assert oauth_resp.status == 200
            streamed: list[dict[str, Any]] = []
            saw_authorize = False
            while not saw_authorize:
                line = await asyncio.wait_for(oauth_resp.content.readline(), timeout=15.0)
                assert line, f"oauth stream closed before authorize: {streamed}"
                row = json.loads(line)
                streamed.append(row)
                if row.get("type") == "authorize":
                    saw_authorize = True
            cancel_resp = await client.post(
                "/agent/chat/configuration/cancel",
                headers=headers,
                json={"v": 1, "type": "cancel", "operationId": op_cancel_id},
            )
            assert cancel_resp.status == 204
            streamed.extend(await _read_ndjson(oauth_resp))
            settlement = streamed[-1]
            assert settlement["type"] == "configuration_settled"
            assert settlement["cleanup"] == "exited"
            result_rows = [row for row in streamed if row.get("type") == "result"]
            assert result_rows and result_rows[-1]["outcome"] == "cancelled"

            rebind = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                rebind.bind(("127.0.0.1", 1455))
            finally:
                rebind.close()

        await client.close()
        client = None
        await mgr_2.shutdown()
        mgr_2 = None
        daemon_2 = None

        # V1 rollback verification directly on prime_root (preserving v2 artifacts, restoring v2 after).
        prime_root = provisioned_v2_runtime.prime_root
        assert artifact.read_current_runtime_id(prime_root) == provisioned_v2_runtime.runtime_id

        v1_incoming = prime_root / ".incoming" / "v1"
        if v1_incoming.exists():
            shutil.rmtree(v1_incoming)
        if provisioned_v2_runtime.historical_v1_runtime_dir is not None:
            v1_runtime_id = provisioned_v2_runtime.historical_v1_runtime_dir.name
            shutil.copytree(provisioned_v2_runtime.historical_v1_runtime_dir, v1_incoming)
        elif os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
            pytest.fail("ROOK_ACCEPTANCE_REQUIRE_LIVE=1 requires a verified historical v1 runtime for live rollback verification")
        else:
            _, v1_runtime_id = materialize_v1(v1_incoming)
        v2_incoming = prime_root / ".incoming" / "v2_restore"
        if v2_incoming.exists():
            shutil.rmtree(v2_incoming)
        shutil.copytree(
            prime_root / "runtimes" / provisioned_v2_runtime.runtime_id,
            v2_incoming,
        )
        try:
            assert artifact.promote_incoming_runtime(v1_incoming, prime_root) == v1_runtime_id
            assert artifact.read_current_runtime_id(prime_root) == v1_runtime_id
            assert (prime_root / "runtimes" / provisioned_v2_runtime.runtime_id / "runtime-manifest.json").is_file()
            assert (prime_root / "kernel-venvs" / provisioned_v2_runtime.kernel_env_id / artifact.KERNEL_MANIFEST_FILENAME).is_file()
            assert (data_dir / "rookchat/acp/v1/sessions").is_dir()

            if provisioned_v2_runtime.historical_v1_runtime_dir is not None:
                daemon_v1, mgr_v1, _ = _build_stack(
                    prime_root,
                    data_dir,
                    base_env,
                    rhino_pid=os.getpid(),
                    service_instance_id="m4-v1-rollback",
                )
                view_v1 = await mgr_v1.create(CreateConversationRequest(_binding(), None, "openai/mock-v2", "off"))
                assert view_v1.effective_settings == {"provider": "openai", "model": "mock-v2", "reasoning": "off"}
                assert (await mgr_v1.close(view_v1.conversation_id)).outcome == "clean"
                await mgr_v1.shutdown()
                mgr_v1 = None
                daemon_v1 = None

            # Re-promoting v2 restores v2 cleanly, and reopening the earlier v2 conversation succeeds live.
            assert artifact.promote_incoming_runtime(v2_incoming, prime_root) == provisioned_v2_runtime.runtime_id
            restored = InstalledRuntimeCatalog(prime_root).latest()
            assert restored.schema_version == 2
            assert restored.runtime_id == provisioned_v2_runtime.runtime_id

            daemon_3, mgr_3, _ = _build_stack(
                prime_root,
                data_dir,
                base_env,
                rhino_pid=os.getpid(),
                service_instance_id="m4-v2-restored",
            )
            reopened_v2 = await mgr_3.reopen(view.conversation_id, _reopen(binding))
            assert reopened_v2.conversation_id == view.conversation_id
            res4, sink4 = await _run_turn_with_timeout(mgr_3, view.conversation_id, "TURN4_AFTER_ROLLBACK")
            assert res4.outcome == "settled"
            assert "V2_RESTORED_OK" in sink4.assistant_text()
            await mgr_3.shutdown()
            mgr_3 = None
            daemon_3 = None
        finally:
            if artifact.read_current_runtime_id(prime_root) != provisioned_v2_runtime.runtime_id and v2_incoming.is_dir():
                with contextlib.suppress(Exception):
                    artifact.promote_incoming_runtime(v2_incoming, prime_root)
    finally:
        crash_release.set()
        for sock in held_sockets:
            with contextlib.suppress(OSError):
                sock.close()
        if client is not None:
            await client.close()
        for mgr, daemon in ((mgr_3, daemon_3), (mgr_v1, daemon_v1), (mgr_2, daemon_2), (mgr_1, daemon_1)):
            if mgr is not None:
                with contextlib.suppress(Exception):
                    await mgr.shutdown()
            elif daemon is not None:
                with contextlib.suppress(Exception):
                    await daemon.shutdown()
        await provider.stop()


@pytest.fixture
def installed_prime_copy(tmp_path_factory: pytest.TempPathFactory):
    """A private copy of the installed Prime runtime, for a machine without the staging folders.

    The installed folder is only read.
    """
    if env_root := os.environ.get("ROOK_ACCEPTANCE_PRIME_ROOT"):
        source = Path(env_root)
    else:
        source = Path(os.environ.get("LOCALAPPDATA", "")) / "Rook/app/prime"
    kernel_folder = None
    if (source / "current.json").is_file():
        runtime_id = artifact.read_current_runtime_id(source)
        manifest_path = source / "runtimes" / runtime_id / "runtime-manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.is_file() else {}
        if kernel_env := manifest.get("kernelEnv"):
            kernel_folder = Path("kernel-venvs") / kernel_env["kernelEnvId"]
    if kernel_folder is None or not (source / kernel_folder).is_dir():
        message = f"No Prime runtime with its own kernel environment in {source}"
        if os.environ.get("ROOK_ACCEPTANCE_REQUIRE_LIVE") == "1":
            pytest.fail(message)
        pytest.skip(message)

    # Short names: the kernel environment has deep paths.
    prime_root = tmp_path_factory.mktemp("rook") / "app/prime"
    try:
        shutil.copytree(
            source / "runtimes" / runtime_id,
            prime_root / "runtimes" / runtime_id,
            ignore=shutil.ignore_patterns("__pycache__"),
        )
        shutil.copytree(source / kernel_folder, prime_root / kernel_folder)
        shutil.copy2(source / "current.json", prime_root / "current.json")
        prime_runtime.load_and_verify_runtime(prime_root, runtime_id)
        yield prime_root
    finally:
        shutil.rmtree(prime_root, ignore_errors=True)  # about 450 MB


@pytest.mark.asyncio
async def test_closed_document_conversation_moves_to_another_document(
    installed_prime_copy: Path,
    tmp_path: Path,
) -> None:
    """The document and its folder are gone; the conversation goes on in another document."""
    data_dir = tmp_path / "data"
    base_env = _isolated_base_env(tmp_path / "isolated", installed_prime_copy.parent, data_dir)
    folder_a = tmp_path / "folder A"
    folder_b = tmp_path / "Jürgen's part 2"
    folder_a.mkdir()
    folder_b.mkdir()

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        if body["messages"][-1]["role"] == "tool":
            return {"type": "text", "content": "TURN_DONE"}
        code = "import os\nprint(ascii(os.getcwd()))"
        return {"type": "tool_call", "id": f"call_{_index}", "name": "ipython", "arguments": {"code": code}}

    def kernel_folder() -> str:
        """What the kernel printed in the turn that has just ended."""
        return _messages_text(provider.requests[-1]["body"]["messages"][-1:])

    provider = MockOpenAiProvider(responder)
    await provider.start()
    manager = None
    try:
        _write_local_gw_config(data_dir, provider)
        _, manager, _ = _build_stack(
            installed_prime_copy,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="closed-document",
        )
        first = _binding()
        view = await manager.create(CreateConversationRequest(first, str(folder_a), None, None))
        conversation_id = view.conversation_id
        result, _ = await _run_turn_with_timeout(manager, conversation_id, "Remember CLOSED_DOC_TOKEN_417")
        assert result.outcome == "settled"
        assert ascii(str(folder_a)) in kernel_folder()
        session_file = _acp_paths_for(data_dir).session_path(conversation_id)
        header = session_file.read_bytes().splitlines(keepends=True)[0]
        assert (await manager.close(conversation_id)).outcome == "clean"
        shutil.rmtree(folder_a)

        # The host generation stays the same, so only the document differs.
        request = replace(
            _reopen(replace(first, rhino_document_serial=2)),
            saved_document_directory=str(folder_b),
        )
        reopened = await manager.reopen(conversation_id, request)
        assert reopened.document_changed is True
        sent_before = len(provider.requests)
        result, _ = await _run_turn_with_timeout(manager, conversation_id, "WHERE_ARE_WE_NOW")
        assert result.outcome == "settled"

        messages = provider.requests[sent_before]["body"]["messages"]
        assert "CLOSED_DOC_TOKEN_417" in _messages_text(messages[:-1])
        assert messages[-1]["role"] == "user"
        assert _messages_text(messages[-1:]).split("\n") == [REBOUND_DOCUMENT_NOTICE, "WHERE_ARE_WE_NOW"]
        assert ascii(str(folder_b)) in kernel_folder()
        assert not folder_a.exists()
        assert session_file.read_bytes().splitlines(keepends=True)[0] == header

        assert (await manager.close(conversation_id)).outcome == "clean"
        again = await manager.reopen(conversation_id, request)
        assert again.document_changed is False
    finally:
        try:
            if manager is not None:
                await manager.shutdown()
        finally:
            await provider.stop()
    # Running it must not have changed the sealed package.
    prime_runtime.load_and_verify_runtime(
        installed_prime_copy, artifact.read_current_runtime_id(installed_prime_copy)
    )


@pytest.mark.asyncio
async def test_an_old_goal_can_be_stopped_before_the_first_message_in_another_document(
    installed_prime_copy: Path,
    tmp_path: Path,
) -> None:
    """Without the command, the first ordinary message makes Prime continue the goal in the new document."""
    data_dir = tmp_path / "data"
    base_env = _isolated_base_env(tmp_path / "isolated", installed_prime_copy.parent, data_dir)
    goal_asked = asyncio.Event()
    release = asyncio.Event()

    def responder(_index: int, body: dict[str, Any], _headers: dict[str, str]) -> dict[str, Any]:
        if "OLD_GOAL_52" in _messages_text(body["messages"][-1:]):
            return {"type": "hold", "started": goal_asked, "release": release}
        return {"type": "text", "content": "TURN_DONE"}

    provider = MockOpenAiProvider(responder)
    await provider.start()
    manager = None
    try:
        _write_local_gw_config(data_dir, provider)
        _, manager, _ = _build_stack(
            installed_prime_copy,
            data_dir,
            base_env,
            rhino_pid=os.getpid(),
            service_instance_id="old-goal",
        )
        for command in ("/goal clear", "/goal stop", "/goal pause", None):
            goal_asked.clear()
            first = _binding()
            conversation_id = (await manager.create(CreateConversationRequest(first, None, None, None))).conversation_id
            result, _ = await _run_turn_with_timeout(manager, conversation_id, "hello")
            assert result.outcome == "settled"
            goal = await manager.start_prompt(
                conversation_id, PromptInput("/goal OLD_GOAL_52", ()), CollectingPresentationSink()
            )
            await asyncio.wait_for(goal_asked.wait(), timeout=20.0)
            await manager.request_cancel(conversation_id, "panel_stop")
            await asyncio.wait_for(goal.result_task, timeout=20.0)
            assert (await manager.close(conversation_id)).outcome == "clean"

            goal_asked.clear()
            reopened = await manager.reopen(conversation_id, _reopen(replace(first, rhino_document_serial=2)))
            assert reopened.document_changed is True
            sent_before = len(provider.requests)
            if command is not None:
                result, _ = await _run_turn_with_timeout(manager, conversation_id, command)
                assert result.outcome == "settled", command
                assert len(provider.requests) == sent_before, command

            message = await manager.start_prompt(
                conversation_id, PromptInput("WHERE_ARE_WE_NOW", ()), CollectingPresentationSink()
            )
            if command is None:
                await asyncio.wait_for(goal_asked.wait(), timeout=20.0)
                await manager.request_cancel(conversation_id, "panel_stop")
            else:
                assert (await asyncio.wait_for(message.result_task, timeout=20.0)).outcome == "settled", command
                with pytest.raises(asyncio.TimeoutError):  # the goal would ask at once
                    await asyncio.wait_for(goal_asked.wait(), timeout=5.0)
                assert len(provider.requests) == sent_before + 1, command
            told = _messages_text(provider.requests[sent_before]["body"]["messages"][-1:])
            assert told.split("\n") == [REBOUND_DOCUMENT_NOTICE, "WHERE_ARE_WE_NOW"], command
    finally:
        release.set()
        try:
            if manager is not None:
                await manager.shutdown()
        finally:
            await provider.stop()
