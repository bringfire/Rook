"""Contract & GH2 support/reader import loader (supports both wheel install and repo checkout)."""
from __future__ import annotations

import hashlib
import importlib.resources as resources
import json
import sys
from pathlib import Path
from typing import Any

_CONTRACT_FILES = (
    "examined-types-table.json",
    "limits.json",
    "refusal-codes.json",
    "inspection-result.schema.json",
)


def _find_repo_gh2_dir() -> Path | None:
    """Locate `<repo>/gh2` when running from an editable source checkout; None inside a standalone wheel."""
    here = Path(__file__).resolve()
    for parent in here.parents:
        candidate = parent / "gh2"
        if (
            (candidate / "reader-py" / "rook_gh2_reader").is_dir()
            and (candidate / "support-py" / "rook_gh2_support").is_dir()
            and (candidate / "contracts" / "examined-types-table.json").is_file()
        ):
            return candidate
    return None


def ensure_gh2_imports():
    """Import and return `(rook_gh2_reader, rook_gh2_support)` from installed packages or checkout fallback."""
    try:
        import rook_gh2_reader
        import rook_gh2_support
        return rook_gh2_reader, rook_gh2_support
    except ImportError:
        gh2_dir = _find_repo_gh2_dir()
        if gh2_dir is None:
            raise
        for sub in ("reader-py", "support-py"):
            path_str = str(gh2_dir / sub)
            if path_str not in sys.path:
                sys.path.insert(0, path_str)
        import rook_gh2_reader
        import rook_gh2_support
        return rook_gh2_reader, rook_gh2_support


def load_contract_json(filename: str) -> dict[str, Any]:
    """Load a bundled GH2 contract JSON file from package resources, falling back to `<repo>/gh2/contracts/`."""
    if filename not in _CONTRACT_FILES:
        raise ValueError(f"Unsupported contract file: {filename!r}")
    try:
        res = resources.files("rook.gh2_index").joinpath("_contracts", filename)
        if res.is_file():
            return json.loads(res.read_text(encoding="utf-8"))
    except (FileNotFoundError, ModuleNotFoundError, OSError):
        pass

    gh2_dir = _find_repo_gh2_dir()
    if gh2_dir is not None:
        contract_path = gh2_dir / "contracts" / filename
        if contract_path.is_file():
            return json.loads(contract_path.read_text(encoding="utf-8"))

    raise FileNotFoundError(
        f"GH2 contract resource {filename!r} was not found in package resources or repo checkout."
    )


def _canonical_json_sha256(obj: dict[str, Any]) -> str:
    payload = json.dumps(obj, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()[:16]


def load_contracts() -> tuple[dict[str, Any], dict[str, Any], str]:
    """Return `(examined_types_table, limits, contract_revision_key)`."""
    table = load_contract_json("examined-types-table.json")
    limits = load_contract_json("limits.json")
    schema = load_contract_json("inspection-result.schema.json")
    schema_id = schema.get("$id", "rook.gh2.inspection/2")
    table_hash = _canonical_json_sha256(table)
    limits_hash = _canonical_json_sha256(limits)
    rev_key = f"table:{table['revision']}:{table_hash}|limits:{limits['revision']}:{limits_hash}|schema:{schema_id}"
    return table, limits, rev_key
