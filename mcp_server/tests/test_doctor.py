import json
import sys
from pathlib import Path

import pytest

import rook.doctor as doctor
from rook.doctor import (
    _build_probe_server_parameters,
    _config_targets,
    _managed_companion_payloads,
    _probe_stderr_buffer,
    _should_check_claude,
    _should_check_codex,
    _validate_codex_config,
    _validate_mcp_entry,
)
from rook.mcp_tool_profiles import ENV_VAR as PROFILE_ENV_VAR
from rook.runtime_paths import RuntimePaths


def _runtime_paths(tmp_path: Path) -> RuntimePaths:
    install_root = tmp_path / "install"
    data_root = tmp_path / "data"
    logs_root = tmp_path / "logs"
    mcp_server_dir = install_root / "mcp_server"
    install_root.mkdir(parents=True)
    data_root.mkdir(parents=True)
    logs_root.mkdir(parents=True)
    mcp_server_dir.mkdir(parents=True)
    return RuntimePaths(
        mode="release",
        install_root=install_root,
        data_root=data_root,
        logs_root=logs_root,
        runtime_root=tmp_path,
        mcp_server_dir=mcp_server_dir,
        repo_root=tmp_path,
    )


def test_codex_toml_sets_lean_profile(tmp_path: Path):
    rp = _runtime_paths(tmp_path)
    toml = doctor._generate_codex_toml(rp, python_path="/usr/bin/python")
    assert f'{PROFILE_ENV_VAR} = "lean"' in toml


def test_shared_env_has_no_profile_key(tmp_path: Path):
    rp = _runtime_paths(tmp_path)
    assert PROFILE_ENV_VAR not in doctor._build_expected_env(rp)


def test_claude_entry_env_has_no_profile_key(tmp_path: Path):
    rp = _runtime_paths(tmp_path)
    entry = doctor._build_expected_mcp_entry(rp, python_path="/usr/bin/python")
    assert PROFILE_ENV_VAR not in entry["env"]


def test_managed_companion_payloads_use_runtime_child_folders(tmp_path: Path):
    payloads = dict(_managed_companion_payloads(tmp_path / "RookNative"))

    assert payloads == {
        "net8.0": tmp_path / "RookNative" / "net8.0" / "Rook.rhp",
        "net7.0": tmp_path / "RookNative" / "net7.0" / "Rook.rhp",
        "net48": tmp_path / "RookNative" / "net48" / "Rook.rhp",
    }
    assert tmp_path / "RookNative" / "Rook.rhp" not in payloads.values()


def test_validate_mcp_entry_checks_required_fields_but_ignores_optional_chirp_home(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")

    entry = {
        "type": "stdio",
        "command": str(python_path),
        "args": ["-m", "rook"],
        "cwd": str(runtime_paths.mcp_server_dir),
        "env": {
            "PYTHONPATH": "",
            "PYTHONHOME": "",
            "ROOK_INSTALL_ROOT": str(runtime_paths.install_root).replace("\\", "/"),
            "ROOK_DATA_DIR": str(runtime_paths.data_root).replace("\\", "/"),
            "ROOK_MODE": "release",
            "DSPY_CACHEDIR": str(runtime_paths.data_root / "dspy-cache").replace("\\", "/"),
            "ROOK_DSPY_RESTRICT_PICKLE": "1",
            "CHIRP_HOME": "C:/custom/chirp",
        },
    }

    ok, detail = _validate_mcp_entry(entry, runtime_paths, expected_python_path=str(python_path))

    assert ok is True
    assert detail is None


def test_expected_mcp_entry_includes_dspy_cache_release_env(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    chirp_home = runtime_paths.install_root / "chirp"
    chirp_home.mkdir()

    entry = doctor._build_expected_mcp_entry(
        runtime_paths,
        str(tmp_path / "venv" / "Scripts" / "python.exe"),
        chirp_home=str(chirp_home),
    )

    env = entry["env"]
    assert env["DSPY_CACHEDIR"] == str(runtime_paths.data_root / "dspy-cache").replace("\\", "/")
    assert env["ROOK_DSPY_RESTRICT_PICKLE"] == "1"
    assert env["CHIRP_HOME"] == str(chirp_home).replace("\\", "/")


def test_validate_mcp_entry_rejects_missing_dspy_cache_contract(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")
    entry = {
        "type": "stdio",
        "command": str(python_path),
        "args": ["-m", "rook"],
        "cwd": str(runtime_paths.mcp_server_dir),
        "env": {
            "PYTHONPATH": "",
            "PYTHONHOME": "",
            "ROOK_INSTALL_ROOT": str(runtime_paths.install_root).replace("\\", "/"),
            "ROOK_DATA_DIR": str(runtime_paths.data_root).replace("\\", "/"),
            "ROOK_MODE": "release",
        },
    }

    ok, detail = doctor._validate_mcp_entry(
        entry,
        runtime_paths,
        expected_python_path=str(python_path),
    )

    assert ok is False
    assert detail == "env DSPY_CACHEDIR does not match expected value"


def test_config_targets_use_supported_codex_skill_root(tmp_path: Path, monkeypatch):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)

    targets = _config_targets()

    assert targets["codex_skill_root"] == tmp_path / ".codex" / "skills"


def test_should_check_codex_detects_supported_skill_root(tmp_path: Path, monkeypatch):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    (tmp_path / ".codex" / "skills").mkdir(parents=True)

    assert _should_check_codex(force=False) is True


def test_should_check_claude_ignores_marketplace_skill_root(tmp_path: Path, monkeypatch):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    (tmp_path / ".claude" / "skills").mkdir(parents=True)

    assert _should_check_claude(force=False) is False
    assert _should_check_claude(force=True) is True


def test_probe_stdio_uses_replacement_decoding_for_windows_encoded_output(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")

    server = _build_probe_server_parameters(runtime_paths, str(python_path))

    assert server.encoding_error_handler == "replace"
    with _probe_stderr_buffer() as stderr_buffer:
        stderr_buffer.buffer.write(b"cp1252 dash: \x97")
        stderr_buffer.seek(0)
        assert stderr_buffer.read() == "cp1252 dash: \ufffd"


def test_validate_codex_config_parses_semantically(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")
    config_path = tmp_path / "config.toml"
    python_normalized = str(python_path).replace("\\", "/")
    mcp_server_normalized = str(runtime_paths.mcp_server_dir).replace("\\", "/")
    install_root_normalized = str(runtime_paths.install_root).replace("\\", "/")
    data_root_normalized = str(runtime_paths.data_root).replace("\\", "/")
    config_path.write_text(
        "\n".join(
            [
                "[mcp_servers.rook]",
                f'command = "{python_normalized}"',
                'args = ["-m", "rook"]',
                f'cwd = "{mcp_server_normalized}"',
                "",
                "[mcp_servers.rook.env]",
                'PYTHONPATH = ""',
                'PYTHONHOME = ""',
                f'ROOK_INSTALL_ROOT = "{install_root_normalized}"',
                f'ROOK_DATA_DIR = "{data_root_normalized}"',
                'ROOK_MODE = "release"',
                f'DSPY_CACHEDIR = "{data_root_normalized}/dspy-cache"',
                'ROOK_DSPY_RESTRICT_PICKLE = "1"',
                "",
                "[other]",
                'value = "kept"',
            ]
        ),
        encoding="utf-8",
    )

    ok, detail = _validate_codex_config(config_path, runtime_paths, expected_python_path=str(python_path))

    assert ok is True
    assert detail is None


def test_validate_codex_config_parses_on_python310_without_tomllib(tmp_path: Path, monkeypatch):
    monkeypatch.setattr(doctor, "tomllib", None)
    monkeypatch.setattr(doctor, "TOMLDecodeError", ValueError)
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")
    config_path = tmp_path / "config.toml"
    python_normalized = str(python_path).replace("\\", "/")
    mcp_server_normalized = str(runtime_paths.mcp_server_dir).replace("\\", "/")
    install_root_normalized = str(runtime_paths.install_root).replace("\\", "/")
    data_root_normalized = str(runtime_paths.data_root).replace("\\", "/")
    config_path.write_text(
        "\n".join(
            [
                "[mcp_servers.rook]",
                f'command = "{python_normalized}"',
                'args = ["-m", "rook"]',
                f'cwd = "{mcp_server_normalized}"',
                "startup_timeout_sec = 30",
                "",
                "[mcp_servers.rook.env]",
                'PYTHONPATH = ""',
                'PYTHONHOME = ""',
                f'ROOK_INSTALL_ROOT = "{install_root_normalized}"',
                f'ROOK_DATA_DIR = "{data_root_normalized}"',
                'ROOK_MODE = "release"',
                f'DSPY_CACHEDIR = "{data_root_normalized}/dspy-cache"',
                'ROOK_DSPY_RESTRICT_PICKLE = "1"',
            ]
        ),
        encoding="utf-8",
    )

    ok, detail = _validate_codex_config(config_path, runtime_paths, expected_python_path=str(python_path))

    assert ok is True
    assert detail is None


def test_upsert_toml_section_replaces_only_target_section():
    original = "\n".join(
        [
            "[alpha]",
            'value = "a"',
            "",
            "[mcp_servers.rook]",
            'command = "old"',
            "",
            "[beta]",
            'value = "b"',
            "",
        ]
    )

    updated = doctor.client_config.edit_codex(
        original,
        "\n".join(
            [
                "[mcp_servers.rook]",
                'command = "new"',
                'args = ["-m", "rook"]',
            ]
        ),
    )

    assert '[alpha]\nvalue = "a"' in updated
    assert '[mcp_servers.rook]\ncommand = "new"\nargs = ["-m", "rook"]' in updated
    assert '[beta]\nvalue = "b"' in updated
    assert 'command = "old"' not in updated


@pytest.mark.parametrize("table", ["{}", '{ other = { command = "peer" } }'])
def test_codex_root_inline_table_survives_setup_repair_and_removal(table):
    original = f'mcp_servers = {table} # team\nmodel = "example"\n'
    expected = doctor._load_codex_toml(original)
    installed = doctor.client_config.edit_codex(original, '[mcp_servers.rook]\ncommand="old"')
    repaired = doctor.client_config.edit_codex(installed, '[mcp_servers.rook]\ncommand="new"')
    assert doctor._load_codex_toml(repaired)["mcp_servers"]["rook"] == {"command": "new"}
    removed = doctor.client_config.edit_codex(repaired, None)
    assert doctor._load_codex_toml(removed) == expected
    assert "# team" in removed


def test_codex_repair_preserves_peer_with_header_comment():
    peer = '# these options belong to my team\n  [mcp_servers.other] # workplace server\n  command = "other"\n'
    updated = doctor.client_config.edit_codex(
        '[mcp_servers.rook]\ncommand = "old"\n' + peer,
        '[mcp_servers.rook]\ncommand = "new"',
    )
    assert peer in updated
    assert peer in doctor.client_config.edit_codex(updated, None)


def test_validate_mcp_entry_fails_for_wrong_args(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    python_path = tmp_path / "python.exe"
    python_path.write_text("")
    entry = {
        "type": "stdio",
        "command": str(python_path),
        "args": ["-m", "not-rook"],
        "cwd": str(runtime_paths.mcp_server_dir),
        "env": {
            "PYTHONPATH": "",
            "PYTHONHOME": "",
            "ROOK_INSTALL_ROOT": str(runtime_paths.install_root).replace("\\", "/"),
            "ROOK_DATA_DIR": str(runtime_paths.data_root).replace("\\", "/"),
            "ROOK_MODE": "release",
        },
    }

    ok, detail = _validate_mcp_entry(entry, runtime_paths, expected_python_path=str(python_path))

    assert ok is False
    assert detail == "entry args do not match ['-m', 'rook']"


def test_validate_codex_config_fails_for_invalid_toml(tmp_path: Path):
    runtime_paths = _runtime_paths(tmp_path)
    config_path = tmp_path / "config.toml"
    config_path.write_text("[mcp_servers.rook\nbroken = true", encoding="utf-8")

    ok, detail = _validate_codex_config(config_path, runtime_paths)

    assert ok is False
    assert detail is not None
    assert detail.startswith("invalid TOML:")


def test_upsert_toml_section_appends_when_missing():
    original = '[alpha]\nvalue = "a"\n'

    updated = doctor.client_config.edit_codex(
        original,
        "\n".join(
            [
                "[mcp_servers.rook]",
                'command = "new"',
            ]
        ),
    )

    assert updated.startswith(original)
    assert '[mcp_servers.rook]\ncommand = "new"' in updated


def test_upsert_toml_section_replaces_child_sections_with_parent():
    original = "\n".join(
        [
            "[mcp_servers.rook]",
            'command = "old"',
            "",
            "[mcp_servers.rook.env]",
            'ROOK_MODE = "release"',
            "",
            "[beta]",
            'value = "b"',
            "",
        ]
    )

    updated = doctor.client_config.edit_codex(
        original,
        "\n".join(
            [
                "[mcp_servers.rook]",
                'command = "new"',
                "",
                "[mcp_servers.rook.env]",
                'ROOK_MODE = "dev"',
            ]
        ),
    )

    assert updated.count("[mcp_servers.rook.env]") == 1
    assert 'ROOK_MODE = "dev"' in updated
    assert 'ROOK_MODE = "release"' not in updated
    assert '[beta]\nvalue = "b"' in updated


def test_write_claude_user_config_never_clobbers_malformed_config(tmp_path: Path, monkeypatch):
    """Regression for the 1.5.11 release smoke (PR #238 re-review): doctor
    --fix must NEVER overwrite an existing ~/.claude.json it cannot parse —
    that destroys the user's projects and other MCP entries."""
    import pytest

    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    runtime_paths = _runtime_paths(tmp_path)
    target = _config_targets()["claude_user"]
    target.parent.mkdir(parents=True, exist_ok=True)
    broken = b'{ "mcpServers": { broken json \x9d\xff'
    target.write_bytes(broken)

    with pytest.raises(doctor._UnreadableConfigError):
        doctor._write_claude_user_config(runtime_paths, str(tmp_path / "python.exe"))

    # Byte-identical: nothing was rewritten.
    assert target.read_bytes() == broken


def test_read_json_for_update_missing_file_and_cp1252_fallback(tmp_path: Path):
    """Missing file -> fresh {}; legacy cp1252 content (invalid UTF-8 start
    byte 0xE9 for an accented char) -> parsed via fallback, not rejected."""
    import json as _json

    assert doctor._read_json_for_update(tmp_path / "absent.json") == {}

    legacy = tmp_path / "legacy.json"
    legacy.write_bytes(_json.dumps({"projects": {"Café": {}}}, ensure_ascii=False).encode("cp1252"))
    parsed = doctor._read_json_for_update(legacy)
    assert "Café" in parsed["projects"]


@pytest.mark.parametrize("original", [
    'mcp_servers.rook.command="old"\nmcp_servers.rook.enabled=false\n',
    '[mcp_servers]\nrook = {command="old", enabled=false}\n',
])
def test_codex_inline_and_dotted_registration(original):
    updated = doctor.client_config.edit_codex(original, '[mcp_servers.rook]\ncommand="new"\n')
    assert doctor._load_codex_toml(updated)["mcp_servers"]["rook"] == {"command": "new", "enabled": False}
    removed = doctor.client_config.edit_codex(original, None)
    assert "rook" not in doctor._load_codex_toml(removed).get("mcp_servers", {})


@pytest.mark.parametrize("broken", [
    b'{"mcpServers":null}',
    b'{"mcpServers":{"rook":{"type":"stdio","command":["python"]}}}',
    b'{"mcpServers":{"rook":{"type":"stdio","command":"python","args":null}}}',
])
def test_malformed_server_map_is_nonfatal_during_repair_and_verification(tmp_path, monkeypatch, broken):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime_paths = _runtime_paths(tmp_path)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime_paths)
    targets = _config_targets()
    for target in (targets["claude_user"], targets["claude_desktop"]):
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(broken)
    assert not _should_check_claude(False)
    for fix in (True, False):
        result = doctor.run_doctor(fix=fix, check_claude=True, skip_handshake=True)
        for name in ("Claude Code config", "Claude Desktop config"):
            check = next(c for c in result.checks if c.name == name)
            assert not check.ok and check.severity == "warning"
        assert targets["claude_user"].read_bytes() == targets["claude_desktop"].read_bytes() == broken


def test_run_doctor_fix_survives_invalid_utf8_claude_config(tmp_path: Path, monkeypatch):
    """Re-review repro: run_doctor(fix=True, check_claude=True,
    skip_handshake=True) against an invalid-UTF-8 ~/.claude.json must not
    crash, must leave the file byte-identical, and must report both the fix
    skip and the config validation as WARNING severity (non-fatal)."""
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime_paths = _runtime_paths(tmp_path)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime_paths)

    target = _config_targets()["claude_user"]
    target.parent.mkdir(parents=True, exist_ok=True)
    broken = b"\xff\xfe{ not utf8 \x9d"
    target.write_bytes(broken)

    result = doctor.run_doctor(fix=True, check_claude=True, skip_handshake=True)

    assert target.read_bytes() == broken
    fix_checks = [c for c in result.checks if c.name == "--fix Claude integration"]
    assert fix_checks and fix_checks[0].severity == "warning"
    config_checks = [c for c in result.checks if c.name == "Claude Code config"]
    assert config_checks and config_checks[0].severity == "warning"
    assert "left untouched" in (config_checks[0].detail or "")


def _seed_curated_skill_sources(runtime_paths, version: str = "2.1.0") -> None:
    mcp_dir = runtime_paths.mcp_server_dir
    mcp_dir.mkdir(parents=True, exist_ok=True)
    (mcp_dir / "pyproject.toml").write_text(
        f'[project]\nname = "rook"\nversion = "{version}"\n',
        encoding="utf-8",
    )
    skills_src = runtime_paths.install_root / ".agents" / "skills"
    for name in doctor.CURATED_AGENT_SKILLS:
        sdir = skills_src / name
        sdir.mkdir(parents=True, exist_ok=True)
        (sdir / "SKILL.md").write_text(f"# {name}\n", encoding="utf-8")


@pytest.mark.parametrize("omitted", [("type",), ("cwd",), ("type", "cwd")])
def test_doctor_preserves_claude_desktop_omissions_only(tmp_path, monkeypatch, omitted):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime = _runtime_paths(tmp_path)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime)
    entry = doctor._build_expected_mcp_entry(
        runtime, sys.executable, extra_env={"ROOK_MCP_TARGET_MODE": "shared_client"},
    )
    for field in omitted:
        del entry[field]
    targets = _config_targets()
    config = {"mcpServers": {"rook": entry}, "preferences": {"theme": "dark"}}
    desktop = targets["claude_desktop"]
    desktop.parent.mkdir(parents=True)
    for path in (desktop, targets["claude_user"]):
        path.write_text(json.dumps(config), encoding="utf-8")

    def check(*, fix=False):
        result = doctor.run_doctor(
            fix=fix, check_claude=True, skip_handshake=True, expected_python_path=sys.executable,
        )
        return {c.name: c for c in result.checks}

    checks = check()
    assert checks["Claude Desktop config"].ok
    assert not checks["Claude Code config"].ok
    original = desktop.read_bytes()
    for _ in range(2):
        checks = check(fix=True)
        assert checks["Claude Desktop config"].ok and checks["Claude Code config"].ok
        assert desktop.read_bytes() == original

    # A wrong value still needs repair, without restoring the omitted keys.
    broken = json.loads(original)
    registration = broken["mcpServers"]["rook"]
    if "type" in registration:
        registration["type"] = "http"
    elif "cwd" in registration:
        registration["cwd"] = str(tmp_path)
    else:
        del registration["env"]["ROOK_MCP_TARGET_MODE"]
    desktop.write_text(json.dumps(broken), encoding="utf-8")
    assert not check()["Claude Desktop config"].ok
    assert check(fix=True)["Claude Desktop config"].ok
    assert json.loads(desktop.read_bytes()) == config


@pytest.mark.parametrize("trimmed", [True, False])
def test_doctor_does_not_claim_desktop_for_equivalent_windows_paths(tmp_path, monkeypatch, trimmed):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    monkeypatch.setenv("CHIRP_HOME", str(tmp_path))
    runtime = _runtime_paths(tmp_path)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime)
    entry = doctor._build_expected_mcp_entry(
        runtime, sys.executable, extra_env={"ROOK_MCP_TARGET_MODE": "shared_client"},
    )
    if trimmed:
        del entry["type"], entry["cwd"]
        entry["command"] = sys.executable
    else:
        entry["cwd"] = entry["cwd"].replace("/", "\\")
        for key in ("ROOK_INSTALL_ROOT", "ROOK_DATA_DIR", "DSPY_CACHEDIR", "CHIRP_HOME"):
            entry["env"][key] = entry["env"][key].replace("/", "\\")

    desktop = _config_targets()["claude_desktop"]
    desktop.parent.mkdir(parents=True)
    desktop.write_text(json.dumps({"mcpServers": {"rook": entry}}), encoding="utf-8")
    original = desktop.read_bytes()
    doctor._record_doctor_ownership(runtime.data_root, claude_desktop_registered=False)
    ledger = runtime.data_root / "client-assets-ownership.json"

    result = doctor.run_doctor(check_claude=True, skip_handshake=True, fix=True)
    assert next(c for c in result.checks if c.name == "Claude Desktop config").ok
    assert json.loads(ledger.read_bytes())["claude_desktop_registered"] is False
    assert desktop.read_bytes() == original
    assert f"updated {desktop}" not in result.fixes_applied


def test_release_doctor_rejects_wrong_desktop_interpreter_without_python_path(tmp_path, monkeypatch, capsys):
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime = _runtime_paths(tmp_path)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime)
    doctor._write_claude_user_config(runtime, sys.executable)
    other_python = tmp_path / "other-python.exe"
    other_python.touch()
    entry = doctor._build_expected_mcp_entry(
        runtime, str(other_python), include_type=False, extra_env={"ROOK_MCP_TARGET_MODE": "shared_client"},
    )
    del entry["cwd"]
    desktop = _config_targets()["claude_desktop"]
    desktop.parent.mkdir(parents=True)
    desktop.write_text(json.dumps({"mcpServers": {"rook": entry}}), encoding="utf-8")

    args = ["--skip-handshake", "--json"]
    assert doctor.main(args) == 1
    checks = {c["name"]: c for c in json.loads(capsys.readouterr().out)["checks"]}
    assert checks["Claude Code config"]["ok"]
    assert "expected command" in checks["Claude Desktop config"]["detail"]
    assert doctor.main([*args, "--fix"]) == 0
    entry["command"] = Path(sys.executable).as_posix()
    assert json.loads(desktop.read_bytes())["mcpServers"]["rook"] == entry
    ledger = runtime.data_root / "client-assets-ownership.json"
    assert json.loads(ledger.read_bytes())["claude_desktop_registered"] is True


def test_doctor_fix_antigravity_and_claude_desktop_target_mode(tmp_path: Path, monkeypatch):
    import json as _json

    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    appdata = tmp_path / "appdata"
    (appdata / "Claude").mkdir(parents=True, exist_ok=True)
    monkeypatch.setenv("APPDATA", str(appdata))
    runtime_paths = _runtime_paths(tmp_path)
    _seed_curated_skill_sources(runtime_paths, version="2.3.4")
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime_paths)

    fake_python = tmp_path / "python.exe"
    fake_python.write_bytes(b"MZ")

    result = doctor.run_doctor(
        fix=True,
        check_claude=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=str(fake_python),
    )

    ag_plugin = tmp_path / ".gemini" / "config" / "plugins" / "rook"
    manifest = _json.loads((ag_plugin / "plugin.json").read_text(encoding="utf-8"))
    assert manifest["version"] == "2.3.4"
    ag_mcp = _json.loads((ag_plugin / "mcp_config.json").read_text(encoding="utf-8"))
    assert ag_mcp["mcpServers"]["rook"]["env"]["ROOK_MCP_TOOL_PROFILE"] == "lean"
    assert ag_mcp["mcpServers"]["rook"]["env"]["ROOK_MCP_TARGET_MODE"] == "shared_client"
    assert "type" not in ag_mcp["mcpServers"]["rook"]

    claude_user = _json.loads((tmp_path / ".claude.json").read_text(encoding="utf-8"))
    assert "ROOK_MCP_TARGET_MODE" not in claude_user["mcpServers"]["rook"]["env"]

    claude_desktop = _json.loads((appdata / "Claude" / "claude_desktop_config.json").read_text(encoding="utf-8"))
    assert claude_desktop["mcpServers"]["rook"]["env"]["ROOK_MCP_TARGET_MODE"] == "shared_client"

    check_map = {c.name: c for c in result.checks}
    assert check_map["Antigravity plugin manifest"].ok is True
    assert check_map["Antigravity plugin skills"].ok is True
    assert check_map["Antigravity MCP config"].ok is True
    assert check_map["Claude Desktop config"].ok is True


def test_doctor_preserves_custom_global_antigravity_and_unmanaged_plugin(tmp_path: Path, monkeypatch):
    import json as _json

    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime_paths = _runtime_paths(tmp_path)
    _seed_curated_skill_sources(runtime_paths, version="2.3.4")
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime_paths)

    fake_python = tmp_path / "python.exe"
    fake_python.write_bytes(b"MZ")

    global_mcp = tmp_path / ".gemini" / "config" / "mcp_config.json"
    global_mcp.parent.mkdir(parents=True, exist_ok=True)
    global_mcp.write_text(
        _json.dumps(
            {
                "mcpServers": {
                    "rook": {
                        "command": str(fake_python),
                        "args": ["-m", "rook"],
                        "cwd": str(runtime_paths.mcp_server_dir),
                        "env": {"ROOK_MCP_TOOL_PROFILE": "readonly"},
                    }
                }
            }
        ),
        encoding="utf-8",
    )

    res = doctor.run_doctor(
        fix=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=str(fake_python),
    )
    ag_plugin = tmp_path / ".gemini" / "config" / "plugins" / "rook"
    assert not (ag_plugin / "mcp_config.json").exists()
    check_map = {c.name: c for c in res.checks}
    assert check_map["Antigravity MCP config"].ok is True
    assert check_map["Antigravity MCP config"].value == "custom global rook preserved"

    # Shape-aware _should_check_claude does not crash on null mcpServers.
    (tmp_path / ".claude.json").write_text('{"mcpServers": null}', encoding="utf-8")
    assert doctor._should_check_claude(False) is False


def test_doctor_warns_on_duplicate_legacy_global_and_migrates_with_fix(tmp_path: Path, monkeypatch):
    import json as _json
    import sys as _sys

    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    runtime_paths = _runtime_paths(tmp_path)
    _seed_curated_skill_sources(runtime_paths, version="2.3.4")
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: runtime_paths)

    real_python = _sys.executable

    # Seed managed plugin FIRST, then add an exact-legacy global rook entry alongside it.
    doctor.run_doctor(
        fix=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    global_mcp = tmp_path / ".gemini" / "config" / "mcp_config.json"
    global_mcp.parent.mkdir(parents=True, exist_ok=True)
    legacy_env = doctor._build_expected_env(runtime_paths)
    global_mcp.write_text(
        _json.dumps(
            {
                "mcpServers": {
                    "rook": {
                        "type": "stdio",
                        "command": real_python,
                        "args": ["-m", "rook"],
                        "cwd": str(runtime_paths.mcp_server_dir),
                        "env": legacy_env,
                    }
                }
            }
        ),
        encoding="utf-8",
    )

    res_warn = doctor.run_doctor(
        fix=False,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    assert res_warn.ok is True
    warn_checks = {c.name: c for c in res_warn.checks}
    assert warn_checks["Antigravity MCP config"].ok is True
    assert warn_checks["Antigravity global MCP config"].severity == "warning"
    assert "duplicate exact-legacy" in (warn_checks["Antigravity global MCP config"].detail or "")

    # Migrate the duplicate without overwriting a user's backup with live credentials.
    backup = global_mcp.with_suffix(".json.bak")
    backup.write_bytes(b"prior backup")
    res_fix = doctor.run_doctor(
        fix=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    assert res_fix.ok is True
    assert backup.read_bytes() == b"prior backup"
    updated_global = _json.loads(global_mcp.read_text(encoding="utf-8"))
    assert "rook" not in updated_global["mcpServers"]

    # P2 #2: Doctor --fix persists ownership ledger entries so uninstall cleans repaired clients.
    ownership = _json.loads((runtime_paths.data_root / "client-assets-ownership.json").read_text(encoding="utf-8"))
    assert ownership["antigravity_plugin"] is True

    # Round 2 P2 #4: Doctor records only Codex skills actually present/copied from source, not absent ones.
    partial_home = tmp_path / "partial"
    partial_home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: partial_home)
    partial_rt = _runtime_paths(partial_home)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: partial_rt)
    partial_mcp = partial_rt.mcp_server_dir
    partial_mcp.mkdir(parents=True, exist_ok=True)
    (partial_mcp / "pyproject.toml").write_text('[project]\nname="rook"\nversion="1.9.0"\n', encoding="utf-8")
    partial_src = partial_rt.install_root / ".agents" / "skills" / "design-grasshopper"
    partial_src.mkdir(parents=True, exist_ok=True)
    (partial_src / "SKILL.md").write_text("# dg\n", encoding="utf-8")
    doctor.run_doctor(
        fix=True,
        check_codex=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    partial_ownership = _json.loads((partial_rt.data_root / "client-assets-ownership.json").read_text(encoding="utf-8"))
    assert partial_ownership["codex_skills"] == ["design-grasshopper"]

    # Round 2 P2 #7: UTF-8 BOM + {"mcpServers": {"rook": null}} treated as custom global preserved in doctor.
    bom_global = partial_home / ".gemini" / "config" / "mcp_config.json"
    bom_global.parent.mkdir(parents=True, exist_ok=True)
    bom_global.write_bytes(b'\xef\xbb\xbf{"mcpServers": {"rook": null}}')
    res_null_rook = doctor.run_doctor(
        fix=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    null_checks = {c.name: c for c in res_null_rook.checks}
    assert null_checks["Antigravity MCP config"].ok is True
    assert null_checks["Antigravity MCP config"].value == "custom global rook preserved"
    assert not (partial_home / ".gemini" / "config" / "plugins" / "rook" / "mcp_config.json").exists()

    # Round 3 P2 #2: Corrupted ownership ledger (codex_skills dict) is rejected and left untouched.
    corrupt_home = tmp_path / "corrupt_ledger"
    corrupt_home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: corrupt_home)
    corrupt_rt = _runtime_paths(corrupt_home)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: corrupt_rt)
    (corrupt_rt.mcp_server_dir).mkdir(parents=True, exist_ok=True)
    (corrupt_rt.mcp_server_dir / "pyproject.toml").write_text('[project]\nname="rook"\nversion="1.9.0"\n', encoding="utf-8")
    (corrupt_rt.data_root).mkdir(parents=True, exist_ok=True)
    corrupt_ledger_path = corrupt_rt.data_root / "client-assets-ownership.json"
    corrupt_payload = _json.dumps({"schema_version": 1, "codex_skills": {"project-setup": False}})
    corrupt_ledger_path.write_text(corrupt_payload, encoding="utf-8")
    doctor._record_doctor_ownership(corrupt_rt.data_root, codex_skills=["chirp"])
    assert corrupt_ledger_path.read_text(encoding="utf-8") == corrupt_payload

    # Round 3 P1 #5: Unowned curated skill dir with user extra files is not claimed as owned, and symlinked targets are skipped.
    safe_home = tmp_path / "safe_skills"
    safe_home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: safe_home)
    safe_rt = _runtime_paths(safe_home)
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: safe_rt)
    safe_rt.mcp_server_dir.mkdir(parents=True, exist_ok=True)
    (safe_rt.mcp_server_dir / "pyproject.toml").write_text('[project]\nname="rook"\nversion="1.9.0"\n', encoding="utf-8")
    for sname in ("project-setup", "chirp"):
        sdir = safe_rt.install_root / ".agents" / "skills" / sname
        sdir.mkdir(parents=True, exist_ok=True)
        (sdir / "SKILL.md").write_text(f"# {sname}\n", encoding="utf-8")

    user_skill = safe_home / ".codex" / "skills" / "project-setup"
    user_skill.mkdir(parents=True, exist_ok=True)
    (user_skill / "user_notes.txt").write_text("do not delete", encoding="utf-8")

    outside_target = tmp_path / "outside_checkout"
    outside_target.mkdir()
    (outside_target / "SKILL.md").write_text("outside-original", encoding="utf-8")
    symlink_skill = safe_home / ".codex" / "skills" / "chirp"
    try:
        symlink_skill.symlink_to(outside_target, target_is_directory=True)
        created_link = True
    except OSError:
        created_link = False

    doctor.run_doctor(
        fix=True,
        check_codex=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    assert (user_skill / "user_notes.txt").read_text(encoding="utf-8") == "do not delete"
    safe_ownership = _json.loads((safe_rt.data_root / "client-assets-ownership.json").read_text(encoding="utf-8"))
    assert "project-setup" not in safe_ownership["codex_skills"]
    if created_link:
        assert (outside_target / "SKILL.md").read_text(encoding="utf-8") == "outside-original"
        assert "chirp" not in safe_ownership["codex_skills"]

    # 0-byte ~/.gemini/config/mcp_config.json (fresh Antigravity 2.0 default) is treated as empty, not unreadable.
    empty_ag_home = tmp_path / "empty_ag_global"
    empty_ag_home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: empty_ag_home)
    empty_ag_rt = _runtime_paths(empty_ag_home)
    _seed_curated_skill_sources(empty_ag_rt, version="1.9.0")
    monkeypatch.setattr(doctor, "resolve_runtime_paths", lambda: empty_ag_rt)
    empty_global = empty_ag_home / ".gemini" / "config" / "mcp_config.json"
    empty_global.parent.mkdir(parents=True, exist_ok=True)
    empty_global.write_bytes(b"")
    res_empty_ag = doctor.run_doctor(
        fix=True,
        check_antigravity=True,
        explicit_client_selection=True,
        skip_handshake=True,
        expected_python_path=real_python,
    )
    assert res_empty_ag.ok is True
    assert (empty_ag_home / ".gemini" / "config" / "plugins" / "rook" / "mcp_config.json").is_file()
    assert empty_global.read_bytes() == b""
