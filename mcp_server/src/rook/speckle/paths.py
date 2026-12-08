"""Path containment, opaque storage keys, and atomic JSON helpers for Rook Speckle."""

from __future__ import annotations

import json
import os
import re
import stat
import tempfile
import hashlib
from pathlib import Path
from typing import Any, Mapping

from rook.runtime_paths import resolve_runtime_paths

OPERATION_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")


class SpecklePathError(ValueError):
    """Raised when a Speckle identifier or storage path fails validation."""


def validate_operation_id(op_id: str) -> str:
    """Validate a caller-supplied operationId against the strict ASCII grammar."""
    if not isinstance(op_id, str) or not OPERATION_ID_RE.fullmatch(op_id):
        raise SpecklePathError(
            "operationId must match ^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$"
        )
    return op_id


def opaque_key(raw: str, *, length: int = 24) -> str:
    """Return a deterministic compact lowercase SHA-256 hex key safe for Windows MAX_PATH."""
    if not isinstance(raw, str) or not raw:
        raise SpecklePathError("Key input must be a non-empty string")
    if length < 12 or length > 64:
        raise SpecklePathError("Key length must be between 12 and 64")
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()[:length]


def canonical_path(path: Path) -> Path:
    """Expand and resolve a path without requiring the leaf to exist yet."""
    return path.expanduser().resolve(strict=False)


def is_under(path: Path, root: Path) -> bool:
    """Return True if `path` resolves inside `root`."""
    try:
        canonical_path(path).relative_to(canonical_path(root))
    except ValueError:
        return False
    return True


def is_symlink_or_reparse(path: Path) -> bool:
    """Return True if `path` is a symlink, Windows junction, or reparse point."""
    if path.is_symlink():
        return True
    is_junction = getattr(path, "is_junction", None)
    if is_junction is not None and is_junction():
        return True
    try:
        attributes = os.lstat(path).st_file_attributes
    except (AttributeError, FileNotFoundError, OSError):
        return False
    return bool(attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _assert_no_reparse_between(target: Path, root: Path) -> None:
    """Ensure neither `root` nor any existing path segment up to `target` is a reparse point."""
    canon_root = canonical_path(root)
    if root.exists() and is_symlink_or_reparse(root):
        raise SpecklePathError(f"Storage root is a symlink or reparse point: {root}")
    try:
        rel = canonical_path(target).relative_to(canon_root)
    except ValueError as exc:
        raise SpecklePathError(f"Path escapes storage root: {target}") from exc

    cur = canon_root
    for part in rel.parts:
        cur = cur / part
        if cur.exists() and is_symlink_or_reparse(cur):
            raise SpecklePathError(f"Path segment is a symlink or reparse point: {cur}")


def assert_contained_path(path: Path, root: Path) -> Path:
    """Validate that `path` is contained inside `root` without symlinks/reparse points."""
    canon_root = canonical_path(root)
    canon_target = canonical_path(path)
    if not is_under(canon_target, canon_root):
        raise SpecklePathError(f"Path escapes storage root: {path}")
    _assert_no_reparse_between(canon_target, canon_root)
    return canon_target


def assert_contained_regular_file(path: Path, root: Path) -> Path:
    """Validate that `path` exists inside `root`, is not a reparse point, and is a regular file."""
    canon_target = assert_contained_path(path, root)
    try:
        mode = os.lstat(canon_target).st_mode
    except OSError as exc:
        raise SpecklePathError(f"File is missing or unreadable: {canon_target}") from exc
    if not stat.S_ISREG(mode):
        raise SpecklePathError(f"Path is not a regular file: {canon_target}")
    return canon_target


def get_speckle_data_root(data_root: Path | None = None) -> Path:
    """Return the Rook Speckle data root directory."""
    base = data_root if data_root is not None else resolve_runtime_paths().data_root
    return canonical_path(base) / "speckle"


def ensure_contained_dir(path: Path, root: Path) -> Path:
    """Create `path` inside `root` after verifying containment and absence of reparse points."""
    root.mkdir(parents=True, exist_ok=True)
    canon_target = assert_contained_path(path, root)
    canon_target.mkdir(parents=True, exist_ok=True)
    _assert_no_reparse_between(canon_target, root)
    return canon_target


def atomic_write_json(path: Path, payload: Mapping[str, Any], root: Path) -> None:
    """Atomically write JSON to `path` inside `root` via temp file + fsync + os.replace."""
    ensure_contained_dir(path.parent, root)
    canon_target = assert_contained_path(path, root)
    encoded = json.dumps(payload, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8")

    fd, tmp_name = tempfile.mkstemp(prefix=".tmp-", suffix=".json", dir=str(canon_target.parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(encoded)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, canon_target)
    except BaseException:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def read_json_file(path: Path, root: Path) -> dict[str, Any]:
    """Read and parse a regular UTF-8 JSON object file contained inside `root`."""
    canon_target = assert_contained_regular_file(path, root)
    raw = canon_target.read_text(encoding="utf-8")
    parsed = json.loads(raw)
    if not isinstance(parsed, dict):
        raise SpecklePathError(f"Expected JSON object in {canon_target}")
    return parsed
