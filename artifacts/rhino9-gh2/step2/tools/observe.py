# Step 2 — start Rhino 9, watch it from outside, close it. Nothing here calls Rook and nothing presses a key.
# What is read: the modules loaded in the process and their paths; the top-level windows of the process;
# RookNative's own files for that process id (discovery record, companion status, companion-load log).
import csv, ctypes, io, json, os, subprocess, sys, time
from ctypes import wintypes
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reg  # noqa: E402

_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_psapi = ctypes.WinDLL("psapi", use_last_error=True)
_u32 = ctypes.WinDLL("user32", use_last_error=True)
_k32.OpenProcess.restype = wintypes.HANDLE
_k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
_k32.CloseHandle.argtypes = [wintypes.HANDLE]
_psapi.EnumProcessModulesEx.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.HMODULE), wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), wintypes.DWORD]
_psapi.GetModuleFileNameExW.argtypes = [wintypes.HANDLE, wintypes.HMODULE, wintypes.LPWSTR, wintypes.DWORD]
_ENUM = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
_u32.EnumWindows.argtypes = [_ENUM, wintypes.LPARAM]
_u32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
_u32.IsWindowVisible.argtypes = [wintypes.HWND]
_u32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
_u32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
_k32.ProcessIdToSessionId.argtypes = [wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
_wts = ctypes.WinDLL("wtsapi32", use_last_error=True)
_wts.WTSQuerySessionInformationW.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.c_int, ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(wintypes.DWORD)]
_wts.WTSFreeMemory.argtypes = [ctypes.c_void_p]


def modules(pid):
    """Paths of the modules loaded in a process, or None if the process cannot be read."""
    h = _k32.OpenProcess(0x0410, False, pid)
    if not h:
        return None
    try:
        arr = (wintypes.HMODULE * 16384)()
        needed = wintypes.DWORD()
        if not _psapi.EnumProcessModulesEx(h, arr, ctypes.sizeof(arr), ctypes.byref(needed), 3):
            return None
        n = min(needed.value // ctypes.sizeof(wintypes.HMODULE), 16384)
        buf = ctypes.create_unicode_buffer(2048)
        out = []
        for i in range(n):
            if _psapi.GetModuleFileNameExW(h, arr[i], buf, 2048):
                out.append(buf.value)
        return out
    finally:
        _k32.CloseHandle(h)


def windows(pid):
    """Visible top-level windows of a process: title and class."""
    found = []

    def cb(hwnd, _l):
        p = wintypes.DWORD()
        _u32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and _u32.IsWindowVisible(hwnd):
            t, c = ctypes.create_unicode_buffer(512), ctypes.create_unicode_buffer(256)
            _u32.GetWindowTextW(hwnd, t, 512); _u32.GetClassNameW(hwnd, c, 256)
            found.append({"title": t.value, "class": c.value})
        return True
    _u32.EnumWindows(_ENUM(cb), 0)
    return found


def rhino_exe(version="9.0"):
    """Requirement I-1: the exact version's key, an existing file, and the file's own version."""
    v = reg.values(r"SOFTWARE\McNeel\Rhinoceros\%s\Install" % version, reg.HKLM)
    if not v or "ExePath" not in v:
        return None, "no Install key for Rhino %s" % version
    exe = v["ExePath"][1]
    if not os.path.isfile(exe):
        return None, "the Install key names a file that is not there: %s" % exe
    out = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-Item -LiteralPath '%s').VersionInfo.ProductVersion" % exe],
                         capture_output=True, text=True).stdout.strip()
    if not out.startswith(version.split(".")[0] + "."):
        return None, "the file's version is %s, not Rhino %s" % (out, version)
    return exe, out


def parse_tasklist(text):
    """Rows of `tasklist /V /FO CSV /NH`: process id, session number, user name ('N/A' when Windows will not say)."""
    rows = []
    for row in csv.reader(io.StringIO(text)):
        if len(row) >= 7 and row[0].lower() == "rhino.exe":
            rows.append({"pid": row[1], "session": row[3], "user": row[6]})
    return rows


def rhino_processes():
    return parse_tasklist(subprocess.run(["tasklist", "/V", "/FI", "IMAGENAME eq Rhino.exe", "/FO", "CSV", "/NH"], capture_output=True, text=True).stdout)


def split_mine(procs, own_session, own_user):
    """(mine, others): a Rhino is mine when it runs in this sign-in or under this user name; any other belongs to another account."""
    mine = [p["pid"] for p in procs if p["session"] == str(own_session) or p["user"].lower().split("\\")[-1] == own_user.lower()]
    return mine, [p["pid"] for p in procs if p["pid"] not in mine]


def own_session():
    sid = wintypes.DWORD()
    _k32.ProcessIdToSessionId(os.getpid(), ctypes.byref(sid))
    return str(sid.value)


def rhino_running():
    """Every Rhino on the machine, whoever started it."""
    return [p["pid"] for p in rhino_processes()]


def session_state():
    """'active' while this sign-in is the one on the screen (a locked screen counts as active); 'disconnected' once another
    user has the screen. Windows' own answer (WTSConnectState); anything else is returned as its number."""
    buf, n = ctypes.c_void_p(), wintypes.DWORD()
    if not _wts.WTSQuerySessionInformationW(None, 0xFFFFFFFF, 8, ctypes.byref(buf), ctypes.byref(n)):
        return "unknown"
    try:
        v = ctypes.cast(buf, ctypes.POINTER(ctypes.c_int)).contents.value
    finally:
        _wts.WTSFreeMemory(buf)
    return {0: "active", 1: "connected", 4: "disconnected"}.get(v, "state %d" % v)


def conditions():
    """What a start ran under, besides the prepared state: who has the screen, and Rhinos of other accounts running at the time."""
    return {"session": session_state(), "rhino_of_other_accounts": split_mine(rhino_processes(), own_session(), os.environ.get("USERNAME", ""))[1]}


def _pick(mods, name):
    for m in mods or []:
        if os.path.basename(m).lower() == name:
            return m
    return None


def rook_files(roots, pid):
    out = {}
    for folder in (roots.rook_local / "discovery", roots.temp_rook):
        for label, fn in (("instance", "instance-%d-native.json" % pid), ("companion", "companion-%d.json" % pid), ("load_log", "companion-load-%d.log" % pid)):
            f = folder / fn
            if label in out or not f.exists():
                continue
            try:
                raw = f.read_bytes()
                text = raw.decode("utf-16") if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else raw.decode("utf-8", errors="replace")
                out[label] = {"path": str(f), "text": text}
            except OSError:
                pass
    return out


def gh_routes(files):
    try:
        return len(json.loads(files["instance"]["text"])["capabilities"]["ghRoutes"])
    except Exception:
        return 0


class RhinoHost:
    DEADLINE, ATTENDED_DEADLINE, NO_NATIVE_AFTER, SETTLE, CLOSE_WAIT = 150, 900, 60, 6, 45

    def __init__(self, roots, exe, say=print, major="9"):
        self.roots, self.exe, self.say, self.major = roots, exe, say, major
        self._enters, self._reader = [], None

    def _listen_for_enter(self):
        """Attended runs only: the person presses Enter in the terminal to say 'Rhino is open and idle'. Nothing is sent to Rhino."""
        if self._reader is None:
            import threading

            def read():
                while sys.stdin.readline():
                    self._enters.append(time.time())
            self._reader = threading.Thread(target=read, daemon=True)
            self._reader.start()

    def start(self):
        p = subprocess.Popen([self.exe, "/nosplash"] + list(getattr(self, "extra_args", [])))
        return {"pid": p.pid, "proc": p, "t0": time.time(), "started_utc": datetime.now(timezone.utc).isoformat()}

    def read(self, h):
        mods = modules(h["pid"])
        files = rook_files(self.roots, h["pid"])
        native, companion = _pick(mods, "rooknative.rhp"), _pick(mods, "rook.rhp")
        clr = next((m for m in mods or [] if os.path.basename(m).lower() in ("coreclr.dll", "clr.dll")), None)
        other = [m for m in mods or [] if "rook" in os.path.basename(m).lower() and m not in (native, companion)]
        routes = gh_routes(files)
        return {"native_path": native, "companion_path": companion, "runtime_module": clr, "other_rook_modules": other,
                "gh_routes": routes, "ready": bool(native and companion and routes), "module_count": len(mods or []), "files": files}

    def observe(self, h, attended):
        p, t0 = h["proc"], h["t0"]
        deadline = self.ATTENDED_DEADLINE if attended else self.DEADLINE
        seen_windows, marks, main_seen, told, state, why = [], {}, None, False, {}, "deadline"
        if attended:
            self._listen_for_enter()
            self.say("   Watching Rhino (process %d). If it shows a window of its own, answer it as you normally would." % h["pid"])
            self.say("   If this is still waiting when Rhino is open and idle, press Enter HERE (in this terminal, not in Rhino).")
        while True:
            now = time.time() - t0
            if p.poll() is not None:
                why = "the process ended by itself (exit code %s)" % p.returncode
                break
            state = self.read(h)
            for w in windows(h["pid"]):
                if w not in seen_windows:
                    seen_windows.append(w)
                    marks.setdefault("window: %s [%s]" % (w["title"], w["class"]), round(now, 1))
            if attended:                                   # the person's Enter, not a window title, says "idle"
                pressed = [t for t in self._enters if t > t0]
                if pressed and main_seen is None:
                    main_seen = pressed[0] - t0
                    marks["person said Rhino is open and idle"] = round(main_seen, 1)
            elif main_seen is None and any(("Rhino %s" % self.major) in w["title"] and w["class"].startswith("Afx:") for w in windows(h["pid"])):
                main_seen = now
                marks["main window"] = round(now, 1)
            for key in ("native_path", "companion_path", "ready"):
                if state[key] and key not in marks:
                    marks[key] = round(now, 1)
            dialog = [w for w in windows(h["pid"]) if w["class"] == "#32770"]
            if attended and dialog and not told:
                self.say("   Rhino is showing a window: %r. Answer it as you normally would." % dialog[0]["title"]); told = True
            if state["ready"]:
                why = "ready"; break
            log = state["files"].get("load_log", {}).get("text", "")
            if "startup window expired" in log:
                why = "RookNative gave up loading the companion"; break
            if main_seen is not None and not state["native_path"] and now - main_seen > self.NO_NATIVE_AFTER:
                why = "RookNative was not loaded %d s after Rhino was open (%s)" % (
                    self.NO_NATIVE_AFTER, "the person's Enter" if attended else "its main window"); break
            if now > deadline:
                break
            time.sleep(2)
        if p.poll() is None:
            time.sleep(self.SETTLE)
            state = self.read(h)
        state.update({"pid": h["pid"], "started_utc": h["started_utc"], "seconds": round(time.time() - t0, 1), "stopped_watching_because": why,
                      "first_seen_at_seconds": marks, "windows": seen_windows, "attended": attended})
        return state

    def wait_until_closed_by_person(self, h):
        seen = []
        while h["proc"].poll() is None:
            for w in windows(h["pid"]):
                if w not in seen:
                    seen.append(w)
            time.sleep(2)
        return seen

    def close(self, h):
        p = h["proc"]
        if p.poll() is not None:
            return "had already ended"
        subprocess.run(["powershell", "-NoProfile", "-Command", "$p = Get-Process -Id %d -ErrorAction SilentlyContinue; if ($p) { [void]$p.CloseMainWindow() }" % h["pid"]],
                       capture_output=True)
        try:
            p.wait(self.CLOSE_WAIT)
            return "closed"
        except subprocess.TimeoutExpired:
            still = windows(h["pid"])
            p.kill(); p.wait(30)
            return "ended by the runner (did not close in %d s; windows then: %s)" % (self.CLOSE_WAIT, [w["title"] for w in still if w["title"]])
