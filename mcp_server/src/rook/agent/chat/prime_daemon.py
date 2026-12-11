"""Rook-private Prime v0.10.8 daemon lifecycle inside a Win32 Job Object."""

from __future__ import annotations

import asyncio
import contextlib
import json
import logging
import os
import secrets
import time
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from pathlib import Path

from .configuration_storage import ConfigurationStorageRefused, admit_configuration_storage
from .prime_runtime import (
    PrimeLaunchError,
    PrimeRuntimeContract,
    build_prime_v2_env,
    verify_kernel_python_cached,
)
from .prime_runtime_artifact import RuntimeUnavailable
from .win32_job_launcher import JobScopedProcess, spawn_job_scoped_process_async

logger = logging.getLogger(__name__)

DEFAULT_DAEMON_READY_TIMEOUT_SECONDS = 10.0
DEFAULT_DAEMON_SHUTDOWN_TIMEOUT_SECONDS = 5.0


@dataclass(frozen=True)
class PrimeDaemonGeneration:
    runtime_id: str
    generation_id: int
    daemon_socket: str
    daemon_state_dir: Path
    daemon_cache_dir: Path
    auth_lock_dir: Path
    session_leases_dir: Path
    session_artifacts_dir: Path
    executable_path: Path
    environment: Mapping[str, str]
    process: JobScopedProcess


DaemonExitCallback = Callable[[PrimeDaemonGeneration], Awaitable[None] | None]


class PrimeDaemonManager:
    """Owns one active Rook-private pa-daemon per verified schemaVersion 2 runtime_id."""

    def __init__(
        self,
        *,
        data_root: Path,
        base_environment: Mapping[str, str],
        service_instance_id: str | None = None,
        rhino_pid: int = 0,
        ready_timeout_seconds: float = DEFAULT_DAEMON_READY_TIMEOUT_SECONDS,
        shutdown_timeout_seconds: float = DEFAULT_DAEMON_SHUTDOWN_TIMEOUT_SECONDS,
        kernel_probe: Callable[[PrimeRuntimeContract], None] | None = None,
    ) -> None:
        if not data_root.is_absolute():
            raise ValueError("data_root must be absolute")
        self.data_root = data_root
        self._base_environment = dict(base_environment)
        self._service_instance_id = service_instance_id or f"{os.getpid()}-{secrets.token_hex(4)}"
        self._rhino_pid = int(rhino_pid)
        self._ready_timeout_seconds = float(ready_timeout_seconds)
        self._shutdown_timeout_seconds = float(shutdown_timeout_seconds)
        self._kernel_probe = kernel_probe
        self._verified_kernels: set[tuple[str, Path, int, int]] = set()
        self._lock = asyncio.Lock()
        self._generations_by_runtime: dict[str, PrimeDaemonGeneration] = {}
        self._retired_generations: set[int] = set()
        self._watcher_tasks: dict[int, asyncio.Task[None]] = {}
        self._exit_callbacks: list[DaemonExitCallback] = []
        self._generation_seq = 0
        self._shutting_down = False

    def register_exit_callback(self, callback: DaemonExitCallback) -> None:
        self._exit_callbacks.append(callback)

    def current_generation(self, runtime_id: str) -> PrimeDaemonGeneration | None:
        generation = self._generations_by_runtime.get(runtime_id)
        if generation is None or generation.generation_id in self._retired_generations:
            return None
        if generation.process.returncode is not None:
            return None
        return generation

    def is_generation_live(self, generation: PrimeDaemonGeneration) -> bool:
        current = self._generations_by_runtime.get(generation.runtime_id)
        return (
            current is not None
            and current.generation_id == generation.generation_id
            and generation.generation_id not in self._retired_generations
            and generation.process.returncode is None
        )

    def is_generation_id_live(self, runtime_id: str, generation_id: int | None) -> bool:
        if generation_id is None or generation_id in self._retired_generations:
            return False
        current = self.current_generation(runtime_id)
        return current is not None and current.generation_id == generation_id

    def _pipe_name(self) -> str:
        return rf"\\.\pipe\rook-prime-{self._rhino_pid}-{os.getpid()}-{secrets.token_hex(6)}"

    async def _run_daemon_ctl(
        self,
        executable: Path,
        pipe: str,
        action: str,
        env: Mapping[str, str],
        *,
        timeout: float = 2.0,
        force: bool = False,
    ) -> tuple[int, dict | None]:
        argv = [str(executable), "daemon-ctl", "--socket", pipe, action, "--json"]
        if force and action == "shutdown":
            argv.append("--force")
        proc = await spawn_job_scoped_process_async(
            argv,
            cwd=self.data_root,
            env=env,
            capture_stdio=True,
            loop=asyncio.get_running_loop(),
        )
        try:
            async with asyncio.timeout(timeout):
                assert proc.stdout is not None
                raw_stdout, _ = await asyncio.gather(
                    proc.stdout.read(),
                    proc.stderr.read() if proc.stderr is not None else asyncio.sleep(0, result=b""),
                )
                code = await proc.wait()
            try:
                payload = json.loads(raw_stdout.decode("utf-8", errors="replace"))
            except (UnicodeDecodeError, json.JSONDecodeError):
                payload = None
            return code, payload if isinstance(payload, dict) else None
        except TimeoutError:
            proc.terminate()
            return 1, None
        except BaseException:
            with contextlib.suppress(Exception):
                proc.terminate()
            raise
        finally:
            proc.close()

    async def _poll_ping_ready(
        self,
        contract: PrimeRuntimeContract,
        proc: JobScopedProcess,
        pipe: str,
        env: Mapping[str, str],
    ) -> None:
        deadline = time.monotonic() + self._ready_timeout_seconds
        last_detail = "daemon ping did not succeed before timeout"
        while time.monotonic() < deadline:
            if proc.returncode is not None:
                raise RuntimeUnavailable(f"private daemon exited during startup ({proc.returncode})")
            remaining = max(0.2, deadline - time.monotonic())
            code, payload = await self._run_daemon_ctl(
                contract.executable_path,
                pipe,
                "ping",
                env,
                timeout=min(2.0, remaining),
            )
            if code == 0 and payload and payload.get("reachable") is True:
                pid_match = payload.get("supervisorPid") == proc.pid
                start_id = payload.get("supervisorProcessStartId")
                start_match = isinstance(start_id, str) and start_id == proc.process_start_id
                if pid_match and start_match:
                    return
                last_detail = (
                    f"daemon identity mismatch (expected pid={proc.pid} start={proc.process_start_id}, "
                    f"got pid={payload.get('supervisorPid')} start={start_id})"
                )
                raise RuntimeUnavailable(last_detail)
            await asyncio.sleep(0.05)
        raise RuntimeUnavailable(last_detail)

    async def _watch_daemon(self, generation: PrimeDaemonGeneration) -> None:
        try:
            await generation.process.wait()
        except Exception:
            logger.exception("daemon watcher failed for generation %s", generation.generation_id)
        finally:
            current = self._generations_by_runtime.get(generation.runtime_id)
            if current is generation:
                del self._generations_by_runtime[generation.runtime_id]
            unexpected = (
                not self._shutting_down
                and generation.generation_id not in self._retired_generations
            )
            generation.process.close()
            self._watcher_tasks.pop(generation.generation_id, None)
            if unexpected:
                self._retired_generations.add(generation.generation_id)
                for callback in list(self._exit_callbacks):
                    try:
                        maybe = callback(generation)
                        if asyncio.iscoroutine(maybe):
                            await maybe
                    except Exception:
                        logger.exception("daemon exit callback failed")

    def _verify_kernel_once(self, contract: PrimeRuntimeContract) -> None:
        if self._kernel_probe is not None:
            self._kernel_probe(contract)
            return
        if (
            contract.kernel_env_id is None
            or contract.kernel_python_path is None
            or contract.kernel_python_version is None
        ):
            raise RuntimeUnavailable("kernel environment identity is missing")
        verify_kernel_python_cached(
            contract.kernel_env_id,
            contract.kernel_python_path,
            contract.kernel_python_version,
        )

    async def ensure_running(self, contract: PrimeRuntimeContract) -> PrimeDaemonGeneration:
        if contract.schema_version != 2:
            raise RuntimeUnavailable("private daemon requires schemaVersion 2 runtime")
        async with self._lock:
            if self._shutting_down:
                raise RuntimeUnavailable("daemon manager is shutting down")
            existing = self.current_generation(contract.runtime_id)
            if existing is not None:
                return existing

            prime_config_dir = self.data_root / "prime-config"
            try:
                admit_configuration_storage(prime_config_dir)
            except ConfigurationStorageRefused as exc:
                raise RuntimeUnavailable(f"prime-config custody rejected: {exc}") from exc
            await asyncio.to_thread(self._verify_kernel_once, contract)

            next_seq = self._generation_seq + 1
            daemon_state_dir = self.data_root / "rookchat/acp/v1/daemons" / f"{self._service_instance_id}-g{next_seq}"
            daemon_cache_dir = daemon_state_dir / "cache"
            auth_lock_dir = self.data_root / "rookchat/acp/v1/prime-auth-locks"
            session_leases_dir = self.data_root / "rookchat/acp/v1/prime-session-leases"
            session_artifacts_dir = self.data_root / "rookchat/acp/v1/prime-session-artifacts"
            for directory in (
                daemon_state_dir,
                daemon_cache_dir,
                auth_lock_dir,
                session_leases_dir,
                session_artifacts_dir,
            ):
                directory.mkdir(parents=True, exist_ok=True)

            pipe = self._pipe_name()
            try:
                env = build_prime_v2_env(
                    self._base_environment,
                    contract,
                    data_root=self.data_root,
                    daemon_state_dir=daemon_state_dir,
                    daemon_cache_dir=daemon_cache_dir,
                    daemon_socket=pipe,
                )
            except PrimeLaunchError as exc:
                raise RuntimeUnavailable(f"daemon environment invalid: {exc.code}") from exc

            argv = (
                str(contract.executable_path),
                "--mode",
                "daemon",
                "--daemon-socket",
                pipe,
            )
            proc = await spawn_job_scoped_process_async(
                argv,
                cwd=self.data_root,
                env=env,
                capture_stdio=False,
            )
            try:
                await self._poll_ping_ready(contract, proc, pipe, env)
            except BaseException:
                with contextlib.suppress(Exception):
                    proc.terminate()
                with contextlib.suppress(Exception):
                    proc.close()
                raise

            self._generation_seq = next_seq
            generation = PrimeDaemonGeneration(
                runtime_id=contract.runtime_id,
                generation_id=next_seq,
                daemon_socket=pipe,
                daemon_state_dir=daemon_state_dir,
                daemon_cache_dir=daemon_cache_dir,
                auth_lock_dir=auth_lock_dir,
                session_leases_dir=session_leases_dir,
                session_artifacts_dir=session_artifacts_dir,
                executable_path=contract.executable_path,
                environment=env,
                process=proc,
            )
            self._generations_by_runtime[contract.runtime_id] = generation
            self._watcher_tasks[next_seq] = asyncio.create_task(self._watch_daemon(generation))
            return generation

    async def shutdown_generation(
        self, generation: PrimeDaemonGeneration, *, force: bool = False
    ) -> None:
        self._retired_generations.add(generation.generation_id)
        watcher = self._watcher_tasks.pop(generation.generation_id, None)
        current = self._generations_by_runtime.get(generation.runtime_id)
        if current is generation:
            del self._generations_by_runtime[generation.runtime_id]
        try:
            if generation.process.returncode is None:
                await self._run_daemon_ctl(
                    generation.executable_path,
                    generation.daemon_socket,
                    "shutdown",
                    generation.environment,
                    timeout=self._shutdown_timeout_seconds,
                    force=force,
                )
                try:
                    async with asyncio.timeout(self._shutdown_timeout_seconds):
                        await generation.process.wait()
                except TimeoutError:
                    generation.process.terminate()
        finally:
            generation.process.close()
            if watcher is not None:
                watcher.cancel()
                await asyncio.gather(watcher, return_exceptions=True)

    async def shutdown(self) -> None:
        async with self._lock:
            self._shutting_down = True
            generations = list(self._generations_by_runtime.values())
        for generation in generations:
            await self.shutdown_generation(generation, force=True)
