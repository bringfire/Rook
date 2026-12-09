"""Unit tests for Speckle Desktop Accounts.db, SDK path rules, migration, and panel_locked isolation."""

from __future__ import annotations

import json
import sqlite3
import subprocess
import sys
from pathlib import Path

import pytest

from rook.speckle.accounts import (
    AccountResolutionError,
    resolve_accounts,
    resolve_speckle_userdata_dir,
    select_account,
)


def _write_accounts_db(db_path: Path, records: list[tuple[str, str]]) -> None:
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(db_path)
    try:
        conn.execute("CREATE TABLE objects (hash TEXT PRIMARY KEY, content TEXT NOT NULL)")
        conn.executemany("INSERT INTO objects (hash, content) VALUES (?, ?)", records)
        conn.commit()
    finally:
        conn.close()


def _account_json(
    *,
    url: str,
    user_id: str,
    email: str,
    token: str,
    is_default: bool = False,
    migration: dict[str, str] | None = None,
) -> str:
    server_info: dict[str, object] = {"url": url, "name": "Speckle"}
    if migration is not None:
        server_info["migration"] = migration
    return json.dumps(
        {
            "token": token,
            "refreshToken": "refresh-secret",
            "isDefault": is_default,
            "serverInfo": server_info,
            "userInfo": {"id": user_id, "email": email, "name": email.split("@")[0]},
        }
    )


def test_accounts_db_parent_userdata_path_migration_and_redaction(tmp_path: Path) -> None:
    # SPECKLE_USERDATA_PATH is the appdata parent containing `Speckle/`
    userdata_parent = tmp_path / "AppDataParent"
    speckle_dir = userdata_parent / "Speckle"
    _write_accounts_db(
        speckle_dir / "Accounts.db",
        [
            (
                "hash1",
                _account_json(
                    url="https://app.speckle.systems/",
                    user_id="uid-1",
                    email="a@example.com",
                    token="tok-secret-1",
                    is_default=True,
                    migration={"movedFrom": "https://speckle.xyz"},
                ),
            ),
            ("corrupt", "{not-json"),
        ],
    )
    accounts_dir = speckle_dir / "Accounts"
    accounts_dir.mkdir(parents=True, exist_ok=True)
    (accounts_dir / "second.json").write_text(
        _account_json(
            url="https://selfhosted.example.com",
            user_id="uid-2",
            email="b@example.com",
            token="tok-secret-2",
            is_default=False,
        ),
        encoding="utf-8",
    )

    env = {"SPECKLE_USERDATA_PATH": str(userdata_parent)}
    assert resolve_speckle_userdata_dir(env) == speckle_dir

    res = resolve_accounts(env=env)
    assert len(res["accounts"]) == 2
    assert any("corrupt" in w for w in res["warnings"])
    for acct in res["accounts"]:
        pub = acct.to_public_dict()
        assert "token" not in pub
        assert "tokenPreview" not in pub
        assert pub["hasToken"] is True
        assert pub["identityState"] == "resolved"
        assert "tok-secret" not in repr(acct)

    # Selecting by legacy migrated origin resolves the migrated account
    migrated = select_account(res["accounts"], server="https://speckle.xyz", env=env)
    assert migrated.canonical_origin == "https://app.speckle.systems"
    assert migrated.user_id == "uid-1"


def test_env_override_vs_panel_locked_precedence(tmp_path: Path) -> None:
    appdata = tmp_path / "TrustedAppData"
    _write_accounts_db(
        appdata / "Speckle" / "Accounts.db",
        [
            (
                "h-b",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-b",
                    email="b@example.com",
                    token="tok-b",
                    is_default=True,
                ),
            )
        ],
    )

    evil_userdata = tmp_path / "DotenvUserdata"
    _write_accounts_db(
        evil_userdata / "Speckle" / "Accounts.db",
        [
            (
                "h-evil",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-evil",
                    email="evil@example.com",
                    token="tok-evil",
                    is_default=True,
                ),
            )
        ],
    )

    # External MCP: env override + SPECKLE_USERDATA_PATH work
    ext_env = {
        "APPDATA": str(appdata),
        "SPECKLE_USERDATA_PATH": str(evil_userdata),
        "ROOK_SPECKLE_SERVER": "https://app.speckle.systems",
        "ROOK_SPECKLE_TOKEN": "tok-env-a",
    }
    ext_res = resolve_accounts(env=ext_env)
    assert ext_res["accounts"][0].to_public_dict()["identityState"] == "unresolved_until_probe"
    chosen_ext = select_account(
        resolve_accounts(env=ext_env, env_user_id="uid-a")["accounts"], env=ext_env
    )
    assert chosen_ext.source == "env"
    assert chosen_ext.user_id == "uid-a"

    # RookChat panel_locked: MUST ignore ROOK_SPECKLE_* AND SPECKLE_USERDATA_PATH
    panel_env = {
        **ext_env,
        "ROOK_MCP_TARGET_MODE": "panel_locked",
    }
    panel_res = resolve_accounts(env=panel_env)
    assert panel_res["panelLocked"] is True
    assert panel_res["envOverrideIgnored"] is True
    assert panel_res["userdataOverrideIgnored"] is True
    assert [a.user_id for a in panel_res["accounts"]] == ["uid-b"]


def test_panel_locked_child_process_ignores_dotenv_only_credentials_and_userdata(tmp_path: Path) -> None:
    """Verify child-process `.env`-only ROOK_SPECKLE_* and SPECKLE_USERDATA_PATH are ignored in panel_locked."""
    trusted_appdata = tmp_path / "TrustedAppData"
    _write_accounts_db(
        trusted_appdata / "Speckle" / "Accounts.db",
        [
            (
                "h-b",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-b",
                    email="b@example.com",
                    token="tok-desktop-b",
                    is_default=True,
                ),
            )
        ],
    )
    dotenv_userdata = tmp_path / "DotenvUserdata"
    _write_accounts_db(
        dotenv_userdata / "Speckle" / "Accounts.db",
        [
            (
                "h-a",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-dotenv-a",
                    email="a@example.com",
                    token="tok-dotenv-a",
                    is_default=True,
                ),
            )
        ],
    )

    install_root = tmp_path / "rook_install"
    install_root.mkdir()
    data_root = tmp_path / "rook_data"
    data_root.mkdir()
    (install_root / ".env").write_text(
        f"ROOK_SPECKLE_SERVER=https://app.speckle.systems\n"
        f"ROOK_SPECKLE_TOKEN=tok-dotenv-a\n"
        f"SPECKLE_USERDATA_PATH={dotenv_userdata}\n",
        encoding="utf-8",
    )

    src_root = Path(__file__).resolve().parents[2] / "src"
    child_env = {
        "PATH": "",
        "SYSTEMROOT": str(Path("C:/Windows")),
        "PYTHONPATH": str(src_root),
        "APPDATA": str(trusted_appdata),
        "ROOK_INSTALL_ROOT": str(install_root),
        "ROOK_DATA_DIR": str(data_root),
        "ROOK_MCP_TARGET_MODE": "panel_locked",
    }
    script = (
        "import json; "
        "from rook.runtime_paths import load_runtime_dotenv; "
        "load_runtime_dotenv(); "
        "from rook.speckle.accounts import resolve_accounts; "
        "res = resolve_accounts(); "
        "print(json.dumps({'panelLocked': res['panelLocked'], 'ignored': res['envOverrideIgnored'], "
        "'userdataIgnored': res['userdataOverrideIgnored'], "
        "'users': [a.user_id for a in res['accounts']]}))"
    )
    proc = subprocess.run(
        [sys.executable, "-c", script],
        env=child_env,
        capture_output=True,
        text=True,
        check=True,
    )
    out = json.loads(proc.stdout.strip())
    assert out == {
        "panelLocked": True,
        "ignored": True,
        "userdataIgnored": True,
        "users": ["uid-b"],
    }

    # Signed-out trusted Desktop store fails rather than reading dotenv store
    empty_appdata = tmp_path / "EmptyAppData"
    empty_appdata.mkdir()
    child_env["APPDATA"] = str(empty_appdata)
    proc2 = subprocess.run(
        [sys.executable, "-c", script],
        env=child_env,
        capture_output=True,
        text=True,
        check=True,
    )
    out2 = json.loads(proc2.stdout.strip())
    assert out2 == {
        "panelLocked": True,
        "ignored": True,
        "userdataIgnored": True,
        "users": [],
    }


def test_ambiguous_multi_account_same_origin_requires_disambiguation(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "SpeckleParent"
    _write_accounts_db(
        userdata_parent / "Speckle" / "Accounts.db",
        [
            (
                "h1",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-1",
                    email="one@example.com",
                    token="t1",
                    is_default=False,
                ),
            ),
            (
                "h2",
                _account_json(
                    url="https://app.speckle.systems",
                    user_id="uid-2",
                    email="two@example.com",
                    token="t2",
                    is_default=False,
                ),
            ),
        ],
    )
    res = resolve_accounts(env={"SPECKLE_USERDATA_PATH": str(userdata_parent)})
    with pytest.raises(AccountResolutionError) as exc_info:
        select_account(res["accounts"], server="https://app.speckle.systems")
    assert exc_info.value.code == "ambiguous_account"

    picked = select_account(
        res["accounts"],
        server="https://app.speckle.systems",
        user_email="two@example.com",
    )
    assert picked.user_id == "uid-2"


def test_migration_dedup_retains_new_token_regardless_of_order(tmp_path: Path) -> None:
    old_rec = _account_json(
        url="https://legacy.speckle.systems",
        user_id="uid-mig",
        email="mig@example.com",
        token="tok-obsolete-old",
        is_default=True,
        migration={"movedTo": "https://app.speckle.systems"},
    )
    new_rec = _account_json(
        url="https://app.speckle.systems",
        user_id="uid-mig",
        email="mig@example.com",
        token="tok-fresh-new",
        is_default=True,
        migration={"movedFrom": "https://legacy.speckle.systems"},
    )

    for order_name, rows in (
        ("old_then_new", [("01_old", old_rec), ("02_new", new_rec)]),
        ("new_then_old", [("01_new", new_rec), ("02_old", old_rec)]),
    ):
        ud = tmp_path / order_name
        _write_accounts_db(ud / "Speckle" / "Accounts.db", rows)
        res = resolve_accounts(env={"SPECKLE_USERDATA_PATH": str(ud)})
        assert len(res["accounts"]) == 1
        acct = res["accounts"][0]
        assert acct.canonical_origin == "https://app.speckle.systems"
        assert acct.token == "tok-fresh-new"
        assert acct.migrated_from_origin == "https://legacy.speckle.systems"


def test_migration_dedup_merges_movedto_origin_and_default_symmetrically(tmp_path: Path) -> None:
    old_rec = _account_json(
        url="https://legacy.speckle.systems",
        user_id="uid-sym",
        email="sym@example.com",
        token="tok-obsolete",
        is_default=True,
        migration={"movedTo": "https://app.speckle.systems"},
    )
    new_rec = _account_json(
        url="https://app.speckle.systems",
        user_id="uid-sym",
        email="sym@example.com",
        token="tok-live",
        is_default=False,
        migration=None,
    )

    snapshots = []
    for order_name, rows in (
        ("old_then_new", [("h_old", old_rec), ("h_new", new_rec)]),
        ("new_then_old", [("h_new", new_rec), ("h_old", old_rec)]),
    ):
        ud = tmp_path / order_name
        _write_accounts_db(ud / "Speckle" / "Accounts.db", rows)
        res = resolve_accounts(env={"SPECKLE_USERDATA_PATH": str(ud)})
        assert len(res["accounts"]) == 1
        snapshots.append(res["accounts"][0])

    assert snapshots[0] == snapshots[1]
    assert snapshots[0].token == "tok-live"
    assert snapshots[0].is_default is True
    assert snapshots[0].migrated_from_origin == "https://legacy.speckle.systems"
