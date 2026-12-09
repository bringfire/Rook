"""Speckle account discovery, `panel_locked` enforcement, and Desktop store reader."""

from __future__ import annotations

import json
import os
import sqlite3
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import quote

from .principals import OriginError, compute_principal_key, normalize_origin

SUPPORTED_ACCOUNT_SCHEMAS = ("speckle-desktop-sqlite-v1", "speckle-json-v1")


class AccountResolutionError(RuntimeError):
    """Raised when no valid Speckle account can be resolved or selection is ambiguous."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


@dataclass(frozen=True, slots=True)
class SpeckleAccount:
    """Resolved Speckle account with private bearer token excluded from repr/serialization."""

    canonical_origin: str
    user_id: str
    email: str
    name: str
    is_default: bool
    source: str
    token: str = field(repr=False)
    principal_key: str
    migrated_from_origin: str | None = None
    is_migrated_source: bool = False

    def to_public_dict(self) -> dict[str, Any]:
        """Serialize non-secret account metadata (never emits token or tokenPreview)."""
        out: dict[str, Any] = {
            "canonicalOrigin": self.canonical_origin,
            "userId": self.user_id,
            "email": self.email,
            "name": self.name,
            "isDefault": self.is_default,
            "source": self.source,
            "principalKey": self.principal_key,
            "identityState": "resolved" if self.user_id else "unresolved_until_probe",
            "hasToken": bool(self.token),
        }
        if self.migrated_from_origin:
            out["migratedFromOrigin"] = self.migrated_from_origin
        return out


def is_panel_locked(env: Mapping[str, str] | None = None) -> bool:
    """Return True when running inside RookChat's service-owned panel_locked MCP mode."""
    env_map = env if env is not None else os.environ
    return env_map.get("ROOK_MCP_TARGET_MODE", "").strip().lower() == "panel_locked"


def resolve_speckle_userdata_dir(env: Mapping[str, str] | None = None) -> Path:
    """Locate Speckle's local user-data directory.

    Matches `speckle_path_provider.py` (`SPECKLE_USERDATA_PATH/Speckle`) when not
    in `panel_locked` mode (with direct-dir fallback only if `Accounts.db` or `Accounts/`
    sits directly inside `SPECKLE_USERDATA_PATH` and `Speckle/` does not exist).
    Under `panel_locked`, `SPECKLE_USERDATA_PATH` from `.env`/env is ignored.
    """
    env_map = env if env is not None else os.environ
    if not is_panel_locked(env_map):
        override = env_map.get("SPECKLE_USERDATA_PATH", "").strip()
        if override:
            base = Path(override).expanduser()
            speckle_child = base / "Speckle"
            if speckle_child.exists():
                return speckle_child
            if (base / "Accounts.db").exists() or (base / "Accounts").is_dir():
                return base
            return speckle_child

    appdata = env_map.get("APPDATA", "").strip()
    if appdata:
        return Path(appdata) / "Speckle"
    return Path.home() / ".config" / "Speckle"


def _parse_account_record(
    raw_json: str | Mapping[str, Any],
    *,
    source: str,
    env: Mapping[str, str] | None = None,
) -> tuple[SpeckleAccount | None, str | None]:
    try:
        record = json.loads(raw_json) if isinstance(raw_json, str) else dict(raw_json)
    except (TypeError, ValueError) as exc:
        return None, f"{source}: malformed JSON account record ({exc})"

    if not isinstance(record, Mapping):
        return None, f"{source}: account record is not a JSON object"

    server_info = record.get("serverInfo")
    user_info = record.get("userInfo")
    token = record.get("token")
    if not isinstance(server_info, Mapping) or not isinstance(user_info, Mapping):
        return None, f"{source}: missing serverInfo or userInfo"
    raw_url = server_info.get("url")
    user_id = user_info.get("id")
    if not isinstance(raw_url, str) or not isinstance(user_id, str) or not user_id.strip():
        return None, f"{source}: missing serverInfo.url or userInfo.id"
    if not isinstance(token, str) or not token.strip():
        return None, f"{source}: missing bearer token"

    try:
        origin = normalize_origin(raw_url, env=env)
    except OriginError as exc:
        return None, f"{source}: invalid server URL ({exc})"

    migrated_from_origin: str | None = None
    is_migrated_source: bool = False
    migration = server_info.get("migration")
    if isinstance(migration, Mapping):
        moved_from = migration.get("movedFrom")
        if isinstance(moved_from, str) and moved_from.strip():
            try:
                migrated_from_origin = normalize_origin(moved_from, env=env)
            except OriginError:
                migrated_from_origin = None
        moved_to = migration.get("movedTo")
        if isinstance(moved_to, str) and moved_to.strip():
            try:
                migrated_from_origin = migrated_from_origin or origin
                origin = normalize_origin(moved_to, env=env)
                is_migrated_source = True
            except OriginError:
                pass

    uid = user_id.strip()
    email = str(user_info.get("email") or "").strip()
    name = str(user_info.get("name") or "").strip()
    is_default = bool(record.get("isDefault", False))
    return (
        SpeckleAccount(
            canonical_origin=origin,
            user_id=uid,
            email=email,
            name=name,
            is_default=is_default,
            source=source,
            token=token.strip(),
            principal_key=compute_principal_key(origin, uid),
            migrated_from_origin=migrated_from_origin,
            is_migrated_source=is_migrated_source,
        ),
        None,
    )


def _sqlite_ro_uri(db_path: Path) -> str:
    resolved = db_path.resolve(strict=True)
    posix = resolved.as_posix()
    if posix.startswith("/"):
        return f"file:{quote(posix)}?mode=ro"
    return f"file:/{quote(posix)}?mode=ro"


def _merge_desktop_account(
    accounts_by_key: dict[tuple[str, str], SpeckleAccount],
    acct: SpeckleAccount,
    warnings: list[str],
) -> None:
    key = (acct.canonical_origin, acct.user_id)
    existing = accounts_by_key.get(key)
    if existing is None:
        accounts_by_key[key] = acct
        return
    if existing.is_migrated_source != acct.is_migrated_source:
        # Prefer live credentials while merging migration origin & default flag symmetrically.
        live, obsolete = (
            (acct, existing) if existing.is_migrated_source else (existing, acct)
        )
        merged_from = live.migrated_from_origin or obsolete.migrated_from_origin
        merged_default = live.is_default or obsolete.is_default
        if (
            merged_from != live.migrated_from_origin
            or merged_default != live.is_default
        ):
            live = SpeckleAccount(
                canonical_origin=live.canonical_origin,
                user_id=live.user_id,
                email=live.email,
                name=live.name,
                is_default=merged_default,
                source=live.source,
                token=live.token,
                principal_key=live.principal_key,
                migrated_from_origin=merged_from,
                is_migrated_source=False,
            )
        accounts_by_key[key] = live
        return
    warnings.append(f"duplicate_account:{acct.canonical_origin}:{acct.user_id}")


def load_desktop_accounts(
    userdata_dir: Path | None = None,
    *,
    env: Mapping[str, str] | None = None,
) -> tuple[list[SpeckleAccount], list[str]]:
    """Load Speckle Desktop / connector accounts from Accounts.db and JSON account files."""
    base_dir = userdata_dir if userdata_dir is not None else resolve_speckle_userdata_dir(env)
    accounts_by_key: dict[tuple[str, str], SpeckleAccount] = {}
    warnings: list[str] = []

    db_path = base_dir / "Accounts.db"
    if db_path.exists():
        conn: sqlite3.Connection | None = None
        try:
            conn = sqlite3.connect(_sqlite_ro_uri(db_path), uri=True, timeout=2.0)
            conn.execute("PRAGMA busy_timeout = 2000")
            cursor = conn.execute("SELECT hash, content FROM objects")
            for row_hash, content in cursor.fetchall():
                acct, warn = _parse_account_record(
                    content, source=f"accounts_db:{row_hash}", env=env
                )
                if warn:
                    warnings.append(warn)
                    continue
                if acct is not None:
                    _merge_desktop_account(accounts_by_key, acct, warnings)
        except sqlite3.Error as exc:
            warnings.append(f"accounts_db_error:{exc}")
        finally:
            if conn is not None:
                conn.close()

    json_candidates: list[Path] = []
    accounts_subdir = base_dir / "Accounts"
    if accounts_subdir.is_dir():
        json_candidates.extend(sorted(accounts_subdir.glob("*.json")))
    if base_dir.is_dir():
        json_candidates.extend(
            sorted(p for p in base_dir.glob("*.json") if p.name.lower() != "settings.json")
        )

    for json_path in json_candidates:
        try:
            raw_text = json_path.read_text(encoding="utf-8")
        except OSError as exc:
            warnings.append(f"json_read_error:{json_path.name}:{exc}")
            continue
        acct, warn = _parse_account_record(raw_text, source=f"json:{json_path.name}", env=env)
        if warn:
            warnings.append(warn)
            continue
        if acct is not None:
            _merge_desktop_account(accounts_by_key, acct, warnings)

    return list(accounts_by_key.values()), warnings


def resolve_accounts(
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    env_user_id: str | None = None,
    env_user_email: str = "",
    env_user_name: str = "",
) -> dict[str, Any]:
    """Resolve available Speckle accounts enforcing panel_locked credential & path policy."""
    env_map = env if env is not None else os.environ
    panel_locked = is_panel_locked(env_map)
    desktop_accounts, warnings = load_desktop_accounts(userdata_dir, env=env_map)

    accounts: list[SpeckleAccount] = []
    env_override_ignored = False
    userdata_override_ignored = bool(
        panel_locked and env_map.get("SPECKLE_USERDATA_PATH", "").strip()
    )
    raw_env_server = env_map.get("ROOK_SPECKLE_SERVER", "").strip()
    raw_env_token = env_map.get("ROOK_SPECKLE_TOKEN", "").strip()

    if raw_env_server or raw_env_token:
        if panel_locked:
            env_override_ignored = True
        elif raw_env_server and raw_env_token:
            origin = normalize_origin(raw_env_server, env=env_map)
            uid = (env_user_id or "").strip()
            pkey = compute_principal_key(origin, uid) if uid else ""
            accounts.append(
                SpeckleAccount(
                    canonical_origin=origin,
                    user_id=uid,
                    email=env_user_email,
                    name=env_user_name,
                    is_default=True,
                    source="env",
                    token=raw_env_token,
                    principal_key=pkey,
                )
            )
        else:
            warnings.append("partial_env_override_ignored:both_server_and_token_required")

    accounts.extend(desktop_accounts)
    return {
        "accounts": accounts,
        "warnings": warnings,
        "panelLocked": panel_locked,
        "envOverrideIgnored": env_override_ignored,
        "userdataOverrideIgnored": userdata_override_ignored,
        "supportedSchemas": list(SUPPORTED_ACCOUNT_SCHEMAS),
    }


def select_account(
    accounts: list[SpeckleAccount],
    *,
    server: str | None = None,
    account_id: str | None = None,
    user_email: str | None = None,
    env: Mapping[str, str] | None = None,
) -> SpeckleAccount:
    """Select one unambiguous Speckle account from resolved accounts."""
    if not accounts:
        raise AccountResolutionError(
            "no_speckle_account",
            "No Speckle account found. Sign in via Speckle Desktop or set ROOK_SPECKLE_SERVER and ROOK_SPECKLE_TOKEN.",
        )

    candidates = list(accounts)
    if server:
        target_origin = normalize_origin(server, env=env)
        candidates = [
            a
            for a in candidates
            if a.canonical_origin == target_origin or a.migrated_from_origin == target_origin
        ]
        if not candidates:
            raise AccountResolutionError(
                "account_not_found",
                f"No Speckle account configured for origin {target_origin}",
            )

    if account_id:
        candidates = [a for a in candidates if a.user_id == account_id.strip()]
        if not candidates:
            raise AccountResolutionError(
                "account_not_found",
                f"No Speckle account matching userId {account_id!r}",
            )

    if user_email:
        target_email = user_email.strip().lower()
        candidates = [a for a in candidates if a.email.lower() == target_email]
        if not candidates:
            raise AccountResolutionError(
                "account_not_found",
                f"No Speckle account matching email {user_email!r}",
            )

    if len(candidates) == 1:
        return candidates[0]

    env_matches = [a for a in candidates if a.source == "env"]
    if len(env_matches) == 1:
        return env_matches[0]

    defaults = [a for a in candidates if a.is_default]
    if len(defaults) == 1:
        return defaults[0]

    origins = {a.canonical_origin for a in candidates}
    if len(origins) > 1 and not server:
        raise AccountResolutionError(
            "ambiguous_account",
            "Multiple Speckle servers configured and no unique default; specify `server`, `account_id`, or `user_email`.",
        )
    raise AccountResolutionError(
        "ambiguous_account",
        "Multiple Speckle accounts share this origin with no unique default; specify `account_id` or `user_email`.",
    )
