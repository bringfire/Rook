"""Content-addressable hashing, RFC 4122 UUID5 over raw bytes, and containment-aligned locators."""
from __future__ import annotations

import hashlib
import ntpath
import os
import sys
import uuid

from .contracts import ensure_gh2_imports

ROOK_GH2_FILE_NAMESPACE = uuid.uuid5(uuid.NAMESPACE_URL, "https://rook.local/gh2/file-bytes/v1")


def content_sha256(raw: bytes) -> str:
    """Lowercase hexadecimal SHA-256 digest of raw file bytes."""
    return hashlib.sha256(raw).hexdigest()


def uuid5_bytes(namespace: uuid.UUID, payload: bytes) -> str:
    """Compute an RFC 4122 §4.3 UUIDv5 directly over arbitrary binary `payload` bytes."""
    if not isinstance(namespace, uuid.UUID):
        raise TypeError("namespace must be a uuid.UUID")
    if not isinstance(payload, (bytes, bytearray, memoryview)):
        raise TypeError("payload must be bytes-like")
    digest = bytearray(hashlib.sha1(namespace.bytes + bytes(payload)).digest()[:16])
    digest[6] = (digest[6] & 0x0F) | 0x50
    digest[8] = (digest[8] & 0x3F) | 0x80
    return str(uuid.UUID(bytes=bytes(digest)))


def canonical_path_key(path: str) -> str:
    """Windows-aligned canonical locator key: ASCII-folds volume root only, preserves non-volume case."""
    if not isinstance(path, str) or not path.strip():
        raise ValueError("path must be a non-empty string")
    p = path.replace("/", "\\")
    if p.startswith("\\\\?\\UNC\\"):
        p = "\\\\" + p[8:]
    elif p.startswith("\\\\?\\"):
        p = p[4:]
    if p.startswith("\\\\"):
        parts = [s for s in p[2:].split("\\") if s]
        if len(parts) >= 2:
            root = ("\\\\" + parts[0] + "\\" + parts[1]).lower()
            return root + "".join("\\" + s for s in parts[2:])
        return p.rstrip("\\") or "\\\\"
    if len(p) >= 2 and p[1] == ":" and p[0].isascii() and p[0].isalpha():
        drive = p[:2].lower()
        rest = p[2:]
        if not rest or rest == "\\" * len(rest):
            return drive + "\\"
        segs = [s for s in rest.split("\\") if s]
        return drive + "\\" + "\\".join(segs)
    return p.rstrip("\\")


def resolve_real_path(path: str | os.PathLike[str]) -> str:
    """Resolve an existing file or folder via Windows handle final path when available."""
    raw = str(path)
    _, support = ensure_gh2_imports()
    if sys.platform == "win32":
        from rook_gh2_support import containment  # noqa: PLC0415

        final, _err = containment._final(raw.replace("/", "\\"))
        if final is not None:
            stripped = containment._strip(final)
            if len(stripped) > 3:
                return stripped.rstrip("\\")
            return stripped
    resolved = os.path.realpath(raw)
    if sys.platform == "win32" and len(resolved) > 3:
        return resolved.rstrip("\\")
    return resolved


def normalize_rel_path(rel_path: str) -> str:
    """Normalized POSIX-style relative path inside a project folder."""
    return rel_path.replace("\\", "/").lstrip("/")


def resolve_lexical_target(base_dir: str, rel_or_abs: str) -> str:
    """Lexically join a project-relative (or absolute) path to `base_dir` for preview simulation."""
    cleaned = rel_or_abs.replace("/", "\\")
    if (
        len(cleaned) >= 2 and cleaned[1] == ":" and cleaned[0].isascii() and cleaned[0].isalpha()
    ) or cleaned.startswith("\\\\"):
        norm = ntpath.normpath(cleaned)
    else:
        norm = ntpath.normpath(ntpath.join(base_dir.replace("/", "\\"), cleaned))
    if len(norm) > 3:
        norm = norm.rstrip("\\")
    return norm
