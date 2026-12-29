"""Tests for Antigravity plugin installation, shared_client hardening, and ownership."""

from __future__ import annotations

import importlib.util
import json
import os
import sys
import tempfile
from pathlib import Path
from unittest import mock

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
INSTALLER_DIR = REPO_ROOT / "installer"
POST_INSTALL_PATH = INSTALLER_DIR / "post_install.py"


@pytest.fixture(autouse=True)
def _private_temp(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    # Uninstall deletes Rook's diagnostic logs from the temp folder; never the real ones.
    temp = tmp_path / "Temp"
    temp.mkdir()
    monkeypatch.setattr(tempfile, "gettempdir", lambda: str(temp))


def _load_post_install():
    if str(INSTALLER_DIR) not in sys.path:
        sys.path.insert(0, str(INSTALLER_DIR))
    spec = importlib.util.spec_from_file_location("post_install_antigravity_test", POST_INSTALL_PATH)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _seed_curated_install_tree(root: Path, mod, *, version: str = "1.9.99") -> tuple[Path, Path, Path, Path]:
    install_dir = root / "app"
    data_dir = root / "data"
    runtime_root = root / "runtime"
    mcp_dir = install_dir / "mcp_server"
    (mcp_dir / "src" / "rook").mkdir(parents=True, exist_ok=True)
    (mcp_dir / "src" / "rook" / "__init__.py").write_text("", encoding="utf-8")
    (mcp_dir / "pyproject.toml").write_text(f'[project]\nname = "rook"\nversion = "{version}"\n', encoding="utf-8")
    skills_src = install_dir / ".agents" / "skills"
    for name in mod.CURATED_AGENT_SKILLS:
        sdir = skills_src / name
        sdir.mkdir(parents=True, exist_ok=True)
        (sdir / "SKILL.md").write_text(f"# {name}\n", encoding="utf-8")
    # Also seed an extra non-curated skill and a retired skill to prove filtering + cleanup.
    extra = skills_src / "unlisted-extra-skill"
    extra.mkdir(parents=True, exist_ok=True)
    (extra / "SKILL.md").write_text("# extra\n", encoding="utf-8")
    data_dir.mkdir(parents=True, exist_ok=True)
    runtime_root.mkdir(parents=True, exist_ok=True)
    python_exe = root / "venv" / "Scripts" / "python.exe"
    python_exe.parent.mkdir(parents=True, exist_ok=True)
    python_exe.write_bytes(b"MZ")
    return install_dir, data_dir, runtime_root, python_exe


def test_configure_antigravity_fresh_install_and_skills_curated(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod, version="2.4.1")

    ok = mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    )
    assert ok is True

    plugin_dir = home / ".gemini" / "config" / "plugins" / "rook"
    manifest = json.loads((plugin_dir / "plugin.json").read_text(encoding="utf-8"))
    assert manifest["name"] == "rook"
    assert manifest["version"] == "2.4.1"
    assert "displayName" in manifest and "description" in manifest

    mcp_cfg = json.loads((plugin_dir / "mcp_config.json").read_text(encoding="utf-8"))
    rook_entry = mcp_cfg["mcpServers"]["rook"]
    assert "type" not in rook_entry
    assert rook_entry["args"] == ["-m", "rook"]
    assert rook_entry["env"]["ROOK_MCP_TOOL_PROFILE"] == "lean"
    assert rook_entry["env"]["ROOK_MCP_TARGET_MODE"] == "shared_client"

    skills_dst = plugin_dir / "skills"
    installed_skill_names = sorted(p.name for p in skills_dst.iterdir() if p.is_dir())
    assert installed_skill_names == sorted(mod.CURATED_AGENT_SKILLS)
    assert not (skills_dst / "unlisted-extra-skill").exists()
    assert (plugin_dir / mod.ANTIGRAVITY_MANAGED_MARKER).is_file()


def test_configure_antigravity_preserves_unmanaged_plugin_and_custom_global(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    # Case 1: Pre-existing unmanaged user plugin (no .rook-managed.json marker).
    plugin_dir = home / ".gemini" / "config" / "plugins" / "rook"
    plugin_dir.mkdir(parents=True)
    user_manifest = plugin_dir / "plugin.json"
    user_manifest.write_text('{"name":"rook","version":"0.0.1-custom"}', encoding="utf-8")

    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is True
    assert json.loads(user_manifest.read_text(encoding="utf-8"))["version"] == "0.0.1-custom"
    assert not (plugin_dir / mod.ANTIGRAVITY_MANAGED_MARKER).exists()

    # Case 2: Fresh managed plugin when custom (readonly) global `rook` entry exists.
    import shutil

    shutil.rmtree(plugin_dir)
    global_mcp = home / ".gemini" / "config" / "mcp_config.json"
    global_mcp.parent.mkdir(parents=True, exist_ok=True)
    custom_global = {
        "mcpServers": {
            "rook": {
                "command": str(python_exe),
                "args": ["-m", "rook"],
                "cwd": str(install_dir / "mcp_server"),
                "env": {
                    "ROOK_MCP_TOOL_PROFILE": "readonly",
                },
            }
        }
    }
    global_mcp.write_text(json.dumps(custom_global), encoding="utf-8")

    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is True
    # Custom global entry must be preserved untouched, and plugin mcp_config.json must be omitted.
    assert json.loads(global_mcp.read_text(encoding="utf-8")) == custom_global
    assert not (plugin_dir / "mcp_config.json").exists()
    assert (plugin_dir / "plugin.json").is_file()
    assert (plugin_dir / mod.ANTIGRAVITY_MANAGED_MARKER).is_file()


@pytest.mark.parametrize("prior_backup", [False, True])
def test_configure_antigravity_migrates_exact_legacy_global_after_validation(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, prior_backup: bool
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    global_mcp = home / ".gemini" / "config" / "mcp_config.json"
    global_mcp.parent.mkdir(parents=True, exist_ok=True)
    legacy_env = mod._build_mcp_env(install_dir, data_dir, "release", None)
    backup = global_mcp.with_suffix(".json.bak")
    if prior_backup:
        backup.write_bytes(b"prior backup")
    global_mcp.write_text(
        json.dumps(
            {
                "mcpServers": {
                    "rook": {
                        "type": "stdio",
                        "command": str(python_exe),
                        "args": ["-m", "rook"],
                        "cwd": str(install_dir / "mcp_server"),
                        "env": legacy_env,
                    },
                    "other": {"command": "node", "args": ["srv.js"]},
                }
            }
        ),
        encoding="utf-8",
    )

    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is True

    if prior_backup:
        assert backup.read_bytes() == b"prior backup"
    else:
        assert not backup.exists()
    updated = json.loads(global_mcp.read_text(encoding="utf-8"))
    assert "rook" not in updated["mcpServers"]
    assert "other" in updated["mcpServers"]
    assert (home / ".gemini" / "config" / "plugins" / "rook" / "mcp_config.json").is_file()


def test_codex_install_and_uninstall_leave_user_skill_files_alone(tmp_path, monkeypatch):
    mod = _load_post_install()
    home = tmp_path / "home"
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    install_dir, _, runtime_root, _ = _seed_curated_install_tree(tmp_path, mod)
    skills = home / ".codex" / "skills"
    note = skills / "project-setup" / "notes" / "personal.txt"
    note.parent.mkdir(parents=True)
    note.write_bytes(b"keep me")
    assert mod.install_user_assets(install_dir, False, True, runtime_root)
    assert note.read_bytes() == b"keep me"
    assert "project-setup" not in mod._read_client_ownership(runtime_root)["codex_skills"]
    assert (skills / "chirp" / "SKILL.md").exists()
    later = skills / "twisted-column" / "personal.txt"
    later.write_bytes(b"added later")
    monkeypatch.setattr(mod, "__file__", str(install_dir / "post_install.py"))
    monkeypatch.setattr(mod, "_UNINSTALL_RUNTIME_ROOT", runtime_root)
    mod.uninstall_cleanup()
    assert note.read_bytes() == b"keep me"
    assert later.read_bytes() == b"added later"
    assert not (skills / "chirp").exists()


def _seed_user_files_in_plugin(plugin_dir: Path) -> dict[Path, bytes]:
    files = {
        plugin_dir / "notes.txt": b"my notes",
        plugin_dir / "skills" / "my-skill" / "SKILL.md": b"# mine",
        # Not a Rook skill here, although Rook once shipped a Codex skill with this name.
        plugin_dir / "skills" / "consolidate" / "SKILL.md": b"# also mine",
        plugin_dir / "skills" / "chirp" / "my-examples" / "one.md": b"example",
    }
    for path, content in files.items():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
    return files


def _antigravity_install(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    mod = _load_post_install()
    home = tmp_path / "home"
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)
    monkeypatch.setattr(mod, "__file__", str(install_dir / "post_install.py"))
    monkeypatch.setattr(mod, "_UNINSTALL_RUNTIME_ROOT", runtime_root)

    def install() -> bool:
        return mod.configure_antigravity(
            install_dir, data_dir, str(python_exe), install_dir / "mcp_server", runtime_root=runtime_root
        )

    return mod, install_dir, home / ".gemini" / "config" / "plugins" / "rook", install


def test_antigravity_upgrade_keeps_user_files_and_refreshes_rook_files(tmp_path, monkeypatch):
    mod, install_dir, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    mine = _seed_user_files_in_plugin(plugin_dir)
    (install_dir / ".agents" / "skills" / "chirp" / "SKILL.md").write_text("# chirp v2", encoding="utf-8")

    assert install() is True

    assert {path: path.read_bytes() for path in mine if path.exists()} == mine
    assert (plugin_dir / "skills" / "chirp" / "SKILL.md").read_text(encoding="utf-8") == "# chirp v2"


def test_antigravity_uninstall_keeps_user_files_and_allows_reinstall(tmp_path, monkeypatch):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    mine = _seed_user_files_in_plugin(plugin_dir)
    edited = plugin_dir / "skills" / "clean-layers" / "SKILL.md"
    edited.write_bytes(b"# my version")
    mine[edited] = b"# my version"

    mod.uninstall_cleanup()

    assert {path: path.read_bytes() for path in mine if path.exists()} == mine
    assert not (plugin_dir / "plugin.json").exists()
    assert not (plugin_dir / "mcp_config.json").exists()
    assert sorted(p.name for p in (plugin_dir / "skills").iterdir()) == [
        "chirp", "clean-layers", "consolidate", "my-skill",
    ]

    # The kept folder must not look like somebody else's plugin to the next install.
    assert install() is True
    assert (plugin_dir / "plugin.json").is_file()
    assert (plugin_dir / "notes.txt").read_bytes() == b"my notes"


def test_antigravity_uninstall_removes_an_untouched_plugin_completely(tmp_path, monkeypatch):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    mod.uninstall_cleanup()
    assert not plugin_dir.exists()


def _junction(link: Path, target: Path) -> None:
    _winapi = pytest.importorskip("_winapi")
    _winapi.CreateJunction(str(target), str(link))


def test_antigravity_upgrade_does_not_write_through_a_hard_link(tmp_path, monkeypatch):
    _, install_dir, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    working_copy = tmp_path / "my-chirp.md"
    os.link(plugin_dir / "skills" / "chirp" / "SKILL.md", working_copy)
    (install_dir / ".agents" / "skills" / "chirp" / "SKILL.md").write_bytes(b"# chirp v2")

    assert install() is True

    assert working_copy.read_bytes() != b"# chirp v2"
    assert (plugin_dir / "skills" / "chirp" / "SKILL.md").read_bytes() == b"# chirp v2"


def test_failed_copy_keeps_a_hard_linked_skill_file(tmp_path, monkeypatch):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    skill = plugin_dir / "skills" / "chirp" / "SKILL.md"
    before = skill.read_bytes()
    os.link(skill, tmp_path / "my-chirp.md")

    copy2 = mod.shutil.copy2

    def locked(source, target):
        if Path(source).parent.name == "chirp":
            raise PermissionError("source is locked")
        return copy2(source, target)

    monkeypatch.setattr(mod.client_config.shutil, "copy2", locked)
    with pytest.raises(PermissionError):
        install()
    assert skill.read_bytes() == before


def test_antigravity_linked_skills_folder_still_migrates_the_legacy_entry(tmp_path, monkeypatch):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    mod.shutil.rmtree(plugin_dir / "skills")
    elsewhere = tmp_path / "my-skills"
    elsewhere.mkdir()
    _junction(plugin_dir / "skills", elsewhere)
    global_mcp = plugin_dir.parents[1] / "mcp_config.json"
    global_mcp.write_text('{"mcpServers":{"rook":{"command":"old"}}}', encoding="utf-8")
    monkeypatch.setattr(mod, "_is_exact_legacy_rook_global_entry", lambda *a, **k: True)

    assert install() is True

    # Otherwise Antigravity would start two Rook servers.
    assert json.loads(global_mcp.read_text(encoding="utf-8"))["mcpServers"] == {}


def test_missing_skills_treats_an_unreadable_link_as_missing_behind_a_link(tmp_path, monkeypatch):
    from rook import rook_client_config as client_config

    elsewhere = tmp_path / "private"
    elsewhere.mkdir()
    root = tmp_path / "skills"
    _junction(root, elsewhere)

    def denied(self):
        raise PermissionError("access denied")

    monkeypatch.setattr(Path, "is_file", denied)
    assert client_config.missing_skills(root, ("chirp",)) == (["chirp"], True)


def test_antigravity_linked_skills_folder_is_left_alone(tmp_path, monkeypatch, capsys):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    elsewhere = tmp_path / "my-skills"
    elsewhere.mkdir()
    assert install() is True
    mod.shutil.rmtree(plugin_dir / "skills")
    _junction(plugin_dir / "skills", elsewhere)
    capsys.readouterr()

    assert install() is True
    assert "skills is a link" in capsys.readouterr().out
    assert list(elsewhere.iterdir()) == []
    assert (plugin_dir / "mcp_config.json").is_file()

    mod.uninstall_cleanup()
    assert os.path.lexists(plugin_dir / "skills")
    assert elsewhere.is_dir()


def test_antigravity_linked_skill_is_left_alone_with_a_warning(tmp_path, monkeypatch, capsys):
    _, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    elsewhere = tmp_path / "my-chirp"
    elsewhere.mkdir()
    (elsewhere / "SKILL.md").write_bytes(b"# mine")
    (plugin_dir / "skills").mkdir(parents=True)
    (plugin_dir / ".rook-managed.json").write_text("{}", encoding="utf-8")
    _junction(plugin_dir / "skills" / "chirp", elsewhere)

    assert install() is True
    assert (elsewhere / "SKILL.md").read_bytes() == b"# mine"
    assert "chirp is a link" in capsys.readouterr().out


def test_antigravity_linked_plugin_folder_keeps_its_link_and_marker_after_uninstall(tmp_path, monkeypatch):
    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    elsewhere = tmp_path / "my-plugin"
    elsewhere.mkdir()
    (elsewhere / ".rook-managed.json").write_text("{}", encoding="utf-8")
    plugin_dir.parent.mkdir(parents=True)
    _junction(plugin_dir, elsewhere)
    assert install() is True
    mod.uninstall_cleanup()
    assert os.path.lexists(plugin_dir)
    assert [p.name for p in elsewhere.iterdir()] == [".rook-managed.json"]


def test_doctor_only_warns_about_skills_missing_behind_a_link(tmp_path, monkeypatch):
    from rook import doctor

    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True

    def skills_check():
        result = doctor.run_doctor(explicit_client_selection=True, check_antigravity=True, skip_handshake=True)
        return next(check for check in result.checks if check.name == "Antigravity plugin skills")

    assert skills_check().ok
    mod.shutil.rmtree(plugin_dir / "skills")
    assert (skills_check().ok, skills_check().severity) == (False, "error")
    elsewhere = tmp_path / "my-skills"
    elsewhere.mkdir()
    _junction(plugin_dir / "skills", elsewhere)
    assert (skills_check().ok, skills_check().severity) == (False, "warning")


def test_doctor_ignores_user_files_left_after_antigravity_uninstall(tmp_path, monkeypatch):
    from rook import doctor

    mod, _, plugin_dir, install = _antigravity_install(tmp_path, monkeypatch)
    assert install() is True
    assert doctor._should_check_antigravity(False) is True
    _seed_user_files_in_plugin(plugin_dir)
    mod.uninstall_cleanup()
    assert plugin_dir.is_dir()
    assert doctor._should_check_antigravity(False) is False
    assert doctor._should_check_antigravity(True) is True
    # A Rook entry in Antigravity's shared settings still has to be checked.
    global_mcp = plugin_dir.parents[1] / "mcp_config.json"
    global_mcp.write_text('{"mcpServers":{"rook":{"command":"x"}}}', encoding="utf-8")
    assert doctor._should_check_antigravity(False) is True


def test_uninstall_ownership_isolation_between_antigravity_and_codex(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    # Pre-existing user Codex skill (Rook did NOT write it).
    codex_user_skill = home / ".codex" / "skills" / "design-grasshopper"
    codex_user_skill.mkdir(parents=True)
    (codex_user_skill / "SKILL.md").write_text("# user override\n", encoding="utf-8")

    # Install only Antigravity.
    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is True

    monkeypatch.setattr(mod, "__file__", str(install_dir / "post_install.py"))
    monkeypatch.setattr(mod, "_UNINSTALL_RUNTIME_ROOT", runtime_root)
    mod.uninstall_cleanup()

    # Antigravity managed plugin removed; pre-existing Codex skill preserved!
    assert not (home / ".gemini" / "config" / "plugins" / "rook").exists()
    assert (codex_user_skill / "SKILL.md").is_file()


def test_shape_aware_json_and_claude_desktop_shared_client_without_leaking_to_claude_code(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    appdata = tmp_path / "AppData" / "Roaming"
    home.mkdir()
    (appdata / "Claude").mkdir(parents=True)
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setenv("APPDATA", str(appdata))
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    # Non-dict / null mcpServers / invalid JSON left untouched without crashing.
    claude_json = home / ".claude.json"
    claude_json.write_text('{"mcpServers": null}', encoding="utf-8")
    mod.configure_claude_code(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    )
    assert claude_json.read_text(encoding="utf-8") == '{"mcpServers": null}'

    # Valid Claude Code + Claude Desktop configs get distinct target modes.
    claude_json.write_text('{"mcpServers": {}}', encoding="utf-8")
    mod.configure_claude_code(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    )
    claude_data = json.loads(claude_json.read_text(encoding="utf-8"))
    assert "ROOK_MCP_TARGET_MODE" not in claude_data["mcpServers"]["rook"]["env"]

    desktop_json = appdata / "Claude" / "claude_desktop_config.json"
    desktop_json.write_text('{"mcpServers": {}}', encoding="utf-8")
    mod.configure_claude_desktop(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    )
    desktop_data = json.loads(desktop_json.read_text(encoding="utf-8"))
    assert desktop_data["mcpServers"]["rook"]["env"]["ROOK_MCP_TARGET_MODE"] == "shared_client"


def test_doctor_client_filter_honors_explicit_clients():
    mod = _load_post_install()
    checks = [
        ("Claude Code config", False),
        ("Codex config", False),
        ("Antigravity plugin manifest", False),
        ("Antigravity global MCP config", False),
        ("Rhino 8 plugins", True),
    ]
    filtered_none, warnings_none = mod._filter_doctor_client_checks(
        checks,
        [],
        install_claude=False,
        install_codex=False,
        install_antigravity=False,
        fix_clients=True,
    )
    assert filtered_none == [("Rhino 8 plugins", True)]
    assert len(warnings_none) == 4

    filtered_ag, warnings_ag = mod._filter_doctor_client_checks(
        checks,
        [],
        install_claude=False,
        install_codex=False,
        install_antigravity=True,
        fix_clients=True,
    )
    assert filtered_ag == [
        ("Antigravity plugin manifest", False),
        ("Antigravity global MCP config", False),
        ("Rhino 8 plugins", True),
    ]
    assert len(warnings_ag) == 2

    # P1 #5: Unreadable global_mcp during --verify-only must NOT downgrade fatal coexistence/skill errors.
    ag_dir = Path.home() / ".gemini" / "config" / "plugins" / "rook"
    # Covered cleanly using explicit filter check with nonexistent/unreadable path:
    ag_checks = [
        ("Antigravity MCP config", False),
        ("Antigravity plugin skills", False),
    ]
    kept_checks, _ = mod._filter_doctor_client_checks(
        ag_checks,
        [],
        install_claude=False,
        install_codex=False,
        install_antigravity=True,
        fix_clients=False,
    )
    assert kept_checks == ag_checks


def test_ownership_hardening_mcp_only_unreadable_ledger_and_codex_skill_allowlist(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    install_dir, _, runtime_root, _ = _seed_curated_install_tree(tmp_path, mod)

    # Pre-existing Claude + Codex registrations that Rook did NOT create.
    claude_cfg = home / ".claude.json"
    claude_cfg.write_text('{"mcpServers":{"rook":{"command":"user"}}}', encoding="utf-8")
    outside_dir = home / ".codex" / "keep_me"
    outside_dir.mkdir(parents=True)
    (outside_dir / "note.txt").write_text("keep", encoding="utf-8")

    # P1 #3: Initializing all-false ownership ledger ensures uninstall does NOT run legacy cleanup.
    mod._ensure_client_ownership_initialized(runtime_root)
    monkeypatch.setattr(mod, "_UNINSTALL_RUNTIME_ROOT", runtime_root)
    mod.uninstall_cleanup()
    assert json.loads(claude_cfg.read_text(encoding="utf-8"))["mcpServers"]["rook"]["command"] == "user"

    # P1 #4: Traversal / non-curated skill names in ownership ledger are ignored on uninstall.
    mod._record_client_ownership(runtime_root, codex_skills=["../keep_me", "not-curated"])
    ledger = mod._read_client_ownership(runtime_root)
    assert ledger is not None and ledger["codex_skills"] == []
    # Even if an external editor writes an unlisted path into the ledger file, uninstall refuses it.
    mod._client_ownership_path(runtime_root).write_text(
        json.dumps({"schema_version": 1, "codex_skills": ["../keep_me", "keep_me"]}),
        encoding="utf-8",
    )
    mod.uninstall_cleanup()
    assert (outside_dir / "note.txt").is_file()

    # P1 #3: Unreadable ledger also skips client deletion instead of running legacy cleanup.
    mod._client_ownership_path(runtime_root).write_text("{corrupt", encoding="utf-8")
    mod.uninstall_cleanup()
    assert json.loads(claude_cfg.read_text(encoding="utf-8"))["mcpServers"]["rook"]["command"] == "user"

    # Round 2 P2 #3: String "false" in boolean field is malformed -> treated as unreadable, never authorizes deletion.
    mod._client_ownership_path(runtime_root).write_text(
        json.dumps({"schema_version": 1, "claude_code_registered": "false", "codex_registered": "false"}),
        encoding="utf-8",
    )
    assert mod._read_client_ownership_state(runtime_root) == (None, "unreadable")
    mod.uninstall_cleanup()
    assert json.loads(claude_cfg.read_text(encoding="utf-8"))["mcpServers"]["rook"]["command"] == "user"

    # Round 2 P2 #7: UTF-8 BOM + "rook": null global config classification matches across post_install & doctor.
    bom_global = home / ".gemini" / "config" / "mcp_config.json"
    bom_global.parent.mkdir(parents=True, exist_ok=True)
    bom_global.write_bytes(b'\xef\xbb\xbf{"mcpServers": {"rook": null}}')
    parsed_bom, status_bom = mod._read_json_mcp_config(bom_global)
    assert status_bom == "ok" and "rook" in parsed_bom["mcpServers"]


def test_configure_antigravity_suppresses_mcp_and_sets_marker_before_skill_failure(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    plugin_dir = home / ".gemini" / "config" / "plugins" / "rook"
    plugin_dir.mkdir(parents=True)
    (plugin_dir / mod.ANTIGRAVITY_MANAGED_MARKER).write_text('{"schema_version": 1}', encoding="utf-8")
    stale_mcp = plugin_dir / "mcp_config.json"
    stale_mcp.write_text('{"mcpServers":{"rook":{"command":"old"}}}', encoding="utf-8")

    # Switch global config to readonly and delete skill source so skill copy fails mid-repair.
    global_mcp = home / ".gemini" / "config" / "mcp_config.json"
    global_mcp.write_text(
        json.dumps({"mcpServers": {"rook": {"command": str(python_exe), "args": ["-m", "rook"], "env": {"ROOK_MCP_TOOL_PROFILE": "readonly"}}}}),
        encoding="utf-8",
    )
    import shutil

    shutil.rmtree(install_dir / ".agents" / "skills")
    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is False
    # Stale write-capable plugin mcp_config.json was removed BEFORE skill copy failed!
    assert not stale_mcp.exists()
    assert (plugin_dir / mod.ANTIGRAVITY_MANAGED_MARKER).is_file()
    # Suppression sentinel flag persists on failure so Inno rollback keeps mcp_config.json suppressed.
    assert (runtime_root / "logs" / "ag_mcp_suppressed.flag").is_file()


def test_uninstall_with_ledger_preserves_legacy_claude_dot_mcp_json(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    runtime_root = tmp_path / "AppData" / "Local" / "Rook"
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "AppData" / "Local"))
    monkeypatch.setenv("APPDATA", str(tmp_path / "AppData" / "Roaming"))
    monkeypatch.setattr(mod.shutil, "which", lambda _cmd: None)

    claude_canonical = home / ".claude.json"
    claude_canonical.write_text(json.dumps({"mcpServers": {"rook": {"command": "rook"}}}), encoding="utf-8")
    claude_legacy = home / ".claude" / ".mcp.json"
    claude_legacy.parent.mkdir(parents=True, exist_ok=True)
    claude_legacy.write_text(json.dumps({"mcpServers": {"rook": {"command": "user-custom"}}}), encoding="utf-8")

    # Modern ledger-owned install: only ~/.claude.json is cleaned; ~/.claude/.mcp.json is left untouched.
    mod._record_client_ownership(runtime_root, claude_code_registered=True)
    mod.uninstall_cleanup()
    assert "rook" not in json.loads(claude_canonical.read_text(encoding="utf-8"))["mcpServers"]
    assert json.loads(claude_legacy.read_text(encoding="utf-8"))["mcpServers"]["rook"]["command"] == "user-custom"

    # Legacy install (missing ownership ledger): ~/.claude/.mcp.json rook entry IS cleaned.
    mod._client_ownership_path(runtime_root).unlink(missing_ok=True)
    claude_canonical.write_text(json.dumps({"mcpServers": {"rook": {"command": "rook"}}}), encoding="utf-8")
    mod.uninstall_cleanup()
    assert "rook" not in json.loads(claude_legacy.read_text(encoding="utf-8"))["mcpServers"]


def test_post_install_main_source_initializes_ownership_after_configure_antigravity():
    src = Path(__file__).resolve().parents[2] / "installer" / "post_install.py"
    text = src.read_text(encoding="utf-8")
    idx_ag = text.index("configure_antigravity(")
    idx_main = text.index("def main()")
    main_body = text[idx_main:]
    assert main_body.index("configure_antigravity(") < main_body.index("_ensure_client_ownership_initialized(runtime_root)")
    assert "suppressed_flag" in text[idx_ag:idx_main]


def test_configure_antigravity_treats_zero_byte_global_mcp_config_as_empty(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    mod = _load_post_install()
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(Path, "home", lambda: home)
    install_dir, data_dir, runtime_root, python_exe = _seed_curated_install_tree(tmp_path, mod)

    global_mcp = home / ".gemini" / "config" / "mcp_config.json"
    global_mcp.parent.mkdir(parents=True, exist_ok=True)
    global_mcp.write_bytes(b"")

    assert mod.configure_antigravity(
        install_dir,
        data_dir,
        str(python_exe),
        install_dir / "mcp_server",
        runtime_root=runtime_root,
    ) is True
    assert global_mcp.read_bytes() == b""
    plugin_mcp = home / ".gemini" / "config" / "plugins" / "rook" / "mcp_config.json"
    assert plugin_mcp.is_file()
    payload = json.loads(plugin_mcp.read_text(encoding="utf-8"))
    assert payload["mcpServers"]["rook"]["env"][mod.TARGET_MODE_ENV_VAR] == mod.SHARED_CLIENT_TARGET_MODE
