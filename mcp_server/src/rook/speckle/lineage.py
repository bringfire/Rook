"""GraphRoots-vocabulary sidecar builder and strictly read-only lineage inspection."""

from __future__ import annotations

import re
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping, Sequence

from .client import SpeckleClient, SpeckleClientError
from .paths import (
    atomic_write_json,
    read_json_file,
    validate_operation_id,
)
from .principals import PrincipalStorage, get_revocation


def _exact_marker_present(message: Any, operation_id: str) -> bool:
    if not isinstance(message, str) or not message:
        return False
    pattern = re.compile(rf"(?:^|\s)rook-op:{re.escape(operation_id)}(?:$|\s)")
    return pattern.search(message) is not None


def build_graphroots_computational_record(
    *,
    gh_document_id: str,
    document_hash: str,
    graphroots_document_id: str | None = None,
    graphroots_version_id: str | None = None,
    nodes: Sequence[Mapping[str, Any]] = (),
    ports: Sequence[Mapping[str, Any]] = (),
    edges: Sequence[Mapping[str, Any]] = (),
    libraries: Sequence[Mapping[str, Any]] = (),
    captured_inputs: Mapping[str, Any] | None = None,
    gh_state_hash: str | None = None,
    caller_trace_id: str | None = None,
    solve_readiness_receipt: str | None = None,
    accepted_payload_digest: str | None = None,
) -> dict[str, Any]:
    """Build GraphRoots-vocabulary computational provenance using exact upstream equality keys.

    Equality keys aligned with GraphRootsApi/docs/graph-model.md:
    - Document/Version: `(documentId, versionId)` or `graphRootsVersionState: "unsaved_local"`
    - Nodes: `nodeInstanceId` distinct from `componentTypeGuid`
    - Ports: `(versionId, portId)`
    - Edges: `(versionId, sourcePortId, targetPortId)`
    - Libraries: `(origin, libraryId, version, assemblyVersion)` (nullable `assemblyVersion`)
    """
    if graphroots_document_id and graphroots_version_id:
        doc_version: dict[str, Any] = {
            "graphRootsVersionState": "versioned",
            "documentId": graphroots_document_id,
            "versionId": graphroots_version_id,
            "ghDocumentId": gh_document_id,
            "documentHash": document_hash,
        }
    else:
        doc_version = {
            "graphRootsVersionState": "unsaved_local",
            "ghDocumentId": gh_document_id,
            "documentHash": document_hash,
        }

    norm_nodes = [
        {
            "nodeInstanceId": str(n["nodeInstanceId"]),
            "componentTypeGuid": str(n["componentTypeGuid"]),
            "name": n.get("name"),
        }
        for n in nodes
    ]
    norm_ports = [
        {
            "versionId": p.get("versionId", graphroots_version_id),
            "portId": str(p["portId"]),
            "nodeInstanceId": str(p.get("nodeInstanceId", "")),
            "direction": p.get("direction"),
        }
        for p in ports
    ]
    norm_edges = [
        {
            "versionId": e.get("versionId", graphroots_version_id),
            "sourcePortId": str(e["sourcePortId"]),
            "targetPortId": str(e["targetPortId"]),
        }
        for e in edges
    ]
    norm_libs = [
        {
            "origin": str(lib["origin"]),
            "libraryId": str(lib["libraryId"]),
            "version": str(lib["version"]),
            "assemblyVersion": (
                None
                if lib.get("assemblyVersion") is None
                else str(lib["assemblyVersion"])
            ),
        }
        for lib in libraries
    ]

    record: dict[str, Any] = {
        "documentVersion": doc_version,
        "nodes": norm_nodes,
        "ports": norm_ports,
        "edges": norm_edges,
        "libraries": norm_libs,
        "capturedInputs": dict(captured_inputs or {}),
        "rookExecution": {
            "callerTraceId": caller_trace_id,
            "solveReadinessReceipt": solve_readiness_receipt,
            "acceptedPayloadDigest": accepted_payload_digest,
        },
    }
    if gh_state_hash:
        record["ghStateHash"] = {
            "value": gh_state_hash,
            "status": "proposal_stage",
        }
    return record


def build_lineage_sidecar(
    *,
    storage: PrincipalStorage,
    operation_id: str,
    project_id: str,
    model_id: str,
    version_id: str | None,
    payload_format: str,
    units: str | None = None,
    parent_version_id: str | None = None,
    root_object_id: str | None = None,
    payload_correspondence_state: str | None = None,
    upstream_references: Sequence[Mapping[str, Any]] = (),
    elements: Sequence[Mapping[str, Any]] = (),
    graphroots: Mapping[str, Any] | None = None,
) -> dict[str, Any]:
    """Assemble a principal-scoped Rook × Speckle × GraphRoots provenance sidecar."""
    valid_op = validate_operation_id(operation_id)
    speckle_section: dict[str, Any] = {
        "canonicalOrigin": storage.canonical_origin,
        "projectId": project_id,
        "modelId": model_id,
        "versionId": version_id,
        "payloadFormat": payload_format,
        "units": units,
        "upstreamReferences": list(upstream_references),
    }
    if parent_version_id is not None:
        speckle_section["parentVersionId"] = parent_version_id
    if payload_format == "graphql_legacy" and root_object_id is not None:
        speckle_section["rootObjectId"] = root_object_id
    if payload_correspondence_state is not None:
        speckle_section["payloadCorrespondenceState"] = payload_correspondence_state

    sidecar: dict[str, Any] = {
        "schemaVersion": "rook-speckle-lineage-v1",
        "operationId": valid_op,
        "principalKey": storage.principal_key,
        "createdAtUtc": datetime.now(timezone.utc).isoformat(),
        "speckle": speckle_section,
        "elements": list(elements),
    }
    if graphroots is not None:
        sidecar["graphRoots"] = dict(graphroots)
    return sidecar


def write_lineage_sidecar(
    storage: PrincipalStorage,
    sidecar: Mapping[str, Any],
) -> Path:
    """Atomically persist a lineage sidecar under the principal partition."""
    storage.ensure_dirs()
    op_id = validate_operation_id(str(sidecar["operationId"]))
    speckle = sidecar["speckle"]
    path = storage.lineage_sidecar_path(
        str(speckle["projectId"]),
        str(speckle["modelId"]),
        op_id,
    )
    atomic_write_json(path, sidecar, storage.speckle_root)
    return path


async def inspect_lineage(
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    operation_id: str,
    client: SpeckleClient | None = None,
    require_online_auth: bool = False,
) -> dict[str, Any]:
    """Strictly read-only inspection of local sidecar, operation ledger, and optional remote marker."""
    valid_op = validate_operation_id(operation_id)

    if client is None:
        if require_online_auth:
            raise SpeckleClientError(
                "unauthorized",
                "require_online_auth=true cannot inspect derived local state while offline",
                status_code=401,
            )
        if get_revocation(storage, project_id=project_id) is not None:
            raise SpeckleClientError(
                "unauthorized",
                f"Access to project {project_id!r} was revoked for this principal",
                status_code=403,
            )

    sidecar_path = storage.lineage_sidecar_path(project_id, model_id, valid_op)
    ledger_path = storage.op_ledger_path(valid_op)

    sidecar: dict[str, Any] | None = None
    ledger: dict[str, Any] | None = None

    if sidecar_path.exists():
        sidecar = read_json_file(sidecar_path, storage.speckle_root)
        if sidecar.get("principalKey") != storage.principal_key:
            raise SpeckleClientError("unauthorized", "Sidecar belongs to a different principal", status_code=403)
    if ledger_path.exists():
        candidate_ledger = read_json_file(ledger_path, storage.speckle_root)
        if candidate_ledger.get("principalKey") != storage.principal_key:
            raise SpeckleClientError("unauthorized", "Operation ledger belongs to a different principal", status_code=403)
        # Only expose ledger records matching the requested project_id and model_id
        if (
            candidate_ledger.get("projectId") == project_id
            and candidate_ledger.get("modelId") == model_id
        ):
            ledger = candidate_ledger

    if client is None:
        state = "verified_offline_cache" if sidecar is not None else (
            str(ledger.get("state", "pending_reconciliation")) if ledger is not None else "not_found"
        )
        return {
            "operationId": valid_op,
            "principalKey": storage.principal_key,
            "authorizationState": "unverified_offline",
            "reconciliationState": state,
            "stale": "unknown",
            "staleReason": "unverified_offline",
            "sidecar": sidecar,
            "ledgerSummary": {"state": ledger.get("state")} if ledger else None,
        }

    # Online read-only check against paginated remote versions on the model (never writes to disk)
    page = await client.list_versions_paginated(
        project_id=project_id, model_id=model_id, limit=50, max_pages=4
    )
    versions = page["items"]
    scan_truncated = bool(page["truncated"])

    marker_matches = [
        v for v in versions if _exact_marker_present(v.get("message"), valid_op)
    ]
    if len(marker_matches) > 1:
        return {
            "operationId": valid_op,
            "principalKey": storage.principal_key,
            "authorizationState": "verified_online",
            "reconciliationState": "ambiguous_remote_markers",
            "scanTruncated": scan_truncated,
            "stale": "unknown",
            "staleReason": "ambiguous_remote_markers",
            "remoteMatchedVersion": None,
            "sidecar": sidecar,
            "ledgerSummary": {"state": ledger.get("state")} if ledger else None,
        }

    remote_match = marker_matches[0] if len(marker_matches) == 1 else None

    if sidecar is not None:
        recorded_ver = (sidecar.get("speckle") or {}).get("versionId")
        head_ver = versions[0].get("id") if versions else None
        recorded_obj = (
            next((v for v in versions if v.get("id") == recorded_ver), None)
            if recorded_ver
            else None
        )

        if remote_match is not None and recorded_ver and remote_match.get("id") != recorded_ver:
            return {
                "operationId": valid_op,
                "principalKey": storage.principal_key,
                "authorizationState": "verified_online",
                "reconciliationState": "conflicting_remote_evidence",
                "scanTruncated": scan_truncated,
                "stale": "unknown",
                "staleReason": "sidecar_marker_version_mismatch",
                "remoteMatchedVersion": remote_match,
                "sidecar": sidecar,
            }

        if not recorded_ver or recorded_obj is None:
            return {
                "operationId": valid_op,
                "principalKey": storage.principal_key,
                "authorizationState": "verified_online",
                "reconciliationState": (
                    "unverified_remote_truncated" if scan_truncated else "remote_version_not_found"
                ),
                "scanTruncated": scan_truncated,
                "stale": "unknown",
                "staleReason": (
                    "remote_scan_truncated" if scan_truncated else "remote_version_not_found"
                ),
                "remoteMatchedVersion": remote_match,
                "sidecar": sidecar,
            }

        if not _exact_marker_present(recorded_obj.get("message"), valid_op):
            return {
                "operationId": valid_op,
                "principalKey": storage.principal_key,
                "authorizationState": "verified_online",
                "reconciliationState": "marker_missing_on_recorded_version",
                "scanTruncated": scan_truncated,
                "stale": "unknown",
                "staleReason": "marker_missing_on_recorded_version",
                "remoteMatchedVersion": None,
                "sidecar": sidecar,
            }

        is_stale: bool | str = "unknown"
        stale_reason: str | None = "head_version_unavailable"
        if head_ver and recorded_ver:
            if head_ver != recorded_ver:
                is_stale = True
                stale_reason = "upstream_version_advanced"
            else:
                is_stale = False
                stale_reason = None

        res = {
            "operationId": valid_op,
            "principalKey": storage.principal_key,
            "authorizationState": "verified_online",
            "reconciliationState": "verified",
            "scanTruncated": scan_truncated,
            "stale": is_stale,
            "staleReason": stale_reason,
            "remoteMatchedVersion": recorded_obj,
            "sidecar": sidecar,
        }
        correspondence = (sidecar.get("speckle") or {}).get("payloadCorrespondenceState")
        if correspondence is not None:
            res["payloadCorrespondenceState"] = correspondence
        return res

    if remote_match is not None:
        return {
            "operationId": valid_op,
            "principalKey": storage.principal_key,
            "authorizationState": "verified_online",
            "reconciliationState": "committed_remote_sidecar_pending",
            "scanTruncated": scan_truncated,
            "stale": "unknown",
            "staleReason": "sidecar_pending_repair",
            "remoteMatchedVersion": remote_match,
            "sidecar": None,
            "ledgerSummary": {"state": ledger.get("state")} if ledger else None,
        }

    if ledger is not None:
        return {
            "operationId": valid_op,
            "principalKey": storage.principal_key,
            "authorizationState": "verified_online",
            "reconciliationState": (
                "unverified_remote_truncated"
                if scan_truncated
                else str(ledger.get("state") or "pending_reconciliation")
            ),
            "scanTruncated": scan_truncated,
            "stale": "unknown",
            "staleReason": "remote_commit_not_observed",
            "remoteMatchedVersion": None,
            "sidecar": None,
            "ledgerSummary": {"state": ledger.get("state")},
        }

    return {
        "operationId": valid_op,
        "principalKey": storage.principal_key,
        "authorizationState": "verified_online",
        "reconciliationState": "unverified_remote_truncated" if scan_truncated else "not_found",
        "scanTruncated": scan_truncated,
        "stale": "unknown",
        "staleReason": "no_sidecar_or_ledger",
        "remoteMatchedVersion": None,
        "sidecar": None,
    }
