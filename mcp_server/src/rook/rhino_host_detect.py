"""Pure-stdlib Win32 FileVersion + 64-bit HKLM Rhino host detector.

Shared by `rhino_launch.py` and `doctor.py` (including bundled CPython 3.11.9
offline doctor runs where third-party libraries like httpx/anyio/mcp are absent).
"""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import os
from pathlib import Path
from typing import Mapping, Callable

try:
    import winreg
except ImportError:  # pragma: no cover - non-Windows
    winreg = None  # type: ignore[assignment]


class _VS_FIXEDFILEINFO(ctypes.Structure):
    _fields_ = [
        ("dwSignature", wintypes.DWORD),
        ("dwStrucVersion", wintypes.DWORD),
        ("dwFileVersionMS", wintypes.DWORD),
        ("dwFileVersionLS", wintypes.DWORD),
        ("dwProductVersionMS", wintypes.DWORD),
        ("dwProductVersionLS", wintypes.DWORD),
        ("dwFileFlagsMask", wintypes.DWORD),
        ("dwFileFlags", wintypes.DWORD),
        ("dwFileOS", wintypes.DWORD),
        ("dwFileType", wintypes.DWORD),
        ("dwFileSubtype", wintypes.DWORD),
        ("dwFileDateMS", wintypes.DWORD),
        ("dwFileDateLS", wintypes.DWORD),
    ]


def read_exe_file_major(exe_path: Path | str) -> int | None:
    """Return Win32 VS_FIXEDFILEINFO FileVersion major (dwFileVersionMS >> 16)."""
    if os.name != "nt":
        return None
    target = str(exe_path)
    try:
        version_dll = ctypes.WinDLL("version", use_last_error=True)
    except OSError:
        return None

    version_dll.GetFileVersionInfoSizeW.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(wintypes.DWORD)]
    version_dll.GetFileVersionInfoSizeW.restype = wintypes.DWORD
    version_dll.GetFileVersionInfoW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
    version_dll.GetFileVersionInfoW.restype = wintypes.BOOL
    version_dll.VerQueryValueW.argtypes = [
        ctypes.c_void_p,
        wintypes.LPCWSTR,
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(wintypes.UINT),
    ]
    version_dll.VerQueryValueW.restype = wintypes.BOOL

    handle = wintypes.DWORD(0)
    size = version_dll.GetFileVersionInfoSizeW(target, ctypes.byref(handle))
    if size <= 0:
        return None

    buf = ctypes.create_string_buffer(size)
    if not version_dll.GetFileVersionInfoW(target, 0, size, buf):
        return None

    ptr = ctypes.c_void_p()
    length = wintypes.UINT(0)
    if not version_dll.VerQueryValueW(buf, "\\", ctypes.byref(ptr), ctypes.byref(length)):
        return None
    if not ptr.value or length.value < ctypes.sizeof(_VS_FIXEDFILEINFO):
        return None

    info = ctypes.cast(ptr, ctypes.POINTER(_VS_FIXEDFILEINFO)).contents
    if info.dwSignature != 0xFEEF04BD:
        return None
    return int((info.dwFileVersionMS >> 16) & 0xFFFF)


def read_registry_install_dirs(reg_version: str) -> dict[str, str] | None:
    """Read 64-bit HKLM McNeel Install values for '8.0' or '9.0' (never '7.0')."""
    if reg_version not in ("8.0", "9.0") or winreg is None:
        return None
    subkey = rf"SOFTWARE\McNeel\Rhinoceros\{reg_version}\Install"
    access = winreg.KEY_READ | getattr(winreg, "KEY_WOW64_64KEY", 0)
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, subkey, 0, access) as key:
            values: dict[str, str] = {}
            for name in ("Path", "InstallPath"):
                try:
                    raw, _ = winreg.QueryValueEx(key, name)
                    if isinstance(raw, str) and raw.strip():
                        values[name] = raw.strip()
                except OSError:
                    continue
            return values
    except OSError:
        return None


def _candidate_rhino_exes(
    reg_values: Mapping[str, str],
    expected_major: int,
    *,
    program_files: str | None = None,
) -> list[Path]:
    candidates: list[Path] = []
    seen: set[str] = set()

    def _add(p: Path) -> None:
        key = str(p).lower()
        if key not in seen:
            seen.add(key)
            candidates.append(p)

    path_val = str(reg_values.get("Path") or "").strip().rstrip("\\/")
    if path_val:
        _add(Path(path_val) / "Rhino.exe")

    install_path_val = str(reg_values.get("InstallPath") or "").strip().rstrip("\\/")
    if install_path_val:
        _add(Path(install_path_val) / "System" / "Rhino.exe")

    pf_root = (
        program_files
        or os.environ.get("ProgramW6432")
        or os.environ.get("ProgramFiles")
        or r"C:\Program Files"
    )
    _add(Path(pf_root) / f"Rhino {expected_major}" / "System" / "Rhino.exe")
    return candidates


def detect_installed_rhino_hosts(
    *,
    read_reg: Callable[[str], Mapping[str, str] | None] | None = None,
    read_file_major: Callable[[Path | str], int | None] | None = None,
    path_exists: Callable[[Path], bool] | None = None,
    program_files: str | None = None,
) -> dict[str, Path]:
    """Detect installed Rhino 8 and Rhino 9 executables using Win32 FileVersion major."""
    reg_reader = read_reg or read_registry_install_dirs
    major_reader = read_file_major or read_exe_file_major
    exists_fn = path_exists or (lambda p: p.exists())
    found: dict[str, Path] = {}

    for key_str, reg_ver, expected_major in (("8", "8.0", 8), ("9", "9.0", 9)):
        reg_values = reg_reader(reg_ver)
        if reg_values is None:
            continue
        for cand in _candidate_rhino_exes(reg_values, expected_major, program_files=program_files):
            try:
                if not exists_fn(cand):
                    continue
            except OSError:
                continue
            if major_reader(cand) == expected_major:
                found[key_str] = cand
                break
    return found
