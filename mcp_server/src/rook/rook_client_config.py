"""Client registration edits shared by doctor and the standalone Windows installer.

Keep this module stdlib-only. Setup runs before the MCP environment exists.
"""

from __future__ import annotations

import json
import re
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
