"""Client registration edits shared by doctor and the standalone Windows installer.

Keep this module stdlib-only. Setup runs before the MCP environment exists.
"""

from __future__ import annotations

import filecmp
import hashlib
import json
import os
import re
import shutil
import stat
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

# Files Rook once shipped inside a skill it still ships, with the SHA-256 of every
# version on main (line endings as LF). An upgrade copies over the old skill folder, so these
# must be named to be removed, and only an unedited copy is. Add a file here when it is
# deleted from installer/agent-assets/codex-skills/<skill>.
RETIRED_SKILL_FILES = {
    "design-grasshopper": {
        "references/wasp-domain-context.md": (
            "82ee7381a45ccce0ef7b1078479600bf6313cf0010cbadb87156f69ac5bf2098",
            "62bb54761f350c7f1cdc2a1fda57bbdcd6137e6b82796204c2f6cbe197f610ec",
        ),
        "references/wasp-rhino-scaffold.md": (
            "9c161c6edaa63128585a393599783e1418c48df67d29d78c723a266179f38300",
            "5dc98e1b67d2cd753d6279c3c5403488ecb89a44173124733674f2cf812d12b2",
        ),
    },
    "plan-grasshopper": {
        "references/wasp/wasp-aggregate.md": (
            "2758ff1ceeda686092d2f23dea569198fcf47732ab53a68df61a52bd1fa2ce6e",
            "88a68fdcfbf6b028df240db747ebfa49478515549e0c6988d773bef75e605bf2",
        ),
        "references/wasp/wasp-catalog.md": (
            "92898674dcf61f7d45b1e572ed999ca7c01884a413592c3ea6534a739a3b3307",
            "7f2c09210549500e046e3c787d6434731afc3d857713d26694b957d823851bca",
        ),
        "references/wasp/wasp-constraints.md": (
            "e5b001f61c83e834893ffcfda874a5ebbc493d27983eddbd5bce85f7c381da59",
            "ae0c8b693f142abbc8e2c87c6adec79ec63b78f0ba697873f113c62fb11fb666",
        ),
        "references/wasp/wasp-disco-export.md": (
            "8b5e95fc3504d358562e6ddf64ce5802eed154552394e5d82adecb6b4f2a5267",
            "254f9af34a34dec789ed261e670e77d220be5f0529512edfd43ed75b6da0be54",
        ),
        "references/wasp/wasp-field.md": (
            "aecedad96cd65b18609a38a092e88637e13328faf0ae6663d8c246f58a784ebe",
            "0d0f618660412f2c18cac3a9438f2a7c86dffea7c44ed20829213ebb462db548",
        ),
        "references/wasp/wasp-grammar-aggregate.md": (
            "8dd487c30a439f867933643e00907f43a5f1032c2a1cb3740a390a31c0f3fb4a",
            "2ad212f344932dfabf312e142a2e75c035b8326658b9b4ab48635cc6e532ba6d",
        ),
        "references/wasp/wasp-hierarchy.md": (
            "0b58e3215803c49c8cd8e368e0aa0a6729bf31a920ee1135aef3723cff3c0984",
            "5bf65774fe0a6b236f8351ac3522912f890f090c6050361fb006e9055cac8d3b",
        ),
        "references/wasp/wasp-learn.md": (
            "f4969390829d4a0f8092fa7824c59e77fde22b4e392079f540d7b737ebbd3cb4",
            "7bcf2685a5f1a6a380d6a3860a49c9d2ff030864fb87fa3fe067433accca4a84",
        ),
        "references/wasp/wasp-parts.md": (
            "44ec5886ced334c5e1ff0f0d8b2806cbec3b8c81feac4bc292d2453443919234",
            "e6f2d4b0bc8151630a26ac3239e020d5786129b6b1e788bd9926dcdddfc75317",
        ),
        "references/wasp/wasp-rules.md": (
            "f13dee4eacac1aa594e14d5a494900cd7db9270b86126fed4ac37053dcaa5caa",
            "361d51e872b58043d94eaccd5ea44ba90a758eecc14dce41d5adeb7cc6fb4084",
        ),
        "references/wasp/wasp-save-load.md": (
            "d59aae82625fde1d4db1b0a346183e247b51bc77f653f07cfc88380a9fb79a06",
            "41fd4849c52b232676ca34c1dfb78ebb10908160e6a814d68540bd20bdc7ca3b",
        ),
    },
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


def _has_edited_files(src_dir: Path, dst_dir: Path) -> bool:
    for entry in dst_dir.iterdir():
        src_child = src_dir / entry.name
        if entry.is_dir():
            if _has_edited_files(src_child, entry):
                return True
        elif not filecmp.cmp(src_child, entry, shallow=False):
            return True
    return False


def can_remove_skill(source: Path, target: Path) -> bool:
    """Ownership at installation cannot account for files added or edited afterwards."""
    try:
        return (
            source.is_dir()
            and target.is_dir()
            and not _is_reparse_or_symlink(target.parent)
            and not _is_reparse_or_symlink(target)
            and not _dir_has_extra_entries(source, target)
            and not _has_edited_files(source, target)
        )
    except OSError:
        return False


def _copy_file(source: Path, target: Path) -> None:
    """Copy source over target without changing a file that shares target's contents by hard link."""
    if not target.is_file() or os.lstat(target).st_nlink < 2:
        shutil.copy2(source, target)
        return
    temp = target.with_name(f".{target.name}.rook-tmp-{os.getpid()}")
    try:
        shutil.copy2(source, temp)
        os.replace(temp, target)
    finally:
        temp.unlink(missing_ok=True)


def missing_skills(skills_root: Path, names: tuple[str, ...]) -> tuple[list[str], bool]:
    """Names without a readable SKILL.md, and whether all of those are behind a link.

    Rook never writes behind a link the user made, so what is missing there is not a failed install.
    """
    missing: list[str] = []
    behind_link = True
    for name in names:
        try:
            present = (skills_root / name / "SKILL.md").is_file()
        except OSError:
            present = False
        if not present:
            missing.append(name)
            behind_link = behind_link and (
                _is_reparse_or_symlink(skills_root) or _is_reparse_or_symlink(skills_root / name)
            )
    return missing, bool(missing) and behind_link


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
            _copy_file(src_item, dst_item)
    return True


def _is_link(path: Path) -> bool:
    """Like _is_reparse_or_symlink, but a path that cannot be inspected raises."""
    st = os.lstat(path)
    return stat.S_ISLNK(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & 0x400)


def _is_absent(path: Path) -> bool:
    """True only when the path is known to be missing; one that cannot be inspected raises."""
    try:
        os.lstat(path)
    except FileNotFoundError:
        return True
    return False


def _remove_retired_skill_files(source: Path, destination: Path) -> None:
    """Remove unedited files Rook no longer ships in this skill, and folders left empty.

    Everything else in the folder belongs to the user and stays. A file that cannot be
    inspected or removed also stays, and then keeps the skill from being claimed.
    """
    for relative, shipped in RETIRED_SKILL_FILES.get(source.name, {}).items():
        target = destination / relative
        folders = [parent for parent in target.parents if destination in parent.parents]
        try:
            # An older source, as doctor may repair from, can still have the file.
            if not _is_absent(source / relative):
                continue
            # Outermost first, so nothing behind a link is ever looked at.
            if any(
                _is_link(path)
                for path in (destination.parent, destination, *reversed(folders), target)
            ):
                continue
            content = target.read_bytes().replace(b"\r\n", b"\n")
            if hashlib.sha256(content).hexdigest() not in shipped:
                continue
            target.unlink()
            for folder in folders:
                if any(folder.iterdir()):
                    break
                folder.rmdir()
        except OSError:
            continue


def _holds_only_packaged_entries(source: Path, destination: Path) -> bool:
    try:
        return not _dir_has_extra_entries(source, destination)
    except OSError:
        return False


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
            if destination.exists():
                _dir_has_extra_entries(child, destination)  # raises before anything is overwritten
            if not _copy_dir_no_reparse(child, destination):
                continue
            _remove_retired_skill_files(child, destination)
            if _holds_only_packaged_entries(child, destination):
                copied.append(child.name)
        else:
            shutil.copy2(child, destination)
    return True, sorted(copied)
