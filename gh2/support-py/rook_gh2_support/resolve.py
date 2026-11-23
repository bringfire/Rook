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


def _join(parts):
    """Windows path text from parts, resolving `.` and `..` lexically (nothing is looked up)."""
    out = []
    for p in parts:
        if p == "." or p == "":
            continue
        if p == ".." and out and out[-1] != ".." and not out[-1].endswith(":"):
            out.pop()
            continue
        out.append(p)
    return "\\".join(out)


def _absolute(form) -> str:
    return _join(list(form["folders"]) + [form["file"] + form["extension"]])


def _relative(form, directory: str) -> str:
    base = [s for s in directory.replace("/", "\\").split("\\") if s != ""]
    return _join(base + list(form["folders"]) + [form["file"] + form["extension"]])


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
