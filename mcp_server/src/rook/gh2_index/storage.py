"""Persistent project registry, SQLite path resolution, and read-only trusted roots lookup."""
from __future__ import annotations

import json
import os
import re
import tempfile
import time
import uuid
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator

from .identity import canonical_path_key, resolve_real_path

_PROJECT_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")


def validate_project_id(project_id: str) -> str:
    """Validate that `project_id` is a single safe directory component (no separators or '..')."""
    if not isinstance(project_id, str) or not _PROJECT_ID_RE.match(project_id) or ".." in project_id:
        raise ValueError(
            f"Invalid project_id {project_id!r}: must match ^[A-Za-z0-9][A-Za-z0-9._-]{{0,127}}$ without '..'."
        )
    return project_id


@contextmanager
def _registry_lock(data_dir: Path, timeout_seconds: float = 10.0) -> Iterator[None]:
    """Serialize registry read-modify-write transactions across threads and processes."""
    data_dir.mkdir(parents=True, exist_ok=True)
    lock_path = data_dir / ".projects-registry.lock"
    with open(lock_path, "a+b") as lock_fh:
        locked = False
        deadline = time.monotonic() + timeout_seconds
        while True:
            try:
                lock_fh.seek(0)
                if os.name == "nt":
                    import msvcrt  # noqa: PLC0415
                    msvcrt.locking(lock_fh.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl  # noqa: PLC0415
                    fcntl.flock(lock_fh.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
                locked = True
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise TimeoutError(f"Timed out waiting for GH2 registry lock at {lock_path}")
                time.sleep(0.02)
        try:
            yield
        finally:
            if locked:
                try:
                    lock_fh.seek(0)
                    if os.name == "nt":
                        import msvcrt  # noqa: PLC0415
                        msvcrt.locking(lock_fh.fileno(), msvcrt.LK_UNLCK, 1)
                    else:
                        import fcntl  # noqa: PLC0415
                        fcntl.flock(lock_fh.fileno(), fcntl.LOCK_UN)
                except OSError:
                    pass


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def resolve_data_dir(storage_root: str | os.PathLike[str] | None = None) -> Path:
    """Return Rook GH2 data directory (`%LOCALAPPDATA%\\Rook\\gh2` by default). Never inside user projects."""
    if storage_root is not None:
        return Path(storage_root)
    env_dir = os.environ.get("ROOK_GH2_DATA_DIR")
    if env_dir:
        return Path(env_dir)
    local_app = os.environ.get("LOCALAPPDATA")
    base = Path(local_app) if local_app else Path.home()
    return base / "Rook" / "gh2"


def registry_file(data_dir: Path) -> Path:
    return data_dir / "projects-registry.json"


def project_db_path(data_dir: Path, project_id: str) -> Path:
    validate_project_id(project_id)
    projects_root = (data_dir / "projects").resolve()
    candidate = (projects_root / project_id / "index.sqlite3").resolve()
    if not candidate.is_relative_to(projects_root):
        raise ValueError(f"Resolved DB path {candidate} escaped projects directory {projects_root}.")
    return candidate


def _load_registry_data(reg_path: Path) -> dict[str, Any]:
    if not reg_path.is_file():
        return {"schema": "rook.gh2.projects_registry/1", "projects": []}
    raw = reg_path.read_text(encoding="utf-8")
    data = json.loads(raw)
    if not isinstance(data, dict) or not isinstance(data.get("projects"), list):
        raise ValueError(f"Malformed GH2 projects registry at {reg_path}")
    return data


def _save_registry_data(reg_path: Path, data: dict[str, Any]) -> None:
    reg_path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=".registry-", suffix=".tmp", dir=str(reg_path.parent))
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            json.dump(data, fh, indent=2, sort_keys=True)
            fh.write("\n")
        os.replace(tmp_name, reg_path)
    except BaseException:
        if os.path.exists(tmp_name):
            try:
                os.unlink(tmp_name)
            except OSError:
                pass
        raise


def get_or_register_project(
    project_root: str | os.PathLike[str],
    *,
    project_id: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
) -> dict[str, Any]:
    """Return registry record for `project_root`, creating a persistent `project_id` if new."""
    if project_id is not None:
        validate_project_id(project_id)
    data_dir = resolve_data_dir(storage_root)
    real_root = resolve_real_path(project_root)
    root_key = canonical_path_key(real_root)
    reg_path = registry_file(data_dir)

    with _registry_lock(data_dir):
        reg = _load_registry_data(reg_path)

        pid_folded = project_id.casefold() if project_id is not None else None
        if project_id is not None:
            for entry in reg["projects"]:
                if entry.get("project_id") == project_id:
                    if entry.get("canonical_key") != root_key:
                        raise ValueError(
                            f"project_id {project_id!r} is already bound to {entry.get('project_root')!r}, not {real_root!r}."
                        )
                    return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}

        for entry in reg["projects"]:
            entry_pid = entry.get("project_id")
            if pid_folded is not None and isinstance(entry_pid, str) and entry_pid.casefold() == pid_folded:
                if entry.get("canonical_key") != root_key:
                    raise ValueError(
                        f"project_id {project_id!r} is already bound to {entry.get('project_root')!r}, not {real_root!r}."
                    )
                return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}
            if entry.get("canonical_key") == root_key:
                return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}

        assigned_id = project_id or str(uuid.uuid4())
        validate_project_id(assigned_id)
        db_target = str(project_db_path(data_dir, assigned_id))
        now = utc_now_iso()
        record = {
            "project_id": assigned_id,
            "project_root": real_root,
            "canonical_key": root_key,
            "created_at": now,
        }
        reg["projects"].append(record)
        _save_registry_data(reg_path, reg)
        return {**record, "db_path": db_target, "data_dir": str(data_dir)}


def lookup_project(
    *,
    project_root: str | os.PathLike[str] | None = None,
    project_id: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
) -> dict[str, Any] | None:
    """Look up a registered project without mutating the registry."""
    if project_root is None and project_id is None:
        raise ValueError("Provide either project_root or project_id.")
    if project_id is not None:
        validate_project_id(project_id)
    data_dir = resolve_data_dir(storage_root)
    reg_path = registry_file(data_dir)
    if not reg_path.is_file():
        return None
    with _registry_lock(data_dir):
        reg = _load_registry_data(reg_path)

    target_key = canonical_path_key(resolve_real_path(project_root)) if project_root is not None else None
    if project_id is not None:
        for entry in reg["projects"]:
            if entry.get("project_id") != project_id:
                continue
            if target_key is not None and entry.get("canonical_key") != target_key:
                continue
            return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}

    pid_folded = project_id.casefold() if project_id is not None else None
    folded_matches = []
    for entry in reg["projects"]:
        entry_pid = entry.get("project_id")
        if pid_folded is not None and (not isinstance(entry_pid, str) or entry_pid.casefold() != pid_folded):
            continue
        if target_key is not None and entry.get("canonical_key") != target_key:
            continue
        folded_matches.append(entry)
    if not folded_matches:
        return None
    if len(folded_matches) > 1:
        ids = ", ".join(str(e.get("project_id")) for e in folded_matches)
        raise ValueError(
            f"Ambiguous project_id {project_id!r} matches multiple registered projects ({ids}); "
            "provide exact project_id casing or project_root."
        )
    chosen = folded_matches[0]
    return {**chosen, "db_path": str(project_db_path(data_dir, chosen["project_id"])), "data_dir": str(data_dir)}


def load_trusted_roots(storage_root: str | os.PathLike[str] | None = None) -> dict[str, Any]:
    """Read `%LOCALAPPDATA%\\Rook\\gh2\\trusted-roots.json` strictly read-only (`TR-1`/`TR-2`)."""
    data_dir = resolve_data_dir(storage_root)
    roots_path = data_dir / "trusted-roots.json"
    if not roots_path.is_file():
        return {
            "status": "missing",
            "path": str(roots_path),
            "roots": [],
            "error": None,
        }
    try:
        parsed = json.loads(roots_path.read_text(encoding="utf-8"))
        raw_list = parsed.get("roots") if isinstance(parsed, dict) else parsed
        if not isinstance(raw_list, list) or not all(isinstance(r, str) and r.strip() for r in raw_list):
            return {
                "status": "malformed",
                "path": str(roots_path),
                "roots": [],
                "error": "trusted-roots.json must be a list of non-empty path strings or an object with a 'roots' list.",
            }
        return {
            "status": "configured",
            "path": str(roots_path),
            "roots": list(raw_list),
            "error": None,
        }
    except (OSError, ValueError) as exc:
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": f"{type(exc).__name__}: {exc}",
        }
