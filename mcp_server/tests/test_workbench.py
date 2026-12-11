import asyncio
import os
import sys
from unittest.mock import AsyncMock, patch

import pytest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from rook import workbench
from rook import registry
from rook import artifacts
from rook import targeting
from rook.runtime_harness import DiscoveryError, DiscoveryFailureReason, OwnedRhinoRecord


@pytest.fixture(autouse=True)
def clear_owned():
    workbench._OWNED.clear()
    yield
    workbench._OWNED.clear()


def _reset_registry_singleton():
    if workbench._REGISTRY is not None:
        try:
            workbench._REGISTRY.close()
        except Exception:
            pass
    workbench._REGISTRY = None


@pytest.fixture(autouse=True)
def fresh_registry(tmp_path, monkeypatch):
    # Isolate every workbench test's registry to a throwaway db + a fixed runtime
    # identity + external scope. Autouse so the P5 refactor of launch/list/close
    # (now registry-backed) never touches the real %LOCALAPPDATA% registry.
    db = tmp_path / "owned.db"
    # workbench did `from .registry import resolve_registry_path`, so it holds a LOCAL
    # name — patch the name workbench actually calls, not registry's module attribute.
    monkeypatch.setattr(workbench, "resolve_registry_path", lambda: db)
    monkeypatch.setattr(registry, "_RUNTIME_OWNER",
                        registry.RuntimeOwner(pid=4242, token="me-tok", started_at=1))
    monkeypatch.setattr(workbench, "current_owner_scope", lambda: "external")
    # Also isolate the P6 artifact registry: the list_owned_workbenches observe hook
    # could otherwise touch the real %LOCALAPPDATA% artifacts.db. Defense in depth.
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    # Manage singletons MANUALLY (not via monkeypatch): monkeypatch would restore a
    # stale closed connection at teardown, so the accessor would reopen the prior
    # (real) db on the next test -> UNIQUE-constraint contamination across tests.
    _reset_registry_singleton()
    artifacts._reset_artifact_registry_singleton()
    yield
    _reset_registry_singleton()
    artifacts._reset_artifact_registry_singleton()


# --- P6 observe hook (stat-gated, owned-only, post-list side effect) -------------

def test_observe_owned_saved_present_upserts(tmp_path, monkeypatch):
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()
    f = tmp_path / "wb.3dm"; f.write_bytes(b"abc")

    async def fake_md(inst):
        return {"documentPath": str(f), "documentName": "wb.3dm"}
    monkeypatch.setattr(targeting, "fetch_document_metadata", fake_md)

    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))
    row = artifacts.artifact_registry().get(path=artifacts.normalize_path(str(f)))
    assert row is not None and row.source == "owned_workbench" and row.file_state == "present"
    artifacts._reset_artifact_registry_singleton()


def test_observe_unsaved_makes_no_row(tmp_path, monkeypatch):
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()

    async def fake_md(inst):
        return {"documentName": "Untitled"}  # no documentPath
    monkeypatch.setattr(targeting, "fetch_document_metadata", fake_md)
    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))
    assert artifacts.artifact_registry().list_all() == []
    artifacts._reset_artifact_registry_singleton()


def test_observe_swallows_failure(tmp_path, monkeypatch):
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()

    async def boom(inst):
        raise RuntimeError("bridge down")
    monkeypatch.setattr(targeting, "fetch_document_metadata", boom)
    # Must NOT raise (I4).
    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))
    artifacts._reset_artifact_registry_singleton()


def test_observe_bounds_slow_fetch_and_swallows(tmp_path, monkeypatch):
    # A busy/modal Workbench must not stall listing (Codex Finding 4).
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()
    monkeypatch.setattr(workbench, "_OBSERVE_TIMEOUT_SECONDS", 0.05)

    async def slow(inst):
        await asyncio.sleep(1.0)
        return {"documentPath": "/x.3dm"}
    monkeypatch.setattr(targeting, "fetch_document_metadata", slow)
    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))  # ~0.05s, no raise
    assert artifacts.artifact_registry().list_all() == []
    artifacts._reset_artifact_registry_singleton()


def test_observe_saved_but_missing_makes_no_row(tmp_path, monkeypatch):
    # Stat-gate at the HOOK: Rhino reports a saved path, but the file isn't on disk
    # -> born-present means NO phantom row (spec section 7.1 case 2, Codex Finding 1).
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()
    ghost = str(tmp_path / "ghost.3dm")

    async def fake_md(inst):
        return {"documentPath": ghost, "documentName": "ghost.3dm"}
    monkeypatch.setattr(targeting, "fetch_document_metadata", fake_md)
    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))
    assert artifacts.artifact_registry().list_all() == []
    artifacts._reset_artifact_registry_singleton()


def test_observe_transitions_existing_row_to_missing(tmp_path, monkeypatch):
    # Stat-gate at the HOOK: an EXISTING row whose file later vanishes transitions
    # to 'missing' (history kept), not deleted (spec section 7.1 case 3 + I1).
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()
    f = tmp_path / "wb.3dm"; f.write_bytes(b"abc")
    asyncio.run(artifacts.register_artifact(str(f)))   # seed a present row
    f.unlink()                                          # file vanishes

    async def fake_md(inst):
        return {"documentPath": str(f), "documentName": "wb.3dm"}
    monkeypatch.setattr(targeting, "fetch_document_metadata", fake_md)
    asyncio.run(workbench._best_effort_observe_owned_artifact(
        {"processId": 42, "host": "127.0.0.1", "port": 1234}, "rhino-42"))
    row = artifacts.artifact_registry().get(path=artifacts.normalize_path(str(f)))
    assert row is not None and row.file_state == "missing"
    artifacts._reset_artifact_registry_singleton()


def test_observe_owned_runs_concurrently(tmp_path, monkeypatch):
    # A busy fleet must cap delay at ~one observe timeout, not N (Codex finding).
    import time as _time
    from types import SimpleNamespace
    monkeypatch.setattr(artifacts, "resolve_artifact_db_path", lambda: tmp_path / "artifacts.db")
    artifacts._reset_artifact_registry_singleton()
    monkeypatch.setattr(workbench, "_OBSERVE_TIMEOUT_SECONDS", 0.3)

    async def slow(inst):
        await asyncio.sleep(1.0)  # longer than the per-row timeout
        return {"documentPath": "/x.3dm"}
    monkeypatch.setattr(targeting, "fetch_document_metadata", slow)

    rows = [SimpleNamespace(rhino_pid=1, port=1001, session_id="rhino-1"),
            SimpleNamespace(rhino_pid=2, port=1002, session_id="rhino-2")]
    start = _time.monotonic()
    asyncio.run(workbench._observe_owned_artifacts(rows))
    elapsed = _time.monotonic() - start
    # Concurrent: ~one timeout (~0.3s), NOT two (~0.6s). Generous bound for CI jitter.
    assert elapsed < 0.55
    assert artifacts.artifact_registry().list_all() == []  # all timed out -> swallowed
    artifacts._reset_artifact_registry_singleton()


class _FakeProc:
    def __init__(self, pid):
        self.pid = pid
    def poll(self):
        return None


def _record(pid, port=9010):
    from pathlib import Path
    return OwnedRhinoRecord(pid=pid, host="127.0.0.1", port=port,
                            path=Path(f"instance-{pid}-native.json"), raw={})


async def _sync_to_thread(fn, *a, **k):
    # Deterministic stand-in for asyncio.to_thread in unit tests: run fn inline.
    # (Launch + close now route BOTH wait_for_ready and the cleanup primitives
    # through to_thread, so we control behaviour by monkeypatching those, not by
    # replacing to_thread wholesale.)
    return fn(*a, **k)


@pytest.mark.asyncio
async def test_launch_success_registers_owned(monkeypatch):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7777))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready",
                        lambda self, *a, **k: _record(7777, port=64000))

    out = await workbench.launch_owned_workbench(readiness_timeout_seconds=5)

    assert out["success"] is True
    d = out["data"]
    assert d["session"] == "rhino-7777"
    assert d["processId"] == 7777
    assert d["port"] == 64000
    assert d["owned"] is True
    assert d["mode"] == "workbench"
    assert 7777 in workbench._OWNED


@pytest.mark.asyncio
async def test_launch_success_uses_built_launch_env_and_returns_evidence(monkeypatch):
    from types import SimpleNamespace

    launch_envs: list[dict[str, str]] = []
    report = {
        "authoritative": {
            "SystemDrive": "C:",
            "SystemRoot": r"C:\Windows",
            "windir": r"C:\Windows",
        },
        "backfilled": {"ProgramData": r"C:\ProgramData"},
        "inherited": {"PATH": r"C:\Tools"},
        "missing_unresolved": [],
        "fallback_used": [],
    }
    fake_env = SimpleNamespace(
        env={"windir": r"C:\Windows", "SystemRoot": r"C:\Windows", "SystemDrive": "C:", "PATH": r"C:\Tools"},
        report=report,
    )

    monkeypatch.setattr(workbench, "build_launch_env", lambda base_env: fake_env)
    monkeypatch.setattr(
        workbench.subprocess,
        "Popen",
        lambda command, **kwargs: launch_envs.append(kwargs["env"]) or _FakeProc(7778),
    )
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(
        workbench.OwnedRhinoDiscovery,
        "wait_for_ready",
        lambda self, *a, **k: _record(7778, port=64001),
    )

    out = await workbench.launch_owned_workbench(readiness_timeout_seconds=5)

    assert out["success"] is True
    assert launch_envs == [fake_env.env]
    assert out["data"]["evidence"]["launchEnv"] == report


@pytest.mark.asyncio
async def test_launch_exe_missing(monkeypatch):
    monkeypatch.setattr(workbench.Path, "exists", lambda self: False)
    out = await workbench.launch_owned_workbench()
    assert out["success"] is False
    assert out["data"]["code"] == "rhino_executable_not_found"
    assert out["data"]["retryable"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("reason,code", [
    (DiscoveryFailureReason.EXITED_BEFORE_BIND, "workbench_exited_before_bind"),
    (DiscoveryFailureReason.EXITED_BEFORE_READY, "workbench_exited_before_ready"),
    (DiscoveryFailureReason.BIND_TIMEOUT_NO_DISCOVERY, "workbench_bind_timeout"),
    (DiscoveryFailureReason.INVALID_DISCOVERY_RECORD, "workbench_discovery_invalid"),
    (DiscoveryFailureReason.BIND_TIMEOUT_NO_PING, "workbench_listener_unreachable"),
])
async def test_launch_failure_maps_reason_to_code(monkeypatch, reason, code):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(8888))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    reaped = []
    monkeypatch.setattr(workbench, "force_owned_process_cleanup",
                        lambda p, d: reaped.append(p.pid) or True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("boom", reason=reason)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()
    assert out["success"] is False
    assert out["data"]["code"] == code
    assert out["data"]["retryable"] is True   # all launch DiscoveryError reasons are retryable
    assert 8888 not in workbench._OWNED        # failed launch never registered
    assert reaped == [8888]                    # EVERY failed launch is reaped (incl. bind timeout)


@pytest.mark.asyncio
async def test_launch_failure_returns_launch_env_evidence(monkeypatch):
    from types import SimpleNamespace

    report = {
        "authoritative": {
            "SystemDrive": "C:",
            "SystemRoot": r"C:\Windows",
            "windir": r"C:\Windows",
        },
        "backfilled": {},
        "inherited": {"PATH": r"C:\Tools"},
        "missing_unresolved": [],
        "fallback_used": [],
    }
    fake_env = SimpleNamespace(
        env={"windir": r"C:\Windows", "SystemRoot": r"C:\Windows", "SystemDrive": "C:", "PATH": r"C:\Tools"},
        report=report,
    )

    monkeypatch.setattr(workbench, "build_launch_env", lambda base_env: fake_env)
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda command, **kwargs: _FakeProc(8891))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("boom", reason=DiscoveryFailureReason.EXITED_BEFORE_BIND)

    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()

    assert out["success"] is False
    assert out["data"]["code"] == "workbench_exited_before_bind"
    assert out["data"]["evidence"]["launchEnv"] == report


@pytest.mark.asyncio
async def test_bind_timeout_attaches_window_hint(monkeypatch):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(8889))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid",
                        lambda pid: [{"hwnd": "0x1", "visible": True, "title": ""}])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("timeout", reason=DiscoveryFailureReason.BIND_TIMEOUT_NO_DISCOVERY)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert d["code"] == "workbench_bind_timeout"
    assert d["blockingWindows"] == [{"hwnd": "0x1", "visible": True, "title": ""}]
    assert d["diagnosticConfidence"] == "window_present_no_discovery"


@pytest.mark.asyncio
async def test_discovery_invalid_has_no_window_hint(monkeypatch):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(8890))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid",
                        lambda pid: [{"hwnd": "0x1", "visible": True, "title": ""}])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("bad", reason=DiscoveryFailureReason.INVALID_DISCOVERY_RECORD)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()
    assert out["data"]["code"] == "workbench_discovery_invalid"
    assert "blockingWindows" not in out["data"]


class _ClosableProc:
    def __init__(self, pid, poll_value=None):
        self.pid = pid
        self._poll = poll_value
    def poll(self):
        return self._poll


def _register(pid, proc):
    workbench._OWNED[pid] = workbench.OwnedWorkbench(
        record=_record(pid), process=proc, session=f"rhino-{pid}", launched_at=1.0)


@pytest.mark.asyncio
async def test_list_projects_owned_with_liveness(monkeypatch):
    # P5: list is registry-backed (reconcile-at-entry + read rows), not _OWNED.
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    monkeypatch.setattr(workbench, "classify_session_liveness",
                        lambda inst: {"state": "live", "pidAlive": True, "portListening": True})
    reg = workbench._registry()
    reg.insert_launching("rhino-7001", 7001, registry.get_runtime_owner(), "external", 1000)
    reg.bind("rhino-7001", 64001)
    out = await workbench.list_owned_workbenches()
    assert out["success"] is True
    wbs = out["data"]["workbenches"]
    assert len(wbs) == 1
    assert wbs[0]["session"] == "rhino-7001"
    assert wbs[0]["mode"] == "workbench"
    assert wbs[0]["lifecycleStatus"] == "bound"
    assert wbs[0]["liveness"]["state"] == "live"


@pytest.mark.asyncio
async def test_close_not_owned(monkeypatch):
    out = await workbench.close_owned_workbench("rhino-9999")
    assert out["success"] is False
    assert out["data"]["code"] == "not_owned"
    assert out["data"]["retryable"] is False


@pytest.mark.asyncio
async def test_close_invalid_session():
    out = await workbench.close_owned_workbench("bogus")
    assert out["success"] is False
    assert out["data"]["code"] == "invalid_session_id"
    assert out["data"]["retryable"] is False


def _seed_registry_owned(pid, port=64700):
    # P5 close is registry-backed: seed a bound row owned by the fixed runtime owner.
    reg = workbench._registry()
    reg.insert_launching(f"rhino-{pid}", pid, registry.get_runtime_owner(), "external", 1000)
    reg.bind(f"rhino-{pid}", port)


@pytest.mark.asyncio
async def test_close_already_exited(monkeypatch):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    _seed_registry_owned(7002)
    _register(7002, _ClosableProc(7002, poll_value=0))  # already exited
    out = await workbench.close_owned_workbench("rhino-7002")
    assert out["success"] is True
    assert out["data"]["cleanupStatus"] == "already_exited"
    assert 7002 not in workbench._OWNED
    assert workbench._registry().get("rhino-7002") is None   # row deleted on success


@pytest.mark.asyncio
async def test_close_default_force(monkeypatch):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)
    _seed_registry_owned(7003)
    _register(7003, _ClosableProc(7003))
    out = await workbench.close_owned_workbench("rhino-7003")
    assert out["success"] is True
    assert out["data"]["cleanupStatus"] == "forced_kill"
    assert out["data"]["discardedUnsavedChanges"] is True
    assert 7003 not in workbench._OWNED


@pytest.mark.asyncio
async def test_close_force_failed_keeps_entry(monkeypatch):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: False)
    _seed_registry_owned(7004)
    _register(7004, _ClosableProc(7004))
    out = await workbench.close_owned_workbench("rhino-7004")
    assert out["success"] is False
    assert out["data"]["code"] == "force_kill_failed"
    assert out["data"]["retryable"] is True
    assert 7004 in workbench._OWNED  # retained on failure
    assert workbench._registry().get("rhino-7004").status == registry.BOUND  # reverted to resting


@pytest.mark.asyncio
async def test_close_graceful_clean_exit(monkeypatch):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    # request_external_graceful_close returns False => WM_CLOSE exited cleanly.
    monkeypatch.setattr(workbench, "request_external_graceful_close",
                        lambda p, timeout_seconds, diagnostics=None: False)
    _seed_registry_owned(7005)
    _register(7005, _ClosableProc(7005, poll_value=None))
    out = await workbench.close_owned_workbench("rhino-7005", graceful=True)
    assert out["data"]["cleanupStatus"] == "graceful_exit"
    assert out["data"]["discardedUnsavedChanges"] is False
    assert 7005 not in workbench._OWNED


def test_workbench_tools_are_meta():
    from rook import targeting
    for name in ("rhino_workbench_launch", "rhino_workbench_list", "rhino_workbench_close"):
        policy = targeting.policy_for_tool(name)
        assert policy.requires_rhino is False
        assert policy.risk == "meta"


def test_workbench_close_allows_non_routed_session():
    from rook import targeting
    assert targeting.allows_non_routed_session_argument("rhino_workbench_close") is True
    assert targeting.allows_non_routed_session_argument("rhino_workbench_launch") is False


@pytest.mark.asyncio
async def test_call_tool_dispatches_launch(monkeypatch):
    from rook import server, targeting
    targeting.reset_targeting_state_for_tests()
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {
            "session": "rhino-5", "processId": 5, "port": 64000,
            "owned": True, "mode": "workbench", "boundInSeconds": 1.0}}
        result = await server.call_tool("rhino_workbench_launch", {})
    assert "rhino-5" in result[0].text
    mock.assert_awaited()


@pytest.mark.asyncio
async def test_rhino_launch_delegates_to_workbench_with_default_timeout(monkeypatch):
    import os

    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    async def unreachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        raise RuntimeError("not reachable")

    monkeypatch.setattr(server, "call_rhino", unreachable_cap)
    monkeypatch.setattr(os.path, "exists", lambda path: False)
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {
            "session": "rhino-5",
            "processId": 5,
            "port": 64000,
            "owned": True,
            "mode": "workbench",
            "boundInSeconds": 1.0,
        }}
        result = await server.call_tool("rhino_launch", {})

    text = result[0].text
    assert '"session": "rhino-5"' in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text
    mock.assert_awaited_once_with(readiness_timeout_seconds=90)


@pytest.mark.asyncio
async def test_rhino_launch_maps_timeout_to_readiness_timeout(monkeypatch):
    import os

    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    async def unreachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        raise RuntimeError("not reachable")

    monkeypatch.setattr(server, "call_rhino", unreachable_cap)
    monkeypatch.setattr(os.path, "exists", lambda path: False)
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {
            "session": "rhino-7",
            "processId": 7,
            "port": 64001,
            "owned": True,
            "mode": "workbench",
            "boundInSeconds": 1.0,
        }}
        result = await server.call_tool("rhino_launch", {"timeout": 120})

    assert '"canonicalTool": "rhino_workbench_launch"' in result[0].text
    mock.assert_awaited_once_with(readiness_timeout_seconds=120)


@pytest.mark.asyncio
@pytest.mark.parametrize("bad", [None, "abc", 0, -5, True, False])
async def test_rhino_launch_invalid_timeout_uses_owned_launcher_validation(monkeypatch, bad):
    import os

    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    async def unreachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        raise RuntimeError("not reachable")

    monkeypatch.setattr(server, "call_rhino", unreachable_cap)
    monkeypatch.setattr(os.path, "exists", lambda path: False)
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {
            "success": False,
            "data": {
                "code": "invalid_readiness_timeout",
                "message": f"readinessTimeoutSeconds must be a positive number, got {bad!r}",
                "retryable": False,
            },
        }
        result = await server.call_tool("rhino_launch", {"timeout": bad})

    text = result[0].text
    assert '"code": "invalid_readiness_timeout"' in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text
    mock.assert_awaited_once_with(readiness_timeout_seconds=bad)


@pytest.mark.asyncio
async def test_rhino_launch_external_reachable_returns_already_running_without_launch_or_rebind(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()
    called = {"bind": False}

    async def reachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        return {
            "schemaVersion": 1,
            "processId": 7101,
            "hostGenerationId": "11111111-1111-1111-1111-111111111111",
            "rhinoMajorVersion": 8,
            "domains": [],
        }

    monkeypatch.setattr(server, "call_rhino", reachable_cap)
    monkeypatch.setattr(
        targeting,
        "bind_single_available_instance",
        lambda: called.__setitem__("bind", True),
    )
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        result = await server.call_tool("rhino_launch", {})

    text = result[0].text
    assert '"status": "already_running"' in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text
    assert '"auto_bound": true' not in text
    assert called["bind"] is False
    mock.assert_not_awaited()


@pytest.mark.asyncio
async def test_rhino_launch_config_error_precedes_reachability(monkeypatch):
    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()
    targeting.initialize_from_environment({"ROOK_MCP_TARGET_MODE": "bogus_mode"})

    async def reachable_ping(endpoint, *args, **kwargs):
        raise AssertionError("reachability must not be checked after config error")

    monkeypatch.setattr(server, "call_rhino", reachable_ping)
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        try:
            result = await server.call_tool("rhino_launch", {})
        finally:
            targeting.reset_targeting_state_for_tests()

    text = result[0].text
    assert "panel_target_config_error" in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text
    mock.assert_not_awaited()


@pytest.mark.asyncio
async def test_rhino_launch_structured_failure_envelope_replaces_legacy_string(monkeypatch):
    import os

    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    async def unreachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        raise RuntimeError("not reachable")

    monkeypatch.setattr(server, "call_rhino", unreachable_cap)
    monkeypatch.setattr(os.path, "exists", lambda path: False)
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {
            "success": False,
            "data": {
                "code": "workbench_readiness_timeout",
                "message": "Rhino did not publish discovery before readiness timeout",
                "reason": "timeout",
                "retryable": True,
                "evidence": {
                    "discoveryLogSeen": False,
                    "elapsedSeconds": 90.0,
                },
            },
        }
        result = await server.call_tool("rhino_launch", {})

    text = result[0].text
    assert '"code": "workbench_readiness_timeout"' in text
    assert '"reason": "timeout"' in text
    assert '"discoveryLogSeen": false' in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text
    assert "Rhino failed to start within" not in text


@pytest.mark.asyncio
async def test_rhino_launch_launch_success_may_auto_bind(monkeypatch):
    import os

    from rook import server, targeting

    targeting.reset_targeting_state_for_tests()

    async def unreachable_cap(endpoint, *args, **kwargs):
        assert endpoint == "/capabilities"
        raise RuntimeError("not reachable")

    monkeypatch.setattr(server, "call_rhino", unreachable_cap)
    monkeypatch.setattr(os.path, "exists", lambda path: False)
    monkeypatch.setattr(targeting, "should_auto_bind_launched_instance", lambda: True)
    monkeypatch.setattr(
        targeting,
        "bind_single_available_instance",
        lambda: targeting.InstanceRef(64002, 42),
    )
    with patch.object(server.workbench, "launch_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {
            "session": "rhino-42",
            "processId": 42,
            "port": 64002,
            "owned": True,
            "mode": "workbench",
            "boundInSeconds": 1.0,
        }}
        result = await server.call_tool("rhino_launch", {})

    text = result[0].text
    assert '"auto_bound": true' in text
    assert '"processId": 42' in text
    assert '"port": 64002' in text
    assert '"canonicalTool": "rhino_workbench_launch"' in text


@pytest.mark.asyncio
async def test_rhino_launch_tool_schema_documents_workbench_alias():
    from rook.server import list_tools

    tools = await list_tools()
    launch_tool = next(tool for tool in tools if tool.name == "rhino_launch")

    assert "compatibility" in launch_tool.description.lower()
    assert "rhino_workbench_launch" in launch_tool.description
    assert "default: 90" in launch_tool.inputSchema["properties"]["timeout"]["description"]


def test_rhino_launch_case_does_not_hardcode_rhino_executable():
    from pathlib import Path

    source = Path("mcp_server/src/rook/server.py").read_text(encoding="utf-8")
    start = source.index('case "rhino_launch":')
    end = source.index('case "rhino_workbench_launch":', start)
    launch_case = source[start:end]

    assert "Program Files" not in launch_case
    assert "Rhino 8/System/Rhino.exe" not in launch_case
    assert "subprocess" not in launch_case
    assert "Popen" not in launch_case


@pytest.mark.asyncio
async def test_call_tool_close_not_rejected_by_p3_guard(monkeypatch):
    # rhino_workbench_close is non-routed + takes `session`; must NOT be
    # session_not_targetable.
    from rook import server, targeting
    targeting.reset_targeting_state_for_tests()
    with patch.object(server.workbench, "close_owned_workbench",
                      new_callable=AsyncMock) as mock:
        mock.return_value = {"success": False, "data": {"code": "not_owned", "message": "x"}}
        result = await server.call_tool("rhino_workbench_close", {"session": "rhino-5"})
    assert "session_not_targetable" not in result[0].text
    mock.assert_awaited()


@pytest.mark.asyncio
async def test_workbench_tools_fail_closed_under_panel_lock(monkeypatch):
    from rook import server, targeting
    targeting.reset_targeting_state_for_tests()
    targeting.initialize_from_environment({
        "ROOK_MCP_TARGET_MODE": "panel_locked", "ROOK_MCP_TARGET_PROCESS_ID": "4242"})
    try:
        result = await server.call_tool("rhino_workbench_launch", {})
        assert "panel_target_locked" in result[0].text
    finally:
        targeting.reset_targeting_state_for_tests()


@pytest.mark.asyncio
async def test_workbench_tools_fail_closed_under_panel_config_error(monkeypatch):
    from rook import server, targeting
    targeting.reset_targeting_state_for_tests()
    targeting.initialize_from_environment({"ROOK_MCP_TARGET_MODE": "bogus_mode"})
    try:
        result = await server.call_tool("rhino_workbench_launch", {})
        assert "panel_target_config_error" in result[0].text
    finally:
        targeting.reset_targeting_state_for_tests()


@pytest.mark.asyncio
@pytest.mark.parametrize("bad", [None, "abc", 0, -5, True, False])
async def test_launch_invalid_timeout_rejected_before_popen(monkeypatch, bad):
    called = []
    monkeypatch.setattr(workbench.subprocess, "Popen",
                        lambda *a, **k: called.append(1) or _FakeProc(1))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    out = await workbench.launch_owned_workbench(readiness_timeout_seconds=bad)
    assert out["success"] is False
    assert out["data"]["code"] == "invalid_readiness_timeout"
    assert out["data"]["retryable"] is False
    assert called == []  # Rhino must NOT be launched for a malformed timeout


@pytest.mark.asyncio
async def test_launch_failure_surfaces_cleanup_failure(monkeypatch):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(9001))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: False)  # reap FAILS
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("boom", reason=DiscoveryFailureReason.EXITED_BEFORE_BIND)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert d["code"] == "workbench_exited_before_bind"
    assert d["cleanupStatus"] == "force_kill_failed"   # orphan honestly surfaced
    assert d["processId"] == 9001
    assert d["retryable"] is True


@pytest.mark.asyncio
async def test_launch_failure_reports_forced_kill_when_reaped(monkeypatch):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(9002))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def raise_wfr(self, *a, **k):
        raise DiscoveryError("boom", reason=DiscoveryFailureReason.EXITED_BEFORE_BIND)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", raise_wfr)

    out = await workbench.launch_owned_workbench()
    assert out["data"]["cleanupStatus"] == "forced_kill"


@pytest.mark.asyncio
@pytest.mark.parametrize("bad", ["false", "true", 1, 0, None])
async def test_close_invalid_graceful_flag(bad):
    out = await workbench.close_owned_workbench("rhino-7001", graceful=bad)
    assert out["success"] is False
    assert out["data"]["code"] == "invalid_graceful_flag"
    assert out["data"]["retryable"] is False


# ==== P5 Task 7: PidProcessHandle surrogate ====
def test_pid_process_handle(monkeypatch):
    alive = {555}
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: pid in alive)
    h = workbench.PidProcessHandle(555)
    assert h.pid == 555
    assert h.poll() is None            # alive
    alive.discard(555)
    assert h.poll() == 0               # dead -> exit sentinel
    assert h.returncode == 0


def test_pid_process_handle_wait_timeout(monkeypatch):
    import subprocess
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    h = workbench.PidProcessHandle(556)
    with pytest.raises(subprocess.TimeoutExpired):
        h.wait(timeout=0.05)


# ==== P5 Task 8: registry-backed launch ====
@pytest.mark.asyncio
async def test_launch_writes_bound_row_and_session(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7000))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready",
                        lambda self, *a, **k: _record(7000, port=64500))

    out = await workbench.launch_owned_workbench(readiness_timeout_seconds=5)
    assert out["success"] is True and out["data"]["session"] == "rhino-7000"
    row = workbench._registry().get("rhino-7000")
    assert row.status == registry.BOUND and row.port == 64500
    assert 7000 in workbench._OWNED


@pytest.mark.asyncio
async def test_launch_force_kill_failed_retains_launching_with_session(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7001))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: False)  # reap fails
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready",
                        lambda self, *a, **k: (_ for _ in ()).throw(
                            DiscoveryError("boom", reason=DiscoveryFailureReason.BIND_TIMEOUT_NO_DISCOVERY)))

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert out["success"] is False
    assert d["session"] == "rhino-7001"
    assert d["lifecycleStatus"] == "launching"
    assert d["port"] is None
    assert d["cleanupStatus"] == "force_kill_failed"
    assert workbench._registry().get("rhino-7001").status == registry.LAUNCHING


@pytest.mark.asyncio
async def test_launch_superseded_when_bind_loses_to_close(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7002))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)

    def wfr_then_close(self, *a, **k):
        # a concurrent close moved the row to 'closing' before bind commits
        workbench._registry()._conn.execute(
            "UPDATE owned_sessions SET status='closing' WHERE session_id='rhino-7002';")
        return _record(7002, port=64502)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready", wfr_then_close)

    out = await workbench.launch_owned_workbench()
    assert out["success"] is False
    assert out["data"]["code"] == "workbench_launch_superseded"
    assert out["data"]["retryable"] is False
    assert workbench._registry().get("rhino-7002").status == registry.CLOSING  # not resurrected


@pytest.mark.asyncio
async def test_launch_registry_claim_failure_reaps(monkeypatch, fresh_registry):
    # insert_launching raises after Popen -> the live Rhino must be REAPED, not orphaned (finding 1).
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7003))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    reaped = []
    monkeypatch.setattr(workbench, "force_owned_process_cleanup",
                        lambda p, d: reaped.append(p.pid) or True)

    class _BoomReg:
        def insert_launching(self, *a, **k):
            raise RuntimeError("db locked")
    monkeypatch.setattr(workbench, "_registry", lambda: _BoomReg())

    out = await workbench.launch_owned_workbench()
    assert out["success"] is False
    assert out["data"]["code"] == "workbench_registry_claim_failed"
    assert out["data"]["cleanupStatus"] == "forced_kill"
    assert reaped == [7003]   # the live Rhino was reaped, not orphaned


@pytest.mark.asyncio
async def test_launch_claim_failure_reap_fails_retains(monkeypatch, fresh_registry):
    # bind throws AND cleanup fails -> the live Rhino's launching row must be RETAINED
    # (not deleted), with a session handle returned (finding 1 — delete only when dead).
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7004))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: False)  # reap fails
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready",
                        lambda self, *a, **k: _record(7004, port=64504))

    def boom_bind(self, *a, **k):
        raise RuntimeError("db locked during bind")
    monkeypatch.setattr(workbench._reg.OwnedSessionRegistry, "bind", boom_bind)

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert out["success"] is False
    assert d["code"] == "workbench_launch_retained_after_registry_error"   # recovered, not "failed" (finding 1)
    assert d["cleanupStatus"] == "force_kill_failed" and d["retryable"] is True
    assert d["session"] == "rhino-7004" and d["lifecycleStatus"] == "launching"
    assert workbench._registry().get("rhino-7004").status == registry.LAUNCHING  # RETAINED, not deleted
    assert 7004 in workbench._OWNED   # real handle kept for a retry-close


@pytest.mark.asyncio
async def test_launch_insert_failure_rescue_insert(monkeypatch, fresh_registry):
    # initial insert raises, cleanup FAILS (alive), rescue insert succeeds -> a durable
    # launching row is created so the live process is listable/closable (finding 2).
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7005))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: False)  # reap fails

    real_insert = workbench._reg.OwnedSessionRegistry.insert_launching
    calls = {"n": 0}
    def flaky_insert(self, *a, **k):
        calls["n"] += 1
        if calls["n"] == 1:
            raise RuntimeError("db locked")     # initial claim fails
        return real_insert(self, *a, **k)       # rescue succeeds
    monkeypatch.setattr(workbench._reg.OwnedSessionRegistry, "insert_launching", flaky_insert)

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert out["success"] is False
    assert d["code"] == "workbench_launch_retained_after_registry_error"
    assert d["session"] == "rhino-7005" and d["lifecycleStatus"] == "launching"
    assert workbench._registry().get("rhino-7005").status == registry.LAUNCHING  # rescue row exists
    assert 7005 in workbench._OWNED   # listable + closable


@pytest.mark.asyncio
async def test_launch_panel_locked_does_not_popen(monkeypatch, fresh_registry):
    # Panel-scope defense-in-depth (finding 2): refuse BEFORE Popen; never launch a Rhino.
    monkeypatch.setattr(workbench, "current_owner_scope", lambda: "panel_locked")
    popened = []
    monkeypatch.setattr(workbench.subprocess, "Popen",
                        lambda *a, **k: popened.append(1) or _FakeProc(1))

    out = await workbench.launch_owned_workbench()
    assert out["success"] is False
    assert out["data"]["code"] == "workbench_requires_external_scope"
    assert popened == []   # Popen NEVER called under panel lock


# ==== P5 Task 9: list includes launching/closing + lifecycleStatus ====
@pytest.mark.asyncio
async def test_list_includes_launching_and_bound(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    owner = registry.get_runtime_owner()
    reg = workbench._registry()
    reg.insert_launching("rhino-7100", 7100, owner, "external", 1000)
    reg.insert_launching("rhino-7101", 7101, owner, "external", 1000)
    reg.bind("rhino-7101", 64511)

    out = await workbench.list_owned_workbenches()
    by = {w["session"]: w for w in out["data"]["workbenches"]}
    assert by["rhino-7100"]["lifecycleStatus"] == "launching" and by["rhino-7100"]["port"] is None
    assert by["rhino-7101"]["lifecycleStatus"] == "bound" and by["rhino-7101"]["port"] == 64511


# ==== P5 Task 10: registry-backed close ====
def _OWNED_set(pid, session):
    workbench._OWNED[pid] = workbench.OwnedWorkbench(
        record=None, process=workbench.PidProcessHandle(pid), session=session, launched_at=1.0)


@pytest.mark.asyncio
async def test_close_success_deletes_row(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    owner = registry.get_runtime_owner()
    reg = workbench._registry()
    reg.insert_launching("rhino-7200", 7200, owner, "external", 1000)
    reg.bind("rhino-7200", 64600)
    _OWNED_set(7200, "rhino-7200")
    monkeypatch.setattr(workbench, "_terminate", lambda proc, graceful: ("forced_kill", True))

    out = await workbench.close_owned_workbench("rhino-7200")
    assert out["success"] is True and out["data"]["closed"] is True
    assert reg.get("rhino-7200") is None


@pytest.mark.asyncio
async def test_close_force_kill_failed_reverts_to_resting_and_retries(monkeypatch, fresh_registry):
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(workbench, "_is_port_listening", lambda host, port: True)
    owner = registry.get_runtime_owner()
    reg = workbench._registry()
    reg.insert_launching("rhino-7201", 7201, owner, "external", 1000)
    reg.bind("rhino-7201", 64601)
    _OWNED_set(7201, "rhino-7201")

    monkeypatch.setattr(workbench, "_terminate", lambda proc, graceful: ("force_kill_failed", True))
    out = await workbench.close_owned_workbench("rhino-7201")
    assert out["success"] is False and out["data"]["code"] == "force_kill_failed"
    assert out["data"]["retryable"] is True
    assert reg.get("rhino-7201").status == registry.BOUND   # back to RESTING, not stuck closing

    # a SECOND close re-enters Tx1 and starts another terminate (now succeeds)
    monkeypatch.setattr(workbench, "_terminate", lambda proc, graceful: ("forced_kill", True))
    out2 = await workbench.close_owned_workbench("rhino-7201")
    assert out2["success"] is True and reg.get("rhino-7201") is None


# ==== P5 review round 5: schema fail-closed + guarded launch-failure cleanup ====
@pytest.mark.asyncio
async def test_workbench_tools_fail_closed_on_schema_skew(monkeypatch, fresh_registry):
    # An incompatible registry version -> launch/list/close fail CLOSED with a
    # structured error, never touching/orphaning rows (Codex finding 1).
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    workbench._registry().schema_unsupported = "0.0.0-future"
    for out in (await workbench.list_owned_workbenches(),
                await workbench.close_owned_workbench("rhino-1"),
                await workbench.launch_owned_workbench()):
        assert out["success"] is False
        assert out["data"]["code"] == "registry_schema_unsupported"
        assert out["data"]["retryable"] is False


@pytest.mark.asyncio
async def test_launch_failure_registry_reap_error_is_structured(monkeypatch, fresh_registry):
    # _handle_launch_failure: process confirmed dead, but registry.reap raises -> must
    # return the structured launch-failure envelope, not escape (Codex finding 2).
    monkeypatch.setattr(workbench.subprocess, "Popen", lambda *a, **k: _FakeProc(7300))
    monkeypatch.setattr(workbench.Path, "exists", lambda self: True)
    monkeypatch.setattr(workbench, "describe_windows_for_pid", lambda pid: [])
    monkeypatch.setattr(workbench, "force_owned_process_cleanup", lambda p, d: True)  # reaped
    monkeypatch.setattr(workbench.asyncio, "to_thread", _sync_to_thread)
    monkeypatch.setattr(workbench.OwnedRhinoDiscovery, "wait_for_ready",
                        lambda self, *a, **k: (_ for _ in ()).throw(
                            DiscoveryError("boom", reason=DiscoveryFailureReason.EXITED_BEFORE_BIND)))
    monkeypatch.setattr(workbench._reg.OwnedSessionRegistry, "reap",
                        lambda self, sid: (_ for _ in ()).throw(RuntimeError("db locked")))

    out = await workbench.launch_owned_workbench()
    d = out["data"]
    assert out["success"] is False
    assert d["code"] == "workbench_exited_before_bind"   # original structured failure preserved
    assert d["cleanupStatus"] == "forced_kill"
    assert d["registryCleanupError"] == "db locked"
