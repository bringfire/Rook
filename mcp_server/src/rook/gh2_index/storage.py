"""Persistent project registry, SQLite path resolution, and read-only trusted roots lookup."""
from __future__ import annotations

import json
import os
import tempfile
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from .identity import canonical_path_key, resolve_real_path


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
    return data_dir / "projects" / project_id / "index.sqlite3"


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
    data_dir = resolve_data_dir(storage_root)
    real_root = resolve_real_path(project_root)
    root_key = canonical_path_key(real_root)
    reg_path = registry_file(data_dir)
    reg = _load_registry_data(reg_path)

    for entry in reg["projects"]:
        if project_id is not None and entry.get("project_id") == project_id:
            if entry.get("canonical_key") != root_key:
                raise ValueError(
                    f"project_id {project_id!r} is already bound to {entry.get('project_root')!r}, not {real_root!r}."
                )
            return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}
        if entry.get("canonical_key") == root_key:
            return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}

    assigned_id = project_id or str(uuid.uuid4())
    now = utc_now_iso()
    record = {
        "project_id": assigned_id,
        "project_root": real_root,
        "canonical_key": root_key,
        "created_at": now,
    }
    reg["projects"].append(record)
    _save_registry_data(reg_path, reg)
    return {**record, "db_path": str(project_db_path(data_dir, assigned_id)), "data_dir": str(data_dir)}


def lookup_project(
    *,
    project_root: str | os.PathLike[str] | None = None,
    project_id: str | None = None,
    storage_root: str | os.PathLike[str] | None = None,
) -> dict[str, Any] | None:
    """Look up a registered project without mutating the registry."""
    if project_root is None and project_id is None:
        raise ValueError("Provide either project_root or project_id.")
    data_dir = resolve_data_dir(storage_root)
    reg_path = registry_file(data_dir)
    if not reg_path.is_file():
        return None
    reg = _load_registry_data(reg_path)

    target_key = canonical_path_key(resolve_real_path(project_root)) if project_root is not None else None
    for entry in reg["projects"]:
        if project_id is not None and entry.get("project_id") != project_id:
            continue
        if target_key is not None and entry.get("canonical_key") != target_key:
            continue
        return {**entry, "db_path": str(project_db_path(data_dir, entry["project_id"])), "data_dir": str(data_dir)}
    return None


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
