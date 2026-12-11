"""Canonical server origin binding, principal isolation, and revocation tombstones."""

from __future__ import annotations

import hashlib
import os
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import urlsplit

from .paths import (
    SpecklePathError,
    _lstat_exists,
    assert_contained_path,
    assert_contained_regular_file,
    atomic_write_json,
    ensure_contained_dir,
    get_speckle_data_root,
    opaque_key,
    read_json_file,
)

_LOOPBACK_HOSTS = frozenset({"localhost", "127.0.0.1", "::1"})


class OriginError(ValueError):
    """Raised when a Speckle server URL violates canonical origin or TLS rules."""


def normalize_origin(
    server_url: str,
    *,
    allow_insecure_http: bool | None = None,
    env: Mapping[str, str] | None = None,
) -> str:
    """Normalize a Speckle server URL to `scheme://host[:port]` and enforce HTTPS rules."""
    if not isinstance(server_url, str) or not server_url.strip():
        raise OriginError("Server URL must be a non-empty string")
    raw = server_url.strip()
    if "://" not in raw:
        raw = f"https://{raw}"
    parts = urlsplit(raw)
    scheme = parts.scheme.lower()
    if scheme not in {"https", "http"}:
        raise OriginError(f"Unsupported URL scheme {scheme!r}; expected https or http")
    if parts.username is not None or parts.password is not None:
        raise OriginError("Server URL must not contain embedded credentials")
    hostname = (parts.hostname or "").lower()
    if not hostname:
        raise OriginError(f"Server URL has no hostname: {server_url!r}")
    if parts.path not in {"", "/"} or parts.query or parts.fragment:
        # Canonical origin strips trailing slash; reject non-root path/query confusion.
        if parts.path not in {"", "/"} or parts.query or parts.fragment:
            raise OriginError(f"Server URL must be an origin without path/query: {server_url!r}")

    port = parts.port
    if scheme == "http":
        if allow_insecure_http is None:
            env_map = env if env is not None else os.environ
            panel_locked = env_map.get("ROOK_MCP_TARGET_MODE", "").strip().lower() == "panel_locked"
            allow_insecure_http = (
                False
                if panel_locked
                else env_map.get("ROOK_SPECKLE_ALLOW_INSECURE_HTTP", "").strip() == "1"
            )
        if not allow_insecure_http or hostname not in _LOOPBACK_HOSTS:
            raise OriginError(
                "Plain HTTP requires ROOK_SPECKLE_ALLOW_INSECURE_HTTP=1 and a loopback host"
            )

    host_fmt = f"[{hostname}]" if ":" in hostname else hostname
    if port is None or (scheme == "https" and port == 443) or (scheme == "http" and port == 80):
        return f"{scheme}://{host_fmt}"
    return f"{scheme}://{host_fmt}:{port}"


def compute_principal_key(canonical_origin: str, user_id: str) -> str:
    """Return a compact 128-bit principal isolation key for `(canonical_origin, user_id)`."""
    if not canonical_origin or not user_id or not user_id.strip():
        raise ValueError("canonical_origin and user_id must be non-empty")
    payload = f"{canonical_origin}\0{user_id.strip()}".encode("utf-8")
    return hashlib.sha256(payload).hexdigest()[:32]


@dataclass(frozen=True, slots=True)
class PrincipalStorage:
    """Principal-isolated filesystem layout under Rook's Speckle data root."""

    speckle_root: Path
    principal_key: str
    canonical_origin: str
    user_id: str

    @classmethod
    def for_principal(
        cls,
        *,
        canonical_origin: str,
        user_id: str,
        data_root: Path | None = None,
    ) -> PrincipalStorage:
        speckle_root = get_speckle_data_root(data_root)
        pkey = compute_principal_key(canonical_origin, user_id)
        return cls(
            speckle_root=speckle_root,
            principal_key=pkey,
            canonical_origin=canonical_origin,
            user_id=user_id,
        )

    @property
    def root(self) -> Path:
        return self.speckle_root / "principals" / self.principal_key

    @property
    def cache_dir(self) -> Path:
        return self.root / "cache"

    @property
    def lineage_dir(self) -> Path:
        return self.root / "lineage"

    @property
    def ops_dir(self) -> Path:
        return self.root / "ops"

    @property
    def revoked_dir(self) -> Path:
        return self.root / "revoked"

    @property
    def staging_dir(self) -> Path:
        return self.root / "staging"

    @property
    def staging_provisioning_dir(self) -> Path:
        return self.staging_dir / "provisioning"

    @property
    def tmp_dir(self) -> Path:
        return self.root / "tmp"

    def ensure_dirs(self) -> None:
        self.speckle_root.mkdir(parents=True, exist_ok=True)
        for sub in (
            self.cache_dir,
            self.lineage_dir,
            self.ops_dir,
            self.revoked_dir,
            self.staging_dir,
            self.staging_provisioning_dir,
            self.tmp_dir,
        ):
            ensure_contained_dir(sub, self.speckle_root)

    def bundle_cache_dir(self, project_id: str, model_id: str, version_id: str) -> Path:
        return self.cache_dir / opaque_key(f"{project_id}\0{model_id}\0{version_id}")

    def lineage_sidecar_path(self, project_id: str, model_id: str, operation_id: str) -> Path:
        return (
            self.lineage_dir
            / opaque_key(f"{project_id}\0{model_id}")
            / f"{opaque_key(operation_id)}.json"
        )

    def op_ledger_path(self, operation_id: str) -> Path:
        return self.ops_dir / f"{opaque_key(operation_id)}.json"

    def staging_registry_path(self) -> Path:
        return self.staging_dir / "registry.json"

    def provisioning_intent_path(self, prov_op_id: str) -> Path:
        return self.staging_provisioning_dir / f"{opaque_key(prov_op_id)}.json"


def _revocation_file(storage: PrincipalStorage, project_id: str | None) -> Path:
    scope = f"project:{project_id}" if project_id else "__principal__"
    return storage.revoked_dir / f"{opaque_key(scope)}.json"


def record_revocation(
    storage: PrincipalStorage,
    *,
    project_id: str | None,
    reason: str,
    status_code: int,
) -> Path:
    """Persist a cross-process revocation tombstone for the principal or project."""
    storage.ensure_dirs()
    path = _revocation_file(storage, project_id)
    payload = {
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "userId": storage.user_id,
        "projectId": project_id,
        "statusCode": status_code,
        "reason": reason,
        "revokedAtUtc": datetime.now(timezone.utc).isoformat(),
    }
    atomic_write_json(path, payload, storage.speckle_root)
    return path


def get_revocation(
    storage: PrincipalStorage,
    *,
    project_id: str | None = None,
) -> dict[str, Any] | None:
    """Return an active revocation tombstone for the principal or specific project, if any."""
    candidates = [_revocation_file(storage, None)]
    if project_id:
        candidates.append(_revocation_file(storage, project_id))
    for path in candidates:
        try:
            canon = assert_contained_path(path, storage.speckle_root)
            if _lstat_exists(path):
                return read_json_file(canon, storage.speckle_root)
        except (SpecklePathError, OSError, ValueError):
            # Fail closed on unreadable/tampered/symlinked tombstone
            return {
                "principalKey": storage.principal_key,
                "projectId": project_id,
                "reason": "unreadable_revocation_tombstone",
            }
    return None


def clear_revocation(storage: PrincipalStorage, *, project_id: str | None = None) -> bool:
    """Remove a revocation tombstone after validating containment inside storage.speckle_root."""
    path = _revocation_file(storage, project_id)
    assert_contained_path(path, storage.speckle_root)
    if _lstat_exists(path):
        canon = assert_contained_regular_file(path, storage.speckle_root)
        canon.unlink()
        return True
    return False
