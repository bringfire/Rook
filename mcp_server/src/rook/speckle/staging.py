"""Operator staging model registry and collision-safe provisioning for Rook Speckle."""

from __future__ import annotations

import re
import secrets
from datetime import datetime, timezone
from typing import Any, Mapping

from .client import SpeckleClient, SpeckleClientError
from .paths import (
    ExclusiveFileLock,
    LockContentionError,
    SpecklePathError,
    assert_contained_regular_file,
    atomic_write_json,
    read_json_file,
    validate_operation_id,
)
from .principals import PrincipalStorage, get_revocation

STAGING_REGISTRY_SCHEMA_VERSION = "rook-speckle-staging-v1"
_SEGMENT_RE = re.compile(r"^[A-Za-z0-9](?:[A-Za-z0-9._-]{0,62}[A-Za-z0-9])?$")
_MARKER_PREFIX = "rook-prov:"


def _exact_prov_marker_present(description: Any, marker: str) -> bool:
    if not isinstance(description, str) or not description or not marker:
        return False
    pattern = re.compile(rf"(?:^|\s)rook-prov:{re.escape(marker)}(?:$|\s)")
    return pattern.search(description) is not None


def _validate_staging_segments(
    raw: str,
    *,
    require_trailing_slash: bool,
    require_nonempty_suffix: bool,
) -> str:
    if not isinstance(raw, str) or not raw:
        raise SpecklePathError("Staging model name/prefix must be a non-empty string")
    if raw.strip() != raw:
        raise SpecklePathError("Staging model name/prefix cannot have leading or trailing whitespace")
    if len(raw) > 256:
        raise SpecklePathError("Staging model name/prefix exceeds 256 characters")
    if any(ch in raw for ch in ("\\", "?", "#")) or any(ord(ch) < 32 for ch in raw):
        raise SpecklePathError("Staging model name/prefix contains invalid characters")

    if require_trailing_slash:
        normalized = raw if raw.endswith("/") else f"{raw}/"
        trimmed = normalized[:-1]
    else:
        if raw.endswith("/"):
            raise SpecklePathError("Staging model name must not end with '/'")
        normalized = raw
        trimmed = raw

    parts = trimmed.split("/")
    if not parts or parts[0] != "rook":
        raise SpecklePathError("Staging model name/prefix must start with 'rook/'")
    suffix = parts[1:]
    if require_nonempty_suffix and not suffix:
        raise SpecklePathError("Staging model name must include at least one segment after 'rook/'")
    for seg in suffix:
        if not seg or seg in {".", ".."} or not _SEGMENT_RE.fullmatch(seg):
            raise SpecklePathError(f"Invalid staging model path segment: {seg!r}")
    return normalized


def validate_staging_model_name(name: str) -> str:
    """Validate an immutable `rook/...` staging model name (no trailing slash)."""
    return _validate_staging_segments(
        name, require_trailing_slash=False, require_nonempty_suffix=True
    )


def validate_authorized_prefix(prefix: str) -> str:
    """Validate and normalize an operator-authorized staging prefix (trailing `/`)."""
    return _validate_staging_segments(
        prefix, require_trailing_slash=True, require_nonempty_suffix=False
    )


def _registry_lock(storage: PrincipalStorage) -> ExclusiveFileLock:
    storage.ensure_dirs()
    try:
        return ExclusiveFileLock.acquire(
            storage.staging_dir / "registry.lock",
            storage.speckle_root,
            metadata=f"staging={storage.principal_key}",
            timeout_seconds=2.0,
        )
    except LockContentionError as exc:
        raise SpeckleClientError(
            "staging_lock_held",
            "Another Speckle staging registry operation is in progress",
            retryable=True,
        ) from exc


def _empty_registry(storage: PrincipalStorage) -> dict[str, Any]:
    return {
        "schemaVersion": STAGING_REGISTRY_SCHEMA_VERSION,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "authorizedProjects": [],
        "models": [],
    }


def _read_registry_unlocked(storage: PrincipalStorage) -> dict[str, Any]:
    reg_path = storage.staging_registry_path()
    if not reg_path.is_file():
        return _empty_registry(storage)
    data = read_json_file(reg_path, storage.speckle_root)
    if data.get("principalKey") not in (None, storage.principal_key):
        raise SpeckleClientError("unauthorized", "Staging registry belongs to another principal", status_code=403)
    out = _empty_registry(storage)
    out["authorizedProjects"] = [
        dict(item) for item in (data.get("authorizedProjects") or []) if isinstance(item, Mapping)
    ]
    out["models"] = [
        dict(item) for item in (data.get("models") or []) if isinstance(item, Mapping)
    ]
    return out


def _write_registry_locked(storage: PrincipalStorage, reg: Mapping[str, Any]) -> None:
    payload = {
        "schemaVersion": STAGING_REGISTRY_SCHEMA_VERSION,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "authorizedProjects": list(reg.get("authorizedProjects") or []),
        "models": list(reg.get("models") or []),
    }
    atomic_write_json(storage.staging_registry_path(), payload, storage.speckle_root)


def list_staging_registry(
    storage: PrincipalStorage,
    *,
    project_id: str | None = None,
) -> dict[str, Any]:
    """Read staging registry without mutating or creating directories on empty installs."""
    if get_revocation(storage, project_id=None) is not None:
        raise SpeckleClientError(
            "unauthorized",
            "Active Speckle principal has a local revocation tombstone",
            status_code=403,
        )
    if project_id and get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )

    reg_path = storage.staging_registry_path()
    if not storage.speckle_root.exists() or not reg_path.is_file():
        return _empty_registry(storage)

    assert_contained_regular_file(reg_path, storage.speckle_root)
    reg = _read_registry_unlocked(storage)
    models = [
        m for m in reg["models"]
        if (project_id is None or m.get("projectId") == project_id)
        and get_revocation(storage, project_id=str(m.get("projectId") or "")) is None
    ]
    auth_projects = [
        p for p in reg["authorizedProjects"]
        if (project_id is None or p.get("projectId") == project_id)
        and get_revocation(storage, project_id=str(p.get("projectId") or "")) is None
    ]
    return {
        "schemaVersion": STAGING_REGISTRY_SCHEMA_VERSION,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "authorizedProjects": auth_projects,
        "models": models,
    }


def require_registered_staging_model(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    check_revocation: bool = True,
) -> dict[str, Any]:
    """Return the registered staging model entry or fail closed."""
    if check_revocation and get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )
    reg_path = storage.staging_registry_path()
    if not reg_path.is_file():
        raise SpeckleClientError(
            "staging_model_not_registered",
            f"Model {model_id!r} in project {project_id!r} is not registered as a Rook staging model. "
            "Run `rook-mcp speckle staging register` or `rook-mcp speckle staging create` first.",
            status_code=403,
        )
    reg = _read_registry_unlocked(storage)
    for entry in reg["models"]:
        if entry.get("projectId") == project_id and entry.get("modelId") == model_id:
            try:
                validate_staging_model_name(str(entry.get("name") or ""))
            except SpecklePathError as exc:
                raise SpeckleClientError(
                    "staging_model_not_registered",
                    f"Registered staging entry {model_id!r} has invalid name: {exc}",
                    status_code=403,
                ) from exc
            return dict(entry)
    raise SpeckleClientError(
        "staging_model_not_registered",
        f"Model {model_id!r} in project {project_id!r} is not registered as a Rook staging model. "
        "Run `rook-mcp speckle staging register` or `rook-mcp speckle staging create` first.",
        status_code=403,
    )


def _assert_3dm_supported_and_perm(
    proj_info: Mapping[str, Any],
    *,
    perm_field: str,
) -> None:
    perms = proj_info.get("permissions") or {}
    perm = perms.get(perm_field) or {}
    if perm.get("authorized") is not True:
        code = str(perm.get("code") or "FORBIDDEN")
        msg = str(perm.get("message") or f"Permission {perm_field} denied ({code})")
        raise SpeckleClientError(
            "unauthorized",
            f"Speckle denied {perm_field}: {msg} ({code})",
            status_code=403,
        )
    accepted = proj_info.get("acceptedIngestionFileTypes")
    if isinstance(accepted, list):
        norm = {str(t).strip().lower() for t in accepted}
        if "3dm" not in norm:
            raise SpeckleClientError(
                "unsupported_format",
                "Target Speckle project does not accept '.3dm' file ingestion",
                status_code=400,
            )


async def register_staging_model(
    storage: PrincipalStorage,
    client: SpeckleClient,
    *,
    project_id: str,
    model_id: str,
) -> dict[str, Any]:
    """Verify remote `rook/...` model eligibility and record it in staging registry."""
    await client.get_active_user()
    proj_info = await client.get_project_publish_info(project_id=project_id)
    _assert_3dm_supported_and_perm(proj_info, perm_field="canPublish")
    model = await client.get_model(project_id=project_id, model_id=model_id)
    model_name = validate_staging_model_name(str(model.get("name") or ""))

    now = datetime.now(timezone.utc).isoformat()
    with _registry_lock(storage):
        reg = _read_registry_unlocked(storage)
        updated_models = [
            m for m in reg["models"]
            if not (m.get("projectId") == project_id and m.get("modelId") == model_id)
        ]
        entry = {
            "projectId": project_id,
            "modelId": str(model["id"]),
            "name": model_name,
            "registeredAtUtc": now,
            "provisioningOpId": None,
        }
        updated_models.append(entry)
        reg["models"] = updated_models
        _write_registry_locked(storage, reg)
    return {
        "registered": True,
        "entry": entry,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
    }


def unregister_staging_model(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
) -> dict[str, Any]:
    """Idempotently remove a local staging registration."""
    if not storage.staging_registry_path().is_file():
        return {"removed": False, "projectId": project_id, "modelId": model_id}
    with _registry_lock(storage):
        reg = _read_registry_unlocked(storage)
        before = len(reg["models"])
        reg["models"] = [
            m for m in reg["models"]
            if not (m.get("projectId") == project_id and m.get("modelId") == model_id)
        ]
        removed = len(reg["models"]) < before
        if removed:
            _write_registry_locked(storage, reg)
    return {"removed": removed, "projectId": project_id, "modelId": model_id}


async def authorize_staging_project(
    storage: PrincipalStorage,
    client: SpeckleClient,
    *,
    project_id: str,
    prefix: str = "rook/",
) -> dict[str, Any]:
    """Record operator opt-in for provisioning `rook/...` staging models in a project."""
    await client.get_active_user()
    norm_prefix = validate_authorized_prefix(prefix)
    proj_info = await client.get_project_publish_info(project_id=project_id)
    _assert_3dm_supported_and_perm(proj_info, perm_field="canCreateModel")

    now = datetime.now(timezone.utc).isoformat()
    with _registry_lock(storage):
        reg = _read_registry_unlocked(storage)
        filtered = [
            p for p in reg["authorizedProjects"]
            if not (p.get("projectId") == project_id and p.get("allowedPrefix") == norm_prefix)
        ]
        entry = {
            "projectId": project_id,
            "allowedPrefix": norm_prefix,
            "authorizedAtUtc": now,
        }
        filtered.append(entry)
        reg["authorizedProjects"] = filtered
        _write_registry_locked(storage, reg)
    return {"authorized": True, "entry": entry, "principalKey": storage.principal_key}


def _prefix_covers_name(authorized_projects: list[dict[str, Any]], *, project_id: str, name: str) -> bool:
    for item in authorized_projects:
        if item.get("projectId") != project_id:
            continue
        pref = str(item.get("allowedPrefix") or "")
        if pref and name.startswith(pref):
            return True
    return False


def _verify_provisioned_model(
    model_obj: Mapping[str, Any],
    proj_info: Mapping[str, Any],
    *,
    expected_name: str,
    prov_marker: str,
) -> str:
    _assert_3dm_supported_and_perm(proj_info, perm_field="canPublish")
    actual_name = str(model_obj.get("name") or "")
    if actual_name != expected_name:
        raise SpeckleClientError(
            "model_name_collision",
            f"Provisioned model name {actual_name!r} does not match requested {expected_name!r}",
            status_code=409,
        )
    if not _exact_prov_marker_present(model_obj.get("description"), prov_marker):
        raise SpeckleClientError(
            "model_name_collision",
            f"Existing remote model {expected_name!r} does not carry provisioning marker for this operation; "
            "refusing silent adoption. Use a distinct name or run `staging register` with its modelId.",
            status_code=409,
        )
    return str(model_obj["id"])


async def create_staging_model(
    storage: PrincipalStorage,
    client: SpeckleClient,
    *,
    project_id: str,
    name: str,
    operation_id: str,
    description: str = "",
) -> dict[str, Any]:
    """Collision-safe staging model provisioning with pre-persisted provMarker intent."""
    valid_op = validate_operation_id(operation_id)
    valid_name = validate_staging_model_name(name)

    await client.get_active_user()
    proj_info = await client.get_project_publish_info(project_id=project_id)
    _assert_3dm_supported_and_perm(proj_info, perm_field="canCreateModel")
    _assert_3dm_supported_and_perm(proj_info, perm_field="canPublish")

    intent_path = storage.provisioning_intent_path(valid_op)
    now = datetime.now(timezone.utc).isoformat()

    with _registry_lock(storage):
        reg = _read_registry_unlocked(storage)
        if not _prefix_covers_name(reg["authorizedProjects"], project_id=project_id, name=valid_name):
            raise SpeckleClientError(
                "project_not_authorized",
                f"Project {project_id!r} is not authorized for prefix covering {valid_name!r}. "
                "Run `rook-mcp speckle staging authorize-project` first.",
                status_code=403,
            )

        if intent_path.is_file():
            intent = read_json_file(intent_path, storage.speckle_root)
            if (
                intent.get("principalKey") != storage.principal_key
                or intent.get("canonicalOrigin") != storage.canonical_origin
                or intent.get("projectId") != project_id
                or intent.get("name") != valid_name
            ):
                raise SpeckleClientError(
                    "provisioning_op_conflict",
                    f"Provisioning operationId {valid_op!r} is already bound to a different model target",
                    status_code=409,
                )
            prov_marker = str(intent.get("provMarker") or "")
            created_id = intent.get("createdModelId")
            candidate: dict[str, Any] | None = None
            if isinstance(created_id, str) and created_id:
                try:
                    candidate = await client.get_model(project_id=project_id, model_id=created_id)
                except SpeckleClientError:
                    candidate = None
            if candidate is None:
                candidate = await client.get_model_by_name(project_id=project_id, name=valid_name)
            if candidate is None:
                raise SpeckleClientError(
                    "provisioning_indeterminate",
                    f"Provisioning intent {valid_op!r} is still in state 'creating' and no remote model "
                    f"matching {valid_name!r} was observed yet. Inspect Speckle and retry once settled.",
                    status_code=409,
                )
            verified_id = _verify_provisioned_model(
                candidate, proj_info, expected_name=valid_name, prov_marker=prov_marker
            )
            intent["state"] = "committed"
            intent["createdModelId"] = verified_id
            intent["updatedAtUtc"] = now
            atomic_write_json(intent_path, intent, storage.speckle_root)
            entry = {
                "projectId": project_id,
                "modelId": verified_id,
                "name": valid_name,
                "registeredAtUtc": now,
                "provisioningOpId": valid_op,
            }
            reg["models"] = [
                m for m in reg["models"]
                if not (m.get("projectId") == project_id and m.get("modelId") == verified_id)
            ] + [entry]
            _write_registry_locked(storage, reg)
            return {"created": False, "recovered": True, "entry": entry}

        existing = await client.get_model_by_name(project_id=project_id, name=valid_name)
        if existing is not None:
            raise SpeckleClientError(
                "model_name_collision",
                f"Remote model {valid_name!r} already exists in project {project_id!r}; "
                "refusing silent adoption. Choose a new name or run `staging register --model <id>`.",
                status_code=409,
            )

        prov_marker = f"{valid_op}-{secrets.token_hex(8)}"
        intent = {
            "schemaVersion": "rook-speckle-provisioning-v1",
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": project_id,
            "name": valid_name,
            "provOpId": valid_op,
            "provMarker": prov_marker,
            "state": "creating",
            "createdModelId": None,
            "createdAtUtc": now,
        }
        atomic_write_json(intent_path, intent, storage.speckle_root)

        clean_desc = (description or "").strip()
        full_desc = f"{clean_desc}\n\n{_MARKER_PREFIX}{prov_marker}" if clean_desc else f"{_MARKER_PREFIX}{prov_marker}"
        created = await client.create_model(project_id=project_id, name=valid_name, description=full_desc)
        verified_id = _verify_provisioned_model(
            created, proj_info, expected_name=valid_name, prov_marker=prov_marker
        )
        intent["state"] = "committed"
        intent["createdModelId"] = verified_id
        intent["updatedAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(intent_path, intent, storage.speckle_root)

        entry = {
            "projectId": project_id,
            "modelId": verified_id,
            "name": valid_name,
            "registeredAtUtc": now,
            "provisioningOpId": valid_op,
        }
        reg["models"] = [
            m for m in reg["models"]
            if not (m.get("projectId") == project_id and m.get("modelId") == verified_id)
        ] + [entry]
        _write_registry_locked(storage, reg)
        return {"created": True, "recovered": False, "entry": entry}
