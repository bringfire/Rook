"""Client registration edits shared by doctor and the standalone Windows installer.

Keep this module stdlib-only. Setup runs before the MCP environment exists.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import sys
import tempfile
from pathlib import Path

if __package__:
    from .rook_dpapi import DpapiProtector
else:  # Standalone installer
    from rook_dpapi import DpapiProtector

try:
    import tomllib
except ImportError:  # Python 3.10 development environments
    tomllib = None


MANAGED_ENV = (
    "PYTHONPATH", "PYTHONHOME", "ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "ROOK_MODE",
    "DSPY_CACHEDIR", "ROOK_DSPY_RESTRICT_PICKLE",
)

# Files Rook once shipped inside a skill it still ships. An upgrade copies over the
# old skill folder, so these must be named to be removed. Add a file here when it is
# deleted from installer/agent-assets/codex-skills/<skill>.
RETIRED_SKILL_FILES = {
    "design-grasshopper": (
        "references/wasp-domain-context.md",
        "references/wasp-rhino-scaffold.md",
    ),
    "plan-grasshopper": (
        "references/wasp/wasp-aggregate.md",
        "references/wasp/wasp-catalog.md",
        "references/wasp/wasp-constraints.md",
        "references/wasp/wasp-disco-export.md",
        "references/wasp/wasp-field.md",
        "references/wasp/wasp-grammar-aggregate.md",
        "references/wasp/wasp-hierarchy.md",
        "references/wasp/wasp-learn.md",
        "references/wasp/wasp-parts.md",
        "references/wasp/wasp-rules.md",
        "references/wasp/wasp-save-load.md",
    ),
}
_CODEX_DEFAULTS = {"startup_timeout_sec": 30, "tool_timeout_sec": 120}


def _protector(client: str) -> DpapiProtector:
    return DpapiProtector(f"BringFire.Rook.ClientSettings.v1.{client}".encode())


def _atomic_write(path: Path, payload: bytes) -> None:
    # Write beside the destination so the final rename stays on the same volume.
    path = path.resolve()
    output = tempfile.NamedTemporaryFile(dir=path.parent, prefix=f".{path.name}.", delete=False)
    temp = Path(output.name)
    try:
        with output:
            output.write(payload)
        temp.replace(path)
    finally:
        temp.unlink(missing_ok=True)


def write_config(path: Path, text: str, *, data_dir: Path | None = None, client: str = "") -> None:
    _atomic_write(path, text.encode("utf-8"))
    if data_dir is not None and client:
        # The live registration is authoritative now. Inno snapshots both files
        # together so rollback can still retry a failed reinstall.
        (data_dir / "client-settings" / f"{client}.bin").unlink(missing_ok=True)


def retain_preferences(data_dir: Path, client: str, entry: dict) -> None:
    """Remove the active registration only after its user overrides are recoverable."""
    path = data_dir / "client-settings" / f"{client}.bin"
    prefs = {k: v for k, v in entry.items() if k not in {"command", "args", "cwd", "type", "env"}}
    env = {k: v for k, v in entry.get("env", {}).items() if k not in MANAGED_ENV and k != "CHIRP_HOME"}
    if client == "codex":
        for key, value in _CODEX_DEFAULTS.items():
            if prefs.get(key) == value:
                prefs.pop(key)
        if env.get("ROOK_MCP_TOOL_PROFILE") == "lean":
            env.pop("ROOK_MCP_TOOL_PROFILE")
    elif client == "claude_desktop":
        if env.get("ROOK_MCP_TARGET_MODE") == "shared_client":
            env.pop("ROOK_MCP_TARGET_MODE")
    if env:
        prefs["env"] = env
    if not prefs:
        path.unlink(missing_ok=True)
        return
    protected = _protector(client).protect(json.dumps(prefs).encode())
    path.parent.mkdir(parents=True, exist_ok=True)
    _atomic_write(path, protected)


def _saved_preferences(generated: dict, client: str) -> dict:
    env = generated.get("env", {})
    if env.get("ROOK_MODE") != "release" or not env.get("ROOK_DATA_DIR"):
        return {}
    path = Path(env["ROOK_DATA_DIR"]) / "client-settings" / f"{client}.bin"
    if not path.is_file():
        return {}
    try:
        prefs = json.loads(_protector(client).unprotect(path.read_bytes()))
        if not isinstance(prefs, dict) or not isinstance(prefs.get("env", {}), dict):
            raise ValueError("Invalid client preferences")
        return prefs
    except (ValueError, OSError):
        # Damaged data or a different Windows account must not block setup.
        print(f"WARNING: could not restore {client} settings. Using defaults.", file=sys.stderr)
        try:
            path.rename(path.with_suffix(".unreadable"))
        except OSError:
            pass
        return {}


def valid_claude_config(data: object) -> bool:
    if not isinstance(data, dict) or not isinstance(data.get("mcpServers", {}), dict):
        return False
    entry = data.get("mcpServers", {}).get("rook", {})
    return (
        isinstance(entry, dict)
        and isinstance(entry.get("env", {}), dict)
        and isinstance(entry.get("command", ""), str)
        and isinstance(entry.get("args", []), list)
    )


def merge_registration(previous: dict | None, generated: dict, client: str) -> dict:
    """Refresh the launch command and managed paths. Client preferences are defaults."""
    if previous is None:
        previous = _saved_preferences(generated, client)
    updated = {**previous, **generated}
    for key in _CODEX_DEFAULTS:
        if key in previous:
            updated[key] = previous[key]
    if "env" in generated:
        old_env = previous.get("env", {})
        updated["env"] = {**old_env, **generated["env"]}
        if "ROOK_MCP_TOOL_PROFILE" in old_env:
            updated["env"]["ROOK_MCP_TOOL_PROFILE"] = old_env["ROOK_MCP_TOOL_PROFILE"]
    return updated


def _key(name: str) -> str:
    return name if re.fullmatch(r"[a-zA-Z0-9_-]+", name) else json.dumps(name, ensure_ascii=False)


def _value(value: object) -> str:
    if isinstance(value, dict):
        return "{ " + ", ".join(f"{_key(k)} = {_value(v)}" for k, v in value.items()) + " }"
    if isinstance(value, list):
        return "[" + ", ".join(_value(v) for v in value) + "]"
    if not isinstance(value, (str, int, float, bool)):
        raise ValueError("Unsupported Codex registration value")
    return json.dumps(value, ensure_ascii=False, allow_nan=False)


def codex_defaults(python: str, cwd: str, env: dict) -> str:
    return codex_block({
        "command": python, "args": ["-m", "rook"], "cwd": cwd, **_CODEX_DEFAULTS,
        "env": {**env, "ROOK_MCP_TOOL_PROFILE": "lean"},
    })


def codex_block(entry: dict) -> str:
    lines = ["[mcp_servers.rook]"]
    lines.extend(f"{_key(k)} = {_value(v)}" for k, v in entry.items() if k != "env")
    if "env" in entry:
        lines.extend(["", "[mcp_servers.rook.env]"])
        lines.extend(f"{_key(k)} = {_value(v)}" for k, v in entry["env"].items())
    return "\n".join(lines) + "\n"


def edit_codex(content: str, block: str | None, *, uninstall_data_dir: Path | None = None) -> str:
    """Replace only Rook tables, or remove them on uninstall. Validate before writing."""
    if tomllib is None:
        if not content.strip():
            return block or content
        raise ValueError("Editing existing Codex settings requires Python 3.11 or later")

    expected = tomllib.loads(content)
    servers = expected.setdefault("mcp_servers", {})
    if not isinstance(servers, dict):
        raise ValueError("Invalid Codex server table")
    if "rook" not in servers and block is None:
        return content
    previous = servers.pop("rook", None)
    if previous is not None and (not isinstance(previous, dict) or not isinstance(previous.get("env", {}), dict)):
        raise ValueError("Invalid Codex Rook registration")

    if block is not None:
        generated = tomllib.loads(block)["mcp_servers"]["rook"]
        servers["rook"] = merge_registration(previous, generated, "codex")
    elif not servers:
        expected.pop("mcp_servers")

    # A header-looking line in a multiline string or array isn't a table.
    # A complete TOML prefix and a standalone table header distinguish them.
    kept = []
    inline_root = False
    dropping = False
    section = {}
    offset = 0
    multiline = '"""' in content or "'''" in content
    for line in content.splitlines(keepends=True):
        start = offset
        offset += len(line)
        stripped = line.lstrip()
        # Also support dotted keys at the root and inline entries in [mcp_servers].
        header = stripped.startswith("[")
        root = not section
        parent = section == {"mcp_servers": {}}
        inline = root and re.match(r"""^(?:mcp_servers|"mcp_servers"|'mcp_servers')\s*=\s*\{""", stripped)
        comment = dropping and stripped.startswith("#")
        if header or inline or comment or ((root or parent) and "=" in line and "rook" in line):
            try:
                parsed = tomllib.loads(line)
                if multiline:
                    tomllib.loads(content[:start])
            except ValueError:
                pass  # A fragment inside a longer value. Verify the entire result below.
            else:
                if comment:
                    kept.append(line)
                    continue
                if inline:
                    # TOML forbids adding a separate child table to an inline map.
                    # Keep the root assignment, its trailing comment and its peers.
                    end = re.search(r"\}[ \t]*(?:#.*)?$", line)
                    if end is None:
                        raise ValueError("Invalid inline server table")
                    line = line[:line.index("{")] + _value(servers) + line[end.start() + 1:]
                    inline_root = True
                elif header:
                    section = parsed
                    group = section.get("mcp_servers")
                    dropping = isinstance(group, dict) and "rook" in group
                else:
                    group = parsed.get("mcp_servers") if root else parsed
                    if isinstance(group, dict) and "rook" in group:
                        continue
        if not dropping:
            kept.append(line)
    result = "".join(kept)
    if block is not None and not inline_root:
        result += ("" if not result or result.endswith("\n") else "\n") + codex_block(servers["rook"])

    actual = tomllib.loads(result)
    if actual.get("mcp_servers") == {}:
        actual.pop("mcp_servers")
    if actual != expected:
        raise ValueError("Cannot safely edit this Codex configuration")
    if block is None and previous is not None and uninstall_data_dir is not None:
        retain_preferences(uninstall_data_dir, "codex", previous)
    return result


def _is_reparse_or_symlink(path: Path) -> bool:
    try:
        if path.is_symlink():
            return True
        st = os.lstat(path)
    except OSError:
        return False
    return bool(getattr(st, "st_file_attributes", 0) & 0x400)


def _dir_has_extra_entries(src_dir: Path, dst_dir: Path) -> bool:
    if not dst_dir.is_dir():
        return False
    src_names = {entry.name for entry in src_dir.iterdir()}
    for entry in dst_dir.iterdir():
        if entry.name not in src_names:
            return True
        src_child = src_dir / entry.name
        if _is_reparse_or_symlink(entry) or src_child.is_dir() != entry.is_dir():
            return True
        if src_child.is_dir():
            if _dir_has_extra_entries(src_child, entry):
                return True
    return False


def can_remove_skill(source: Path, target: Path) -> bool:
    """Ownership at installation cannot account for files added afterwards."""
    try:
        return (
            source.is_dir()
            and target.is_dir()
            and not _is_reparse_or_symlink(target.parent)
            and not _is_reparse_or_symlink(target)
            and not _dir_has_extra_entries(source, target)
        )
    except OSError:
        return False


def _copy_dir_no_reparse(src_dir: Path, dst_dir: Path) -> bool:
    if _is_reparse_or_symlink(dst_dir):
        return False
    dst_dir.mkdir(parents=True, exist_ok=True)
    for src_item in src_dir.iterdir():
        dst_item = dst_dir / src_item.name
        if _is_reparse_or_symlink(dst_item):
            return False
        if src_item.is_dir():
            if not _copy_dir_no_reparse(src_item, dst_item):
                return False
        else:
            shutil.copy2(src_item, dst_item)
    return True


def _remove_retired_skill_files(source: Path, destination: Path) -> None:
    """Remove files Rook no longer ships in this skill, and folders that leaves empty.

    Anything else in the folder belongs to the user and stays. A file that cannot be
    removed also stays, and then keeps the skill from being claimed as Rook-owned.
    """
    for relative in RETIRED_SKILL_FILES.get(source.name, ()):
        target = destination / relative
        parents = [parent for parent in target.parents if destination in parent.parents]
        if (source / relative).exists() or any(
            _is_reparse_or_symlink(path) for path in (target, *parents)
        ):
            continue
        try:
            if not target.is_file():
                continue
            target.unlink()
            for parent in parents:
                if (source / parent.relative_to(destination)).exists() or any(parent.iterdir()):
                    break
                parent.rmdir()
        except OSError:
            continue


def copy_skill_tree_with_names(
    source_root: Path,
    target_root: Path,
    *,
    allowed_names: tuple[str, ...] | set[str] | None = None,
) -> tuple[bool, list[str]]:
    if not source_root.exists():
        return False, []
    if _is_reparse_or_symlink(target_root):
        return False, []
    target_root.mkdir(parents=True, exist_ok=True)
    if _is_reparse_or_symlink(target_root):
        return False, []
    allowed_set = set(allowed_names) if allowed_names is not None else None
    copied: list[str] = []
    for child in source_root.iterdir():
        if allowed_set is not None and child.name not in allowed_set:
            continue
        destination = target_root / child.name
        if _is_reparse_or_symlink(destination):
            continue
        if child.is_dir():
            if not _copy_dir_no_reparse(child, destination):
                continue
            _remove_retired_skill_files(child, destination)
            if not _dir_has_extra_entries(child, destination):
                copied.append(child.name)
        else:
            shutil.copy2(child, destination)
    return True, sorted(copied)
