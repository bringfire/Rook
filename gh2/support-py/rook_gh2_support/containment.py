"""Is a path inside a root? (Windows.)

The rule: for a path that exists, its final path — taken from an open handle on it, so that every junction and link
on the way has been followed by the operating system — lies inside the root's final path, segment by segment. For a
path that does not exist, its deepest existing ancestor is resolved the same way and the remaining segments are
appended. A segment that exists as a link but cannot be followed, or that exists but cannot be opened, gives `False`
with its own reason: nothing is assumed about where it leads. A drive-relative path (`C:name`) is rejected, not
interpreted, and so is anything that is not an absolute path.

What an answer is: true at the moment it was computed. A folder on the path can be exchanged for a junction afterwards
(the tests do exactly that), so an answer does not license a later open by name.
"""
import ctypes
import ctypes.wintypes as wt
import re

from .resolve import materialize_slot

_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_k32.CreateFileW.restype = wt.HANDLE
_k32.CreateFileW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.DWORD, ctypes.c_void_p, wt.DWORD, wt.DWORD, wt.HANDLE]
_k32.GetFinalPathNameByHandleW.restype = wt.DWORD
_k32.GetFinalPathNameByHandleW.argtypes = [wt.HANDLE, wt.LPWSTR, wt.DWORD, wt.DWORD]
_k32.GetFullPathNameW.restype = wt.DWORD
_k32.GetFullPathNameW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.LPWSTR, ctypes.c_void_p]
_k32.CloseHandle.argtypes = [wt.HANDLE]
_INVALID = wt.HANDLE(-1).value
_SHARE_ALL, _OPEN_EXISTING = 0x7, 3
_BACKUP_SEMANTICS, _OPEN_REPARSE_POINT = 0x02000000, 0x00200000
_NOT_FOUND = (2, 3, 53, 67, 123, 161)       # file / path / network path / network name not found, invalid name, bad path name


def _open(path, flags):
    """A handle that asks for no access at all (enough to ask for the final name), or the Windows error code."""
    h = _k32.CreateFileW(path, 0, _SHARE_ALL, None, _OPEN_EXISTING, flags, None)
    if h is None or h == _INVALID:
        return None, ctypes.get_last_error()
    return h, 0


def _final(path):
    """(final path, 0) for something that exists and can be opened, following links; else (None, error code)."""
    h, err = _open(path, _BACKUP_SEMANTICS)
    if h is None:
        return None, err
    try:
        size = 512
        while True:
            buf = ctypes.create_unicode_buffer(size)
            n = _k32.GetFinalPathNameByHandleW(h, buf, size, 0)      # normalised name, DOS volume
            if n == 0:
                return None, ctypes.get_last_error()
            if n < size:
                return buf.value, 0
            size = n + 1
    finally:
        _k32.CloseHandle(h)


def _strip(p):
    """`\\\\?\\C:\\x` -> `C:\\x`; `\\\\?\\UNC\\server\\share\\x` -> `\\\\server\\share\\x`."""
    if p.startswith("\\\\?\\UNC\\"):
        return "\\\\" + p[8:]
    if p.startswith("\\\\?\\"):
        return p[4:]
    return p


def _full(path):
    """The path made absolute and normalised lexically by Windows (`..` collapsed, separators unified)."""
    size = 512
    while True:
        buf = ctypes.create_unicode_buffer(size)
        n = _k32.GetFullPathNameW(path, size, buf, None)
        if n == 0:
            return None
        if n < size:
            return buf.value
        size = n + 1


def _kind(path):
    """'drive-relative', 'not-absolute' or None for an absolute path (drive-rooted, UNC or an extended-length form)."""
    p = path.replace("/", "\\")
    if re.match(r"^[A-Za-z]:(?!\\)", p):
        return "drive-relative"
    if re.match(r"^[A-Za-z]:\\", p) or re.match(r"^\\\\[^\\?.][^\\]*\\[^\\]+", p) or re.match(r"^\\\\\?\\([A-Za-z]:\\|UNC\\[^\\]+\\[^\\]+)", p):
        return None
    return "not-absolute"


def _segments(p):
    p = _strip(p).rstrip("\\")
    if p.startswith("\\\\"):
        parts = p[2:].split("\\")
        return ["\\\\" + parts[0] + "\\" + parts[1]] + parts[2:]
    return p.split("\\")


def _result(contained, reason, path=None, root=None, ancestor=None):
    return {"contained": contained, "reason": reason, "resolved_path": path, "resolved_root": root, "resolved_ancestor": ancestor}


def is_contained(path: str, root: str) -> dict:
    """{"contained": bool, "reason": str, "resolved_path": str|None, "resolved_root": str|None, "resolved_ancestor": str|None}.

    reason is one of: inside, is-root, outside, drive-relative, not-absolute, root-unresolved, ancestor-not-openable,
    unresolvable-link. `resolved_ancestor` is the deepest part of the path that exists, as the operating system names
    it through an open handle; `resolved_path` is that plus the segments that do not exist yet."""
    for p in (path, root):
        k = _kind(p)
        if k is not None:
            return _result(False, k)
    resolved_root, err = _final(root.replace("/", "\\"))
    if resolved_root is None:
        return _result(False, "root-unresolved")
    resolved_root = _strip(resolved_root)

    full = _full(path.replace("/", "\\")) if not path.startswith("\\\\?\\") else path.replace("/", "\\")
    if full is None:
        return _result(False, "not-absolute", root=resolved_root)
    current, missing = full.rstrip("\\") if len(full.rstrip("\\")) > 2 else full, []
    while True:
        final, err = _final(current)
        if final is not None:
            break
        # it could not be opened by following links: does the name itself exist?
        h, err2 = _open(current, _BACKUP_SEMANTICS | _OPEN_REPARSE_POINT)
        if h is not None:
            _k32.CloseHandle(h)
            return _result(False, "unresolvable-link", root=resolved_root)        # a link that leads nowhere we can see
        if err2 not in _NOT_FOUND:
            return _result(False, "ancestor-not-openable", root=resolved_root)    # it exists and refuses
        cut = current.rstrip("\\").rfind("\\")
        if cut <= 0 or current.rstrip("\\").endswith(":") or (current.startswith("\\\\") and len([s for s in current.split("\\") if s]) <= 2):
            return _result(False, "ancestor-not-openable", root=resolved_root)    # not even the volume can be opened
        missing.insert(0, current[cut + 1:])
        current = current[:cut] if cut > 2 or current.startswith("\\\\") else current[:cut + 1]
    ancestor = _strip(final)
    resolved = ancestor.rstrip("\\") + "".join("\\" + m for m in missing) if missing else ancestor
    # Names are compared as the operating system reported them through the handles, exactly: lower-casing them would
    # take `trusted` for `Trusted` where a folder is case-sensitive and both exist. Only the volume (a drive letter, or
    # a server and share) is compared without regard to case. A segment that does not exist yet is compared as given:
    # it cannot lie on the way to the root, because the root exists and would have been the resolved ancestor.
    a, b = _segments(resolved), _segments(resolved_root)
    a[0], b[0] = a[0].lower(), b[0].lower()
    if a == b:
        return _result(True, "is-root", resolved, resolved_root, ancestor)
    if len(a) > len(b) and a[:len(b)] == b:
        return _result(True, "inside", resolved, resolved_root, ancestor)
    return _result(False, "outside", resolved, resolved_root, ancestor)


_FAILURE_PRIORITY = {
    "drive-relative": 0,
    "not-absolute": 0,
    "unresolvable-link": 1,
    "ancestor-not-openable": 2,
    "outside": 3,
    "root-unresolved": 4,
}


def _check_against_roots(path: str, roots: tuple[str, ...]) -> dict:
    best_failure = None
    best_rank = 99
    for root in roots:
        res = is_contained(path, root)
        if res["contained"]:
            return res
        rank = _FAILURE_PRIORITY.get(res["reason"], 5)
        if best_failure is None or rank < best_rank:
            best_failure = res
            best_rank = rank
    assert best_failure is not None
    return best_failure


def check_slot_containment(slot: dict, context: dict, roots) -> dict:
    """Evaluate containment for every materialized candidate form of a listen slot against trusted roots.

    Missing N1 relative paths are checked via `is_contained` (deepest existing ancestor). If `slot` carries a
    relative form and the consumer context has no directory (`inner-document` or `no-path`), fails closed with
    `relative-unmaterializable`. Every non-null materialized form must be contained in at least one trusted root.
    """
    roots_tuple = tuple(roots)
    materialized = materialize_slot(slot, context)
    has_rel = slot.get("relative") is not None
    forms = {"relative": None, "absolute": None}
    if has_rel and materialized["context"] in ("inner-document", "no-path"):
        if materialized["absolute"] is not None and roots_tuple:
            forms["absolute"] = _check_against_roots(materialized["absolute"], roots_tuple)
        return {
            "contained": False,
            "reason": "relative-unmaterializable",
            "forms": forms,
            "materialized": materialized,
        }
    if materialized["relative"] is None and materialized["absolute"] is None:
        return {
            "contained": True,
            "reason": "no-paths",
            "forms": forms,
            "materialized": materialized,
        }
    if not roots_tuple:
        return {
            "contained": False,
            "reason": "no-trusted-roots",
            "forms": forms,
            "materialized": materialized,
        }
    for key in ("relative", "absolute"):
        p = materialized[key]
        if p is not None:
            forms[key] = _check_against_roots(p, roots_tuple)
    for key in ("relative", "absolute"):
        res = forms[key]
        if res is not None and not res["contained"]:
            return {
                "contained": False,
                "reason": res["reason"],
                "forms": forms,
                "materialized": materialized,
            }
    return {
        "contained": True,
        "reason": "contained",
        "forms": forms,
        "materialized": materialized,
    }
