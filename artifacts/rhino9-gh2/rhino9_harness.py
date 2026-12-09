"""Reusable Rhino 9 + Grasshopper 2 lifecycle harness (start / stop / status / serve / run)."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

import httpx

REPO_ROOT = Path(__file__).resolve().parents[2]
MCP_SRC = REPO_ROOT / "mcp_server" / "src"
if str(MCP_SRC) not in sys.path:
    sys.path.insert(0, str(MCP_SRC))

from rook import bridge  # noqa: E402
from rook.bridge import NATIVE_CLIENT_HEADERS  # noqa: E402

RHINO9_EXE = Path(r"C:\Program Files\Rhino 9\System\Rhino.exe")
DISC_DIR = Path(os.environ.get("LOCALAPPDATA", "")) / "Rook" / "discovery"


def _rhino9_instances() -> list[dict[str, Any]]:
    return [i for i in bridge.discover_instances() if int(i.get("rhinoMajorVersion") or 0) >= 9]


def _query_gh2_status(port: int) -> dict[str, Any] | None:
    try:
        r = httpx.post(f"http://127.0.0.1:{port}/gh2/status", json={}, headers=NATIVE_CLIENT_HEADERS, timeout=5.0)
        if r.status_code == 200:
            payload = r.json()
            if payload.get("success") and isinstance(payload.get("data"), dict):
                return payload["data"]
    except Exception:
        pass
    return None


def _query_capabilities(port: int) -> dict[str, Any] | None:
    try:
        r = httpx.get(f"http://127.0.0.1:{port}/capabilities", headers=NATIVE_CLIENT_HEADERS, timeout=5.0)
        if r.status_code == 200:
            return r.json()
    except Exception:
        pass
    return None


def _get_rhino9_pids() -> list[int]:
    cmd = (
        "Get-Process Rhino -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Path -like '*Rhino 9*' } | "
        "Select-Object -ExpandProperty Id"
    )
    res = subprocess.run(["powershell", "-NoProfile", "-Command", cmd], capture_output=True, text=True)
    return [int(line.strip()) for line in res.stdout.splitlines() if line.strip().isdigit()]


def _cleanup_stale_discovery(pids: list[int]) -> None:
    if not DISC_DIR.exists():
        return
    for pid in pids:
        for pat in (f"instance-{pid}-native.json", f"companion-{pid}.json"):
            p = DISC_DIR / pat
            if p.exists():
                try:
                    p.unlink()
                except OSError:
                    pass


def cmd_status() -> int:
    insts = _rhino9_instances()
    out = []
    for inst in insts:
        port = int(inst["port"])
        st = _query_gh2_status(port)
        out.append({
            "pid": inst.get("processId"),
            "port": port,
            "hostGenerationId": inst.get("hostGenerationId"),
            "gh2BridgeReady": bool(st and st.get("gh2BridgeReady")),
            "k1State": st.get("k1State") if st else None,
        })
    print(json.dumps({"rhino9Instances": out}, indent=2))
    return 0


def start_and_wait(wait_timeout: float = 60.0) -> tuple[subprocess.Popen[bytes] | None, dict[str, Any]]:
    for inst in _rhino9_instances():
        port = int(inst["port"])
        st = _query_gh2_status(port)
        if st and st.get("gh2BridgeReady") and st.get("k1State") == "ready":
            return None, {
                "alreadyRunning": True,
                "pid": inst.get("processId"),
                "port": port,
                "hostGenerationId": st.get("hostGenerationId") or inst.get("hostGenerationId"),
                "gh2BridgeReady": True,
                "k1State": st.get("k1State"),
            }

    if not RHINO9_EXE.exists():
        raise FileNotFoundError(f"Rhino 9 executable not found: {RHINO9_EXE}")

    existing_pids = _get_rhino9_pids()
    if existing_pids:
        raise RuntimeError(f"Rhino 9 already running without ready GH2 bridge: PIDs {existing_pids}")

    proc = subprocess.Popen([str(RHINO9_EXE), "/nosplash"])
    pid = proc.pid

    disc_file = DISC_DIR / f"instance-{pid}-native.json"
    deadline = time.monotonic() + wait_timeout
    port = None
    host_gen = None
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Rhino 9 PID {pid} exited early with code {proc.returncode}")
        for inst in _rhino9_instances():
            if int(inst.get("processId") or 0) == pid:
                port = int(inst["port"])
                host_gen = inst.get("hostGenerationId")
                break
        if port is not None:
            break
        if disc_file.exists():
            try:
                data = json.loads(disc_file.read_text(encoding="utf-8"))
                port = int(data["port"])
                host_gen = data.get("hostGenerationId")
                break
            except Exception:
                pass
        time.sleep(0.5)

    if port is None:
        raise TimeoutError(f"Timed out waiting for Rhino 9 PID {pid} native discovery file in {DISC_DIR}")

    caps_deadline = time.monotonic() + 45.0
    gh2_cap_ready = False
    while time.monotonic() < caps_deadline:
        caps = _query_capabilities(port)
        if caps:
            domains = {d.get("domainId"): d for d in caps.get("domains", []) if isinstance(d, dict)}
            if domains.get("gh2.bridge", {}).get("ready") is True:
                gh2_cap_ready = True
                break
        time.sleep(0.5)

    if not gh2_cap_ready:
        raise TimeoutError(f"gh2.bridge capability did not become ready on port {port}")

    status_deadline = time.monotonic() + 45.0
    g2_triggered = False
    start_poll = time.monotonic()
    last_status: dict[str, Any] | None = None
    while time.monotonic() < status_deadline:
        st = _query_gh2_status(port)
        if st:
            last_status = st
            if st.get("gh2BridgeReady") is True and st.get("k1State") == "ready":
                return proc, {
                    "alreadyRunning": False,
                    "pid": pid,
                    "port": port,
                    "hostGenerationId": st.get("hostGenerationId") or host_gen,
                    "gh2BridgeReady": True,
                    "k1State": st.get("k1State"),
                }
        if not g2_triggered and (time.monotonic() - start_poll) >= 15.0:
            try:
                httpx.post(f"http://127.0.0.1:{port}/command", json={"command": "_G2"}, headers=NATIVE_CLIENT_HEADERS, timeout=10.0)
            except Exception:
                pass
            g2_triggered = True
        time.sleep(0.5)

    raise TimeoutError(f"GH2 status did not become ready within 45s on port {port}: {last_status}")


def cmd_stop(graceful_timeout: float = 10.0) -> int:
    pids = _get_rhino9_pids()
    if not pids:
        print(json.dumps({"stopped": True, "pids": [], "forced": []}, indent=2), flush=True)
        return 0

    for pid in pids:
        subprocess.run(
            ["powershell", "-NoProfile", "-Command", f"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; if ($p) {{ $null = $p.CloseMainWindow() }}"],
            capture_output=True,
            text=True,
        )

    deadline = time.monotonic() + graceful_timeout
    remaining = _get_rhino9_pids()
    while remaining and time.monotonic() < deadline:
        time.sleep(0.5)
        remaining = _get_rhino9_pids()

    forced: list[int] = []
    if remaining:
        for pid in remaining:
            subprocess.run(
                ["powershell", "-NoProfile", "-Command", f"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue"],
                capture_output=True,
                text=True,
            )
            forced.append(pid)
        time.sleep(1.0)
        still = _get_rhino9_pids()
        if still:
            raise RuntimeError(f"Failed to stop Rhino 9 processes: {still}")

    _cleanup_stale_discovery(pids)
    print(json.dumps({"stopped": True, "pids": pids, "forced": forced}, indent=2), flush=True)
    return 0


def cmd_serve() -> int:
    proc, info = start_and_wait()
    print(json.dumps(info, indent=2), flush=True)
    if proc is not None:
        return proc.wait()
    while True:
        time.sleep(2.0)


def cmd_run(scripts: list[str]) -> int:
    if not scripts:
        raise ValueError("run requires at least one Python script path")

    proc: subprocess.Popen[bytes] | None = None
    launched = False
    try:
        proc, info = start_and_wait()
        launched = proc is not None
        print("HARNESS_READY:", json.dumps(info), flush=True)

        env = os.environ.copy()
        env["PYTHONPATH"] = str(MCP_SRC)
        for script in scripts:
            print(f"=== HARNESS_RUN: {script} ===", flush=True)
            res = subprocess.run([sys.executable, script], env=env)
            if res.returncode != 0:
                print(f"HARNESS_SCRIPT_FAILED: {script} exited with {res.returncode}", flush=True)
                return res.returncode
        return 0
    finally:
        if launched:
            cmd_stop()


def main() -> int:
    parser = argparse.ArgumentParser(description="Rhino 9 + Grasshopper 2 lifecycle harness")
    parser.add_argument("action", choices=["start", "stop", "status", "serve", "run"])
    parser.add_argument("scripts", nargs="*", help="Scripts to execute sequentially for 'run'")
    args = parser.parse_args()

    if args.action == "status":
        return cmd_status()
    if args.action == "start":
        _, info = start_and_wait()
        print(json.dumps(info, indent=2), flush=True)
        return 0
    if args.action == "serve":
        return cmd_serve()
    if args.action == "run":
        return cmd_run(args.scripts)
    return cmd_stop()


if __name__ == "__main__":
    raise SystemExit(main())
