"""Read-only GH2 <-> Rhino provenance and staleness evaluation."""

from __future__ import annotations

import hashlib
import os
import uuid
from pathlib import Path
from typing import Any

from . import ledger
from .models import parse_provenance_stamp


def _norm_guid(raw: Any) -> str:
    if not isinstance(raw, str) or not raw.strip():
        return ""
    try:
        return str(uuid.UUID(raw.strip()))
    except ValueError:
        return raw.strip().lower()


def _norm_path(raw: Any) -> str:
    if not isinstance(raw, str) or not raw.strip():
        return ""
    return os.path.normpath(raw.strip()).replace("\\", "/").rstrip("/").lower()


def compute_file_sha256(path_str: str | None) -> str | None:
    if not isinstance(path_str, str) or not path_str.strip():
        return None
    p = Path(path_str)
    if not p.is_file():
        return None
    h = hashlib.sha256()
    with p.open("rb") as fh:
        while True:
            chunk = fh.read(65536)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def check_source_file_matches(exec_rec: dict[str, Any]) -> bool | None:
    """
    Compare current file bytes at sourceFilePath against recorded sourceFileSha256.
    Returns:
      - None if versionBasis == 'canonical_live_graph' or sourceFilePath/Sha256 is unset
      - True if bytes SHA-256 matches
      - False if file is missing or modified
    """
    basis = exec_rec.get("versionBasis")
    src_path = exec_rec.get("sourceFilePath")
    expected_sha = exec_rec.get("sourceFileSha256")
    if basis == "canonical_live_graph" or not src_path or not expected_sha:
        return None
    actual_sha = compute_file_sha256(src_path)
    if actual_sha is None:
        return False
    return actual_sha.lower() == str(expected_sha).lower()


def _index_live_data(live_data: dict[str, Any] | None) -> tuple[
    dict[str, dict[str, Any]],
    dict[str, dict[str, Any]],
    dict[tuple[str, str, str], list[dict[str, Any]]],
    dict[str, dict[str, Any]],
]:
    if not isinstance(live_data, dict):
        return {}, {}, {}, {}

    objects_by_guid: dict[str, dict[str, Any]] = {}
    for obj in live_data.get("objects") or []:
        if isinstance(obj, dict) and obj.get("rhinoObjectGuid"):
            objects_by_guid[_norm_guid(obj["rhinoObjectGuid"])] = obj

    refs_by_guid: dict[str, dict[str, Any]] = {}
    for rf in live_data.get("rhinoRefs") or []:
        if isinstance(rf, dict) and rf.get("rhinoObjectGuid"):
            refs_by_guid[_norm_guid(rf["rhinoObjectGuid"])] = rf

    bake_owners: dict[tuple[str, str, str], list[dict[str, Any]]] = {}
    for bk_entry in live_data.get("bakeKeys") or []:
        if not isinstance(bk_entry, dict):
            continue
        key = (
            _norm_guid(bk_entry.get("docId")),
            _norm_guid(bk_entry.get("sourceParamId")),
            str(bk_entry.get("bakeKey") or ""),
        )
        bake_owners[key] = list(bk_entry.get("aliveOwners") or [])

    docs_by_id: dict[str, dict[str, Any]] = {}
    for doc_entry in live_data.get("documents") or []:
        if isinstance(doc_entry, dict) and doc_entry.get("docIdentity"):
            for raw_key in (doc_entry.get("docIdentity"), doc_entry.get("resolvedForDocIdentity")):
                dk = _norm_guid(raw_key)
                if dk:
                    prev = docs_by_id.get(dk)
                    if prev is None or (not prev.get("isLoaded") and doc_entry.get("isLoaded")):
                        docs_by_id[dk] = doc_entry
            for rf in doc_entry.get("rhinoRefs") or []:
                if isinstance(rf, dict) and rf.get("rhinoObjectGuid"):
                    rk = _norm_guid(rf["rhinoObjectGuid"])
                    if rk not in refs_by_guid:
                        refs_by_guid[rk] = {
                            "rhinoObjectGuid": rk,
                            "exists": bool(rf.get("existsInActiveDoc")),
                            "geometrySha256": rf.get("geometrySha256"),
                        }

    return objects_by_guid, refs_by_guid, bake_owners, docs_by_id


def _resolve_live_doc_state(
    exec_rec: dict[str, Any],
    docs_by_id: dict[str, dict[str, Any]],
) -> dict[str, Any] | None:
    doc_state = docs_by_id.get(_norm_guid(exec_rec.get("gh2DocIdentity")))
    if isinstance(doc_state, dict) and doc_state.get("isLoaded"):
        return doc_state

    target_path = _norm_path(exec_rec.get("sourceFilePath"))
    if target_path:
        path_matches: list[dict[str, Any]] = []
        seen_live_ids: set[str] = set()
        for cand in docs_by_id.values():
            if not isinstance(cand, dict) or not cand.get("isLoaded"):
                continue
            live_id = _norm_guid(cand.get("docIdentity"))
            if not live_id or live_id in seen_live_ids:
                continue
            seen_live_ids.add(live_id)
            if _norm_path(cand.get("sourceFilePath")) == target_path:
                path_matches.append(cand)
        if len(path_matches) == 1:
            return path_matches[0]
        if len(path_matches) > 1:
            return None

    return doc_state


def _has_active_newer_bake_owner(
    artifact: dict[str, Any],
    bake_owners: dict[tuple[str, str, str], list[dict[str, Any]]],
    effective_exec: dict[str, Any],
    *,
    storage_root: Any = None,
) -> bool:
    bake_key = artifact.get("bakeKey")
    if not isinstance(bake_key, str) or not bake_key:
        return False
    key = (
        _norm_guid(artifact.get("gh2DocIdentity")),
        _norm_guid(artifact.get("sourceParamId")),
        bake_key,
    )
    owners = bake_owners.get(key)
    if not owners:
        return False

    eff_exec = _norm_guid(effective_exec.get("executionId"))
    eff_utc = str(effective_exec.get("createdUtc") or "")
    eff_hg = effective_exec.get("hostGenerationId")
    eff_order = (eff_utc, eff_exec) if eff_exec else None
    sup_by = _norm_guid(artifact.get("supersededByExecutionId"))
    art_guid = _norm_guid(artifact.get("rhinoObjectGuid"))

    candidate_exec_ids = [
        _norm_guid(owner.get("exec"))
        for owner in owners
        if isinstance(owner, dict) and _norm_guid(owner.get("exec"))
    ]
    if eff_exec and eff_exec not in candidate_exec_ids:
        candidate_exec_ids.append(eff_exec)
    order_map = ledger.lookup_execution_order_map(candidate_exec_ids, storage_root=storage_root) if candidate_exec_ids else {}
    if eff_exec in order_map and not eff_utc:
        eff_order = (order_map[eff_exec][0], order_map[eff_exec][1])
        eff_hg = eff_hg or order_map[eff_exec][2]

    for owner in owners:
        if not isinstance(owner, dict):
            continue
        o_exec = _norm_guid(owner.get("exec"))
        o_guid = _norm_guid(owner.get("rhinoObjectGuid"))
        if o_exec:
            if sup_by and o_exec == sup_by:
                return True
            o_info = order_map.get(o_exec)
            if o_info is not None and eff_order is not None:
                o_utc, o_id, o_hg = o_info
                if eff_hg and o_hg and eff_hg != o_hg:
                    continue
                if (o_utc, o_id) > eff_order:
                    return True
                continue
            if o_exec != eff_exec:
                return True
        if not o_exec and o_guid and o_guid != art_guid:
            return True
    return False


def _collect_live_doc_stale_reasons(
    doc_state: dict[str, Any],
    exec_rec: dict[str, Any],
    refs_by_guid: dict[str, dict[str, Any]],
) -> list[str]:
    reasons: list[str] = []
    live_ver = _norm_guid(doc_state.get("versionId"))
    rec_ver = _norm_guid(exec_rec.get("versionId"))
    if live_ver and rec_ver and live_ver != rec_ver:
        reasons.append("gh2_graph_version_changed")

    live_inputs = str(doc_state.get("inputsDigestSha256") or "")
    rec_inputs = str(exec_rec.get("inputsDigestSha256") or "")
    if live_inputs and rec_inputs and live_inputs != rec_inputs:
        reasons.append("gh2_inputs_changed")

    for rec_ref in exec_rec.get("rhinoRefs") or []:
        if not isinstance(rec_ref, dict):
            continue
        r_guid = _norm_guid(rec_ref.get("rhinoObjectGuid"))
        if not r_guid:
            continue
        was_present = bool(rec_ref.get("existsInActiveDoc"))
        prev_sha = rec_ref.get("geometrySha256")
        live_ref = refs_by_guid.get(r_guid)
        now_present = bool(live_ref and live_ref.get("exists"))
        now_sha = live_ref.get("geometrySha256") if live_ref else None
        if (was_present and not now_present) or (not was_present and now_present) or (
            prev_sha and now_sha and str(prev_sha).lower() != str(now_sha).lower()
        ):
            if "rhino_ref_geometry_changed" not in reasons:
                reasons.append("rhino_ref_geometry_changed")
    return reasons


def evaluate_object_provenance(
    rhino_object_guid: str,
    *,
    live_obj: dict[str, Any] | None,
    refs_by_guid: dict[str, dict[str, Any]],
    bake_owners: dict[tuple[str, str, str], list[dict[str, Any]]],
    docs_by_id: dict[str, dict[str, Any]],
    live_verified: bool,
    live_rhino_doc_serial: int | None = None,
    live_host_generation_id: str | None = None,
    fallback_reason: str | None = None,
    expected_artifact_id: str | None = None,
    storage_root: Any = None,
) -> dict[str, Any]:
    norm_guid = _norm_guid(rhino_object_guid)
    norm_expected_aid = _norm_guid(expected_artifact_id)
    parsed_stamp: dict[str, Any] | None = None
    if isinstance(live_obj, dict):
        ps = live_obj.get("parsedStamp")
        if isinstance(ps, dict):
            parsed_stamp = ps
        elif isinstance(live_obj.get("rawStamp"), str):
            parsed_stamp = parse_provenance_stamp(live_obj.get("rawStamp"))

    artifact: dict[str, Any] | None = None
    exec_rec: dict[str, Any] | None = None
    match_source = "unknown_not_tracked"
    db_exists = True

    if norm_expected_aid:
        artifact, exec_rec, db_exists = ledger.lookup_artifact(
            artifact_id=norm_expected_aid,
            storage_root=storage_root,
        )
        if artifact is not None and exec_rec is not None:
            stored_guid = _norm_guid(artifact.get("rhinoObjectGuid"))
            if parsed_stamp is not None and _norm_guid(parsed_stamp.get("aid")) == norm_expected_aid:
                match_source = "userstring_aid" if stored_guid == norm_guid else "userstring_copy"
            elif parsed_stamp is None:
                match_source = "guid_ledger"
            else:
                match_source = "expected_aid_ledger"
        else:
            return {
                "rhinoObjectGuid": norm_guid,
                "artifactId": norm_expected_aid,
                "status": "unknown_ledger_missing" if not db_exists else "unknown_not_tracked",
                "matchSource": "expected_aid_missing_ledger",
                "reasons": ["provenance_ledger_not_initialized" if not db_exists else "artifact_not_in_ledger"],
                "supersededInLedger": False,
                "supersededByExecutionId": None,
                "fileMatches": None,
                **({"stampPointer": parsed_stamp} if parsed_stamp is not None else {}),
            }
    elif parsed_stamp is not None:
        artifact, exec_rec, db_exists = ledger.lookup_artifact(
            artifact_id=parsed_stamp["aid"],
            storage_root=storage_root,
        )
        if artifact is not None and exec_rec is not None:
            stored_guid = _norm_guid(artifact.get("rhinoObjectGuid"))
            match_source = "userstring_aid" if stored_guid == norm_guid else "userstring_copy"
        else:
            return {
                "rhinoObjectGuid": norm_guid,
                "status": "unknown_ledger_missing",
                "matchSource": "userstring_aid_missing_ledger",
                "reasons": ["ledger_missing_for_stamped_artifact" if db_exists else "provenance_ledger_not_initialized"],
                "supersededInLedger": False,
                "supersededByExecutionId": None,
                "fileMatches": None,
                "stampPointer": parsed_stamp,
            }
    else:
        artifact, exec_rec, db_exists = ledger.lookup_artifact(
            rhino_object_guid=norm_guid,
            storage_root=storage_root,
        )
        if artifact is not None and exec_rec is not None:
            match_source = "guid_ledger"
        else:
            return {
                "rhinoObjectGuid": norm_guid,
                "status": "unknown_ledger_missing" if not db_exists else "unknown_not_tracked",
                "matchSource": "unknown_not_tracked",
                "reasons": ["provenance_ledger_not_initialized" if not db_exists else "object_not_in_ledger"],
                "supersededInLedger": False,
                "supersededByExecutionId": None,
                "fileMatches": None,
            }

    superseded_by = artifact.get("supersededByExecutionId")
    deleted_by = artifact.get("deletedByExecutionId")
    superseded_in_ledger = bool(superseded_by)
    verified_by = artifact.get("verifiedByExecutionId")
    verifier_exec: dict[str, Any] | None = None
    if verified_by and not superseded_in_ledger and not deleted_by:
        verifier_exec, _ = ledger.lookup_execution_record(verified_by, storage_root=storage_root)
    effective_exec = verifier_exec or exec_rec
    file_matches = check_source_file_matches(effective_exec)

    base_out: dict[str, Any] = {
        "rhinoObjectGuid": norm_guid,
        "artifactId": artifact["artifactId"],
        "executionId": exec_rec["executionId"],
        "originExecutionId": exec_rec["executionId"],
        "originVersionId": exec_rec["versionId"],
        "verifiedByExecutionId": verified_by,
        "effectiveExecutionId": effective_exec["executionId"],
        "gh2DocIdentity": effective_exec["gh2DocIdentity"],
        "recordedVersionId": effective_exec["versionId"],
        "recordedVersionBasis": effective_exec["versionBasis"],
        "matchSource": match_source,
        "supersededInLedger": superseded_in_ledger,
        "supersededByExecutionId": superseded_by,
        "deletedByExecutionId": deleted_by,
        "stampedUserString": artifact["stampedUserString"],
        "stampError": artifact.get("stampError"),
        "fileMatches": file_matches,
    }
    if parsed_stamp is not None:
        base_out["stampPointer"] = parsed_stamp

    stale_reasons: list[str] = []

    if live_verified and isinstance(live_obj, dict):
        if not live_obj.get("exists"):
            rec_serial = effective_exec.get("rhinoDocSerial")
            if live_rhino_doc_serial is None or rec_serial is None:
                if file_matches is False:
                    return {
                        **base_out,
                        "status": "stale",
                        "reasons": ["rhino_doc_serial_unverified", "source_file_modified_or_missing"],
                    }
                return {
                    **base_out,
                    "status": "unknown_source_unloaded",
                    "reasons": ["rhino_doc_serial_unverified", "live_inputs_unverified"],
                }
            if int(live_rhino_doc_serial) != int(rec_serial):
                if file_matches is False:
                    return {
                        **base_out,
                        "status": "stale",
                        "reasons": ["different_active_rhino_doc", "source_file_modified_or_missing"],
                    }
                return {
                    **base_out,
                    "status": "unknown_source_unloaded",
                    "reasons": ["different_active_rhino_doc", "live_inputs_unverified"],
                }
            rec_host_gen = effective_exec.get("hostGenerationId")
            if rec_host_gen:
                if not live_host_generation_id:
                    return {
                        **base_out,
                        "status": "unknown_source_unloaded",
                        "reasons": ["rhino_host_generation_unverified", "live_inputs_unverified"],
                    }
                if str(live_host_generation_id) != str(rec_host_gen):
                    if file_matches is False:
                        return {
                            **base_out,
                            "status": "stale",
                            "reasons": ["different_active_rhino_doc", "source_file_modified_or_missing"],
                        }
                    return {
                        **base_out,
                        "status": "unknown_source_unloaded",
                        "reasons": ["different_active_rhino_doc", "live_inputs_unverified"],
                    }

            stale_reasons.append("object_deleted_in_rhino")
            if superseded_in_ledger or deleted_by:
                stale_reasons.append("superseded_by_rebake")
            return {
                **base_out,
                "status": "stale",
                "reasons": stale_reasons,
            }

        if norm_expected_aid:
            if parsed_stamp is not None:
                live_stamp_aid = _norm_guid(parsed_stamp.get("aid"))
                if live_stamp_aid != _norm_guid(artifact["artifactId"]):
                    stale_reasons.append("superseded_by_rebake" if (superseded_in_ledger or deleted_by) else "stamp_artifact_mismatch")
            elif superseded_in_ledger:
                latest_guid_art, _, _ = ledger.lookup_artifact(
                    rhino_object_guid=norm_guid,
                    storage_root=storage_root,
                )
                if (
                    latest_guid_art is not None
                    and _norm_guid(latest_guid_art.get("artifactId")) != _norm_guid(artifact["artifactId"])
                    and not latest_guid_art.get("deletedByExecutionId")
                ):
                    stale_reasons.append("superseded_by_rebake")

        if superseded_in_ledger and _has_active_newer_bake_owner(
            artifact, bake_owners, effective_exec, storage_root=storage_root
        ):
            if "superseded_by_rebake" not in stale_reasons:
                stale_reasons.append("superseded_by_rebake")

        expected_geom_sha = artifact.get("outputGeometrySha256")
        live_geom_sha = live_obj.get("liveOutputGeometrySha256")
        if expected_geom_sha and live_geom_sha and str(expected_geom_sha).lower() != str(live_geom_sha).lower():
            stale_reasons.append("output_geometry_modified")

        doc_state = _resolve_live_doc_state(effective_exec, docs_by_id)
        if isinstance(doc_state, dict) and doc_state.get("isLoaded"):
            for r in _collect_live_doc_stale_reasons(doc_state, effective_exec, refs_by_guid):
                if r not in stale_reasons:
                    stale_reasons.append(r)

            status = "stale" if stale_reasons else "fresh"
            return {
                **base_out,
                "status": status,
                "reasons": stale_reasons,
                "liveVersionId": doc_state.get("versionId"),
                "liveVersionBasis": doc_state.get("versionBasis"),
            }

        # Live RhinoDoc evaluated, but source GH2 document is not loaded in GH2
        if file_matches is False:
            stale_reasons.append("source_file_modified_or_missing")
        if stale_reasons:
            return {
                **base_out,
                "status": "stale",
                "reasons": stale_reasons,
            }
        reasons = ["gh2_document_not_loaded", "live_inputs_unverified"]
        return {
            **base_out,
            "status": "unknown_source_unloaded",
            "reasons": reasons,
        }

    # Offline evaluation (verify_live=False or fallback applied):
    # Do NOT infer deletion from historical deletedByExecutionId without checking the active RhinoDoc (Rhino Undo may have restored it).
    if file_matches is False:
        stale_reasons.append("source_file_modified_or_missing")
    if stale_reasons:
        return {
            **base_out,
            "status": "stale",
            "reasons": stale_reasons,
        }

    reasons: list[str] = []
    if fallback_reason:
        reasons.append(fallback_reason)
    reasons.append("live_inputs_unverified")
    if effective_exec.get("rhinoRefs"):
        reasons.append("rhino_refs_present_unverified")
    if effective_exec.get("versionBasis") == "canonical_live_graph":
        reasons.append("canonical_live_graph_unverified")
    return {
        **base_out,
        "status": "unknown_source_unloaded",
        "reasons": reasons,
    }


def evaluate_execution_staleness(
    execution_id: str,
    *,
    live_data: dict[str, Any] | None,
    live_verified: bool,
    fallback_reason: str | None = None,
    storage_root: Any = None,
) -> dict[str, Any]:
    exec_rec, artifacts, db_exists = ledger.lookup_execution(
        execution_id, include_preserved=True, storage_root=storage_root
    )
    if exec_rec is None:
        return {
            "executionId": _norm_guid(execution_id),
            "status": "unknown_ledger_missing" if not db_exists else "unknown_not_tracked",
            "reasons": ["provenance_ledger_not_initialized" if not db_exists else "execution_not_found"],
            "objects": [],
        }

    objects_by_guid, refs_by_guid, bake_owners, docs_by_id = _index_live_data(live_data)
    live_serial = live_data.get("rhinoDocSerial") if isinstance(live_data, dict) else None
    live_host_gen = live_data.get("hostGenerationId") if isinstance(live_data, dict) else None
    if artifacts:
        results = [
            evaluate_object_provenance(
                art["rhinoObjectGuid"],
                live_obj=objects_by_guid.get(_norm_guid(art["rhinoObjectGuid"])),
                refs_by_guid=refs_by_guid,
                bake_owners=bake_owners,
                docs_by_id=docs_by_id,
                live_verified=live_verified,
                live_rhino_doc_serial=live_serial,
                live_host_generation_id=live_host_gen,
                fallback_reason=fallback_reason,
                expected_artifact_id=art["artifactId"],
                storage_root=storage_root,
            )
            for art in artifacts
        ]
        statuses = {r["status"] for r in results}
        if "stale" in statuses:
            agg = "stale"
        elif "unknown_source_unloaded" in statuses:
            agg = "unknown_source_unloaded"
        elif "unknown_ledger_missing" in statuses:
            agg = "unknown_ledger_missing"
        elif statuses == {"fresh"}:
            agg = "fresh"
        else:
            agg = "unknown_not_tracked"
        return {
            "executionId": exec_rec["executionId"],
            "status": agg,
            "fileMatches": check_source_file_matches(exec_rec),
            "objects": results,
        }

    file_matches = check_source_file_matches(exec_rec)
    if file_matches is False:
        return {
            "executionId": exec_rec["executionId"],
            "status": "stale",
            "fileMatches": False,
            "reasons": ["source_file_modified_or_missing"],
            "objects": [],
        }

    if live_verified:
        doc_state = _resolve_live_doc_state(exec_rec, docs_by_id)
        if isinstance(doc_state, dict) and doc_state.get("isLoaded"):
            stale_reasons = _collect_live_doc_stale_reasons(doc_state, exec_rec, refs_by_guid)
            return {
                "executionId": exec_rec["executionId"],
                "status": "stale" if stale_reasons else "fresh",
                "fileMatches": file_matches,
                "reasons": stale_reasons or ["no_baked_artifacts_recorded"],
                "objects": [],
            }

        reasons = [r for r in (fallback_reason, "no_baked_artifacts_recorded", "gh2_document_not_loaded", "live_inputs_unverified") if r]
        return {
            "executionId": exec_rec["executionId"],
            "status": "unknown_source_unloaded",
            "fileMatches": file_matches,
            "reasons": reasons,
            "objects": [],
        }

    reasons = [r for r in (fallback_reason, "no_baked_artifacts_recorded", "live_inputs_unverified") if r]
    return {
        "executionId": exec_rec["executionId"],
        "status": "unknown_source_unloaded",
        "fileMatches": file_matches,
        "reasons": reasons,
        "objects": [],
    }
