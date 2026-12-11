"""Windows creation-time Job Object, handle-list isolation, owner watchdog, and private daemon tests."""

from __future__ import annotations

import asyncio
import json
import os
import shutil
import subprocess
import sys
import threading
import time
from pathlib import Path

import pytest

from rook.agent.chat import prime_runtime, prime_runtime_artifact as artifact
from rook.agent.chat.prime_daemon import PrimeDaemonManager
from rook.agent.chat.win32_job_launcher import (
    OwnerProcessUnavailable,
    close_handle,
    get_process_creation_time_filetime,
    open_verified_owner_process,
    spawn_job_scoped_process,
    wait_process_pid_gone,
)

REPO_ROOT = Path(__file__).resolve().parents[2]
STAGED_V2_ROOT = REPO_ROOT / "installer/runtime/prime/staging/rook-acp-v2-6ddc30e2"
STAGED_V2_META = REPO_ROOT / "installer/runtime/prime/staging/v0.10.8-kernel-metadata.json"

pytestmark = pytest.mark.skipif(os.name != "nt", reason="Windows-only Job and handle custody tests")


@pytest.mark.asyncio
async def test_job_close_kills_parent_and_spawned_grandchild(tmp_path: Path) -> None:
    child_script = tmp_path / "spawn_tree.py"
    child_script.write_text(
        "import subprocess, sys, time\n"
        "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])\n"
        "print(p.pid, flush=True)\n"
        "time.sleep(60)\n",
        encoding="utf-8",
    )
    proc = spawn_job_scoped_process(
        [sys.executable, "-u", str(child_script)],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    grandchild_pid: int | None = None
    try:
        assert proc.stdout is not None
        line = await asyncio.wait_for(proc.stdout.readline(), timeout=10.0)
        grandchild_pid = int(line.decode().strip())
        assert wait_process_pid_gone(proc.pid, 0.05) == "live"
        assert wait_process_pid_gone(grandchild_pid, 0.05) == "live"
    finally:
        proc.close()

    assert wait_process_pid_gone(proc.pid, 5.0, proc.process_start_id) == "gone"
    assert grandchild_pid is not None
    assert wait_process_pid_gone(grandchild_pid, 5.0) == "gone"


@pytest.mark.asyncio
async def test_overlapping_handle_list_isolation_delivers_immediate_eof(tmp_path: Path) -> None:
    loop = asyncio.get_running_loop()
    short_pipes_ready = threading.Event()
    holder_created = threading.Event()

    def holder_pre_create() -> None:
        assert short_pipes_ready.wait(timeout=5.0)

    def holder_post_create() -> None:
        holder_created.set()

    def short_pre_create() -> None:
        short_pipes_ready.set()
        assert holder_created.wait(timeout=5.0)

    def spawn_holder():
        return spawn_job_scoped_process(
            [sys.executable, "-c", "import time; print('holder-ready', flush=True); time.sleep(30)"],
            cwd=tmp_path,
            env=os.environ,
            capture_stdio=True,
            loop=loop,
            pre_create_hook=holder_pre_create,
            post_create_hook=holder_post_create,
        )

    def spawn_short():
        return spawn_job_scoped_process(
            [sys.executable, "-c", "print('short-done', flush=True)"],
            cwd=tmp_path,
            env=os.environ,
            capture_stdio=True,
            loop=loop,
            pre_create_hook=short_pre_create,
        )

    # Guarantee holder executes CreateProcessW while short's inheritable pipe handles are open in parent.
    holder, short = await asyncio.gather(
        asyncio.to_thread(spawn_holder),
        asyncio.to_thread(spawn_short),
    )
    try:
        assert holder.stdout is not None
        ready = await asyncio.wait_for(holder.stdout.readline(), timeout=10.0)
        assert ready.strip() == b"holder-ready"

        assert short.stdout is not None
        t0 = time.monotonic()
        output = await asyncio.wait_for(short.stdout.read(), timeout=3.0)
        elapsed = time.monotonic() - t0
        assert output.strip() == b"short-done"
        assert elapsed < 3.0
        assert await asyncio.wait_for(short.wait(), timeout=3.0) == 0
    finally:
        short.close()
        holder.close()


@pytest.mark.asyncio
async def test_open_verified_owner_process_enforces_liveness_and_creation_time(tmp_path: Path) -> None:
    proc = spawn_job_scoped_process(
        [sys.executable, "-c", "import time; print('up', flush=True); time.sleep(30)"],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    verified_handle = None
    try:
        assert proc.stdout is not None
        await asyncio.wait_for(proc.stdout.readline(), timeout=10.0)
        verified_handle = open_verified_owner_process(proc.pid, proc.creation_time_filetime)
        assert get_process_creation_time_filetime(verified_handle) == proc.creation_time_filetime

        with pytest.raises(OwnerProcessUnavailable):
            open_verified_owner_process(proc.pid, proc.creation_time_filetime + 1)
    finally:
        close_handle(verified_handle)
        proc.close()

    assert wait_process_pid_gone(proc.pid, 5.0, proc.process_start_id) == "gone"
    with pytest.raises(OwnerProcessUnavailable):
        open_verified_owner_process(proc.pid, proc.creation_time_filetime)


@pytest.mark.asyncio
@pytest.mark.skipif(
    not STAGED_V2_ROOT.exists() or not STAGED_V2_META.exists(),
    reason="Staged v2 Prime runtime is not present under installer/runtime/prime/staging",
)
async def test_private_daemon_manager_real_binary_lifecycle(tmp_path: Path) -> None:
    kmeta = json.loads(STAGED_V2_META.read_text(encoding="utf-8-sig"))
    staged_runtimes = list((STAGED_V2_ROOT / "runtimes").glob("[A-F0-9]" * 64))
    assert len(staged_runtimes) == 1
    src_runtime = staged_runtimes[0]
    runtime_id = src_runtime.name

    install_root = tmp_path / "install" / "prime"
    dst_runtime = install_root / "runtimes" / runtime_id
    shutil.copytree(src_runtime, dst_runtime)

    kernel_env_id = kmeta["kernelEnvId"]
    kernel_lock_sha = kmeta["kernelLockSha256"]
    kernel_root = install_root / "kernel-venvs" / kernel_env_id
    (kernel_root / "Scripts").mkdir(parents=True)
    # Only metadata + direct python.exe check runs in load_and_verify_runtime.
    (kernel_root / "Scripts/python.exe").write_bytes(b"kernel python fixture")
    artifact.write_kernel_env_manifest(
        kernel_root,
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=kernel_lock_sha,
    )

    contract = prime_runtime.load_and_verify_runtime(install_root, runtime_id)
    assert contract.schema_version == 2
    assert prime_runtime.supports_configuration(contract)

    data_root = tmp_path / "data"
    data_root.mkdir(parents=True)
    manager = PrimeDaemonManager(
        data_root=data_root,
        base_environment={"PATH": os.environ.get("PATH", ""), "PRIME_TEAM_ID": "leaked-ambient"},
        service_instance_id="testsvc",
        rhino_pid=os.getpid(),
        kernel_probe=lambda _contract: None,
    )
    gen = await manager.ensure_running(contract)
    try:
        assert manager.is_generation_live(gen)
        assert gen.process.returncode is None
        assert gen.environment.get("PRIME_TEAM_ID") is None
        assert gen.environment["PRIME_AGENT_CODING_AGENT_DIR"] == str(data_root / "prime-config")
        assert gen.environment["PRIME_AGENT_DAEMON_STATE_DIR"] == str(gen.daemon_state_dir)
        # Ensure prime-config only ever contains admitted configuration files (never logs/, models/, leases/).
        assert {p.name for p in (data_root / "prime-config").iterdir()} <= {
            "auth.json",
            "settings.json",
            "models.json",
        }
        from rook.agent.chat.configuration_storage import admit_configuration_storage
        admit_configuration_storage(data_root / "prime-config")
        # Calling ensure_running again reuses the live generation.
        same = await manager.ensure_running(contract)
        assert same is gen
    finally:
        await manager.shutdown()

    assert not manager.is_generation_live(gen)
    assert wait_process_pid_gone(gen.process.pid, 5.0, gen.process.process_start_id) == "gone"


@pytest.mark.asyncio
@pytest.mark.skipif(
    not STAGED_V2_ROOT.exists() or not STAGED_V2_META.exists(),
    reason="Staged v2 Prime runtime is not present under installer/runtime/prime/staging",
)
async def test_real_v2_acp_bridge_initialize_and_clean_retire(tmp_path: Path) -> None:
    from rook.agent.chat.acp_process import OwnedAcpProcess, PrimeLaunch
    from rook.agent.chat.acp_storage import OpenClaim

    kmeta = json.loads(STAGED_V2_META.read_text(encoding="utf-8-sig"))
    staged_runtimes = list((STAGED_V2_ROOT / "runtimes").glob("[A-F0-9]" * 64))
    assert len(staged_runtimes) == 1
    src_runtime = staged_runtimes[0]
    runtime_id = src_runtime.name

    install_root = tmp_path / "install" / "prime"
    shutil.copytree(src_runtime, install_root / "runtimes" / runtime_id)

    kernel_env_id = kmeta["kernelEnvId"]
    kernel_lock_sha = kmeta["kernelLockSha256"]
    kernel_root = install_root / "kernel-venvs" / kernel_env_id
    (kernel_root / "Scripts").mkdir(parents=True)
    (kernel_root / "Scripts/python.exe").write_bytes(b"kernel python fixture")
    artifact.write_kernel_env_manifest(
        kernel_root,
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=kernel_lock_sha,
    )

    contract = prime_runtime.load_and_verify_runtime(install_root, runtime_id)
    data_root = tmp_path / "data"
    data_root.mkdir(parents=True)
    workdir = tmp_path / "workspace"
    workdir.mkdir()
    session_path = tmp_path / "sessions/live.jsonl"
    session_path.parent.mkdir(parents=True)

    manager = PrimeDaemonManager(
        data_root=data_root,
        base_environment={"PATH": os.environ.get("PATH", "")},
        service_instance_id="acpbridge",
        rhino_pid=os.getpid(),
        kernel_probe=lambda _contract: None,
    )
    gen = await manager.ensure_running(contract)
    claim = OpenClaim.acquire(tmp_path / "claims", str(session_path))
    proc = None
    try:
        argv = prime_runtime.build_prime_argv(
            contract,
            session_path,
            None,
            None,
            False,
            daemon_socket=gen.daemon_socket,
        )
        env = prime_runtime.build_prime_v2_env(
            {"PATH": os.environ.get("PATH", "")},
            contract,
            data_root=data_root,
            daemon_state_dir=gen.daemon_state_dir,
            daemon_cache_dir=gen.daemon_cache_dir,
            daemon_socket=gen.daemon_socket,
        )
        launch = PrimeLaunch(
            argv=argv,
            environment=env,
            cwd=workdir,
            schema_version=2,
            daemon_generation_id=gen.generation_id,
        )
        proc = await OwnedAcpProcess.start(launch, claim, launch_generation=1)
        init = await proc.initialize()
        assert init.image_supported is True
        sid = await proc.new_session(cwd=workdir, mcp_servers=[])
        assert sid
        assert session_path.exists()
        assert set(proc.client.effective_settings) == {"provider", "model", "reasoning"}
        retired = await proc.retire(send_close=True, release_claim=True)
        assert retired.child_exit_observed is True
        assert retired.worker_exit_confirmed is True
        assert retired.worker_pid is not None and retired.worker_pid > 0
        assert retired.worker_process_state == "gone"
        assert retired.clean is True
        assert not claim.path.exists()
        from rook.agent.chat.configuration_storage import admit_configuration_storage
        admit_configuration_storage(data_root / "prime-config")
        assert {p.name for p in (data_root / "prime-config").iterdir()} <= {
            "auth.json",
            "settings.json",
            "models.json",
        }
    finally:
        if proc is not None and proc._retirement_result is None:
            await proc.retire(send_close=False, release_claim=True)
        await manager.shutdown()


@pytest.mark.asyncio
@pytest.mark.skipif(
    not STAGED_V2_ROOT.exists() or not STAGED_V2_META.exists(),
    reason="Staged v2 Prime runtime is not present under installer/runtime/prime/staging",
)
async def test_real_v2_configuration_stdio_status_and_prime_config_custody(tmp_path: Path) -> None:
    from rook.agent.chat.configuration_process import PrimeConfigurationOperation
    from rook.agent.chat.configuration_protocol import ConfigurationBegin
    from rook.agent.chat.configuration_storage import admit_configuration_storage

    kmeta = json.loads(STAGED_V2_META.read_text(encoding="utf-8-sig"))
    staged_runtimes = list((STAGED_V2_ROOT / "runtimes").glob("[A-F0-9]" * 64))
    assert len(staged_runtimes) == 1
    src_runtime = staged_runtimes[0]
    runtime_id = src_runtime.name

    install_root = tmp_path / "install" / "prime"
    shutil.copytree(src_runtime, install_root / "runtimes" / runtime_id)

    kernel_env_id = kmeta["kernelEnvId"]
    kernel_lock_sha = kmeta["kernelLockSha256"]
    kernel_root = install_root / "kernel-venvs" / kernel_env_id
    (kernel_root / "Scripts").mkdir(parents=True)
    (kernel_root / "Scripts/python.exe").write_bytes(b"kernel python fixture")
    artifact.write_kernel_env_manifest(
        kernel_root,
        kernel_env_id=kernel_env_id,
        kernel_lock_sha256=kernel_lock_sha,
    )

    contract = prime_runtime.load_and_verify_runtime(install_root, runtime_id)
    data_root = tmp_path / "data"
    data_root.mkdir(parents=True)
    events: list[dict] = []

    async def emit(record: dict) -> None:
        events.append(record)

    begin = ConfigurationBegin("11111111111111111111111111111111", "status", {})
    operation = PrimeConfigurationOperation(
        contract,
        begin,
        {
            "PATH": os.environ.get("PATH", ""),
            "OPENAI_API_KEY": "sk-leaked",
            "PRIME_TEAM_ID": "team-leaked",
        },
        data_root,
    )
    settlement = await operation.run(emit)
    assert settlement.exit_code == 0
    assert settlement.cleanup == "exited"
    assert settlement.failure_code is None
    assert settlement.result is not None
    assert settlement.result.outcome == "completed"
    assert settlement.result.code == "ok"
    admit_configuration_storage(data_root / "prime-config")
    assert {p.name for p in (data_root / "prime-config").iterdir()} <= {
        "auth.json",
        "settings.json",
        "models.json",
    }


@pytest.mark.asyncio
async def test_service_main_watchdog_triggers_stop_on_owner_exit(tmp_path: Path, monkeypatch) -> None:
    from rook.agent.chat import service_main

    proc = spawn_job_scoped_process(
        [sys.executable, "-c", "import time; print('owner-up', flush=True); time.sleep(30)"],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    stopped = asyncio.Event()

    async def fake_stop_chat_server() -> None:
        stopped.set()

    monkeypatch.setattr(service_main, "stop_chat_server", fake_stop_chat_server)
    owner_handle = None
    watch_task = None
    try:
        assert proc.stdout is not None
        await asyncio.wait_for(proc.stdout.readline(), timeout=10.0)
        owner_handle = open_verified_owner_process(proc.pid, proc.creation_time_filetime)
        watch_task = asyncio.create_task(service_main._watch_owner_process(owner_handle))
        proc.terminate()
        await asyncio.wait_for(stopped.wait(), timeout=3.0)
        await asyncio.wait_for(watch_task, timeout=3.0)
    finally:
        if watch_task is not None and not watch_task.done():
            watch_task.cancel()
            await asyncio.gather(watch_task, return_exceptions=True)
        close_handle(owner_handle)
        proc.close()

    with pytest.raises(OwnerProcessUnavailable):
        open_verified_owner_process(proc.pid, proc.creation_time_filetime)


@pytest.mark.asyncio
async def test_pipe_writer_backpressure_does_not_block_event_loop(tmp_path: Path) -> None:
    proc = spawn_job_scoped_process(
        [
            sys.executable,
            "-c",
            "import sys, time; time.sleep(0.35); data = sys.stdin.buffer.read(262144); print(len(data), flush=True)",
        ],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    try:
        assert proc.stdin is not None and proc.stdout is not None
        timer_ticks: list[float] = []
        stop_ticks = False

        async def tick_loop() -> None:
            while not stop_ticks:
                timer_ticks.append(time.monotonic())
                await asyncio.sleep(0.02)

        ticker = asyncio.create_task(tick_loop())
        try:
            t0 = time.monotonic()
            proc.stdin.write(b"x" * 262144)
            write_elapsed = time.monotonic() - t0
            assert write_elapsed < 0.05

            drain_task = asyncio.create_task(proc.stdin.drain())
            await asyncio.sleep(0.18)
            assert len(timer_ticks) >= 4
            gaps = [b - a for a, b in zip(timer_ticks, timer_ticks[1:])]
            assert max(gaps) < 0.12

            await asyncio.wait_for(drain_task, timeout=3.0)
            proc.stdin.write_eof()
            line = await asyncio.wait_for(proc.stdout.readline(), timeout=3.0)
            assert int(line.decode().strip()) == 262144
        finally:
            stop_ticks = True
            await asyncio.gather(ticker, return_exceptions=True)
    finally:
        proc.close()


@pytest.mark.asyncio
async def test_daemon_startup_cancellation_terminates_spawned_daemon(tmp_path: Path, monkeypatch) -> None:
    from rook.agent.chat import prime_daemon
    from .test_chat_prime_runtime import PAYLOAD_V2, materialize_v2

    install_root = tmp_path / "prime"
    kernel_id = "C" * 64
    lock_sha = "D" * 64
    kernel_root = install_root / "kernel-venvs" / kernel_id
    (kernel_root / "Scripts").mkdir(parents=True)
    (kernel_root / "Scripts/python.exe").write_bytes(b"fixture")
    artifact.write_kernel_env_manifest(kernel_root, kernel_env_id=kernel_id, kernel_lock_sha256=lock_sha)
    incoming, runtime_id = materialize_v2(
        install_root / ".incoming/v2",
        files=PAYLOAD_V2,
        kernel_env_id=kernel_id,
        kernel_lock_sha256=lock_sha,
    )
    artifact.promote_incoming_runtime(incoming, install_root)
    contract = prime_runtime.load_and_verify_runtime(install_root, runtime_id)

    spawned: list = []
    ready_entered = asyncio.Event()

    async def fake_spawn(argv, *, cwd, env, capture_stdio=False, **_kwargs):
        del argv, capture_stdio
        proc = spawn_job_scoped_process(
            [sys.executable, "-c", "import time; time.sleep(30)"],
            cwd=cwd,
            env=env,
            capture_stdio=False,
        )
        spawned.append(proc)
        return proc

    async def never_ready(*_args, **_kwargs):
        ready_entered.set()
        await asyncio.Future()

    monkeypatch.setattr(prime_daemon, "spawn_job_scoped_process_async", fake_spawn)
    data_root = tmp_path / "data"
    data_root.mkdir()
    manager = PrimeDaemonManager(
        data_root=data_root,
        base_environment={"PATH": os.environ.get("PATH", "")},
        kernel_probe=lambda _contract: None,
    )
    monkeypatch.setattr(manager, "_poll_ping_ready", never_ready)

    task = asyncio.create_task(manager.ensure_running(contract))
    await asyncio.wait_for(ready_entered.wait(), timeout=3.0)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task

    assert len(spawned) == 1
    assert manager.current_generation(runtime_id) is None
    assert wait_process_pid_gone(spawned[0].pid, 5.0, spawned[0].process_start_id) == "gone"


@pytest.mark.asyncio
async def test_owner_watchdog_cancellation_and_process_close_unblock_promptly(tmp_path: Path, monkeypatch) -> None:
    from types import SimpleNamespace
    from rook.agent.chat import service_main

    proc = spawn_job_scoped_process(
        [sys.executable, "-c", "import time; print('up', flush=True); time.sleep(30)"],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    owner_handle = None
    try:
        assert proc.stdout is not None
        await asyncio.wait_for(proc.stdout.readline(), timeout=10.0)
        owner_handle = open_verified_owner_process(proc.pid, proc.creation_time_filetime)

        watch_task = asyncio.create_task(service_main._watch_owner_process(owner_handle))
        await asyncio.sleep(0.05)
        watch_task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await asyncio.wait_for(watch_task, timeout=2.0)

        wait_task = asyncio.create_task(proc.wait())
        await asyncio.sleep(0.05)
        proc.close()
        await asyncio.wait_for(wait_task, timeout=2.0)
        assert wait_process_pid_gone(proc.pid, 5.0, proc.process_start_id) == "gone"
    finally:
        close_handle(owner_handle)
        proc.close()

    # rhino-panel with both owner args omitted must still fail closed.
    monkeypatch.setattr(
        service_main,
        "_parse_args",
        lambda: SimpleNamespace(port=0, include_gh_health=False, owner="rhino-panel", rhino_process_id=0, rhino_process_start_utc=0),
    )
    with pytest.raises(SystemExit) as exc_info:
        service_main.main()
    assert exc_info.value.code == 1


@pytest.mark.asyncio
async def test_poll_ping_ready_rejects_missing_supervisor_start_id(tmp_path: Path, monkeypatch) -> None:
    data_root = tmp_path / "data"
    data_root.mkdir()
    manager = PrimeDaemonManager(
        data_root=data_root,
        base_environment={"PATH": os.environ.get("PATH", "")},
        ready_timeout_seconds=1.0,
    )

    class LiveProc:
        pid = 1234
        process_start_id = "win:999"
        returncode = None

    async def fake_ctl(*_args, **_kwargs):
        return 0, {"reachable": True, "supervisorPid": 1234, "supervisorProcessStartId": None}

    monkeypatch.setattr(manager, "_run_daemon_ctl", fake_ctl)
    with pytest.raises(prime_runtime.RuntimeUnavailable, match="daemon identity mismatch"):
        await manager._poll_ping_ready(
            prime_runtime.PrimeRuntimeContract(
                schema_version=2,
                runtime_id="A" * 64,
                platform="windows",
                architecture="amd64",
                upstream_commit="u",
                compatibility_patch_commit="c",
                manifest_sha256="A" * 64,
                acp_protocol_version=1,
                python_acp_sdk_version="0.12.1",
                executable_path=tmp_path / "prime-agent.exe",
                goal_skill_path=tmp_path / "goal",
                rook_skill_path=tmp_path / "rook",
                rook_skill_manifest_sha256="B" * 64,
                rook_skill_system_prompt="p",
                uv_version=None,
                uv_executable_path=None,
                prime_agent_runtime_path=tmp_path / "rt",
                prime_agent_runtime_manifest_sha256="C" * 64,
                claim_key_version=1,
            ),
            LiveProc(),  # type: ignore[arg-type]
            r"\\.\pipe\test",
            {},
        )


@pytest.mark.asyncio
async def test_damaged_kernel_python_rejected_and_working_kernel_cached(tmp_path: Path) -> None:
    from rook.agent.chat.service_main import InstalledRuntimeCatalog
    from .test_chat_prime_runtime import PAYLOAD_V2, materialize_v2

    install_root = tmp_path / "prime"
    kernel_id = "E" * 64
    lock_sha = "F" * 64
    kernel_root = install_root / "kernel-venvs" / kernel_id
    (kernel_root / "Scripts").mkdir(parents=True)
    kernel_py = kernel_root / "Scripts/python.exe"
    kernel_py.write_bytes(b"damaged python text")
    artifact.write_kernel_env_manifest(kernel_root, kernel_env_id=kernel_id, kernel_lock_sha256=lock_sha)

    incoming, runtime_id = materialize_v2(
        install_root / ".incoming/v2",
        files=PAYLOAD_V2,
        kernel_env_id=kernel_id,
        kernel_lock_sha256=lock_sha,
    )
    artifact.promote_incoming_runtime(incoming, install_root)

    catalog = InstalledRuntimeCatalog(install_root)
    with pytest.raises(prime_runtime.RuntimeUnavailable, match="kernel python verification failed"):
        catalog.get(runtime_id)

    data_root = tmp_path / "data"
    data_root.mkdir()
    manager = PrimeDaemonManager(
        data_root=data_root,
        base_environment={"PATH": os.environ.get("PATH", "")},
    )
    contract_unprobed = prime_runtime.load_and_verify_runtime(install_root, runtime_id)
    with pytest.raises(prime_runtime.RuntimeUnavailable, match="kernel python verification failed"):
        await manager.ensure_running(contract_unprobed)

    # Real isolated interpreter probe verifies version and `rlm.repl`, then caches per identity/stat.
    venv_root = tmp_path / "real-venv"
    subprocess.run([sys.executable, "-m", "venv", "--without-pip", str(venv_root)], check=True)
    rlm_dir = venv_root / "Lib/site-packages/rlm"
    rlm_dir.mkdir(parents=True, exist_ok=True)
    (rlm_dir / "__init__.py").write_text("", encoding="utf-8")
    (rlm_dir / "repl.py").write_text("READY = True\n", encoding="utf-8")
    py_ver = f"{sys.version_info[0]}.{sys.version_info[1]}.{sys.version_info[2]}"
    prime_runtime.verify_kernel_python(venv_root / "Scripts/python.exe", py_ver)

    probe_calls: list[Path] = []
    cached_catalog = InstalledRuntimeCatalog(
        install_root,
        verify_kernel=lambda path, _ver: probe_calls.append(path),
    )
    cached_catalog.get(runtime_id)
    cached_catalog.get(runtime_id)
    assert probe_calls == [kernel_py.resolve()]


@pytest.mark.asyncio
async def test_pipe_writer_back_to_back_drain_and_graceful_eof_preserve_all_bytes(tmp_path: Path) -> None:
    proc = spawn_job_scoped_process(
        [
            sys.executable,
            "-c",
            "import sys, time; time.sleep(0.25); data = sys.stdin.buffer.read(); print(len(data), flush=True)",
        ],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    try:
        assert proc.stdin is not None and proc.stdout is not None
        first_chunk = b"a" * 4096
        second_chunk = b"b" * 262144
        proc.stdin.write(first_chunk)
        await asyncio.sleep(0.02)
        proc.stdin.write(second_chunk)
        await asyncio.wait_for(proc.stdin.drain(), timeout=5.0)
        assert proc.stdin.transport.get_write_buffer_size() == 0

        # Immediate write_eof() + close() must preserve all written data.
        trailing = b"c" * 16384
        proc.stdin.write(trailing)
        proc.stdin.write_eof()
        proc.stdin.close()
        await asyncio.wait_for(proc.stdin.wait_closed(), timeout=5.0)
        line = await asyncio.wait_for(proc.stdout.readline(), timeout=5.0)
        assert int(line.decode().strip()) == len(first_chunk) + len(second_chunk) + len(trailing)
    finally:
        proc.close()


@pytest.mark.asyncio
async def test_pipe_writer_abort_unblocks_stalled_writer_and_job_close_race(tmp_path: Path) -> None:
    proc = spawn_job_scoped_process(
        [sys.executable, "-c", "import time; time.sleep(30)"],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    try:
        assert proc.stdin is not None
        proc.stdin.write(b"x" * 262144)
        await asyncio.sleep(0.05)
        proc.stdin.transport.abort()
        await asyncio.wait_for(proc.stdin.wait_closed(), timeout=2.0)
    finally:
        proc.close()

    # Forced abort after write_eof() with pending bytes must fail awaiting drain().
    proc2 = spawn_job_scoped_process(
        [sys.executable, "-c", "import time; time.sleep(30)"],
        cwd=tmp_path,
        env=os.environ,
        capture_stdio=True,
    )
    try:
        assert proc2.stdin is not None
        proc2.stdin.write(b"z" * 262144)
        drain_task = asyncio.create_task(proc2.stdin.drain())
        await asyncio.sleep(0.05)
        proc2.stdin.write_eof()
        proc2.stdin.transport.abort()
        with pytest.raises(BrokenPipeError):
            await asyncio.wait_for(drain_task, timeout=2.0)
        await asyncio.wait_for(proc2.stdin.wait_closed(), timeout=2.0)
    finally:
        proc2.close()

    # Rapid concurrent wait() vs close() iterations with confirmed active native waiter.
    for _ in range(8):
        p = spawn_job_scoped_process(
            [sys.executable, "-c", "import time; time.sleep(5)"],
            cwd=tmp_path,
            env=os.environ,
            capture_stdio=False,
        )
        wait_task = asyncio.create_task(p.wait())
        deadline = time.monotonic() + 2.0
        while not p._wait_active and time.monotonic() < deadline:
            await asyncio.sleep(0.002)
        assert p._wait_active is True
        p.close()
        await asyncio.wait_for(wait_task, timeout=2.0)


@pytest.mark.asyncio
async def test_cancelled_spawn_during_thread_execution_cleans_up_child_without_loop_callback(tmp_path: Path) -> None:
    from rook.agent.chat.win32_job_launcher import spawn_job_scoped_process_async

    pid_file = tmp_path / "spawned.pid"
    child_started = threading.Event()
    allow_return = threading.Event()

    def post_create() -> None:
        deadline = time.monotonic() + 5.0
        while time.monotonic() < deadline:
            if pid_file.exists() and pid_file.read_text(encoding="utf-8").strip():
                child_started.set()
                break
            time.sleep(0.01)
        allow_return.wait(timeout=5.0)

    spawn_task = asyncio.create_task(
        spawn_job_scoped_process_async(
            [
                sys.executable,
                "-c",
                f"import os, pathlib, time; pathlib.Path({str(pid_file)!r}).write_text(str(os.getpid()), encoding='utf-8'); time.sleep(30)",
            ],
            cwd=tmp_path,
            env=os.environ,
            capture_stdio=False,
            post_create_hook=post_create,
        )
    )
    try:
        deadline = time.monotonic() + 5.0
        while not child_started.is_set():
            if spawn_task.done():
                spawn_task.result()
                pytest.fail("spawn_task finished unexpectedly before child wrote PID")
            if time.monotonic() >= deadline:
                pytest.fail("timed out waiting for child process to write PID marker")
            await asyncio.sleep(0.01)
        spawn_task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await asyncio.wait_for(spawn_task, timeout=2.0)
    finally:
        allow_return.set()
        if spawn_task.done() and not spawn_task.cancelled() and spawn_task.exception() is None:
            proc = spawn_task.result()
            proc.terminate()
            proc.close()

    child_pid = int(pid_file.read_text(encoding="utf-8").strip())
    assert wait_process_pid_gone(child_pid, 5.0) == "gone"


@pytest.mark.asyncio
async def test_kernel_probe_cache_and_nonblocking_health_endpoint(tmp_path: Path, monkeypatch) -> None:
    from aiohttp.test_utils import TestClient, TestServer
    from rook.agent.chat import server

    fake_py = tmp_path / "Scripts/python.exe"
    fake_py.parent.mkdir(parents=True)
    fake_py.write_bytes(b"damaged")
    probe_calls = 0

    def failing_probe(_path, _ver, *, timeout=5.0):
        nonlocal probe_calls
        del timeout
        probe_calls += 1
        raise prime_runtime.RuntimeUnavailable("kernel python verification failed")

    monkeypatch.setattr(prime_runtime, "verify_kernel_python", failing_probe)
    kernel_id = "F" * 63 + "1"
    with pytest.raises(prime_runtime.RuntimeUnavailable):
        prime_runtime.verify_kernel_python_cached(kernel_id, fake_py, "3.11.9")
    with pytest.raises(prime_runtime.RuntimeUnavailable):
        prime_runtime.verify_kernel_python_cached(kernel_id, fake_py, "3.11.9")
    assert probe_calls == 1

    # Concurrent cold probes on the same cache key share a single execution.
    concurrent_calls = 0
    probe_barrier = threading.Barrier(2, timeout=5.0)
    probe_started = threading.Event()

    def slow_passing_probe(_path, _ver, *, timeout=5.0):
        nonlocal concurrent_calls
        del timeout
        concurrent_calls += 1
        probe_started.set()
        time.sleep(0.15)

    monkeypatch.setattr(prime_runtime, "verify_kernel_python", slow_passing_probe)
    concurrent_key = "F" * 63 + "2"

    def run_cold_probe() -> None:
        probe_barrier.wait()
        prime_runtime.verify_kernel_python_cached(concurrent_key, fake_py, "3.11.9")

    await asyncio.gather(
        asyncio.to_thread(run_cold_probe),
        asyncio.to_thread(run_cold_probe),
    )
    assert concurrent_calls == 1

    class SlowConfig:
        def available(self) -> bool:
            time.sleep(0.25)
            return True

        async def shutdown(self) -> None:
            return None

    class MinimalManager:
        async def shutdown(self):
            return ()

    app = server.create_chat_app(MinimalManager(), expected_nonce="health-nonce", configuration=SlowConfig())  # type: ignore[arg-type]
    client = TestClient(TestServer(app))
    await client.start_server()
    timer_ticks: list[float] = []
    stop_ticks = False

    async def ticker() -> None:
        while not stop_ticks:
            timer_ticks.append(time.monotonic())
            await asyncio.sleep(0.02)

    tick_task = asyncio.create_task(ticker())
    try:
        response = await client.get("/agent/chat/health", headers={"X-Rook-Session": "health-nonce"})
        assert response.status == 200
        payload = await response.json()
        assert payload["configurationAvailable"] is True
        gaps = [b - a for a, b in zip(timer_ticks, timer_ticks[1:])]
        assert len(timer_ticks) >= 5
        assert max(gaps) < 0.12
    finally:
        stop_ticks = True
        await asyncio.gather(tick_task, return_exceptions=True)
        await client.close()


@pytest.mark.asyncio
async def test_shutdown_waits_for_cancelled_native_spawn_disposal_before_daemon_shutdown(tmp_path: Path) -> None:
    from rook.agent.chat.acp_conversation import (
        AcpConversationManager,
        CreateConversationRequest,
    )
    from rook.agent.chat.acp_presentation import PresentationCache
    from rook.agent.chat.acp_storage import AssociationStore
    from rook.agent.chat.win32_job_launcher import spawn_job_scoped_process_async
    from .test_chat_acp_conversation import FakeRuntimeCatalog, _binding, _contract, _paths

    events: list[str] = []
    pid_file = tmp_path / "mgr-spawned.pid"
    child_started = threading.Event()
    allow_return = threading.Event()

    def post_create() -> None:
        deadline = time.monotonic() + 5.0
        while time.monotonic() < deadline:
            if pid_file.exists() and pid_file.read_text(encoding="utf-8").strip():
                child_started.set()
                break
            time.sleep(0.01)
        allow_return.wait(timeout=5.0)

    class NativeSpawnLaunch:
        async def start(self, _claim, *, launch_generation: int):
            del launch_generation
            return await spawn_job_scoped_process_async(
                [
                    sys.executable,
                    "-c",
                    f"import os, pathlib, time; pathlib.Path({str(pid_file)!r}).write_text(str(os.getpid()), encoding='utf-8'); time.sleep(30)",
                ],
                cwd=tmp_path,
                env=os.environ,
                capture_stdio=False,
                post_create_hook=post_create,
            )

    class NativeSpawnFactory:
        def prepare(self, _contract, _association, _reopen):
            return NativeSpawnLaunch()

    class FakeDaemonManager:
        def register_exit_callback(self, _cb):
            return None

        async def shutdown(self):
            events.append("daemon_shutdown")

    paths = _paths(tmp_path / "mgr")
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        NativeSpawnFactory(),
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    saved = tmp_path / "saved-native-cancel"
    saved.mkdir()

    create_task = asyncio.create_task(manager.create(CreateConversationRequest(_binding(), str(saved), None, None)))
    try:
        deadline = time.monotonic() + 5.0
        while not child_started.is_set():
            if create_task.done():
                create_task.result()
                pytest.fail("create_task finished before child wrote PID")
            if time.monotonic() >= deadline:
                pytest.fail("timed out waiting for child PID")
            await asyncio.sleep(0.01)
        create_task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await asyncio.wait_for(create_task, timeout=2.0)

        shutdown_task = asyncio.create_task(manager.shutdown())
        await asyncio.sleep(0.05)
        assert events == []
        assert not shutdown_task.done()
    finally:
        allow_return.set()

    await asyncio.wait_for(shutdown_task, timeout=5.0)
    assert events == ["daemon_shutdown"]
    child_pid = int(pid_file.read_text(encoding="utf-8").strip())
    assert wait_process_pid_gone(child_pid, 5.0) == "gone"
