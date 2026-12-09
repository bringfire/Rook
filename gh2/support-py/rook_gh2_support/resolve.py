"""Which provider file a Grasshopper 2 `Listen` slot is predicted to use.

The limit of this, stated once and meant: the rule goes no further than the probe records it names
(gh2/contracts/prediction-cases.json). Those records show whose CONTENT a freshly solved consumer received.
They are not a record of which file Grasshopper 2 opened, or when. The answer is a candidate under the
existence snapshot the caller supplies; an open consumer was seen to keep its earlier value until solved again.

This module touches no file system: every existence answer comes from the `exists` callable.
"""
from typing import Callable, Optional

_RELATIVE = "p03_paths.forms both-exist-differ, only-rel-exists; p03_paths.moved consumer-moved-decoy-at-relative-place; p03_paths.relative-only top-level"
_ABSOLUTE = "p03_paths.forms only-abs-exists; p03_paths.moved consumer-moved"
_NONE = "p03_paths.forms neither-exists"
_INNER_ABSOLUTE = "p03_paths.relative-only-in-cluster control; p07_reader_ctor.ctor-dependencies"
_UNKNOWN = ("p03_paths.relative-only inside-cluster and constructor-built-no-path; p03_paths.relative-only-in-cluster: "
            "one fixture of each kind received nothing, which is not a rule")
_NO_FORM = "a slot that stores neither form names no file"


def _is_root(part: str) -> bool:
    return (len(part) == 2 and part[1] == ":" and part[0].isascii() and part[0].isalpha()) or part.startswith("\\\\")


def _split_segments(items) -> list[str]:
    out = []
    for item in items:
        for seg in item.replace("/", "\\").split("\\"):
            if seg:
                out.append(seg)
    return out


def _join(parts):
    """Windows path text from parts, resolving `.` and `..` lexically and preserving drive/UNC roots."""
    out = []
    for p in parts:
        if p == "." or p == "":
            continue
        if p == "..":
            if out and _is_root(out[-1]):
                continue
            if out and out[-1] != "..":
                out.pop()
                continue
        out.append(p)
    return "\\".join(out)


def _normalize_abs_folders(folders):
    raw = [p.replace("/", "\\") for p in folders]
    if not raw:
        return raw
    is_unc = (
        (len(raw) >= 2 and raw[0] == "" and raw[1] == "")
        or raw[0] in ("\\", "\\\\")
        or raw[0].startswith("\\\\")
    )
    segs = _split_segments(raw)
    if is_unc and len(segs) >= 2:
        return ["\\\\" + segs[0] + "\\" + segs[1]] + segs[2:]
    return segs


def _absolute(form) -> str:
    return _join(_normalize_abs_folders(form["folders"]) + [form["file"] + form["extension"]])


def _relative(form, directory: str) -> str:
    norm = directory.replace("/", "\\")
    segs = _split_segments([norm])
    if norm.startswith("\\\\") and len(segs) >= 2:
        base = ["\\\\" + segs[0] + "\\" + segs[1]] + segs[2:]
    else:
        base = segs
    return _join(base + _split_segments(form["folders"]) + [form["file"] + form["extension"]])


def materialize_slot(slot: dict, context: dict) -> dict:
    """Materialize every stored form (`relative`, `absolute`) independently without requiring existence."""
    kind = context.get("kind")
    if kind not in ("file", "inner-document", "no-path"):
        raise ValueError("unknown context kind: %r" % (kind,))
    if kind == "file":
        directory = context.get("directory")
        if not isinstance(directory, str) or not directory:
            raise ValueError("file context requires a directory")
        rel_path = _relative(slot["relative"], directory) if slot.get("relative") is not None else None
    else:
        rel_path = None
    abs_path = _absolute(slot["absolute"]) if slot.get("absolute") is not None else None
    return {"relative": rel_path, "absolute": abs_path, "context": kind}


def predict_provider(slot: dict, context: dict, exists: Callable[[str], bool]) -> dict:
    """slot: {"absolute": form|None, "relative": form|None}, form = {"folders": [...], "file": str, "extension": str}.
    context: {"kind": "file", "directory": "..."} | {"kind": "inner-document"} | {"kind": "no-path"}.
    Returns {"candidate": str|None, "basis": "relative"|"absolute"|"none"|"unknown", "witness": str}.

    A corroboration by content received, not a record of which file was opened."""
    kind = context.get("kind")
    if kind not in ("file", "inner-document", "no-path"):
        raise ValueError("unknown context kind: %r" % (kind,))
    absolute, relative = slot.get("absolute"), slot.get("relative")
    if absolute is None and relative is None:
        return {"candidate": None, "basis": "none", "witness": _NO_FORM}
    if kind == "file":
        if relative is not None:
            candidate: Optional[str] = _relative(relative, context["directory"])
            if exists(candidate):
                return {"candidate": candidate, "basis": "relative", "witness": _RELATIVE}
        if absolute is not None:
            candidate = _absolute(absolute)
            if exists(candidate):
                return {"candidate": candidate, "basis": "absolute", "witness": _ABSOLUTE}
        return {"candidate": None, "basis": "none", "witness": _NONE}
    if absolute is not None:
        candidate = _absolute(absolute)
        if exists(candidate):
            return {"candidate": candidate, "basis": "absolute", "witness": _INNER_ABSOLUTE}
    return {"candidate": None, "basis": "unknown", "witness": _UNKNOWN}
