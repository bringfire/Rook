"""Bidirectional Rhino -> Revit selection workflow backed by RookBIM user strings."""

from __future__ import annotations

from typing import Any


WORKFLOW_NAME = "rookbim_select_from_rhino"
MAX_SELECTION_BATCH = 1000
_INT32_MIN = -(1 << 31)
_INT32_MAX = (1 << 31) - 1


def _unwrap_data(response: dict[str, Any]) -> Any:
    if isinstance(response, dict) and "data" in response:
        return response["data"]
    return response


def _is_success(response: dict[str, Any]) -> bool:
    return isinstance(response, dict) and response.get("success") is not False


def _parse_int32_or_none(value: Any) -> int | None:
    if value is None or isinstance(value, bool):
        return None
    try:
        parsed = int(str(value).strip())
    except (TypeError, ValueError):
        return None
    if parsed < _INT32_MIN or parsed > _INT32_MAX:
        return None
    return parsed


async def select_from_rhino(
    arguments: dict[str, Any],
    call_rhino_fn,
) -> dict[str, Any]:
    port = arguments.get("port")
    verify_document_key = bool(arguments.get("verifyDocumentKey", True))

    raw_ids = arguments.get("objectIds")
    if raw_ids is not None:
        object_ids = [str(item).strip() for item in raw_ids if str(item).strip()]
    else:
        selection_resp = await call_rhino_fn("/selection", "GET", None, port=port)
        if not _is_success(selection_resp):
            return {
                "success": False,
                "workflow": WORKFLOW_NAME,
                "error": "rhino_selection_failed",
                "message": "Failed to read current Rhino selection.",
                "selectionResponse": selection_resp,
            }
        sel_data = _unwrap_data(selection_resp)
        objects = sel_data.get("objects") if isinstance(sel_data, dict) else None
        object_ids = [
            str(obj["id"]).strip()
            for obj in (objects or [])
            if isinstance(obj, dict) and obj.get("id")
        ]

    if not object_ids:
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "no_rhino_selection",
            "message": "No Rhino objects are currently selected.",
        }

    if len(object_ids) > MAX_SELECTION_BATCH:
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "selection_limit_exceeded",
            "message": (
                f"Selection contains {len(object_ids)} Rhino objects, exceeding the limit of "
                f"{MAX_SELECTION_BATCH}. Narrow your selection and retry."
            ),
            "count": len(object_ids),
            "limit": MAX_SELECTION_BATCH,
        }

    matched_objects: list[dict[str, Any]] = []
    failed_reads: list[dict[str, Any]] = []
    skipped_non_revit = 0

    for oid in object_ids:
        ut_resp = await call_rhino_fn("/usertext/object-get", "POST", {"id": oid}, port=port)
        ut_data = _unwrap_data(ut_resp) if _is_success(ut_resp) else None
        user_strings = ut_data.get("userStrings") if isinstance(ut_data, dict) else None
        if not _is_success(ut_resp) or not isinstance(ut_data, dict) or not isinstance(user_strings, dict):
            failed_reads.append({"rhinoObjectId": oid, "response": ut_resp})
            continue

        source = str(user_strings.get("rook.source") or "").strip().lower()
        unique_id = str(user_strings.get("revit.uniqueId") or "").strip()
        if not unique_id or (source and source != "revit"):
            skipped_non_revit += 1
            continue

        matched_objects.append({
            "rhinoObjectId": oid,
            "uniqueId": unique_id,
            "elementId": _parse_int32_or_none(user_strings.get("revit.elementId")),
            "rawElementId": str(user_strings.get("revit.elementId") or "").strip() or None,
            "documentKey": str(user_strings.get("revit.documentKey") or "").strip(),
            "category": str(user_strings.get("revit.category") or "").strip(),
            "family": str(user_strings.get("revit.family") or "").strip(),
            "type": str(user_strings.get("revit.type") or "").strip(),
            "level": str(user_strings.get("revit.level") or "").strip(),
        })

    if failed_reads:
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "metadata_read_failed",
            "message": (
                f"Failed to read user strings for {len(failed_reads)} Rhino object(s); "
                "aborting before Revit selection."
            ),
            "failedReads": failed_reads,
        }

    if not matched_objects:
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "no_revit_metadata",
            "message": "Selected Rhino objects do not carry RookBIM Revit identity stamps.",
            "skippedNonRevitCount": skipped_non_revit,
        }

    doc_resp = await call_rhino_fn("/bim/active-document", "GET", None, port=port)
    if not _is_success(doc_resp):
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "revit_active_document_failed",
            "message": "Failed to read active Revit document identity.",
            "activeDocumentResponse": doc_resp,
        }
    doc_payload = _unwrap_data(doc_resp)
    active_doc = (doc_payload.get("document") if isinstance(doc_payload, dict) else None) or {}
    active_doc_key = str(active_doc.get("documentKey") or "").strip()
    active_doc_key_source = str(active_doc.get("documentKeySource") or "unavailable")
    active_doc_guid = active_doc.get("guid")
    active_doc_guid_source = str(active_doc.get("guidSource") or "unavailable")
    active_doc_title = str(active_doc.get("title") or "")
    active_doc_path = active_doc.get("path")

    if verify_document_key:
        if not active_doc_key:
            return {
                "success": False,
                "workflow": WORKFLOW_NAME,
                "error": "document_identity_unavailable",
                "message": (
                    f"Active Revit document '{active_doc_title}' has no documentKey; "
                    "cannot verify Rhino object provenance."
                ),
            }
        missing_ids = [obj["rhinoObjectId"] for obj in matched_objects if not obj["documentKey"]]
        if missing_ids:
            return {
                "success": False,
                "workflow": WORKFLOW_NAME,
                "error": "missing_document_provenance",
                "message": (
                    f"{len(missing_ids)} selected Rhino object(s) lack a 'revit.documentKey' stamp; "
                    "re-export with standard/full metadata or pass verifyDocumentKey=false."
                ),
                "missingObjectIds": missing_ids,
            }

    if active_doc_key:
        for obj in matched_objects:
            stamped_key = obj["documentKey"]
            if stamped_key and stamped_key != active_doc_key:
                return {
                    "success": False,
                    "workflow": WORKFLOW_NAME,
                    "error": "document_mismatch",
                    "message": (
                        f"Rhino object '{obj['rhinoObjectId']}' belongs to Revit documentKey "
                        f"'{stamped_key}', which does not match active Revit document '{active_doc_title}' "
                        f"('{active_doc_key}')."
                    ),
                    "expectedDocumentKey": stamped_key,
                    "activeDocumentKey": active_doc_key,
                }

    provenance_verified = bool(
        verify_document_key
        and active_doc_key
        and all(obj["documentKey"] == active_doc_key for obj in matched_objects)
    )

    if active_doc_key:
        doc_identity_fields = {
            "documentKey": active_doc_key,
            "documentKeySource": active_doc_key_source,
            "documentGuid": None,
            "documentGuidSource": "unavailable",
        }
    else:
        doc_identity_fields = {
            "documentKey": None,
            "documentKeySource": "unavailable",
            "documentGuid": active_doc_guid,
            "documentGuidSource": active_doc_guid_source,
        }

    identities: list[dict[str, Any]] = []
    seen_uids: set[str] = set()
    for obj in matched_objects:
        uid = obj["uniqueId"]
        if uid in seen_uids:
            continue
        seen_uids.add(uid)
        identity: dict[str, Any] = {
            "source": "revit",
            **doc_identity_fields,
            "documentTitle": active_doc_title,
            "documentPath": active_doc_path,
            "elementId": obj["elementId"],
            "uniqueId": uid,
            "fullUniqueId": uid,
            "linked": False,
            "resolved": True,
            "confidence": "exact" if provenance_verified else "inferred",
        }
        identities.append(identity)

    select_resp = await call_rhino_fn(
        "/bim/select-elements",
        "POST",
        {"identities": identities},
        port=port,
    )
    if not _is_success(select_resp):
        return {
            "success": False,
            "workflow": WORKFLOW_NAME,
            "error": "revit_select_failed",
            "message": "Failed to select resolved elements in Revit.",
            "selectResponse": select_resp,
        }

    sel_result = _unwrap_data(select_resp)
    selected_count = (
        sel_result.get("selectedCount")
        if isinstance(sel_result, dict) and sel_result.get("selectedCount") is not None
        else len(identities)
    )
    return {
        "success": True,
        "workflow": WORKFLOW_NAME,
        "provenanceVerified": provenance_verified,
        "selectedRevitCount": selected_count,
        "matchedRhinoObjectCount": len(matched_objects),
        "skippedNonRevitCount": skipped_non_revit,
        "document": active_doc,
        "identities": identities,
        "rhinoObjects": matched_objects,
    }
