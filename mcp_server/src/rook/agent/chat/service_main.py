"""Standalone entrypoint for the Rhino-owned chat service."""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import inspect
import logging
import os
import sys
from collections.abc import Callable, Mapping
from pathlib import Path
from types import MappingProxyType

import httpx

from rook.bridge import _fetch_verified_panel_capabilities, discover_instances, native_client
from rook.runtime_paths import get_acp_data_paths, resolve_runtime_paths
from rook.targeting import PanelTargetLock, resolve_panel_target_instance

from .acp_conversation import AcpConversationManager, DirectAcpProcessFactory
from .acp_presentation import PresentationCache
from .acp_storage import AssociationStore, RookBinding
from .configuration_http import ConfigurationHttp
from .prime_daemon import PrimeDaemonManager
from .prime_runtime import (
    RuntimeUnavailable,
    load_and_verify_runtime,
    verify_kernel_python,
    verify_kernel_python_cached,
)
from .prime_runtime_artifact import read_current_runtime_id
from .server import start_chat_server, stop_chat_server, wait_for_chat_server
from .win32_job_launcher import (
    OwnerProcessUnavailable,
    close_handle,
    create_manual_reset_event,
    open_verified_owner_process,
    set_event,
    wait_handle_or_event_sync,
)


class InstalledRuntimeCatalog:
    """Resolve only the product-qualified immutable Prime runtime."""

    def __init__(
        self,
        prime_root: Path,
        *,
        verify_kernel: Callable[[Path, str], None] = verify_kernel_python,
    ) -> None:
        self._prime_root = prime_root.absolute()
        self._verify_kernel = verify_kernel
        self._verified_kernels: set[tuple[str, Path, int, int]] = set()

    def latest(self):
        return self.get(read_current_runtime_id(self._prime_root))

    def get(self, runtime_id: str):
        contract = load_and_verify_runtime(self._prime_root, runtime_id)
        if getattr(contract, "schema_version", None) == 2:
            if (
                contract.kernel_env_id is None
                or contract.kernel_python_path is None
                or contract.kernel_python_version is None
            ):
                raise RuntimeUnavailable("kernel environment identity is missing")
            if self._verify_kernel is verify_kernel_python:
                verify_kernel_python_cached(
                    contract.kernel_env_id,
                    contract.kernel_python_path,
                    contract.kernel_python_version,
                )
            else:
                try:
                    st = contract.kernel_python_path.stat()
                except OSError as exc:
                    raise RuntimeUnavailable("kernel python cannot be statted") from exc
                cache_key = (
                    contract.kernel_env_id,
                    contract.kernel_python_path,
                    st.st_mtime_ns,
                    st.st_size,
                )
                if cache_key not in self._verified_kernels:
                    self._verify_kernel(contract.kernel_python_path, contract.kernel_python_version)
                    self._verified_kernels.add(cache_key)
        return contract


def build_configuration_service(
    prime_base_environment: Mapping[str, str],
    *,
    catalog: InstalledRuntimeCatalog | None = None,
) -> ConfigurationHttp:
    paths = resolve_runtime_paths()
    runtime_catalog = catalog if catalog is not None else InstalledRuntimeCatalog(paths.install_root / "prime")
    return ConfigurationHttp(runtime_catalog, prime_base_environment, paths.data_root)


async def _target_available(binding: RookBinding) -> bool:
    lock = PanelTargetLock(
        mode="panel_locked",
        host_generation_id=binding.host_generation_id,
        process_id=binding.route_process_id,
        document_serial_number=binding.rhino_document_serial,
    )
    instance = resolve_panel_target_instance(discover_instances(), lock)
    if instance is None:
        return False
    # Availability is a bounded snapshot, never a fallback to another document.
    async with asyncio.timeout(2), native_client(timeout=2, trust_env=False) as client:
        await _fetch_verified_panel_capabilities(client, instance, lock)
        host = instance.get("host") or "127.0.0.1"
        response = await client.get(
            f"http://{host}:{instance['port']}/document",
            params={"documentSerialNumber": binding.rhino_document_serial},
        )
        response.raise_for_status()
        payload = response.json()
        if not isinstance(payload, dict) or payload.get("success") is not True:
            return False
        data = payload.get("data")
        serial = data.get("documentSerialNumber") if isinstance(data, dict) else None
        return type(serial) is int and serial == binding.rhino_document_serial


def build_acp_manager(
    prime_base_environment: Mapping[str, str],
    *,
    rhino_process_id: int = 0,
) -> tuple[AcpConversationManager, bool]:
    runtime_paths = resolve_runtime_paths()
    data_paths = get_acp_data_paths(runtime_paths)
    data_paths.create_roots()
    catalog = InstalledRuntimeCatalog(runtime_paths.install_root / "prime")
    runtime_available = True
    try:
        catalog.latest()
    except RuntimeUnavailable:
        runtime_available = False
    base_env = {**prime_base_environment, "ROOK_DATA_DIR": str(runtime_paths.data_root)}
    daemon_manager = PrimeDaemonManager(
        data_root=runtime_paths.data_root,
        base_environment=base_env,
        rhino_pid=rhino_process_id,
    )
    factory_kwargs = (
        {"daemon_manager": daemon_manager}
        if "daemon_manager" in inspect.signature(DirectAcpProcessFactory).parameters
        else {}
    )
    manager_kwargs = (
        {"daemon_manager": daemon_manager}
        if "daemon_manager" in inspect.signature(AcpConversationManager).parameters
        else {}
    )
    manager = AcpConversationManager(
        AssociationStore(data_paths),
        catalog,
        DirectAcpProcessFactory(base_env, **factory_kwargs),
        PresentationCache(data_paths.presentation_root),
        target_available=_target_available,
        **manager_kwargs,
    )
    return manager, runtime_available


def _load_env() -> str | None:
    try:
        from dotenv import load_dotenv

        cwd = Path.cwd()
        repo_root = cwd.parent
        env_locations = [
            cwd / ".env",
            repo_root / ".env",
            repo_root / "autonomous_dev" / ".env",
        ]
        for env_path in env_locations:
            if env_path.exists():
                load_dotenv(env_path)
                return str(env_path)
        return None
    except ImportError:
        return None


def _parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run the Rook agent chat service.")
    parser.add_argument(
        "--port",
        type=int,
        default=0,
        help="Chat service port. Use 0 to let the OS choose a free port.",
    )
    parser.add_argument(
        "--include-gh-health",
        action="store_true",
        help="Include GH health in service health responses.",
    )
    parser.add_argument(
        "--owner",
        default="external",
        help="Ownership marker written to discovery/health for service selection.",
    )
    parser.add_argument(
        "--rhino-process-id",
        type=int,
        default=0,
        help="Owning Rhino process ID for multi-instance discovery scoping.",
    )
    parser.add_argument(
        "--rhino-process-start-utc",
        type=int,
        default=0,
        help="Owning Rhino process creation FILETIME UTC for fail-closed watchdog custody.",
    )
    return parser.parse_args()


async def _watch_owner_process(owner_handle: int) -> None:
    stop_event = create_manual_reset_event() if os.name == "nt" else None
    waiter: asyncio.Task[bool] | None = None
    try:
        if stop_event is None:
            return
        waiter = asyncio.create_task(asyncio.to_thread(wait_handle_or_event_sync, owner_handle, stop_event))
        signaled = await asyncio.shield(waiter)
        if signaled:
            logging.getLogger(__name__).info("Owning Rhino process exited; shutting down chat service.")
            await stop_chat_server()
    except asyncio.CancelledError:
        raise
    except Exception:
        logging.getLogger(__name__).exception("Owning Rhino watchdog failed; shutting down chat service.")
        await stop_chat_server()
    finally:
        set_event(stop_event)
        if waiter is not None:
            with contextlib.suppress(BaseException):
                await asyncio.shield(waiter)
        close_handle(stop_event)


async def _run_service(
    args: argparse.Namespace,
    loaded_env: str | None,
    prime_base_environment: Mapping[str, str],
    owner_handle: int | None = None,
) -> None:
    del loaded_env
    await start_chat_server(
        port=args.port,
        include_gh_health=args.include_gh_health,
        owner=args.owner,
        rhino_process_id=args.rhino_process_id,
        prime_base_environment=prime_base_environment,
    )
    watchdog_task = (
        asyncio.create_task(_watch_owner_process(owner_handle))
        if owner_handle is not None
        else None
    )
    try:
        await wait_for_chat_server()
    finally:
        if watchdog_task is not None:
            watchdog_task.cancel()
            await asyncio.gather(watchdog_task, return_exceptions=True)
        await stop_chat_server()


def main() -> None:
    prime_base_environment = MappingProxyType(
        {key: value for key, value in os.environ.items() if key.upper() != "ROOK_SESSION_NONCE"}
    )
    log_file = os.environ.get("ROOK_LOG_FILE")
    log_handlers: list[logging.Handler] = []
    if log_file:
        log_handlers.append(logging.FileHandler(log_file, encoding="utf-8"))
    else:
        log_handlers.append(logging.StreamHandler())
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        handlers=log_handlers,
    )
    args = _parse_args()
    owner_handle: int | None = None
    rhino_start_utc = int(getattr(args, "rhino_process_start_utc", 0) or 0)
    rhino_pid = int(getattr(args, "rhino_process_id", 0) or 0)
    owner = getattr(args, "owner", "external")
    if os.name == "nt" and (owner == "rhino-panel" or rhino_start_utc > 0):
        try:
            owner_handle = open_verified_owner_process(
                rhino_pid,
                rhino_start_utc,
            )
        except OwnerProcessUnavailable as exc:
            logging.getLogger(__name__).error("Refusing chat service startup without live Rhino owner: %s", exc)
            raise SystemExit(1) from exc
    sys.dont_write_bytecode = True
    loaded_env = _load_env()
    try:
        asyncio.run(_run_service(args, loaded_env, prime_base_environment, owner_handle=owner_handle))
    finally:
        close_handle(owner_handle)


if __name__ == "__main__":
    main()
