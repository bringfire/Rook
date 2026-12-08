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
    return (len(part) == 2 and part[1] == ":" and part[0].isalpha()) or part.startswith("\\\\")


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
    if (raw[0] == "" and len(raw) >= 4 and raw[1] == "") or raw[0] in ("\\", "\\\\"):
        rest = [p for p in raw[1:] if p not in ("", "\\")]
        if len(rest) >= 2:
            return ["\\\\" + rest[0] + "\\" + rest[1]] + rest[2:]
        return rest
    if raw[0].startswith("\\\\"):
        head = [s for s in raw[0][2:].split("\\") if s]
        if len(head) >= 2:
            return ["\\\\" + head[0] + "\\" + head[1]] + head[2:] + raw[1:]
        if len(head) == 1 and len(raw) >= 2 and raw[1]:
            share_parts = [s for s in raw[1].split("\\") if s]
            if share_parts:
                return ["\\\\" + head[0] + "\\" + share_parts[0]] + share_parts[1:] + raw[2:]
    return raw


def _absolute(form) -> str:
    return _join(_normalize_abs_folders(form["folders"]) + [form["file"] + form["extension"]])


def _relative(form, directory: str) -> str:
    norm = directory.replace("/", "\\")
    if norm.startswith("\\\\"):
        parts = [s for s in norm[2:].split("\\") if s]
        base = (["\\\\" + parts[0] + "\\" + parts[1]] + parts[2:]) if len(parts) >= 2 else parts
    else:
        base = [s for s in norm.split("\\") if s]
    return _join(base + [p.replace("/", "\\") for p in form["folders"]] + [form["file"] + form["extension"]])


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
