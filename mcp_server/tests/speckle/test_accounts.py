"""Unit tests for Speckle Desktop Accounts.db, JSON accounts, and panel_locked isolation."""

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
) -> str:
    return json.dumps(
        {
            "token": token,
            "refreshToken": "refresh-secret",
            "isDefault": is_default,
            "serverInfo": {"url": url, "name": "Speckle"},
            "userInfo": {"id": user_id, "email": email, "name": email.split("@")[0]},
        }
    )


def test_accounts_db_and_json_loading_with_redaction(tmp_path: Path) -> None:
    userdata = tmp_path / "SpeckleData"
    userdata.mkdir()
    _write_accounts_db(
        userdata / "Accounts.db",
        [
            (
                "hash1",
                _account_json(
                    url="https://app.speckle.systems/",
                    user_id="uid-1",
                    email="a@example.com",
                    token="tok-secret-1",
                    is_default=True,
                ),
            ),
            ("corrupt", "{not-json"),
        ],
    )
    accounts_dir = userdata / "Accounts"
    accounts_dir.mkdir()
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

    env = {"SPECKLE_USERDATA_PATH": str(userdata)}
    assert resolve_speckle_userdata_dir(env) == userdata

    res = resolve_accounts(env=env)
    assert len(res["accounts"]) == 2
    assert any("corrupt" in w for w in res["warnings"])
    for acct in res["accounts"]:
        pub = acct.to_public_dict()
        assert "token" not in pub
        assert "tokenPreview" not in pub
        assert pub["hasToken"] is True
        assert "tok-secret" not in repr(acct)


def test_env_override_vs_panel_locked_precedence(tmp_path: Path) -> None:
    userdata = tmp_path / "SpeckleData"
    userdata.mkdir()
    _write_accounts_db(
        userdata / "Accounts.db",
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

    # External MCP: env override wins when both ROOK_SPECKLE_SERVER and TOKEN are set
    ext_env = {
        "SPECKLE_USERDATA_PATH": str(userdata),
        "ROOK_SPECKLE_SERVER": "https://app.speckle.systems",
        "ROOK_SPECKLE_TOKEN": "tok-env-a",
    }
    ext_res = resolve_accounts(env=ext_env, env_user_id="uid-a")
    chosen_ext = select_account(ext_res["accounts"], env=ext_env)
    assert chosen_ext.source == "env"
    assert chosen_ext.user_id == "uid-a"

    # RookChat panel_locked: MUST ignore ROOK_SPECKLE_* env/dotenv overrides
    panel_env = {
        **ext_env,
        "ROOK_MCP_TARGET_MODE": "panel_locked",
    }
    panel_res = resolve_accounts(env=panel_env)
    assert panel_res["panelLocked"] is True
    assert panel_res["envOverrideIgnored"] is True
    assert len(panel_res["accounts"]) == 1
    assert panel_res["accounts"][0].user_id == "uid-b"
    assert panel_res["accounts"][0].source != "env"


def test_panel_locked_child_process_ignores_dotenv_and_ambient_env(tmp_path: Path) -> None:
    """Verify real child-process `.env` + ambient env isolation under ROOK_MCP_TARGET_MODE=panel_locked."""
    userdata = tmp_path / "SpeckleData"
    userdata.mkdir()
    _write_accounts_db(
        userdata / "Accounts.db",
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
    data_root = tmp_path / "rook_data"
    data_root.mkdir()
    (data_root / ".env").write_text(
        "ROOK_SPECKLE_SERVER=https://app.speckle.systems\nROOK_SPECKLE_TOKEN=tok-dotenv-a\n",
        encoding="utf-8",
    )

    src_root = Path(__file__).resolve().parents[2] / "src"
    child_env = {
        "PATH": "",
        "SYSTEMROOT": str(Path("C:/Windows")),
        "PYTHONPATH": str(src_root),
        "ROOK_DATA_DIR": str(data_root),
        "ROOK_MCP_TARGET_MODE": "panel_locked",
        "ROOK_SPECKLE_SERVER": "https://app.speckle.systems",
        "ROOK_SPECKLE_TOKEN": "tok-ambient-a",
        "SPECKLE_USERDATA_PATH": str(userdata),
    }
    script = (
        "import json; "
        "from rook.runtime_paths import load_runtime_dotenv; "
        "load_runtime_dotenv(); "
        "from rook.speckle.accounts import resolve_accounts; "
        "res = resolve_accounts(); "
        "print(json.dumps({'panelLocked': res['panelLocked'], 'ignored': res['envOverrideIgnored'], "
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
    assert out == {"panelLocked": True, "ignored": True, "users": ["uid-b"]}

    # Also verify signed-out local store fails rather than falling back to Account A
    empty_userdata = tmp_path / "EmptySpeckle"
    empty_userdata.mkdir()
    child_env["SPECKLE_USERDATA_PATH"] = str(empty_userdata)
    proc2 = subprocess.run(
        [sys.executable, "-c", script],
        env=child_env,
        capture_output=True,
        text=True,
        check=True,
    )
    out2 = json.loads(proc2.stdout.strip())
    assert out2 == {"panelLocked": True, "ignored": True, "users": []}


def test_ambiguous_multi_account_same_origin_requires_disambiguation(tmp_path: Path) -> None:
    userdata = tmp_path / "SpeckleData"
    userdata.mkdir()
    _write_accounts_db(
        userdata / "Accounts.db",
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
    res = resolve_accounts(env={"SPECKLE_USERDATA_PATH": str(userdata)})
    with pytest.raises(AccountResolutionError) as exc_info:
        select_account(res["accounts"], server="https://app.speckle.systems")
    assert exc_info.value.code == "ambiguous_account"

    picked = select_account(
        res["accounts"],
        server="https://app.speckle.systems",
        user_email="two@example.com",
    )
    assert picked.user_id == "uid-2"
