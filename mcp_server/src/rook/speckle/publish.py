"""Speckle Phase 2B-2a crash-safe publish orchestrator and GH2 GraphRoots bridge."""

from __future__ import annotations

import asyncio
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import time
from typing import Any, Callable, Mapping, Sequence
import uuid

from ..gh2_graphroots.ledger import (
    append_external_artifact_refs,
    lookup_artifact_ownership,
    lookup_artifacts_ownership_batch,
    provenance_db_path,
)
from ..gh2_graphroots.models import parse_provenance_stamp
from .accounts import AccountResolutionError, resolve_accounts, select_account
from .client import SpeckleClient, SpeckleClientError
from .lineage import _exact_marker_present, build_lineage_sidecar, write_lineage_sidecar
from .paths import (
    ExclusiveFileLock,
    LockContentionError,
    SpecklePathError,
    acquire_exclusive_lock_async,
    assert_contained_path,
    assert_contained_regular_file,
    atomic_write_json,
    get_speckle_data_root,
    opaque_key,
    read_json_file,
    validate_operation_id,
)
from .principals import PrincipalStorage, get_revocation, normalize_origin
from .ref_sync import CallRhinoFn, RhinoCustodyBridge
from .staging import require_registered_staging_model

PUBLISH_LEDGER_SCHEMA_VERSION = "rook-speckle-publish-op-v1"
MAX_PUBLISH_DEADLINE_SECONDS = 50.0
DEFAULT_WAIT_TIMEOUT_SECONDS = 35.0
MIN_WAIT_TIMEOUT_SECONDS = 1.0
MAX_WAIT_TIMEOUT_SECONDS = 40.0
MAX_PUBLISH_OBJECTS = 20000
MAX_PUBLISH_FILE_BYTES = 64 * 1024 * 1024
DEFAULT_BASE_PUBLISH_MESSAGE = "Rook Speckle publish"

RECOVERABLE_ROUTE_ERRORS: frozenset[str] = frozenset(
    {
        "no_rhino_instance",
        "rhino_session_not_found",
        "active_rhino_instance_unavailable",
    }
)


def _now_utc() -> str:
    return datetime.now(timezone.utc).isoformat()


def _remaining_seconds(deadline: float) -> float:
    return max(0.0, deadline - time.monotonic())


def _ensure_deadline(deadline: float, *, stage: str) -> float:
    rem = deadline - time.monotonic()
    if rem <= 0.0:
        raise SpeckleClientError(
            "operation_timeout",
            f"Publish operation exceeded {MAX_PUBLISH_DEADLINE_SECONDS:.0f}s deadline before {stage}",
            retryable=True,
        )
    return rem


async def _await_with_deadline(
    coro: Any,
    deadline: float,
    *,
    stage: str,
    cap_seconds: float | None = None,
) -> Any:
    rem = _ensure_deadline(deadline, stage=stage)
    budget = min(rem, cap_seconds) if cap_seconds is not None else rem
    try:
        return await asyncio.wait_for(coro, timeout=budget)
    except asyncio.TimeoutError as exc:
        raise SpeckleClientError(
            "operation_timeout",
            f"Publish operation exceeded {MAX_PUBLISH_DEADLINE_SECONDS:.0f}s deadline during {stage}",
            retryable=True,
        ) from exc


def _norm_guid(raw: Any) -> str:
    if raw is None:
        return ""
    s = str(raw).strip().lower()
    if s.startswith("{") and s.endswith("}"):
        s = s[1:-1]
    return s


def _canonical_object_id(raw: str) -> str:
    stripped = raw.strip()
    try:
        return str(uuid.UUID(stripped))
    except ValueError:
        return stripped


def _normalize_ids(raw_ids: Any) -> list[str] | None:
    if raw_ids is None:
        return None
    if isinstance(raw_ids, (str, bytes)) or not isinstance(raw_ids, Sequence):
        raise SpecklePathError("'ids' must be a list of non-empty object IDs when provided")
    cleaned: list[str] = []
    seen: set[str] = set()
    for item in raw_ids:
        val = str(item or "").strip()
        if not val:
            raise SpecklePathError("'ids' cannot contain empty object IDs")
        canon = _canonical_object_id(val)
        norm = canon.lower()
        if norm not in seen:
            seen.add(norm)
            cleaned.append(canon)
    if not cleaned:
        raise SpecklePathError("'ids' must not be empty when provided; omit 'ids' to publish active selection")
    return sorted(cleaned, key=str.lower)


def _build_prepare_request(
    *,
    ids: list[str] | None,
    exclude_references: bool,
    doc_units: str,
    dry_run: bool,
    staging_dir: Path | None = None,
    file_name: str | None = None,
) -> dict[str, Any]:
    req: dict[str, Any] = {
        "excludeReferences": bool(exclude_references),
        "requireActiveDocument": True,
        "expectedDocUnits": doc_units,
        "maxObjects": MAX_PUBLISH_OBJECTS,
        "maxFileBytes": MAX_PUBLISH_FILE_BYTES,
        "dryRunDigestOnly": bool(dry_run),
    }
    if ids is not None:
        req["ids"] = list(ids)
    else:
        req["selection"] = True
    if not dry_run:
        req["stagingDir"] = str(staging_dir)
        req["fileName"] = str(file_name)
    return req


def _normalize_base_message(raw_message: Any) -> str:
    if raw_message is None:
        return ""
    return str(raw_message).strip()


def format_publish_message(operation_id: str, raw_message: str | None) -> tuple[str, str]:
    base = _normalize_base_message(raw_message) or DEFAULT_BASE_PUBLISH_MESSAGE
    return base, f"{base}\n\nrook-op:{operation_id}"


def compute_intent_fingerprint(
    *,
    principal_key: str,
    canonical_origin: str,
    project_id: str,
    model_id: str,
    source: str,
    ids: list[str] | None,
    exclude_references: bool,
    message: str | None,
    expected_head_version_id: str | None,
) -> str:
    payload = {
        "principalKey": principal_key,
        "canonicalOrigin": canonical_origin,
        "projectId": project_id,
        "modelId": model_id,
        "source": source,
        "mode": "ids" if ids is not None else "selection",
        "ids": sorted(set(ids), key=str.lower) if ids is not None else None,
        "excludeReferences": bool(exclude_references),
        "message": _normalize_base_message(message),
        "expectedHeadVersionId": str(expected_head_version_id).strip() if expected_head_version_id else None,
    }
    encoded = json.dumps(payload, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    return hashlib.sha256(encoded).hexdigest()


def _extract_custody_assertions(arguments: Mapping[str, Any]) -> dict[str, Any]:
    raw_session = arguments.get("_original_session")
    if raw_session is None:
        raw_session = arguments.get("session")
    raw_doc_sn = arguments.get("_original_document_serial_number")
    if raw_doc_sn is None:
        raw_doc_sn = arguments.get("document_serial_number")
    raw_gen = arguments.get("_original_expected_host_generation_id")
    if raw_gen is None:
        raw_gen = arguments.get("expected_host_generation_id")

    doc_sn: int | None = None
    if raw_doc_sn is not None:
        if isinstance(raw_doc_sn, bool) or not isinstance(raw_doc_sn, int) or raw_doc_sn <= 0:
            raise SpeckleClientError(
                "stale_document_serial",
                "document_serial_number must be a positive integer",
                status_code=400,
            )
        doc_sn = int(raw_doc_sn)

    return {
        "session": str(raw_session).strip() if raw_session is not None and str(raw_session).strip() else None,
        "documentSerialNumber": doc_sn,
        "hostGenerationId": str(raw_gen).strip() if raw_gen is not None and str(raw_gen).strip() else None,
    }


def _op_lock_path(storage: PrincipalStorage, operation_id: str) -> Path:
    valid_op = validate_operation_id(operation_id)
    return storage.ops_dir / f"{opaque_key(valid_op)}.lock"


async def _acquire_op_lock_async(
    storage: PrincipalStorage,
    operation_id: str,
    *,
    timeout_seconds: float,
) -> ExclusiveFileLock:
    storage.ensure_dirs()
    try:
        return await acquire_exclusive_lock_async(
            _op_lock_path(storage, operation_id),
            storage.speckle_root,
            metadata=f"publish={operation_id}",
            timeout_seconds=max(0.0, min(10.0, timeout_seconds)),
        )
    except LockContentionError as exc:
        raise SpeckleClientError(
            "operation_in_progress",
            f"Publish operation {operation_id!r} is currently held by another process or worker",
            retryable=True,
            status_code=409,
        ) from exc


def has_recoverable_operation(
    arguments: Mapping[str, Any],
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
) -> bool:
    """Strictly read-only check whether an on-disk publish ledger exists for `operation_id`."""
    raw_op = arguments.get("operation_id")
    if not isinstance(raw_op, str) or not raw_op.strip():
        return False
    try:
        valid_op = validate_operation_id(raw_op)
        resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)
        accounts = list(resolved["accounts"])
        root = get_speckle_data_root(data_root)
        if not root.exists():
            return False

        selected_account = None
        candidate_origins: set[str] = set()
        try:
            selected_account = select_account(
                accounts,
                server=arguments.get("server"),
                account_id=arguments.get("account_id"),
                user_email=arguments.get("user_email"),
                env=env,
            )
            candidate_origins = {selected_account.canonical_origin}
        except AccountResolutionError as sel_exc:
            # Env-token accounts have empty user_id until get_active_user() runs online.
            # When caller passes account_id/user_email offline, select_account filters out env
            # accounts; allow origin-scoped read-only scan across unresolved env accounts' origins.
            if sel_exc.code != "account_not_found":
                return False
            env_origins = {a.canonical_origin for a in accounts if a.source == "env" and not a.user_id}
            if not env_origins:
                return False
            if arguments.get("server"):
                req_origin = normalize_origin(str(arguments["server"]), env=env)
                candidate_origins = {o for o in env_origins if o == req_origin}
            else:
                candidate_origins = env_origins
            if not candidate_origins:
                return False

        def _is_valid_ledger_file(path: Path, expected_pk: str | None) -> bool:
            if not path.is_file():
                return False
            assert_contained_regular_file(path, root)
            data = read_json_file(path, root)
            if (
                data.get("schemaVersion") != PUBLISH_LEDGER_SCHEMA_VERSION
                or data.get("operationId") != valid_op
                or data.get("canonicalOrigin") not in candidate_origins
            ):
                return False
            if expected_pk is not None and data.get("principalKey") != expected_pk:
                return False
            return True

        if selected_account is not None and selected_account.user_id:
            storage = PrincipalStorage.for_principal(
                canonical_origin=selected_account.canonical_origin,
                user_id=selected_account.user_id,
                data_root=data_root,
            )
            return _is_valid_ledger_file(storage.op_ledger_path(valid_op), storage.principal_key)

        principals_dir = root / "principals"
        if not principals_dir.is_dir():
            return False
        op_filename = f"{opaque_key(valid_op)}.json"
        for child in principals_dir.iterdir():
            if not child.is_dir() or len(child.name) != 32:
                continue
            cand = child / "ops" / op_filename
            if _is_valid_ledger_file(cand, child.name):
                return True
        return False
    except (AccountResolutionError, SpecklePathError, SpeckleClientError, OSError, ValueError):
        return False


def _save_ledger(storage: PrincipalStorage, ledger: Mapping[str, Any]) -> Path:
    op_id = validate_operation_id(str(ledger["operationId"]))
    path = storage.op_ledger_path(op_id)
    atomic_write_json(path, ledger, storage.speckle_root)
    return path


def _sweep_temp_artifacts(
    storage: PrincipalStorage,
    upload_file_name: str | None,
) -> tuple[bool, bool, list[str]]:
    """Sweep staged temp `.3dm` / `.tmp.*` files. Returns (removed_final, still_present, warnings)."""
    if not upload_file_name:
        return False, False, []
    tmp_dir = storage.tmp_dir
    if not tmp_dir.is_dir():
        return False, False, []
    warnings: list[str] = []
    removed_final = False
    still_present = False
    prefix = f"{upload_file_name}.tmp."
    try:
        for child in tmp_dir.iterdir():
            name = child.name
            if name != upload_file_name and not name.startswith(prefix):
                continue
            try:
                assert_contained_path(child, storage.speckle_root)
                if child.is_file():
                    child.unlink()
                    if name == upload_file_name:
                        removed_final = True
            except OSError as exc:
                still_present = True
                warnings.append(f"Failed to remove temporary publish artifact {name!r}: {exc}")
            except SpecklePathError as exc:
                still_present = True
                warnings.append(f"Unsafe temporary publish path {name!r}: {exc}")
    except OSError as exc:
        still_present = True
        warnings.append(f"Failed scanning staging tmp directory: {exc}")
    return removed_final, still_present, warnings


def _retry_pending_cleanup(storage: PrincipalStorage, ledger: dict[str, Any]) -> bool:
    """Retry sweeping lingering staged .3dm/.tmp.* files if cleanupPending is set. Returns True if changed."""
    upload_name = ledger.get("uploadFileName")
    if not (ledger.get("cleanupPending") and upload_name):
        return False
    removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
    if ledger.get("indeterminatePrepare"):
        if removed_final and not still_present:
            ledger["indeterminatePrepare"] = False
            next_cleanup = False
        else:
            next_cleanup = True
    else:
        next_cleanup = still_present
    changed = (bool(ledger.get("cleanupPending")) != bool(next_cleanup)) or bool(warnings)
    ledger["cleanupPending"] = next_cleanup
    if warnings:
        ledger["warnings"] = list(dict.fromkeys([*(ledger.get("warnings") or []), *warnings]))
    if changed:
        ledger["updatedAtUtc"] = _now_utc()
    return changed


def _verify_existing_ledger_conflict(
    ledger: Mapping[str, Any],
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    intent_fingerprint: str | None,
    custody_assertions: Mapping[str, Any] | None,
) -> None:
    if (
        ledger.get("principalKey") != storage.principal_key
        or ledger.get("canonicalOrigin") != storage.canonical_origin
        or ledger.get("projectId") != project_id
        or ledger.get("modelId") != model_id
    ):
        raise SpeckleClientError(
            "operation_id_conflict",
            "operation_id is already bound to a different Speckle principal, project, or model",
            status_code=409,
        )
    if intent_fingerprint is not None and ledger.get("intentFingerprint") != intent_fingerprint:
        raise SpeckleClientError(
            "operation_id_conflict",
            "operation_id was previously started with different publish arguments/intent",
            status_code=409,
        )
    if custody_assertions:
        recorded_custody = ledger.get("custody") or {}
        recorded_session = recorded_custody.get("session") or recorded_custody.get("routedSession")
        if custody_assertions.get("session"):
            if recorded_session and str(custody_assertions["session"]) != str(recorded_session):
                raise SpeckleClientError(
                    "operation_id_conflict",
                    f"operation_id belongs to session {recorded_session!r}, "
                    f"not {custody_assertions['session']!r}",
                    status_code=409,
                )
            if not recorded_session:
                raise SpeckleClientError(
                    "operation_id_conflict",
                    "operation_id has no recorded session custody to satisfy explicit session assertion",
                    status_code=409,
                )
        if custody_assertions.get("hostGenerationId"):
            rec_gen = recorded_custody.get("hostGenerationId")
            if rec_gen and str(custody_assertions["hostGenerationId"]) != str(rec_gen):
                raise SpeckleClientError(
                    "operation_id_conflict",
                    "operation_id belongs to a different Rhino hostGenerationId",
                    status_code=409,
                )
            if not rec_gen:
                raise SpeckleClientError(
                    "operation_id_conflict",
                    "operation_id has no recorded hostGenerationId custody",
                    status_code=409,
                )
        if custody_assertions.get("documentSerialNumber") is not None:
            rec_sn = recorded_custody.get("documentSerialNumber")
            if rec_sn is not None and int(custody_assertions["documentSerialNumber"]) != int(rec_sn):
                raise SpeckleClientError(
                    "stale_document_serial",
                    f"operation_id belongs to documentSerialNumber {rec_sn}, "
                    f"not {custody_assertions['documentSerialNumber']}",
                    status_code=409,
                )
            if rec_sn is None:
                raise SpeckleClientError(
                    "stale_document_serial",
                    "operation_id has no recorded documentSerialNumber custody",
                    status_code=409,
                )


def _harvest_provenance_from_prepare(
    prep: Mapping[str, Any],
    *,
    gh2_storage_root: Path | None = None,
    deadline: float | None = None,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], dict[str, Any] | None, list[dict[str, Any]]]:
    """Harvest elements, upstream Speckle refs, and verified GH2 GraphRoots links."""
    roots = list(prep.get("objects") or [])
    members = list(prep.get("definitionMembers") or [])
    combined: list[tuple[dict[str, Any], bool]] = [
        (dict(item), False) for item in roots if isinstance(item, Mapping)
    ] + [
        (dict(item), True) for item in members if isinstance(item, Mapping)
    ]

    elements: list[dict[str, Any]] = []
    upstream_refs: list[dict[str, Any]] = []
    seen_upstream: set[tuple[str, str, str, str]] = set()
    owned_targets: list[dict[str, Any]] = []
    seen_target_aids: set[str] = set()
    owned_exec_records: dict[str, dict[str, Any]] = {}
    copied_refs: list[dict[str, Any]] = []
    stamped_entries: list[tuple[bool, str, str, dict[str, Any]]] = []
    candidate_aids: list[str] = []

    for entry, is_member in combined:
        obj_id = str(entry.get("id") or "")
        speckle_app_id = str(entry.get("speckleApplicationId") or obj_id)
        elements.append(
            {
                "rhinoObjectGuid": obj_id,
                "speckleApplicationId": speckle_app_id,
                "objectType": entry.get("objectType"),
                "layerPath": entry.get("layerPath"),
                "inDefinition": is_member,
                "referencingRootIds": list(entry.get("referencingRootIds") or []) if is_member else [],
            }
        )

        sp_origin = entry.get("speckleOrigin")
        sp_proj = entry.get("speckleProjectId")
        sp_model = entry.get("speckleModelId")
        sp_ver = entry.get("speckleVersionId")
        sp_role = entry.get("speckleRole")
        if sp_proj or sp_model or sp_ver or sp_role:
            ref_key = (
                str(sp_origin or ""),
                str(sp_proj or ""),
                str(sp_model or ""),
                str(sp_ver or ""),
            )
            if ref_key not in seen_upstream:
                seen_upstream.add(ref_key)
                upstream_refs.append(
                    {
                        "canonicalOrigin": sp_origin,
                        "projectId": sp_proj,
                        "modelId": sp_model,
                        "versionId": sp_ver,
                        "role": sp_role,
                    }
                )

        stamp = parse_provenance_stamp(entry.get("provenanceV1Raw"))
        if stamp is None:
            continue
        stamped_entries.append((is_member, obj_id, speckle_app_id, stamp))
        stamp_aid = _norm_guid(stamp.get("aid"))
        if stamp_aid:
            candidate_aids.append(stamp_aid)

    artifacts_by_aid: dict[str, dict[str, Any]] = {}
    executions_by_eid: dict[str, dict[str, Any]] = {}
    db_exists = provenance_db_path(gh2_storage_root).is_file() if stamped_entries else False
    ownership_error: str | None = None
    if stamped_entries and db_exists and candidate_aids:
        sqlite_timeout = 5.0
        if deadline is not None:
            rem = _remaining_seconds(deadline)
            if rem <= 0.0:
                raise SpeckleClientError(
                    "operation_timeout",
                    "Publish operation exceeded 50s wall-clock deadline during GH2 provenance harvest.",
                    retryable=True,
                )
            sqlite_timeout = min(5.0, max(0.05, rem * 0.5))
        try:
            artifacts_by_aid, executions_by_eid, db_exists = lookup_artifacts_ownership_batch(
                artifact_ids=candidate_aids,
                storage_root=gh2_storage_root,
                timeout_seconds=sqlite_timeout,
            )
        except Exception as exc:
            ownership_error = str(exc)

    for is_member, obj_id, speckle_app_id, stamp in stamped_entries:
        if deadline is not None and _remaining_seconds(deadline) <= 0.0:
            raise SpeckleClientError(
                "operation_timeout",
                "Publish operation exceeded 50s wall-clock deadline during GH2 provenance harvest.",
                retryable=True,
            )

        stamp_exec = _norm_guid(stamp.get("exec"))
        stamp_aid = _norm_guid(stamp.get("aid"))
        stamp_doc = _norm_guid(stamp.get("doc"))
        stamp_ver = _norm_guid(stamp.get("ver"))
        obj_norm = _norm_guid(obj_id)

        art_row = artifacts_by_aid.get(stamp_aid) if (ownership_error is None and db_exists and stamp_aid) else None
        exec_row = (
            executions_by_eid.get(_norm_guid(art_row.get("executionId")))
            if art_row is not None
            else None
        )

        is_owned = bool(
            ownership_error is None
            and db_exists
            and art_row is not None
            and stamp_aid
            and _norm_guid(art_row.get("artifactId")) == stamp_aid
            and _norm_guid(art_row.get("rhinoObjectGuid")) == obj_norm
            and (not stamp_exec or _norm_guid(art_row.get("executionId")) == stamp_exec)
            and (not stamp_doc or _norm_guid(art_row.get("gh2DocIdentity")) == stamp_doc)
            and (not stamp_ver or _norm_guid(art_row.get("versionId")) == stamp_ver)
        )

        if is_owned and art_row is not None:
            aid_norm = _norm_guid(art_row["artifactId"])
            if aid_norm and aid_norm not in seen_target_aids:
                seen_target_aids.add(aid_norm)
                target_entry = {
                    "artifactId": aid_norm,
                    "rhinoObjectGuid": obj_id,
                    "speckleApplicationId": speckle_app_id,
                    "executionId": _norm_guid(art_row.get("executionId")) or stamp_exec,
                    "gh2DocIdentity": _norm_guid(art_row.get("gh2DocIdentity")) or stamp_doc,
                    "versionId": art_row.get("versionId") or stamp.get("ver"),
                    "inDefinition": is_member,
                }
                if art_row.get("verifiedByExecutionId"):
                    target_entry["verifiedByExecutionId"] = art_row["verifiedByExecutionId"]
                owned_targets.append(target_entry)
            if exec_row is not None:
                eid = str(exec_row.get("executionId") or stamp_exec)
                owned_exec_records[eid] = {
                    "executionId": eid,
                    "operationId": exec_row.get("operationId"),
                    "gh2DocIdentity": exec_row.get("gh2DocIdentity"),
                    "versionId": exec_row.get("versionId"),
                    "versionBasis": exec_row.get("versionBasis"),
                    "extractionSource": exec_row.get("extractionSource"),
                    "sourceFilePath": exec_row.get("sourceFilePath"),
                    "sourceFileSha256": exec_row.get("sourceFileSha256"),
                    "bakeKey": exec_row.get("bakeKey"),
                    "inputsDigestSha256": exec_row.get("inputsDigestSha256"),
                }
        else:
            if ownership_error is not None:
                state_label = "ledger_read_error"
            elif not db_exists:
                state_label = "unverified_no_ledger"
            elif art_row is None:
                state_label = "unverified_unknown_artifact"
            else:
                state_label = "copied_from_artifact"
            copied_entry: dict[str, Any] = {
                "rhinoObjectGuid": obj_id,
                "inDefinition": is_member,
                "ownershipState": state_label,
                "claimedExecutionId": stamp.get("exec"),
                "claimedArtifactId": stamp.get("aid"),
                "claimedDocId": stamp.get("doc"),
                "claimedVersionId": stamp.get("ver"),
            }
            if ownership_error is not None:
                copied_entry["warning"] = ownership_error
            copied_refs.append(copied_entry)

    graphroots_summary: dict[str, Any] | None = None
    if owned_targets or copied_refs:
        graphroots_summary = {
            "ownedExecutions": list(owned_exec_records.values()),
            "ownedArtifacts": list(owned_targets),
            "copiedProvenanceReferences": copied_refs,
        }
    return elements, upstream_refs, graphroots_summary, owned_targets


def _ingestion_status_kind(ingestion: Mapping[str, Any]) -> tuple[str, dict[str, Any]]:
    sd = ingestion.get("statusData")
    if not isinstance(sd, Mapping):
        return "unknown", {}
    tname = str(sd.get("__typename") or "")
    return tname, dict(sd)


def _match_submitting_ingestion(
    items: Sequence[Mapping[str, Any]],
    *,
    upload_file_name: str,
    file_size_bytes: int,
    user_id: str | None,
    project_id: str,
    model_id: str,
) -> list[dict[str, Any]]:
    matches: list[dict[str, Any]] = []
    for item in items:
        if not isinstance(item, Mapping):
            continue
        if str(item.get("projectId") or "") != project_id or str(item.get("modelId") or "") != model_id:
            continue
        if not user_id or str(item.get("userId") or "").strip() != str(user_id).strip():
            continue
        src = item.get("sourceData") or {}
        if not isinstance(src, Mapping):
            continue
        if str(src.get("fileName") or "") != upload_file_name:
            continue
        src_bytes = src.get("fileSizeBytes")
        if not isinstance(src_bytes, int) or int(src_bytes) != int(file_size_bytes):
            continue
        matches.append(dict(item))
    return matches


def _build_external_refs_by_aid(
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    version_id: str,
    operation_id: str,
    targets: Sequence[Mapping[str, Any]],
) -> dict[str, list[dict[str, Any]]]:
    refs: dict[str, list[dict[str, Any]]] = {}
    for target in targets:
        aid = str(target.get("artifactId") or "").strip()
        if not aid:
            continue
        refs.setdefault(aid, []).append(
            {
                "system": "speckle",
                "canonicalOrigin": storage.canonical_origin,
                "projectId": project_id,
                "modelId": model_id,
                "versionId": version_id,
                "applicationId": str(target.get("speckleApplicationId") or target.get("rhinoObjectGuid") or ""),
                "operationId": operation_id,
            }
        )
    return refs


async def _try_backlink_gh2_async(
    *,
    storage: PrincipalStorage,
    ledger: dict[str, Any],
    gh2_storage_root: Path | None,
    deadline: float,
) -> dict[str, Any] | None:
    targets = list(ledger.get("gh2BacklinkTargets") or [])
    if not targets:
        ledger["backlinkCompleted"] = True
        return {"status": "none", "updatedCount": 0, "alreadyLinkedCount": 0}
    version_id = str(ledger.get("versionId") or "")
    if not version_id:
        return None
    rem = _remaining_seconds(deadline)
    if rem <= 0.0:
        res: dict[str, Any] = {
            "status": "deferred_deadline_exceeded",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
        }
        ledger["backlinkCompleted"] = False
        ledger["lastBacklinkResult"] = res
        ledger["warnings"] = list(
            dict.fromkeys(
                [
                    *(ledger.get("warnings") or []),
                    "GH2 backlink deferred due to publish deadline; re-run publish or reconcile to complete.",
                ]
            )
        )
        ledger["updatedAtUtc"] = _now_utc()
        return res

    refs_by_aid = _build_external_refs_by_aid(
        storage=storage,
        project_id=str(ledger["projectId"]),
        model_id=str(ledger["modelId"]),
        version_id=version_id,
        operation_id=str(ledger["operationId"]),
        targets=targets,
    )
    timeout_ms = max(25, min(5000, int(rem * 500)))
    try:
        res = await asyncio.wait_for(
            asyncio.to_thread(
                append_external_artifact_refs,
                refs_by_aid,
                storage_root=gh2_storage_root,
                busy_timeout_ms=timeout_ms,
                deadline_monotonic=deadline,
            ),
            timeout=max(0.05, rem),
        )
    except asyncio.TimeoutError:
        res = {
            "status": "deferred_deadline_exceeded",
            "updatedCount": 0,
            "alreadyLinkedCount": 0,
        }

    if res.get("status") in {"deferred_deadline_exceeded", "deadline_exceeded"}:
        ledger["backlinkCompleted"] = False
        ledger["warnings"] = list(
            dict.fromkeys(
                [
                    *(ledger.get("warnings") or []),
                    "GH2 backlink deferred due to publish deadline; re-run publish or reconcile to complete.",
                ]
            )
        )
    else:
        fully_linked = (
            res.get("status") == "committed"
            and not res.get("missingAids")
            and not res.get("corruptAids")
        )
        ledger["backlinkCompleted"] = bool(fully_linked)
    ledger["lastBacklinkResult"] = res
    ledger["updatedAtUtc"] = _now_utc()
    return res


def _committed_response(
    ledger: Mapping[str, Any],
    *,
    status_label: str = "verified",
) -> dict[str, Any]:
    return {
        "success": True,
        "data": {
            "status": status_label,
            "state": "committed",
            "operationId": ledger["operationId"],
            "principalKey": ledger["principalKey"],
            "canonicalOrigin": ledger["canonicalOrigin"],
            "projectId": ledger["projectId"],
            "modelId": ledger["modelId"],
            "modelName": ledger.get("modelName"),
            "versionId": ledger.get("versionId"),
            "ingestionId": ledger.get("ingestionId"),
            "fileId": ledger.get("fileId"),
            "etag": ledger.get("etag"),
            "docUnits": ledger.get("docUnits"),
            "selectionStateDigest": ledger.get("selectionStateDigest"),
            "fileSizeBytes": ledger.get("fileSizeBytes"),
            "fileSha256": ledger.get("fileSha256"),
            "sidecarPath": ledger.get("sidecarPath"),
            "payloadCorrespondenceState": "pending_bundle",
            "backlinkCompleted": bool(ledger.get("backlinkCompleted", False)),
            "gh2BacklinkCount": len(ledger.get("gh2BacklinkTargets") or []),
            "graphRoots": ledger.get("graphRoots"),
            "lastBacklinkResult": ledger.get("lastBacklinkResult"),
            "cleanupPending": bool(ledger.get("cleanupPending", False)),
            "warnings": list(ledger.get("warnings") or []),
        },
    }


def _build_reconcile_command(
    canonical_origin: str,
    project_id: str,
    model_id: str,
    operation_id: str,
    *,
    user_id: str | None = None,
) -> str:
    bound_uid = str(user_id or "").strip()
    account_flag = f" --account-id {bound_uid}" if bound_uid else ""
    return (
        f"rook-mcp speckle reconcile --server {canonical_origin}"
        f"{account_flag} "
        f"--project {project_id} "
        f"--model {model_id} --operation-id {operation_id}"
    )


def _pending_response(
    ledger: Mapping[str, Any],
    *,
    reason: str,
    user_id: str | None = None,
) -> dict[str, Any]:
    return {
        "success": True,
        "data": {
            "status": "pending_reconciliation",
            "state": ledger.get("state"),
            "reason": reason,
            "operationId": ledger["operationId"],
            "principalKey": ledger["principalKey"],
            "canonicalOrigin": ledger["canonicalOrigin"],
            "projectId": ledger["projectId"],
            "modelId": ledger["modelId"],
            "modelName": ledger.get("modelName"),
            "ingestionId": ledger.get("ingestionId"),
            "versionId": ledger.get("versionId"),
            "fileId": ledger.get("fileId"),
            "cleanupPending": bool(ledger.get("cleanupPending", False)),
            "warnings": list(ledger.get("warnings") or []),
            "reconcileCommand": _build_reconcile_command(
                str(ledger["canonicalOrigin"]),
                str(ledger["projectId"]),
                str(ledger["modelId"]),
                str(ledger["operationId"]),
                user_id=user_id or str(ledger.get("userId") or ""),
            ),
        },
    }


def _unverified_access_pending_response(
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    operation_id: str,
    reason: str,
) -> dict[str, Any]:
    """Minimal retry envelope omitting cached ledger metadata until live project access is verified."""
    return {
        "success": True,
        "data": {
            "status": "pending_reconciliation",
            "authorizationState": "unverified_retryable",
            "reason": reason,
            "operationId": operation_id,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "reconcileCommand": _build_reconcile_command(
                storage.canonical_origin,
                project_id,
                model_id,
                operation_id,
                user_id=storage.user_id,
            ),
        },
    }


def _failed_response(ledger: Mapping[str, Any]) -> dict[str, Any]:
    code = str(ledger.get("errorCode") or "publish_failed")
    msg = str(ledger.get("error") or "Speckle publish operation failed")
    return {
        "success": False,
        "data": {
            "errorCode": code,
            "error": msg,
            "state": "failed_terminal",
            "operationId": ledger["operationId"],
            "projectId": ledger["projectId"],
            "modelId": ledger["modelId"],
            "cleanupPending": bool(ledger.get("cleanupPending", False)),
            "warnings": list(ledger.get("warnings") or []),
        },
    }


async def _commit_version_finalizer(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient,
    ledger: dict[str, Any],
    backlink_gh2: bool,
    gh2_storage_root: Path | None,
    deadline: float,
) -> dict[str, Any]:
    op_id = str(ledger["operationId"])
    project_id = str(ledger["projectId"])
    model_id = str(ledger["modelId"])
    version_id = str(ledger["versionId"])

    rem_get = _ensure_deadline(deadline, stage="version_finalizer_get")
    ver = await _await_with_deadline(
        client.get_version(
            project_id=project_id,
            version_id=version_id,
            timeout_seconds=min(30.0, rem_get),
        ),
        deadline,
        stage="version_finalizer_get",
    )
    remote_model_id = str((ver.get("model") or {}).get("id") or "")
    if remote_model_id != model_id:
        raise SpeckleClientError(
            "version_model_mismatch",
            f"Version {version_id!r} belongs to model {remote_model_id!r}, expected {model_id!r}",
            status_code=409,
        )

    existing_msg = ver.get("message")
    if not _exact_marker_present(existing_msg, op_id):
        cleaned_existing = _normalize_base_message(existing_msg)
        reserved_base = _normalize_base_message(ledger.get("reservedBaseMessage"))
        author_id = str((ver.get("authorUser") or {}).get("id") or "").strip()
        if cleaned_existing and cleaned_existing not in {reserved_base, DEFAULT_BASE_PUBLISH_MESSAGE}:
            raise SpeckleClientError(
                "version_message_conflict",
                f"Version {version_id!r} already has a non-empty message that differs from this operation",
                status_code=409,
            )
        if cleaned_existing and author_id and storage.user_id and author_id != storage.user_id:
            raise SpeckleClientError(
                "version_message_conflict",
                f"Version {version_id!r} was authored by another user ({author_id!r})",
                status_code=409,
            )

        # Speckle UpdateVersionInput has no atomic compare-and-set precondition; perform best-effort update
        # immediately after get_version and verify exact marker presence on mutation readback.
        rem_upd = _ensure_deadline(deadline, stage="version_finalizer_update")
        reserved_msg = str(ledger["reservedMessage"])
        updated = await _await_with_deadline(
            client.update_version_message(
                project_id=project_id,
                version_id=version_id,
                message=reserved_msg,
                timeout_seconds=min(30.0, rem_upd),
            ),
            deadline,
            stage="version_finalizer_update",
        )
        if not _exact_marker_present(updated.get("message"), op_id):
            raise SpeckleClientError(
                "version_message_verification_failed",
                f"Version {version_id!r} message readback omitted expected marker rook-op:{op_id}",
            )

    graphroots = ledger.get("graphRoots")
    sidecar = build_lineage_sidecar(
        storage=storage,
        operation_id=op_id,
        project_id=project_id,
        model_id=model_id,
        version_id=version_id,
        payload_format="3dm_ingestion",
        units=ledger.get("docUnits"),
        parent_version_id=ledger.get("expectedHeadVersionId"),
        payload_correspondence_state="pending_bundle",
        upstream_references=list(ledger.get("upstreamReferences") or []),
        elements=list(ledger.get("elements") or []),
        graphroots=graphroots if isinstance(graphroots, Mapping) else None,
    )
    sidecar_path = write_lineage_sidecar(storage, sidecar)

    ledger["state"] = "committed"
    ledger["sidecarPath"] = str(sidecar_path)
    ledger["committedAtUtc"] = _now_utc()
    ledger["updatedAtUtc"] = _now_utc()
    if not ledger.get("gh2BacklinkTargets"):
        ledger["backlinkCompleted"] = True
    _retry_pending_cleanup(storage, ledger)
    _save_ledger(storage, ledger)

    if backlink_gh2 and ledger.get("gh2BacklinkTargets") and not ledger.get("backlinkCompleted"):
        await _try_backlink_gh2_async(
            storage=storage,
            ledger=ledger,
            gh2_storage_root=gh2_storage_root,
            deadline=deadline,
        )
        _save_ledger(storage, ledger)

    return _committed_response(ledger, status_label="verified")


async def _poll_ingestion_if_needed(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient,
    ledger: dict[str, Any],
    ingestion_id: str,
    poll_seconds: float,
    deadline: float,
    access_verified_out: list[bool] | None = None,
) -> tuple[str, str | None, str | None]:
    """Check and optionally poll an ingestion until terminal or budget exhausted."""
    poll_end = min(deadline, time.monotonic() + max(0.0, poll_seconds))
    sleep_s = 0.25
    first_attempt = True
    while True:
        rem_deadline = _remaining_seconds(deadline)
        rem_poll = min(poll_end - time.monotonic(), rem_deadline)
        if rem_deadline <= 0.0 or (not first_attempt and rem_poll <= 0.0):
            return "pending", None, "deadline_exceeded"
        req_budget = rem_deadline if (first_attempt and rem_poll <= 0.0) else max(0.01, rem_poll)
        first_attempt = False
        try:
            ing = await asyncio.wait_for(
                client.get_model_ingestion(
                    project_id=str(ledger["projectId"]),
                    ingestion_id=ingestion_id,
                    timeout_seconds=min(30.0, req_budget),
                ),
                timeout=req_budget,
            )
        except asyncio.TimeoutError:
            return "pending", None, "deadline_exceeded"
        if access_verified_out is not None and not access_verified_out:
            access_verified_out.append(True)
        if (
            str(ing.get("projectId") or "") != str(ledger["projectId"])
            or str(ing.get("modelId") or "") != str(ledger["modelId"])
            or not storage.user_id
            or str(ing.get("userId") or "").strip() != str(storage.user_id).strip()
        ):
            return "failed", None, "Ingestion ownership/target verification failed"

        tname, sd = _ingestion_status_kind(ing)
        if tname == "ModelIngestionSuccessStatus":
            vid = str(sd.get("versionId") or "").strip()
            if not vid:
                return "failed", None, "ModelIngestionSuccessStatus omitted versionId"
            return "success", vid, None
        if tname in {
            "ModelIngestionFailedStatus",
            "ModelIngestionCancelledStatus",
            "ModelIngestionInvalidStatus",
        }:
            detail = (
                sd.get("errorReason")
                or sd.get("cancellationMessage")
                or sd.get("validationMessage")
                or tname
            )
            return "failed", None, str(detail)

        rem = min(poll_end - time.monotonic(), _remaining_seconds(deadline))
        if rem <= 0.0:
            return "pending", None, str(sd.get("progressMessage") or tname or "pending")
        await asyncio.sleep(min(sleep_s, rem))
        if min(poll_end - time.monotonic(), _remaining_seconds(deadline)) <= 0.0:
            return "pending", None, "deadline_exceeded"
        sleep_s = min(2.0, sleep_s * 1.5)


async def _reconcile_locked(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient,
    ledger: dict[str, Any],
    backlink_gh2: bool,
    deadline: float,
    gh2_storage_root: Path | None = None,
    poll_seconds: float = 0.0,
    project_access_verified: bool = False,
) -> dict[str, Any]:
    state = str(ledger.get("state") or "")
    upload_name = ledger.get("uploadFileName")
    project_id = str(ledger.get("projectId") or "")
    model_id = str(ledger.get("modelId") or "")

    def _retry_pending_or_redacted(reason: str) -> dict[str, Any]:
        if not project_access_verified or (project_id and get_revocation(storage, project_id=project_id) is not None):
            return _unverified_access_pending_response(
                storage=storage,
                project_id=project_id,
                model_id=model_id,
                operation_id=str(ledger["operationId"]),
                reason=reason,
            )
        return _pending_response(ledger, reason=reason, user_id=storage.user_id)

    if state in {"preparing", "prepared", "upload_started", "put_completed", "failed_terminal"}:
        if project_id and get_revocation(storage, project_id=project_id) is not None:
            try:
                rem_rev = _ensure_deadline(deadline, stage="revocation_reverify")
                await _await_with_deadline(
                    client.get_project_publish_info(
                        project_id=project_id,
                        timeout_seconds=min(30.0, rem_rev),
                    ),
                    deadline,
                    stage="revocation_reverify",
                )
            except SpeckleClientError as exc:
                if exc.retryable or exc.code == "operation_timeout":
                    reason = "deadline_exceeded" if exc.code == "operation_timeout" else exc.code
                    return _unverified_access_pending_response(
                        storage=storage,
                        project_id=project_id,
                        model_id=model_id,
                        operation_id=str(ledger["operationId"]),
                        reason=reason,
                    )
                raise
            project_access_verified = True

    if state in {"preparing", "prepared", "upload_started", "put_completed"}:
        if ledger.get("cleanupPending", True) or ledger.get("indeterminatePrepare"):
            removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
            if state == "preparing" or ledger.get("indeterminatePrepare"):
                if removed_final and not still_present:
                    ledger["indeterminatePrepare"] = False
                    ledger["cleanupPending"] = False
                else:
                    ledger["indeterminatePrepare"] = True
                    ledger["cleanupPending"] = True
            else:
                ledger["cleanupPending"] = still_present
            if warnings:
                ledger["warnings"] = list(dict.fromkeys([*(ledger.get("warnings") or []), *warnings]))
        else:
            ledger["cleanupPending"] = False
        ledger["state"] = "failed_terminal"
        ledger["errorCode"] = "aborted_before_ingestion_submission"
        ledger["error"] = (
            f"Publish operation interrupted in pre-ingestion state {state!r}; temporary files cleaned up."
        )
        ledger["updatedAtUtc"] = _now_utc()
        _save_ledger(storage, ledger)
        return _failed_response(ledger)

    if state == "failed_terminal":
        if (ledger.get("cleanupPending") or ledger.get("indeterminatePrepare")) and upload_name:
            removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
            if ledger.get("indeterminatePrepare"):
                if removed_final and not still_present:
                    ledger["indeterminatePrepare"] = False
                    ledger["cleanupPending"] = False
                else:
                    ledger["cleanupPending"] = True
            else:
                ledger["cleanupPending"] = still_present
            if warnings:
                ledger["warnings"] = list(dict.fromkeys([*(ledger.get("warnings") or []), *warnings]))
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)
        return _failed_response(ledger)

    if state == "ingestion_submitting":
        if _retry_pending_cleanup(storage, ledger):
            _save_ledger(storage, ledger)
        if _remaining_seconds(deadline) <= 0.0:
            _save_ledger(storage, ledger)
            return _retry_pending_or_redacted("deadline_exceeded")
        try:
            listed = await _await_with_deadline(
                client.list_model_ingestions(
                    project_id=str(ledger["projectId"]),
                    model_id=str(ledger["modelId"]),
                    limit=50,
                    max_pages=200,
                    deadline=deadline,
                ),
                deadline,
                stage="ingestion_history_scan",
            )
        except SpeckleClientError as exc:
            if exc.retryable or exc.code == "operation_timeout":
                _save_ledger(storage, ledger)
                reason = "deadline_exceeded" if exc.code == "operation_timeout" else exc.code
                return _retry_pending_or_redacted(reason)
            raise
        project_access_verified = True
        matches = _match_submitting_ingestion(
            listed.get("items") or [],
            upload_file_name=str(upload_name or ""),
            file_size_bytes=int(ledger.get("fileSizeBytes") or 0),
            user_id=storage.user_id,
            project_id=str(ledger["projectId"]),
            model_id=str(ledger["modelId"]),
        )
        if len(matches) == 1 and not bool(listed.get("truncated", False)):
            ledger["state"] = "ingestion_started"
            ledger["ingestionId"] = str(matches[0]["id"])
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)
            state = "ingestion_started"
        else:
            reason = (
                "ingestion_lookup_ambiguous"
                if len(matches) > 1
                else ("ingestion_history_truncated" if listed.get("truncated") else "ingestion_submission_unconfirmed")
            )
            return _pending_response(ledger, reason=reason, user_id=storage.user_id)

    if state == "ingestion_started":
        if _retry_pending_cleanup(storage, ledger):
            _save_ledger(storage, ledger)
        ingestion_id = str(ledger.get("ingestionId") or "").strip()
        if not ingestion_id:
            ledger["state"] = "failed_terminal"
            ledger["errorCode"] = "ingestion_failed"
            ledger["error"] = "Ledger entered ingestion_started without ingestionId"
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)
            return _failed_response(ledger)

        if _remaining_seconds(deadline) <= 0.0:
            _save_ledger(storage, ledger)
            return _retry_pending_or_redacted("deadline_exceeded")

        poll_access_ok: list[bool] = []
        try:
            outcome, vid, detail = await _poll_ingestion_if_needed(
                storage=storage,
                client=client,
                ledger=ledger,
                ingestion_id=ingestion_id,
                poll_seconds=poll_seconds,
                deadline=deadline,
                access_verified_out=poll_access_ok,
            )
        except SpeckleClientError as exc:
            if exc.retryable or exc.code == "operation_timeout":
                _save_ledger(storage, ledger)
                reason = "deadline_exceeded" if exc.code == "operation_timeout" else exc.code
                return _retry_pending_or_redacted(reason)
            raise
        if poll_access_ok:
            project_access_verified = True
        if outcome == "failed":
            ledger["state"] = "failed_terminal"
            ledger["errorCode"] = "ingestion_failed"
            ledger["error"] = detail or "Speckle model ingestion failed"
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)
            return _failed_response(ledger)
        if outcome == "pending" or not vid:
            return _retry_pending_or_redacted(detail or "ingestion_in_progress")

        ledger["state"] = "version_committed"
        ledger["versionId"] = vid
        ledger["updatedAtUtc"] = _now_utc()
        _save_ledger(storage, ledger)
        state = "version_committed"

    if state == "version_committed":
        if _retry_pending_cleanup(storage, ledger):
            _save_ledger(storage, ledger)
        try:
            return await _commit_version_finalizer(
                storage=storage,
                client=client,
                ledger=ledger,
                backlink_gh2=backlink_gh2,
                gh2_storage_root=gh2_storage_root,
                deadline=deadline,
            )
        except SpeckleClientError as exc:
            if exc.retryable or exc.code == "operation_timeout":
                _save_ledger(storage, ledger)
                reason = "deadline_exceeded" if exc.code == "operation_timeout" else exc.code
                return _retry_pending_or_redacted(reason)
            raise

    if state == "committed":
        version_id = str(ledger.get("versionId") or "").strip()
        if not version_id:
            raise SpeckleClientError(
                "corrupt_operation_ledger",
                "Committed publish ledger is missing versionId",
                status_code=500,
            )
        try:
            rem_ver = _ensure_deadline(deadline, stage="committed_replay_verify")
            ver = await _await_with_deadline(
                client.get_version(
                    project_id=project_id,
                    version_id=version_id,
                    timeout_seconds=min(30.0, rem_ver),
                ),
                deadline,
                stage="committed_replay_verify",
            )
        except SpeckleClientError as exc:
            if exc.retryable or exc.code == "operation_timeout":
                reason = "deadline_exceeded" if exc.code == "operation_timeout" else exc.code
                return _unverified_access_pending_response(
                    storage=storage,
                    project_id=project_id,
                    model_id=model_id,
                    operation_id=str(ledger["operationId"]),
                    reason=reason,
                )
            raise
        remote_model_id = str((ver.get("model") or {}).get("id") or "")
        if remote_model_id != model_id:
            raise SpeckleClientError(
                "version_model_mismatch",
                f"Version {version_id!r} belongs to model {remote_model_id!r}, expected {model_id!r}",
                status_code=409,
            )
        op_id = str(ledger["operationId"])
        if not _exact_marker_present(ver.get("message"), op_id):
            raise SpeckleClientError(
                "marker_missing_on_recorded_version",
                f"Recorded version {version_id!r} no longer contains exact lineage marker rook-op:{op_id}; "
                "refusing to report verified or overwrite the remote version message.",
                status_code=409,
                extra={"operationId": op_id},
            )
        changed = _retry_pending_cleanup(storage, ledger)
        if not ledger.get("gh2BacklinkTargets") and not ledger.get("backlinkCompleted"):
            ledger["backlinkCompleted"] = True
            changed = True
        if backlink_gh2 and ledger.get("gh2BacklinkTargets") and not ledger.get("backlinkCompleted"):
            await _try_backlink_gh2_async(
                storage=storage,
                ledger=ledger,
                gh2_storage_root=gh2_storage_root,
                deadline=deadline,
            )
            changed = True
        if changed:
            _save_ledger(storage, ledger)
        return _committed_response(ledger, status_label="verified")

    raise SpeckleClientError(
        "corrupt_operation_ledger",
        f"Unknown publish ledger state: {state!r}",
        status_code=500,
    )


async def publish_from_rhino(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient,
    bridge: RhinoCustodyBridge | None,
    arguments: Mapping[str, Any],
    env: Mapping[str, str] | None = None,
    gh2_storage_root: Path | None = None,
    offline_replay_mode: bool = False,
    deadline: float | None = None,
) -> dict[str, Any]:
    """Execute or resume a staged Speckle publish from Rhino 8."""
    del env
    eff_deadline = (time.monotonic() + MAX_PUBLISH_DEADLINE_SECONDS) if deadline is None else deadline

    source = str(arguments.get("source") or "rhino").strip().lower()
    if source == "gh":
        raise SpeckleClientError(
            "unsupported_mode",
            "source='gh' / Grasshopper publish requires Phase 2B-2b; use source='rhino' in Phase 2B-2a.",
        )
    if source != "rhino":
        raise SpeckleClientError("unsupported_mode", f"Unsupported publish source {source!r}; expected 'rhino'")
    if "mode" in arguments and arguments.get("mode") not in (None, "rhino"):
        raise SpeckleClientError("unsupported_mode", "Grasshopper node publish mode is not supported in Phase 2B-2a")

    project_id = str(arguments["project_id"]).strip()
    model_id = str(arguments["model_id"]).strip()
    op_id = validate_operation_id(str(arguments["operation_id"]))
    if not project_id or not model_id:
        raise SpecklePathError("Both project_id and model_id are required")

    ids = _normalize_ids(arguments.get("ids"))
    exclude_refs = arguments.get("exclude_references")
    eff_exclude_refs = (ids is None) if exclude_refs is None else bool(exclude_refs)
    expected_head = (
        str(arguments["expected_head_version_id"]).strip()
        if arguments.get("expected_head_version_id")
        else None
    )
    raw_message = arguments.get("message")
    wait_raw = float(arguments.get("wait_timeout_seconds", DEFAULT_WAIT_TIMEOUT_SECONDS))
    wait_timeout = max(MIN_WAIT_TIMEOUT_SECONDS, min(MAX_WAIT_TIMEOUT_SECONDS, wait_raw))
    custody_assertions = _extract_custody_assertions(arguments)
    routed_session = str(arguments.get("_routed_session") or "").strip() or None

    rem_auth = _ensure_deadline(eff_deadline, stage="active_user_check")
    await _await_with_deadline(
        client.get_active_user(timeout_seconds=min(30.0, rem_auth)),
        eff_deadline,
        stage="active_user_check",
    )
    if not storage.user_id:
        raise SpeckleClientError("unauthorized", "Speckle principal has no resolved userId", status_code=401)

    intent_fp = compute_intent_fingerprint(
        principal_key=storage.principal_key,
        canonical_origin=storage.canonical_origin,
        project_id=project_id,
        model_id=model_id,
        source=source,
        ids=ids,
        exclude_references=eff_exclude_refs,
        message=raw_message,
        expected_head_version_id=expected_head,
    )

    op_lock = await _acquire_op_lock_async(
        storage, op_id, timeout_seconds=min(5.0, _remaining_seconds(eff_deadline))
    )
    try:
        ledger_path = storage.op_ledger_path(op_id)
        if ledger_path.exists():
            assert_contained_regular_file(ledger_path, storage.speckle_root)
            ledger = read_json_file(ledger_path, storage.speckle_root)
            _verify_existing_ledger_conflict(
                ledger,
                storage=storage,
                project_id=project_id,
                model_id=model_id,
                intent_fingerprint=intent_fp,
                custody_assertions=custody_assertions,
            )
            return await _reconcile_locked(
                storage=storage,
                client=client,
                ledger=ledger,
                backlink_gh2=True,
                deadline=eff_deadline,
                gh2_storage_root=gh2_storage_root,
                poll_seconds=min(wait_timeout, _remaining_seconds(eff_deadline)),
                project_access_verified=False,
            )

        if offline_replay_mode or bridge is None:
            raise SpeckleClientError(
                "no_rhino_instance",
                f"No recoverable ledger found for operation_id={op_id!r} and no live Rhino session is available",
                status_code=404,
            )

        # Fresh publish: validate local staging registration + live Rhino custody + remote permissions
        reg_entry = require_registered_staging_model(
            storage, project_id=project_id, model_id=model_id, check_revocation=False
        )
        _ensure_deadline(eff_deadline, stage="rhino_custody_pin")
        custody = await _await_with_deadline(
            bridge.pin_document(
                expected_host_generation_id=custody_assertions.get("hostGenerationId"),
                expected_document_serial_number=custody_assertions.get("documentSerialNumber"),
            ),
            eff_deadline,
            stage="rhino_custody_pin",
        )

        rem_pinfo = _ensure_deadline(eff_deadline, stage="project_publish_info")
        proj_info = await _await_with_deadline(
            client.get_project_publish_info(project_id=project_id, timeout_seconds=min(30.0, rem_pinfo)),
            eff_deadline,
            stage="project_publish_info",
        )
        perms = proj_info.get("permissions") or {}
        can_pub = perms.get("canPublish") or {}
        if can_pub.get("authorized") is not True:
            raise SpeckleClientError(
                "unauthorized",
                f"Not authorized to publish to project {project_id!r}: {can_pub.get('message') or can_pub.get('code') or 'forbidden'}",
                status_code=403,
            )
        accepted_types = [str(t).strip().lower() for t in (proj_info.get("acceptedIngestionFileTypes") or [])]
        if "3dm" not in accepted_types:
            raise SpeckleClientError(
                "unsupported_file_type",
                f"Project {project_id!r} does not accept .3dm ingestion ({accepted_types!r})",
            )

        rem_model = _ensure_deadline(eff_deadline, stage="model_lookup")
        remote_model = await _await_with_deadline(
            client.get_model(project_id=project_id, model_id=model_id, timeout_seconds=min(30.0, rem_model)),
            eff_deadline,
            stage="model_lookup",
        )
        if str(remote_model.get("name") or "") != str(reg_entry.get("name") or ""):
            raise SpeckleClientError(
                "staging_model_renamed",
                f"Registered staging model {model_id!r} name mismatch: remote {remote_model.get('name')!r} != registered {reg_entry.get('name')!r}",
                status_code=409,
            )

        if expected_head:
            rem_head = _ensure_deadline(eff_deadline, stage="head_version_check")
            head_versions = await _await_with_deadline(
                client.list_versions(
                    project_id=project_id,
                    model_id=model_id,
                    limit=1,
                    timeout_seconds=min(30.0, rem_head),
                ),
                eff_deadline,
                stage="head_version_check",
            )
            live_head = str(head_versions[0].get("id") or "") if head_versions else ""
            if live_head != expected_head:
                raise SpeckleClientError(
                    "head_changed",
                    f"Model head moved before publish (expected {expected_head!r}, got {live_head!r})",
                    status_code=409,
                )

        reserved_base, reserved_msg = format_publish_message(op_id, raw_message)
        attempt_nonce = secrets.token_hex(4)
        upload_name = f"rook-op_{opaque_key(f'{storage.principal_key}:{op_id}:{attempt_nonce}', length=16)}.3dm"

        custody_record = {
            "session": custody_assertions.get("session") or routed_session,
            "routedSession": routed_session,
            "hostGenerationId": custody.host_generation_id,
            "documentSerialNumber": custody.document_serial_number,
            "localDocId": custody.local_doc_id,
        }
        ledger: dict[str, Any] = {
            "schemaVersion": PUBLISH_LEDGER_SCHEMA_VERSION,
            "operationId": op_id,
            "principalKey": storage.principal_key,
            "userId": storage.user_id,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "modelName": reg_entry["name"],
            "source": source,
            "intentFingerprint": intent_fp,
            "expectedHeadVersionId": expected_head,
            "custody": custody_record,
            "reservedBaseMessage": reserved_base,
            "reservedMessage": reserved_msg,
            "uploadFileName": upload_name,
            "cleanupPending": True,
            "indeterminatePrepare": True,
            "state": "preparing",
            "backlinkCompleted": False,
            "createdAtUtc": _now_utc(),
            "updatedAtUtc": _now_utc(),
        }
        _save_ledger(storage, ledger)

        prepare_req = _build_prepare_request(
            ids=ids,
            exclude_references=eff_exclude_refs,
            doc_units=custody.units,
            dry_run=False,
            staging_dir=storage.tmp_dir,
            file_name=upload_name,
        )

        staged_file_path = storage.tmp_dir / upload_name
        try:
            _ensure_deadline(eff_deadline, stage="native_prepare_publish")
            prep_data = dict(
                await _await_with_deadline(
                    bridge.call_pinned(
                        "/speckle/prepare-publish",
                        method="POST",
                        data=prepare_req,
                        indeterminate_on_transport_error=True,
                    ),
                    eff_deadline,
                    stage="native_prepare_publish",
                )
            )
            file_path_str = str(prep_data.get("filePath") or "")
            assert_contained_regular_file(Path(file_path_str), storage.speckle_root)
            staged_file_path = Path(file_path_str)
            if staged_file_path.resolve() != (storage.tmp_dir / upload_name).resolve():
                raise SpeckleClientError(
                    "invalid_staging_path",
                    "Native prepare-publish returned unexpected staging file location",
                )

            elements, upstream_refs, graphroots_summary, owned_targets = await _await_with_deadline(
                asyncio.to_thread(
                    _harvest_provenance_from_prepare,
                    prep_data,
                    gh2_storage_root=gh2_storage_root,
                    deadline=eff_deadline,
                ),
                eff_deadline,
                stage="gh2_provenance_harvest",
            )
            ledger.update(
                {
                    "state": "prepared",
                    "indeterminatePrepare": False,
                    "fileSizeBytes": int(prep_data["fileSizeBytes"]),
                    "fileSha256": str(prep_data["fileSha256"]),
                    "selectionStateDigest": str(prep_data["selectionStateDigest"]),
                    "docUnits": str(prep_data.get("docUnits") or custody.units),
                    "objectCount": int(prep_data.get("objectCount") or len(prep_data.get("objects") or [])),
                    "definitionMemberCount": int(
                        prep_data.get("definitionMemberCount") or len(prep_data.get("definitionMembers") or [])
                    ),
                    "excludedObjects": list(prep_data.get("excludedObjects") or []),
                    "elements": elements,
                    "upstreamReferences": upstream_refs,
                    "graphRoots": graphroots_summary,
                    "gh2BacklinkTargets": owned_targets,
                    "updatedAtUtc": _now_utc(),
                }
            )
            _save_ledger(storage, ledger)

            rem_gen = _ensure_deadline(eff_deadline, stage="generate_file_upload_url")
            upload_info = await _await_with_deadline(
                client.generate_file_upload_url(
                    project_id=project_id,
                    file_name=upload_name,
                    timeout_seconds=min(30.0, rem_gen),
                ),
                eff_deadline,
                stage="generate_file_upload_url",
            )
            ledger["state"] = "upload_started"
            ledger["fileId"] = str(upload_info["fileId"])
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)

            # Pre-PUT freshness gate: (1) remote head check, (2) native dry-run digest check
            if expected_head:
                rem_prehead = _ensure_deadline(eff_deadline, stage="pre_put_head_check")
                head_versions = await _await_with_deadline(
                    client.list_versions(
                        project_id=project_id,
                        model_id=model_id,
                        limit=1,
                        timeout_seconds=min(30.0, rem_prehead),
                    ),
                    eff_deadline,
                    stage="pre_put_head_check",
                )
                live_head = str(head_versions[0].get("id") or "") if head_versions else ""
                if live_head != expected_head:
                    _removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
                    ledger.update(
                        {
                            "state": "failed_terminal",
                            "cleanupPending": still_present,
                            "errorCode": "head_changed",
                            "error": f"Model head moved before upload PUT (expected {expected_head!r}, got {live_head!r})",
                            "updatedAtUtc": _now_utc(),
                        }
                    )
                    if warnings:
                        ledger["warnings"] = warnings
                    _save_ledger(storage, ledger)
                    return _failed_response(ledger)

            _ensure_deadline(eff_deadline, stage="pre_put_dry_run_digest")
            dry_req = _build_prepare_request(
                ids=ids,
                exclude_references=eff_exclude_refs,
                doc_units=custody.units,
                dry_run=True,
            )
            dry_data = dict(
                await _await_with_deadline(
                    bridge.call_pinned(
                        "/speckle/prepare-publish",
                        method="POST",
                        data=dry_req,
                    ),
                    eff_deadline,
                    stage="pre_put_dry_run_digest",
                )
            )
            if str(dry_data.get("selectionStateDigest") or "") != str(ledger["selectionStateDigest"]):
                _removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
                ledger.update(
                    {
                        "state": "failed_terminal",
                        "cleanupPending": still_present,
                        "errorCode": "selection_changed_before_upload",
                        "error": "Rhino geometry, attributes, tables, or tolerances changed between prepare and upload; aborted before PUT.",
                        "updatedAtUtc": _now_utc(),
                    }
                )
                if warnings:
                    ledger["warnings"] = warnings
                _save_ledger(storage, ledger)
                return _failed_response(ledger)

            rem_put = _ensure_deadline(eff_deadline, stage="presigned_put_upload")
            etag = await _await_with_deadline(
                client.upload_file_to_presigned_url(
                    presigned_url=str(upload_info["url"]),
                    file_path=staged_file_path,
                    extra_headers=upload_info.get("additionalRequestHeaders") or (),
                    expected_size=int(ledger["fileSizeBytes"]),
                    expected_sha256=str(ledger["fileSha256"]),
                    timeout_seconds=min(30.0, rem_put),
                ),
                eff_deadline,
                stage="presigned_put_upload",
            )
            _removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
            ledger.update(
                {
                    "state": "put_completed",
                    "etag": etag,
                    "cleanupPending": still_present,
                    "updatedAtUtc": _now_utc(),
                }
            )
            if warnings:
                ledger["warnings"] = list(dict.fromkeys([*(ledger.get("warnings") or []), *warnings]))
            _save_ledger(storage, ledger)

            # Mark ingestion_submitting BEFORE invoking startFileIngestion so crash recovery searches history safely
            if _remaining_seconds(eff_deadline) <= 0.0:
                ledger.update(
                    {
                        "state": "failed_terminal",
                        "errorCode": "operation_timeout",
                        "error": f"Publish operation exceeded {MAX_PUBLISH_DEADLINE_SECONDS:.0f}s deadline before startFileIngestion",
                        "updatedAtUtc": _now_utc(),
                    }
                )
                _save_ledger(storage, ledger)
                return _failed_response(ledger)
            ledger["state"] = "ingestion_submitting"
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)

            try:
                rem_sub = _ensure_deadline(eff_deadline, stage="start_file_ingestion")
                ing = await _await_with_deadline(
                    client.start_file_ingestion(
                        project_id=project_id,
                        model_id=model_id,
                        file_id=str(ledger["fileId"]),
                        etag=etag,
                        timeout_seconds=min(30.0, rem_sub),
                    ),
                    eff_deadline,
                    stage="start_file_ingestion",
                )
            except SpeckleClientError as exc:
                ack_ing_id = str(getattr(exc, "_acknowledged_ingestion_id", "") or "").strip()
                if ack_ing_id:
                    ledger["state"] = "ingestion_started"
                    ledger["ingestionId"] = ack_ing_id
                    ledger["updatedAtUtc"] = _now_utc()
                    _save_ledger(storage, ledger)
                    exc.extra["operationId"] = op_id
                    exc.extra["reconcileCommand"] = _build_reconcile_command(
                        storage.canonical_origin,
                        project_id,
                        model_id,
                        op_id,
                        user_id=storage.user_id,
                    )
                    raise
                if getattr(exc, "_post_submission_error", False):
                    if exc.code == "unauthorized":
                        exc.extra["operationId"] = op_id
                        exc.extra["reconcileCommand"] = _build_reconcile_command(
                            storage.canonical_origin,
                            project_id,
                            model_id,
                            op_id,
                            user_id=storage.user_id,
                        )
                        raise
                    return _pending_response(
                        ledger,
                        reason="ingestion_submission_indeterminate",
                        user_id=storage.user_id,
                    )
                # Mark failed_terminal ONLY on confirmed pre-execution rejections (auth, validation, HTTP 4xx, explicit model not-found)
                extra_map = exc.extra if isinstance(exc.extra, Mapping) else {}
                gql_code = str(extra_map.get("graphqlCode") or "")
                http_st = extra_map.get("httpStatus")
                confirmed_rejection = not exc.retryable and (
                    exc.code in {"unauthorized", "invalid_input"}
                    or (exc.code == "not_found" and gql_code in {"BRANCH_NOT_FOUND", "MODEL_NOT_FOUND"})
                    or (http_st is not None and int(http_st) in {400, 401, 403, 404, 409, 422})
                    or (http_st is None and exc.status_code in {400, 401, 403, 404, 409, 422} and exc.code != "not_found")
                )
                if confirmed_rejection:
                    ledger["state"] = "failed_terminal"
                    ledger["errorCode"] = exc.code
                    ledger["error"] = str(exc)
                    ledger["updatedAtUtc"] = _now_utc()
                    _save_ledger(storage, ledger)
                    return _failed_response(ledger)
                reason = "deadline_exceeded" if exc.code == "operation_timeout" else "ingestion_submission_indeterminate"
                return _pending_response(ledger, reason=reason, user_id=storage.user_id)
            ledger["state"] = "ingestion_started"
            ledger["ingestionId"] = str(ing["id"])
            ledger["updatedAtUtc"] = _now_utc()
            _save_ledger(storage, ledger)

            return await _reconcile_locked(
                storage=storage,
                client=client,
                ledger=ledger,
                backlink_gh2=True,
                deadline=eff_deadline,
                gh2_storage_root=gh2_storage_root,
                poll_seconds=min(wait_timeout, _remaining_seconds(eff_deadline)),
                project_access_verified=True,
            )
        except Exception as exc:
            # Always sweep temp .3dm/.tmp.* when pre-PUT or PUT raises (post-PUT already cleaned up)
            if ledger.get("state") in {"preparing", "prepared", "upload_started"}:
                removed_final, still_present, warnings = _sweep_temp_artifacts(storage, upload_name)
                if warnings:
                    ledger["warnings"] = list(dict.fromkeys([*(ledger.get("warnings") or []), *warnings]))
                confirmed_pre_create_rejection = (
                    ledger.get("state") == "preparing"
                    and isinstance(exc, SpeckleClientError)
                    and not exc.retryable
                    and exc.code not in {"indeterminate_mutation", "operation_timeout"}
                )
                if confirmed_pre_create_rejection:
                    ledger["state"] = "failed_terminal"
                    ledger["errorCode"] = exc.code
                    ledger["error"] = str(exc)
                    ledger["indeterminatePrepare"] = False
                    ledger["cleanupPending"] = still_present
                elif ledger.get("indeterminatePrepare"):
                    if removed_final and not still_present:
                        ledger["indeterminatePrepare"] = False
                        ledger["cleanupPending"] = False
                    else:
                        ledger["cleanupPending"] = True
                else:
                    ledger["cleanupPending"] = still_present
                ledger["updatedAtUtc"] = _now_utc()
                try:
                    _save_ledger(storage, ledger)
                except OSError:
                    pass
            raise
    finally:
        op_lock.release()


async def reconcile_cli_operation(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient,
    project_id: str,
    model_id: str,
    operation_id: str,
    backlink_gh2: bool = True,
    gh2_storage_root: Path | None = None,
) -> dict[str, Any]:
    """Reconcile an existing publish operation from the `rook-mcp speckle reconcile` CLI."""
    deadline = time.monotonic() + MAX_PUBLISH_DEADLINE_SECONDS
    op_id = validate_operation_id(operation_id)

    rem_auth = _ensure_deadline(deadline, stage="reconcile_active_user")
    await _await_with_deadline(
        client.get_active_user(timeout_seconds=min(30.0, rem_auth)),
        deadline,
        stage="reconcile_active_user",
    )
    if not storage.user_id:
        raise SpeckleClientError("unauthorized", "Speckle principal has no resolved userId", status_code=401)

    ledger_path = storage.op_ledger_path(op_id)
    if not storage.speckle_root.exists() or not ledger_path.is_file():
        raise SpeckleClientError(
            "operation_not_found",
            f"No publish ledger found for operation_id={op_id!r}",
            status_code=404,
        )

    op_lock = await _acquire_op_lock_async(
        storage, op_id, timeout_seconds=min(5.0, _remaining_seconds(deadline))
    )
    try:
        assert_contained_regular_file(ledger_path, storage.speckle_root)
        ledger = read_json_file(ledger_path, storage.speckle_root)
        _verify_existing_ledger_conflict(
            ledger,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            intent_fingerprint=None,
            custody_assertions=None,
        )
        return await _reconcile_locked(
            storage=storage,
            client=client,
            ledger=ledger,
            backlink_gh2=backlink_gh2,
            deadline=deadline,
            gh2_storage_root=gh2_storage_root,
            poll_seconds=0.0,
        )
    finally:
        op_lock.release()
