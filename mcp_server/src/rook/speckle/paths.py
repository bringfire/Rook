"""Path containment, opaque storage keys, and atomic JSON helpers for Rook Speckle."""

from __future__ import annotations

import asyncio
import hashlib
import json
import os
import re
import stat
import tempfile
import threading
import time
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping

if os.name == "nt":
    import msvcrt
else:  # pragma: no cover
    import fcntl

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


def _abs_unresolved(path: Path) -> Path:
    """Return an absolute path collapsing `.` / `..` WITHOUT resolving symlinks/junctions."""
    return Path(os.path.abspath(os.path.expanduser(str(path))))


def _lstat_exists(path: Path) -> bool:
    try:
        os.lstat(path)
        return True
    except (FileNotFoundError, NotADirectoryError):
        return False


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


def _assert_no_reparse_between_unresolved(abs_target: Path, abs_root: Path) -> None:
    """Inspect unresolved `abs_root` and every segment to `abs_target` for reparse points."""
    if _lstat_exists(abs_root) and is_symlink_or_reparse(abs_root):
        raise SpecklePathError(f"Storage root is a symlink or reparse point: {abs_root}")
    try:
        rel = abs_target.relative_to(abs_root)
    except ValueError as exc:
        raise SpecklePathError(f"Path escapes storage root: {abs_target}") from exc

    cur = abs_root
    for part in rel.parts:
        cur = cur / part
        if _lstat_exists(cur) and is_symlink_or_reparse(cur):
            raise SpecklePathError(f"Path segment is a symlink or reparse point: {cur}")


def assert_contained_path(path: Path, root: Path) -> Path:
    """Validate that `path` is contained inside `root` without symlinks/junctions/reparse points."""
    abs_root = _abs_unresolved(root)
    abs_target = _abs_unresolved(path)
    _assert_no_reparse_between_unresolved(abs_target, abs_root)

    canon_root = canonical_path(abs_root)
    canon_target = canonical_path(abs_target)
    try:
        canon_target.relative_to(canon_root)
    except ValueError as exc:
        raise SpecklePathError(f"Resolved path escapes storage root: {path}") from exc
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


def assert_not_existing_reparse_leaf(path: Path) -> None:
    """Refuse overwriting an existing symlink/junction/non-regular file at `path`."""
    abs_target = _abs_unresolved(path)
    if _lstat_exists(abs_target):
        if is_symlink_or_reparse(abs_target):
            raise SpecklePathError(f"Destination leaf is a symlink or reparse point: {path}")
        mode = os.lstat(abs_target).st_mode
        if not stat.S_ISREG(mode):
            raise SpecklePathError(f"Destination leaf is not a regular file: {path}")


def get_speckle_data_root(data_root: Path | None = None) -> Path:
    """Return the Rook Speckle data root directory."""
    base = data_root if data_root is not None else resolve_runtime_paths().data_root
    return _abs_unresolved(base) / "speckle"


def ensure_contained_dir(path: Path, root: Path) -> Path:
    """Create `path` inside `root` after verifying containment and absence of reparse points."""
    abs_root = _abs_unresolved(root)
    if _lstat_exists(abs_root) and is_symlink_or_reparse(abs_root):
        raise SpecklePathError(f"Storage root is a symlink or reparse point: {abs_root}")
    abs_root.mkdir(parents=True, exist_ok=True)
    canon_target = assert_contained_path(path, root)
    canon_target.mkdir(parents=True, exist_ok=True)
    _assert_no_reparse_between_unresolved(_abs_unresolved(path), abs_root)
    return canon_target


def make_exclusive_temp_file(
    parent: Path,
    root: Path,
    *,
    prefix: str = ".tmp-",
    suffix: str = ".part",
) -> tuple[int, Path]:
    """Create an exclusive temporary file inside a verified contained directory."""
    canon_parent = ensure_contained_dir(parent, root)
    fd, tmp_name = tempfile.mkstemp(prefix=prefix, suffix=suffix, dir=str(canon_parent))
    return fd, Path(tmp_name)


def atomic_write_json(path: Path, payload: Mapping[str, Any], root: Path) -> None:
    """Atomically write JSON to `path` inside `root` via exclusive temp file + fsync + os.replace."""
    canon_target = assert_contained_path(path, root)
    assert_not_existing_reparse_leaf(path)
    encoded = json.dumps(payload, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8")

    fd, tmp_path = make_exclusive_temp_file(path.parent, root, prefix=".tmp-", suffix=".json")
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(encoded)
            handle.flush()
            os.fsync(handle.fileno())
        assert_not_existing_reparse_leaf(path)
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


_HELD_LOCK_GUARD = threading.Lock()
_HELD_LOCK_PATHS: set[Path] = set()


class LockContentionError(RuntimeError):
    """Raised when an exclusive non-reentrant lock is already held."""


@dataclass(slots=True)
class ExclusiveFileLock:
    """Process-lifetime non-reentrant OS byte-range lock inside `root`."""

    path: Path
    root: Path
    fd: int | None

    @classmethod
    def acquire(
        cls,
        lock_path: Path,
        root: Path,
        *,
        metadata: str = "",
        timeout_seconds: float = 0.0,
        poll_interval_seconds: float = 0.025,
    ) -> ExclusiveFileLock:
        """Acquire a non-reentrant OS byte-range lock inside a contained directory."""
        ensure_contained_dir(lock_path.parent, root)
        unresolved_leaf = _abs_unresolved(lock_path)
        assert_contained_path(unresolved_leaf, root)
        assert_not_existing_reparse_leaf(unresolved_leaf)
        resolved_path = unresolved_leaf.resolve(strict=False)
        assert_contained_path(resolved_path, root)
        assert_not_existing_reparse_leaf(resolved_path)

        open_flags = os.O_CREAT | os.O_RDWR | getattr(os, "O_NOFOLLOW", 0)
        deadline = time.monotonic() + max(0.0, float(timeout_seconds))
        while True:
            with _HELD_LOCK_GUARD:
                if resolved_path not in _HELD_LOCK_PATHS:
                    fd = os.open(resolved_path, open_flags, 0o600)
                    locked_os = False
                    try:
                        assert_contained_regular_file(resolved_path, root)
                        st_fd = os.fstat(fd)
                        st_leaf = os.lstat(resolved_path)
                        if not stat.S_ISREG(st_fd.st_mode) or (
                            st_fd.st_ino and st_leaf.st_ino and st_fd.st_ino != st_leaf.st_ino
                        ):
                            raise SpecklePathError(f"Lock target changed during open: {resolved_path}")
                        os.lseek(fd, 0, os.SEEK_SET)
                        if os.name == "nt":
                            msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
                        else:  # pragma: no cover
                            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                        locked_os = True
                        _HELD_LOCK_PATHS.add(resolved_path)
                        if metadata:
                            try:
                                os.lseek(fd, 16, os.SEEK_SET)
                                payload = (
                                    f"pid={os.getpid()} {metadata} "
                                    f"acquiredAtUtc={datetime.now(timezone.utc).isoformat()}\n"
                                ).encode("utf-8", errors="replace")
                                os.write(fd, payload)
                            except OSError:
                                pass
                        return cls(path=resolved_path, root=root, fd=fd)
                    except BaseException as exc:
                        if locked_os:
                            try:
                                os.lseek(fd, 0, os.SEEK_SET)
                                if os.name == "nt":
                                    msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
                                else:  # pragma: no cover
                                    fcntl.flock(fd, fcntl.LOCK_UN)
                            except OSError:
                                pass
                            _HELD_LOCK_PATHS.discard(resolved_path)
                        try:
                            os.close(fd)
                        except OSError:
                            pass
                        if isinstance(exc, OSError):
                            if time.monotonic() >= deadline:
                                raise LockContentionError(
                                    f"Lock already held: {resolved_path}"
                                ) from exc
                        else:
                            raise
                elif time.monotonic() >= deadline:
                    raise LockContentionError(
                        f"Lock already held in current process: {resolved_path}"
                    )
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise LockContentionError(f"Timed out acquiring lock: {resolved_path}")
            time.sleep(min(poll_interval_seconds, remaining))

    def release(self) -> None:
        if self.fd is None:
            return
        fd = self.fd
        self.fd = None
        try:
            assert_contained_regular_file(self.path, self.root)
            try:
                os.lseek(fd, 0, os.SEEK_SET)
                if os.name == "nt":
                    msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
                else:  # pragma: no cover
                    fcntl.flock(fd, fcntl.LOCK_UN)
            except OSError:
                pass
        except (SpecklePathError, OSError):
            pass
        finally:
            try:
                os.close(fd)
            except OSError:
                pass
            with _HELD_LOCK_GUARD:
                _HELD_LOCK_PATHS.discard(self.path)

    def __enter__(self) -> ExclusiveFileLock:
        return self

    def __exit__(self, *_: Any) -> None:
        self.release()


async def acquire_exclusive_lock_async(
    lock_path: Path,
    root: Path,
    *,
    metadata: str = "",
    timeout_seconds: float = 0.0,
    poll_interval_seconds: float = 0.025,
) -> ExclusiveFileLock:
    """Acquire ExclusiveFileLock without blocking the asyncio event loop via synchronous sleep."""
    deadline = time.monotonic() + max(0.0, float(timeout_seconds))
    while True:
        try:
            return ExclusiveFileLock.acquire(
                lock_path,
                root,
                metadata=metadata,
                timeout_seconds=0.0,
            )
        except LockContentionError:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise
            await asyncio.sleep(min(poll_interval_seconds, remaining))
