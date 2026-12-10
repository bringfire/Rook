"""Phase 2A Rhino reference-slice inspection, strict custody bridge, and two-generation sync."""

from __future__ import annotations

import base64
import json
import math
import os
import re
import threading
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Awaitable, Callable, Mapping, Sequence

if os.name == "nt":
    import msvcrt
else:  # pragma: no cover - Windows primary target
    import fcntl

from .client import SpeckleClient, SpeckleClientError
from .paths import (
    SpecklePathError,
    _lstat_exists,
    assert_contained_path,
    assert_contained_regular_file,
    assert_not_existing_reparse_leaf,
    atomic_write_json,
    ensure_contained_dir,
    opaque_key,
    read_json_file,
    validate_operation_id,
)
from .principals import PrincipalStorage
from .query import (
    MAX_FULL_PULL_BYTES,
    TrustedFullGeometry,
    apply_matrix4 as _apply_matrix4,
    apply_matrix4_in_units as _apply_matrix4_in_units,
    canonical_unit_name,
    parse_transform_matrix as _parse_transform_matrix,
    unit_to_meters,
)

MAX_CREATE_WIRE_BYTES = 48 * 1024 * 1024
_INDETERMINATE_NATIVE_CODES = frozenset(
    {
        "rook_native_request_timeout",
        "rook_native_transport_error",
        "rhino_session_dead",
        "rook_native_listener_unreachable",
        "rook_native_mutation_timeout_indeterminate",
    }
)

SPECKLE_REF_ROOT_LAYER = "_SpeckleRef"
DEFAULT_SLICE_ID = "default"
SPECKLE_TAG_PREFIX = "rook.speckle."

TAG_ROLE = "rook.speckle.role"
TAG_PRINCIPAL_KEY = "rook.speckle.principal_key"
TAG_ORIGIN = "rook.speckle.origin"
TAG_PROJECT_ID = "rook.speckle.project_id"
TAG_MODEL_ID = "rook.speckle.model_id"
TAG_VERSION_ID = "rook.speckle.version_id"
TAG_OBJECT_ID = "rook.speckle.object_id"
TAG_APPLICATION_ID = "rook.speckle.application_id"
TAG_SLICE_ID = "rook.speckle.slice_id"
TAG_GENERATION_ID = "rook.speckle.generation_id"

_SAFE_SEGMENT_RE = re.compile(r"[^A-Za-z0-9._-]+")

CallRhinoFn = Callable[..., Awaitable[dict[str, Any]]]

_HELD_LOCKS_GUARD = threading.Lock()
_HELD_LOCK_PATHS: set[Path] = set()


def _sanitize_layer_segment(value: str, *, max_len: int = 32) -> str:
    cleaned = _SAFE_SEGMENT_RE.sub("_", value.strip()).strip("._-")
    return (cleaned or "slice")[:max_len]


def _owned_layer_leaf_name(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    slice_id: str,
) -> str:
    suffix = opaque_key(
        f"{storage.principal_key}\0{storage.canonical_origin}\0{project_id}\0{model_id}\0{slice_id}"
    )[:8]
    return (
        f"{_sanitize_layer_segment(project_id, max_len=14)}_"
        f"{_sanitize_layer_segment(model_id, max_len=14)}_"
        f"{_sanitize_layer_segment(slice_id, max_len=18)}_{suffix}"
    )


def _local_doc_id(host_generation_id: str, doc_sn: int, doc_path: str | None) -> str:
    cleaned = (doc_path or "").strip()
    if cleaned:
        return f"path:{opaque_key(os.path.normcase(os.path.abspath(cleaned)))}"
    gen_tag = opaque_key(host_generation_id)[:12]
    return f"unsaved:{gen_tag}:{doc_sn}"


def slice_journal_key(
    storage: PrincipalStorage,
    *,
    project_id: str,
    model_id: str,
    local_doc_id: str,
    slice_id: str,
) -> str:
    return opaque_key(
        f"{storage.principal_key}\0{storage.canonical_origin}\0"
        f"{project_id}\0{model_id}\0{local_doc_id}\0{slice_id}"
    )


def _sync_journals_dir(storage: PrincipalStorage) -> Path:
    return storage.root / "sync_journals"


def _sync_locks_dir(storage: PrincipalStorage) -> Path:
    return storage.root / "sync_locks"


def _journal_path(storage: PrincipalStorage, s_key: str) -> Path:
    return _sync_journals_dir(storage) / f"{s_key}.json"


@dataclass(slots=True)
class SliceLock:
    """Process-lifetime exclusive OS byte-range lock handle released automatically on crash."""

    path: Path
    fd: int | None
    s_key: str
    slice_id: str


def acquire_slice_lock(storage: PrincipalStorage, s_key: str, *, slice_id: str) -> SliceLock:
    """Acquire an OS-held non-blocking exclusive per-slice lock inside storage.speckle_root."""
    storage.ensure_dirs()
    locks_dir = ensure_contained_dir(_sync_locks_dir(storage), storage.speckle_root)
    lock_path = (locks_dir / f"{s_key}.lock").resolve()
    assert_contained_path(lock_path, storage.speckle_root)
    assert_not_existing_reparse_leaf(lock_path)

    with _HELD_LOCKS_GUARD:
        if lock_path in _HELD_LOCK_PATHS:
            raise SpeckleClientError(
                "slice_lock_held",
                f"A reference sync operation is already active for slice {slice_id!r}",
                retryable=True,
            )
        fd = os.open(lock_path, os.O_CREAT | os.O_RDWR, 0o600)
        locked_os = False
        try:
            assert_contained_regular_file(lock_path, storage.speckle_root)
            os.lseek(fd, 0, os.SEEK_SET)
            if os.name == "nt":
                msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
            else:  # pragma: no cover
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            locked_os = True
            _HELD_LOCK_PATHS.add(lock_path)
            # Record diagnostic PID metadata past locked byte 0 without truncating byte 0
            try:
                os.lseek(fd, 16, os.SEEK_SET)
                payload = (
                    f"pid={os.getpid()} slice={slice_id} "
                    f"acquiredAtUtc={datetime.now(timezone.utc).isoformat()}\n"
                ).encode("utf-8")
                os.write(fd, payload)
            except OSError:
                pass
            return SliceLock(path=lock_path, fd=fd, s_key=s_key, slice_id=slice_id)
        except OSError as exc:
            if locked_os:
                try:
                    os.lseek(fd, 0, os.SEEK_SET)
                    if os.name == "nt":
                        msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
                    else:  # pragma: no cover
                        fcntl.flock(fd, fcntl.LOCK_UN)
                except OSError:
                    pass
                _HELD_LOCK_PATHS.discard(lock_path)
            try:
                os.close(fd)
            except OSError:
                pass
            raise SpeckleClientError(
                "slice_lock_held",
                f"A reference sync operation is already active for slice {slice_id!r}",
                retryable=True,
            ) from exc


def release_slice_lock(storage: PrincipalStorage, lock: SliceLock | None) -> None:
    if lock is None or lock.fd is None:
        return
    fd = lock.fd
    lock.fd = None
    try:
        assert_contained_regular_file(lock.path, storage.speckle_root)
        try:
            os.lseek(fd, 0, os.SEEK_SET)
            if os.name == "nt":
                msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
            else:  # pragma: no cover
                fcntl.flock(fd, fcntl.LOCK_UN)
        except OSError:
            pass
    except (SpecklePathError, OSError):
        pass
    finally:
        try:
            os.close(fd)
        except OSError:
            pass
        with _HELD_LOCKS_GUARD:
            _HELD_LOCK_PATHS.discard(lock.path)


@dataclass(frozen=True, slots=True)
class PinnedDocumentCustody:
    host_generation_id: str
    document_serial_number: int
    local_doc_id: str
    name: str
    path: str
    units: str


def _raise_on_native_error(
    response: Mapping[str, Any] | Any,
    *,
    action: str,
    indeterminate_on_transport_error: bool = False,
) -> Mapping[str, Any]:
    if not isinstance(response, Mapping):
        if indeterminate_on_transport_error:
            raise SpeckleClientError(
                "indeterminate_mutation",
                f"{action} returned non-mapping response; mutation outcome is indeterminate",
                retryable=True,
            )
        raise SpeckleClientError("rhino_bridge_error", f"{action} returned malformed response")
    if response.get("success") is True:
        data = response.get("data")
        if isinstance(data, Mapping):
            return data
        if indeterminate_on_transport_error:
            raise SpeckleClientError(
                "indeterminate_mutation",
                f"{action} returned non-object success payload; mutation outcome is indeterminate",
                retryable=True,
            )
        return {}
    raw_data = response.get("data")
    if isinstance(raw_data, Mapping):
        code = str(raw_data.get("errorCode") or raw_data.get("code") or "rhino_bridge_error")
        msg = str(raw_data.get("error") or raw_data.get("errorMessage") or raw_data.get("message") or action)
        extra = (
            {"orphanedObjectId": str(raw_data["orphanedObjectId"])}
            if raw_data.get("orphanedObjectId")
            else None
        )
        if indeterminate_on_transport_error and code in _INDETERMINATE_NATIVE_CODES:
            raise SpeckleClientError(
                "indeterminate_mutation",
                f"{action} transport/session failure ({code}): {msg}",
                retryable=True,
                extra=extra,
            )
        raise SpeckleClientError(code, msg, extra=extra)
    if indeterminate_on_transport_error:
        raise SpeckleClientError(
            "indeterminate_mutation",
            str(raw_data or f"{action} returned indeterminate failure"),
            retryable=True,
        )
    raise SpeckleClientError("rhino_bridge_error", str(raw_data or f"{action} failed"))


class RhinoCustodyBridge:
    """Enforces initial discovery vs strict `(expectedHostGenerationId, documentSerialNumber)` custody."""

    def __init__(self, call_rhino_fn: CallRhinoFn | None = None) -> None:
        if call_rhino_fn is None:
            from ..bridge import call_rhino as default_call_rhino

            self._call_rhino = default_call_rhino
        else:
            self._call_rhino = call_rhino_fn
        self.custody: PinnedDocumentCustody | None = None

    async def pin_document(
        self,
        *,
        expected_host_generation_id: str | None = None,
        expected_document_serial_number: int | None = None,
    ) -> PinnedDocumentCustody:
        init_params: dict[str, Any] = {}
        if expected_document_serial_number is not None:
            if expected_document_serial_number <= 0:
                raise SpeckleClientError(
                    "stale_document_serial",
                    "document_serial_number must be a positive integer",
                )
            init_params["documentSerialNumber"] = int(expected_document_serial_number)
            init_params["strictDocumentSerial"] = True
        if expected_host_generation_id:
            init_params["expectedHostGenerationId"] = str(expected_host_generation_id)

        doc_resp = await self._call_rhino("/document", method="GET", data=init_params or None)
        doc_data = _raise_on_native_error(doc_resp, action="GET /document")

        live_gen = str(doc_data.get("hostGenerationId") or "").strip()
        if not live_gen:
            raise SpeckleClientError(
                "unsupported_native_listener",
                "RookNative listener did not report hostGenerationId directly on GET /document; "
                "Phase 2A requires a RookNative build supporting strict custody and atomic tags.",
            )
        if expected_host_generation_id and live_gen != str(expected_host_generation_id):
            raise SpeckleClientError(
                "host_generation_mismatch",
                f"Expected hostGenerationId {expected_host_generation_id!r}, got {live_gen!r}",
            )

        sn = doc_data.get("documentSerialNumber")
        if not isinstance(sn, int) or isinstance(sn, bool) or sn <= 0:
            raise SpeckleClientError(
                "stale_document_serial",
                "No valid active Rhino documentSerialNumber returned",
            )
        if expected_document_serial_number is not None and sn != int(expected_document_serial_number):
            raise SpeckleClientError(
                "stale_document_serial",
                f"Expected documentSerialNumber {expected_document_serial_number}, got {sn}",
            )

        raw_units = str(doc_data.get("units") or "").strip()
        if not raw_units:
            raise SpeckleClientError(
                "missing_document_units",
                "Active Rhino document did not report length units on GET /document",
            )
        unit_to_meters(raw_units)

        path_str = str(doc_data.get("path") or "")
        self.custody = PinnedDocumentCustody(
            host_generation_id=live_gen,
            document_serial_number=sn,
            local_doc_id=_local_doc_id(live_gen, sn, path_str),
            name=str(doc_data.get("name") or "Untitled"),
            path=path_str,
            units=raw_units,
        )
        return self.custody

    def _pinned_payload(self, data: Mapping[str, Any] | None = None) -> dict[str, Any]:
        if self.custody is None:
            raise RuntimeError("call_pinned invoked before pin_document")
        payload = dict(data) if data is not None else {}
        payload["documentSerialNumber"] = self.custody.document_serial_number
        payload["strictDocumentSerial"] = True
        payload["expectedHostGenerationId"] = self.custody.host_generation_id
        return payload

    async def call_pinned(
        self,
        endpoint: str,
        *,
        method: str = "GET",
        data: Mapping[str, Any] | None = None,
        indeterminate_on_transport_error: bool = False,
    ) -> Mapping[str, Any]:
        payload = self._pinned_payload(data)
        resp = await self._call_rhino(endpoint, method=method, data=payload)
        if endpoint == "/gh/document":
            return resp
        return _raise_on_native_error(
            resp,
            action=f"{method} {endpoint}",
            indeterminate_on_transport_error=indeterminate_on_transport_error,
        )

    async def get_layers(self) -> list[dict[str, Any]]:
        data = await self.call_pinned("/layers", method="GET")
        return [dict(item) for item in (data.get("layers") or []) if isinstance(item, Mapping)]

    async def get_objects_on_layer(self, layer_id: str) -> list[dict[str, Any]]:
        collected: list[dict[str, Any]] = []
        offset = 0
        limit = 500
        while True:
            try:
                data = await self.call_pinned(
                    "/objects",
                    method="GET",
                    data={
                        "layerId": layer_id,
                        "includeUnlisted": True,
                        "includeUserStrings": True,
                        "userStringPrefix": SPECKLE_TAG_PREFIX,
                        "limit": limit,
                        "offset": offset,
                    },
                )
            except SpeckleClientError as exc:
                if exc.code == "user_strings_budget_exceeded" and limit > 1:
                    limit = max(1, limit // 2)
                    continue
                raise
            batch = [dict(o) for o in (data.get("objects") or []) if isinstance(o, Mapping)]
            collected.extend(batch)
            total = int(data.get("totalCount") or len(collected))
            offset += len(batch)
            if not batch or offset >= total:
                break
        return collected

    async def create_layer(self, *, name: str, parent: str | None = None) -> dict[str, Any]:
        body: dict[str, Any] = {"name": name}
        if parent:
            body["parent"] = parent
        return dict(await self.call_pinned("/layers", method="POST", data=body))

    async def set_layer_lock(self, *, layer_id: str, locked: bool, name: str | None = None) -> dict[str, Any]:
        body: dict[str, Any] = {"layerId": layer_id, "locked": bool(locked)}
        if name:
            body["name"] = name
        return dict(await self.call_pinned("/layers/lock", method="POST", data=body))

    async def create_object(self, body: Mapping[str, Any]) -> dict[str, Any]:
        created = dict(
            await self.call_pinned(
                "/create",
                method="POST",
                data=body,
                indeterminate_on_transport_error=True,
            )
        )
        raw_id = created.get("id")
        if not isinstance(raw_id, str) or not raw_id.strip():
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /create returned success without valid string object id; mutation outcome is indeterminate",
                retryable=True,
            )
        expected_tags = body.get("userStrings")
        if isinstance(expected_tags, Mapping) and expected_tags:
            actual_tags = created.get("userStrings")
            if not isinstance(actual_tags, Mapping):
                raise SpeckleClientError(
                    "atomic_tag_verification_failed",
                    "POST /create omitted userStrings readback on Phase 2A sync object",
                )
            for k, v in expected_tags.items():
                if str(actual_tags.get(k) or "") != str(v):
                    raise SpeckleClientError(
                        "atomic_tag_verification_failed",
                        f"POST /create userStrings mismatch on key {k!r}",
                    )
        return created

    async def delete_objects(
        self,
        ids: Sequence[str],
        *,
        include_hidden: bool = True,
        expected_layer_id: str | None = None,
        expected_user_strings: Mapping[str, str] | None = None,
        expected_user_strings_by_id: Mapping[str, Mapping[str, str]] | None = None,
        require_present_objects: Sequence[Mapping[str, Any]] | None = None,
    ) -> dict[str, Any]:
        if not ids:
            return {"deletedCount": 0, "failedIds": []}
        body: dict[str, Any] = {"ids": list(ids), "includeHidden": bool(include_hidden)}
        if expected_layer_id:
            body["expectedLayerId"] = str(expected_layer_id)
        if expected_user_strings:
            body["expectedUserStrings"] = {str(k): str(v) for k, v in expected_user_strings.items()}
        if expected_user_strings_by_id:
            body["expectedUserStringsById"] = {
                str(oid): {str(k): str(v) for k, v in tags.items()}
                for oid, tags in expected_user_strings_by_id.items()
            }
        if require_present_objects:
            body["requirePresentObjects"] = [dict(req) for req in require_present_objects]
        payload = self._pinned_payload(body)
        resp = await self._call_rhino("/delete", method="POST", data=payload)
        raw_data = resp.get("data") if isinstance(resp, Mapping) else None
        if isinstance(resp, Mapping) and resp.get("success") is True:
            validated = dict(
                _raise_on_native_error(
                    resp,
                    action="POST /delete",
                    indeterminate_on_transport_error=True,
                )
            )
            validated["_envelopeSuccess"] = True
            return validated
        if (
            isinstance(resp, Mapping)
            and resp.get("success") is False
            and isinstance(raw_data, Mapping)
            and ("failedIds" in raw_data or "deletedCount" in raw_data)
            and not raw_data.get("errorCode")
            and not raw_data.get("code")
        ):
            out = dict(raw_data)
            out["_envelopeSuccess"] = False
            return out
        return dict(
            _raise_on_native_error(
                resp,
                action="POST /delete",
                indeterminate_on_transport_error=True,
            )
        )


def _read_unfinished_journals(storage: PrincipalStorage) -> list[dict[str, Any]]:
    jdir = _sync_journals_dir(storage)
    assert_contained_path(jdir, storage.speckle_root)
    if not _lstat_exists(jdir) or not jdir.is_dir():
        return []
    unfinished: list[dict[str, Any]] = []
    for jp in sorted(jdir.glob("*.json")):
        try:
            canon = assert_contained_regular_file(jp, storage.speckle_root)
            doc = read_json_file(canon, storage.speckle_root)
        except (SpecklePathError, OSError, ValueError):
            continue
        if doc.get("phase") in {"staging_new", "cutover_started"}:
            unfinished.append(doc)
    return unfinished


def _matches_slice_provenance(
    tags: Any,
    *,
    principal_key: str,
    canonical_origin: str,
    project_id: str,
    model_id: str,
    slice_id: str,
) -> bool:
    if not isinstance(tags, Mapping):
        return False
    return (
        str(tags.get(TAG_ROLE) or "") == "reference"
        and str(tags.get(TAG_PRINCIPAL_KEY) or "") == principal_key
        and str(tags.get(TAG_ORIGIN) or "") == canonical_origin
        and str(tags.get(TAG_PROJECT_ID) or "") == project_id
        and str(tags.get(TAG_MODEL_ID) or "") == model_id
        and str(tags.get(TAG_SLICE_ID) or "") == slice_id
        and bool(str(tags.get(TAG_GENERATION_ID) or "").strip())
        and bool(str(tags.get(TAG_APPLICATION_ID) or "").strip())
        and bool(str(tags.get(TAG_OBJECT_ID) or "").strip())
        and bool(str(tags.get(TAG_VERSION_ID) or "").strip())
    )


async def inspect_rhino_session(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient | None = None,
    call_rhino_fn: CallRhinoFn | None = None,
    bridge: RhinoCustodyBridge | None = None,
    expected_host_generation_id: str | None = None,
    expected_document_serial_number: int | None = None,
    expected_gh_document_id: str | None = None,
    include_gh: bool = True,
    check_staleness: bool = False,
    auth_verified_online: bool = False,
    auth_precheck_error: str | None = None,
) -> dict[str, Any]:
    """Strictly read-only live inspection of pinned Rhino/GH custody, `_SpeckleRef` slices, and journals."""
    if bridge is None:
        bridge = RhinoCustodyBridge(call_rhino_fn)
    custody = (
        bridge.custody
        if bridge.custody is not None
        else await bridge.pin_document(
            expected_host_generation_id=expected_host_generation_id,
            expected_document_serial_number=expected_document_serial_number,
        )
    )

    layers = await bridge.get_layers()
    all_live_layer_ids = {str(l.get("id") or "") for l in layers if l.get("id")}
    all_journals = _read_unfinished_journals(storage)
    matching_journals = [
        j for j in all_journals if _journal_matches_live_doc(j, custody, all_live_layer_ids)
    ]
    unfinished_layer_ids = {
        str(j.get("ownedLayerId") or "") for j in matching_journals if j.get("ownedLayerId")
    }

    ref_layers = [
        layer
        for layer in layers
        if str(layer.get("fullPath") or "") == SPECKLE_REF_ROOT_LAYER
        or str(layer.get("fullPath") or "").startswith(f"{SPECKLE_REF_ROOT_LAYER}::")
        or str(layer.get("id") or "") in unfinished_layer_ids
    ]

    slices: list[dict[str, Any]] = []
    seen_model_heads: dict[tuple[str, str, str], tuple[str | None, str | None]] = {}
    any_online_head_ok = bool(auth_verified_online)
    any_online_auth_failed = False

    for layer in ref_layers:
        full_path = str(layer.get("fullPath") or "")
        lid = str(layer.get("id") or "")
        if full_path == SPECKLE_REF_ROOT_LAYER and lid not in unfinished_layer_ids:
            continue
        objs = await bridge.get_objects_on_layer(lid) if lid else []
        by_slice: dict[tuple[str, str, str, str, str], dict[str, Any]] = {}
        for obj in objs:
            tags = obj.get("userStrings") if isinstance(obj.get("userStrings"), Mapping) else {}
            if not tags or tags.get(TAG_ROLE) != "reference":
                continue
            sid = str(tags.get(TAG_SLICE_ID) or DEFAULT_SLICE_ID)
            pid = str(tags.get(TAG_PROJECT_ID) or "")
            mid = str(tags.get(TAG_MODEL_ID) or "")
            vid = str(tags.get(TAG_VERSION_ID) or "")
            gid = str(tags.get(TAG_GENERATION_ID) or "")
            pkey = str(tags.get(TAG_PRINCIPAL_KEY) or "")
            orig = str(tags.get(TAG_ORIGIN) or "")
            tag_matches = pkey == storage.principal_key and orig == storage.canonical_origin
            bucket_key = (pkey, orig, pid, mid, sid)
            bucket = by_slice.setdefault(
                bucket_key,
                {
                    "sliceId": sid,
                    "projectId": pid,
                    "modelId": mid,
                    "layerId": lid,
                    "layerPath": full_path,
                    "layerLocked": bool(layer.get("locked", False)),
                    "principalMatch": tag_matches,
                    "storedTagMatchesPrincipal": tag_matches,
                    "versionIds": set(),
                    "generationIds": set(),
                    "objectCount": 0,
                },
            )
            bucket["objectCount"] += 1
            if vid:
                bucket["versionIds"].add(vid)
            if gid:
                bucket["generationIds"].add(gid)
            if not tag_matches:
                bucket["principalMatch"] = False
                bucket["storedTagMatchesPrincipal"] = False

        for (_pkey, _orig, _pid, _mid, _sid), summary in by_slice.items():
            versions = sorted(summary.pop("versionIds"))
            generations = sorted(summary.pop("generationIds"))
            stale_val: bool | str = "unknown"
            stale_reason: str | None = "unverified_offline"
            head_ver_id: str | None = None
            if check_staleness and not summary["storedTagMatchesPrincipal"]:
                stale_val = "unknown"
                stale_reason = "different_principal"
            elif check_staleness and auth_precheck_error is not None:
                stale_val = "unknown"
                stale_reason = f"upstream_check_failed:{auth_precheck_error}"
                if auth_precheck_error in {"unauthorized", "forbidden"}:
                    any_online_auth_failed = True
            elif check_staleness and client is not None and summary["projectId"] and summary["modelId"]:
                cache_k = (storage.canonical_origin, summary["projectId"], summary["modelId"])
                if cache_k not in seen_model_heads:
                    try:
                        vers = await client.list_versions(
                            project_id=summary["projectId"], model_id=summary["modelId"], limit=1
                        )
                        fetched_head = str(vers[0].get("id")) if vers else None
                        seen_model_heads[cache_k] = (fetched_head, None)
                        any_online_head_ok = True
                    except SpeckleClientError as exc:
                        seen_model_heads[cache_k] = (None, exc.code)
                        if exc.code in {"unauthorized", "forbidden"}:
                            any_online_auth_failed = True
                head_ver_id, fetch_err = seen_model_heads[cache_k]
                if fetch_err is not None:
                    stale_val = "unknown"
                    stale_reason = f"upstream_check_failed:{fetch_err}"
                elif head_ver_id and len(versions) == 1:
                    if head_ver_id != versions[0]:
                        stale_val = True
                        stale_reason = "upstream_version_advanced"
                    else:
                        stale_val = False
                        stale_reason = None
                else:
                    stale_val = "unknown"
                    stale_reason = "ambiguous_slice_version"

            slices.append(
                {
                    **summary,
                    "versionIds": versions,
                    "generationIds": generations,
                    "headVersionId": head_ver_id,
                    "stale": stale_val,
                    "staleReason": stale_reason,
                }
            )

    doc_journals = [
        {
            "journalKey": slice_journal_key(
                storage,
                project_id=str(j.get("projectId") or ""),
                model_id=str(j.get("modelId") or ""),
                local_doc_id=str(j.get("localDocId") or ""),
                slice_id=str(j.get("sliceId") or ""),
            ),
            "sliceId": j.get("sliceId"),
            "projectId": j.get("projectId"),
            "modelId": j.get("modelId"),
            "phase": j.get("phase"),
            "ownedLayerId": j.get("ownedLayerId"),
            "oldGenerationId": j.get("oldGenerationId"),
            "newGenerationId": j.get("newGenerationId"),
        }
        for j in matching_journals
    ]

    gh_info: dict[str, Any] = {"ghAvailable": False}
    if include_gh or expected_gh_document_id:
        gh_params: dict[str, Any] = {"_rookGhDispatchScope": "observation"}
        if expected_gh_document_id:
            gh_params["_rookExpectedGhDocumentId"] = expected_gh_document_id
        gh_resp = await bridge.call_pinned("/gh/document", method="GET", data=gh_params)
        if gh_resp.get("success") is True and isinstance(gh_resp.get("data"), Mapping):
            gh_data = gh_resp["data"]
            gh_doc_id = str(
                gh_data.get("ghDocumentId")
                or gh_data.get("documentId")
                or gh_data.get("id")
                or ""
            ).strip()
            gh_info = {
                "ghAvailable": True,
                "ghDocumentId": gh_doc_id or None,
                "name": gh_data.get("name") or gh_data.get("displayName"),
            }
            if expected_gh_document_id and gh_doc_id.lower() != str(expected_gh_document_id).strip().lower():
                raise SpeckleClientError(
                    "gh_document_mismatch",
                    f"Expected ghDocumentId {expected_gh_document_id!r}, got {gh_doc_id!r}",
                )
        else:
            raw_gh_data = gh_resp.get("data")
            err_code = (
                str(
                    raw_gh_data.get("errorCode")
                    or raw_gh_data.get("code")
                    or raw_gh_data.get("error")
                    or ""
                ).strip()
                if isinstance(raw_gh_data, Mapping)
                else ""
            )
            err_msg = (
                str(raw_gh_data.get("message") or raw_gh_data.get("error") or "")
                if isinstance(raw_gh_data, Mapping)
                else str(raw_gh_data or "")
            )
            if err_code in {
                "host_generation_mismatch",
                "stale_document_serial",
                "custody_conflict",
                "invalid_input",
                "gh_document_mismatch",
                "target_unavailable",
                "panel_target_locked",
                "panel_target_config_error",
            }:
                raise SpeckleClientError(
                    err_code,
                    err_msg or f"GET /gh/document custody verification failed ({err_code})",
                )
            if expected_gh_document_id:
                raise SpeckleClientError(
                    "gh_document_mismatch" if "mismatch" in err_msg.lower() else "gh_document_unavailable",
                    err_msg or "expected_gh_document_id was supplied but Grasshopper document custody could not be verified",
                )

    if auth_precheck_error in {"unauthorized", "forbidden"}:
        any_online_auth_failed = True
    if any_online_auth_failed and not any_online_head_ok:
        auth_state = "auth_failed"
    elif any_online_auth_failed and any_online_head_ok:
        auth_state = "partial_auth_failed"
    elif any_online_head_ok:
        auth_state = "verified_online"
    elif auth_precheck_error is not None:
        auth_state = "online_check_failed"
    else:
        auth_state = "unverified_offline"

    return {
        "readOnly": True,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "authorizationState": auth_state,
        "custody": {
            "hostGenerationId": custody.host_generation_id,
            "documentSerialNumber": custody.document_serial_number,
            "localDocId": custody.local_doc_id,
            "name": custody.name,
            "path": custody.path,
            "units": custody.units,
        },
        "refLayers": [
            {
                "id": l.get("id"),
                "fullPath": l.get("fullPath"),
                "locked": bool(l.get("locked", False)),
                "visible": bool(l.get("visible", True)),
                "objectCount": int(l.get("objectCount") or 0),
            }
            for l in ref_layers
        ],
        "slices": slices,
        "pendingRecovery": bool(doc_journals),
        "unfinishedJournals": doc_journals,
        "grasshopper": gh_info,
    }


def _wireframe_box_points(
    corners: Sequence[tuple[float, float, float]],
    *,
    preserve_precision: bool = False,
) -> list[list[float]]:
    """Build a valid closed wireframe polyline for 3D, planar (2D), or linear (1D) boxes.

    Expects 8 corners ordered:
      0..3 = bottom face (z0): (000), (100), (110), (010)
      4..7 = top face    (z1): (001), (101), (111), (011)
    Collapsed axes omit duplicate zero-length vertices so Rhino `AddCurveObject` accepts planar bounds.
    """
    c = corners
    eps = 1e-6
    lx = math.dist(c[0], c[1])
    ly = math.dist(c[0], c[3])
    lz = math.dist(c[0], c[4])
    if lx > eps and ly > eps and lz > eps:
        order = [0, 1, 2, 3, 0, 4, 5, 1, 5, 6, 2, 6, 7, 3, 7, 4, 0]
    elif lx > eps and ly > eps:
        order = [0, 1, 2, 3, 0]
    elif lx > eps and lz > eps:
        order = [0, 1, 5, 4, 0]
    elif ly > eps and lz > eps:
        order = [0, 3, 7, 4, 0]
    elif lx > eps:
        order = [0, 1]
    elif ly > eps:
        order = [0, 3]
    elif lz > eps:
        order = [0, 4]
    else:
        return []
    if preserve_precision:
        return [[float(c[i][0]), float(c[i][1]), float(c[i][2])] for i in order]
    return [[round(c[i][0], 6), round(c[i][1], 6), round(c[i][2], 6)] for i in order]


def _extract_vec3_from_row(row: Mapping[str, Any], key: str) -> tuple[float, float, float] | None:
    val = row.get(key)
    if isinstance(val, Sequence) and not isinstance(val, (str, bytes)) and len(val) >= 3:
        try:
            return float(val[0]), float(val[1]), float(val[2])
        except (TypeError, ValueError):
            return None
    if isinstance(val, Mapping) and {"x", "y", "z"} <= set(val):
        try:
            return float(val["x"]), float(val["y"]), float(val["z"])
        except (TypeError, ValueError):
            return None
    fx, fy, fz = row.get(f"{key}.x"), row.get(f"{key}.y"), row.get(f"{key}.z")
    if fx is not None and fy is not None and fz is not None:
        try:
            return float(fx), float(fy), float(fz)
        except (TypeError, ValueError):
            return None
    return None


def _extract_bounds_from_row(elem: Mapping[str, Any]) -> tuple[float, float, float, float, float, float] | None:
    if {"minX", "minY", "minZ", "maxX", "maxY", "maxZ"} <= set(elem):
        try:
            return (
                float(elem["minX"]),
                float(elem["minY"]),
                float(elem["minZ"]),
                float(elem["maxX"]),
                float(elem["maxY"]),
                float(elem["maxZ"]),
            )
        except (TypeError, ValueError):
            return None
    bmin = _extract_vec3_from_row(elem, "bbox.min")
    bmax = _extract_vec3_from_row(elem, "bbox.max")
    if bmin is not None and bmax is not None:
        return (bmin[0], bmin[1], bmin[2], bmax[0], bmax[1], bmax[2])
    return None


def _apply_row_transforms(
    pt: tuple[float, float, float],
    *,
    elem_units: str,
    obj_tf: Sequence[float] | None,
    obj_tf_units: str | None,
    place_tf: Sequence[float] | None,
    place_tf_units: str | None,
) -> tuple[float, float, float]:
    cur = pt
    if obj_tf is not None:
        cur = _apply_matrix4_in_units(cur, obj_tf, tf_units=obj_tf_units, target_units=elem_units)
    if place_tf is not None:
        cur = _apply_matrix4_in_units(cur, place_tf, tf_units=place_tf_units, target_units=elem_units)
    return cur


def _oriented_corners_from_box_row(
    elem: Mapping[str, Any],
    scale: float,
    *,
    elem_units: str = "m",
    transform_matrix: Sequence[float] | None = None,
    transform_units: str | None = None,
    placement_transform: Sequence[float] | None = None,
    placement_transform_units: str | None = None,
) -> list[tuple[float, float, float]] | None:
    obj_tf = list(transform_matrix) if transform_matrix is not None else _parse_transform_matrix(elem)
    place_tf = (
        list(placement_transform)
        if placement_transform is not None
        else _parse_transform_matrix(elem, key="placementTransform")
    )
    obj_tf_u = transform_units if transform_units is not None else (
        str(elem.get("transformUnits")) if elem.get("transformUnits") else None
    )
    place_tf_u = placement_transform_units if placement_transform_units is not None else (
        str(elem.get("placementTransformUnits")) if elem.get("placementTransformUnits") else None
    )

    if isinstance(elem.get("corners"), Sequence) and len(elem["corners"]) == 8:
        pts: list[tuple[float, float, float]] = []
        for pt in elem["corners"]:
            if not isinstance(pt, Sequence) or len(pt) < 3:
                return None
            raw_pt = (float(pt[0]), float(pt[1]), float(pt[2]))
            transformed = _apply_row_transforms(
                raw_pt,
                elem_units=elem_units,
                obj_tf=obj_tf,
                obj_tf_units=obj_tf_u,
                place_tf=place_tf,
                place_tf_units=place_tf_u,
            )
            pts.append((transformed[0] * scale, transformed[1] * scale, transformed[2] * scale))
        return pts

    bounds = _extract_bounds_from_row(elem)
    if bounds is not None:
        x0, y0, z0, x1, y1, z1 = bounds
        corners = [
            (x0, y0, z0),
            (x1, y0, z0),
            (x1, y1, z0),
            (x0, y1, z0),
            (x0, y0, z1),
            (x1, y0, z1),
            (x1, y1, z1),
            (x0, y1, z1),
        ]
        corners = [
            _apply_row_transforms(
                pt,
                elem_units=elem_units,
                obj_tf=obj_tf,
                obj_tf_units=obj_tf_u,
                place_tf=place_tf,
                place_tf_units=place_tf_u,
            )
            for pt in corners
        ]
        return [(pt[0] * scale, pt[1] * scale, pt[2] * scale) for pt in corners]
    return None


def _is_axis_aligned_corners(c: Sequence[tuple[float, float, float]]) -> bool:
    eps = 1e-6
    return (
        abs(c[0][2] - c[1][2]) < eps
        and abs(c[0][2] - c[2][2]) < eps
        and abs(c[0][2] - c[3][2]) < eps
        and abs(c[0][1] - c[1][1]) < eps
        and abs(c[1][0] - c[2][0]) < eps
        and abs(c[4][0] - c[0][0]) < eps
        and abs(c[4][1] - c[0][1]) < eps
    )


def _validate_canonical_affine(mat: Sequence[float]) -> list[float]:
    """Validate 4x4 affine matrix (finite, [0,0,0,1] bottom row, scale-aware nonsingular)."""
    if len(mat) != 16:
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Transform matrix must have exactly 16 entries",
        )
    vals = [float(x) for x in mat]
    if not all(math.isfinite(x) for x in vals):
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Transform matrix contains non-finite value",
        )
    if (
        abs(vals[12]) > 1e-12
        or abs(vals[13]) > 1e-12
        or abs(vals[14]) > 1e-12
        or abs(vals[15] - 1.0) > 1e-9
    ):
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Transform matrix bottom row must be affine [0, 0, 0, 1]",
        )
    row0 = math.sqrt(vals[0] * vals[0] + vals[1] * vals[1] + vals[2] * vals[2])
    row1 = math.sqrt(vals[4] * vals[4] + vals[5] * vals[5] + vals[6] * vals[6])
    row2 = math.sqrt(vals[8] * vals[8] + vals[9] * vals[9] + vals[10] * vals[10])
    max_row_norm = max(row0, row1, row2)
    if not math.isfinite(max_row_norm) or max_row_norm <= 1e-12:
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Transform matrix 3x3 linear block is singular or degenerate",
        )
    inv_s = 1.0 / max_row_norm
    a00, a01, a02 = vals[0] * inv_s, vals[1] * inv_s, vals[2] * inv_s
    a10, a11, a12 = vals[4] * inv_s, vals[5] * inv_s, vals[6] * inv_s
    a20, a21, a22 = vals[8] * inv_s, vals[9] * inv_s, vals[10] * inv_s
    norm_det3 = (
        a00 * (a11 * a22 - a12 * a21)
        - a01 * (a10 * a22 - a12 * a20)
        + a02 * (a10 * a21 - a11 * a20)
    )
    if not math.isfinite(norm_det3) or abs(norm_det3) <= 1e-12:
        raise SpeckleClientError(
            "invalid_transform_matrix",
            "Transform matrix 3x3 linear block is singular or degenerate",
        )
    vals[12] = 0.0
    vals[13] = 0.0
    vals[14] = 0.0
    vals[15] = 1.0
    return vals


def _matmul4(a: Sequence[float], b: Sequence[float]) -> list[float]:
    out = [0.0] * 16
    for r in range(4):
        for c in range(4):
            out[r * 4 + c] = (
                a[r * 4 + 0] * b[0 * 4 + c]
                + a[r * 4 + 1] * b[1 * 4 + c]
                + a[r * 4 + 2] * b[2 * 4 + c]
                + a[r * 4 + 3] * b[3 * 4 + c]
            )
    return _validate_canonical_affine(out)


def _normalize_matrix_to_units(
    mat: Sequence[float],
    *,
    tf_units: str | None,
    target_units: str,
) -> list[float]:
    vals = _validate_canonical_affine(mat)
    if tf_units and str(tf_units).strip():
        factor = unit_to_meters(str(tf_units)) / unit_to_meters(target_units)
        if abs(factor - 1.0) > 1e-12:
            vals[3] *= factor
            vals[7] *= factor
            vals[11] *= factor
    return vals


def _compose_row_transform_in_units(
    *,
    source_units: str,
    obj_tf: Sequence[float] | None,
    obj_tf_units: str | None,
    place_tf: Sequence[float] | None,
    place_tf_units: str | None,
) -> list[float] | None:
    m_obj = (
        _normalize_matrix_to_units(obj_tf, tf_units=obj_tf_units, target_units=source_units)
        if obj_tf is not None
        else None
    )
    m_place = (
        _normalize_matrix_to_units(place_tf, tf_units=place_tf_units, target_units=source_units)
        if place_tf is not None
        else None
    )
    if m_obj is not None and m_place is not None:
        return _matmul4(m_place, m_obj)
    return m_place if m_place is not None else m_obj


def _transform_mesh_for_doc(
    mesh: Mapping[str, Any],
    *,
    source_units: str,
    doc_units: str,
    m_geom: Sequence[float] | None,
) -> dict[str, Any]:
    """Scale, transform vertices, transform normals via normalized M^-T, and flip faces on det < 0."""
    scale = unit_to_meters(source_units) / unit_to_meters(doc_units)
    verts_in = mesh.get("vertices") or []
    faces_in = mesh.get("faces") or []
    normals_in = mesh.get("normals")
    uvs_in = mesh.get("uvs")
    colors_in = mesh.get("colors")

    if m_geom is not None:
        m = _validate_canonical_affine(m_geom)
    else:
        m = [
            1.0, 0.0, 0.0, 0.0,
            0.0, 1.0, 0.0, 0.0,
            0.0, 0.0, 1.0, 0.0,
            0.0, 0.0, 0.0, 1.0,
        ]

    vertices_out: list[list[float]] = []
    for pt in verts_in:
        vx = (m[0] * pt[0] + m[1] * pt[1] + m[2] * pt[2] + m[3]) * scale
        vy = (m[4] * pt[0] + m[5] * pt[1] + m[6] * pt[2] + m[7]) * scale
        vz = (m[8] * pt[0] + m[9] * pt[1] + m[10] * pt[2] + m[11]) * scale
        if not (math.isfinite(vx) and math.isfinite(vy) and math.isfinite(vz)):
            raise SpeckleClientError(
                "invalid_transform_matrix",
                "Transformed mesh vertex coordinate overflowed to non-finite value",
            )
        vertices_out.append([vx, vy, vz])

    # Exact normalized 3x3 cofactor matrix so M^-T = cof / det handles extreme scales (e.g. 1e110) and reflections.
    row0 = math.sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2])
    row1 = math.sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6])
    row2 = math.sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10])
    inv_s = 1.0 / max(row0, row1, row2)
    a00, a01, a02 = m[0] * inv_s, m[1] * inv_s, m[2] * inv_s
    a10, a11, a12 = m[4] * inv_s, m[5] * inv_s, m[6] * inv_s
    a20, a21, a22 = m[8] * inv_s, m[9] * inv_s, m[10] * inv_s
    c00 = a11 * a22 - a12 * a21
    c01 = -(a10 * a22 - a12 * a20)
    c02 = a10 * a21 - a11 * a20
    c10 = -(a01 * a22 - a02 * a21)
    c11 = a00 * a22 - a02 * a20
    c12 = -(a00 * a21 - a01 * a20)
    c20 = a01 * a12 - a02 * a11
    c21 = -(a00 * a12 - a02 * a10)
    c22 = a00 * a11 - a01 * a10
    det3 = a00 * c00 + a01 * c01 + a02 * c02
    reflected = det3 < 0.0

    normals_out: list[list[float]] | None = None
    if normals_in is not None:
        normals_out = []
        inv_det = 1.0 / det3
        for nx, ny, nz in normals_in:
            tx = (c00 * nx + c01 * ny + c02 * nz) * inv_det
            ty = (c10 * nx + c11 * ny + c12 * nz) * inv_det
            tz = (c20 * nx + c21 * ny + c22 * nz) * inv_det
            norm = math.sqrt(tx * tx + ty * ty + tz * tz)
            if not math.isfinite(norm) or norm <= 1e-24:
                raise SpeckleClientError(
                    "invalid_transform_matrix",
                    "Transformed mesh vertex normal collapsed to zero or non-finite",
                )
            normals_out.append([tx / norm, ty / norm, tz / norm])

    faces_out: list[list[int]] = []
    for f in faces_in:
        if reflected:
            if len(f) == 3:
                faces_out.append([int(f[0]), int(f[2]), int(f[1])])
            else:
                faces_out.append([int(f[0]), int(f[3]), int(f[2]), int(f[1])])
        else:
            faces_out.append([int(idx) for idx in f])

    out: dict[str, Any] = {
        "vertices": vertices_out,
        "faces": faces_out,
        "expectedDocUnits": canonical_unit_name(doc_units),
    }
    if normals_out is not None:
        out["normals"] = normals_out
    if uvs_in is not None:
        out["uvs"] = [[float(uv[0]), float(uv[1])] for uv in uvs_in]
    if colors_in is not None:
        out["colors"] = [int(c) for c in colors_in]
    return out


def _build_mesh_create_spec(
    mesh: Mapping[str, Any],
    *,
    source_units: str,
    doc_units: str,
    m_geom: Sequence[float] | None,
    name: str,
    layer_id: str | None,
    tags: Mapping[str, str],
) -> dict[str, Any]:
    body = _transform_mesh_for_doc(
        mesh,
        source_units=source_units,
        doc_units=doc_units,
        m_geom=m_geom,
    )
    body["type"] = "MESH"
    body["name"] = name
    body["userStrings"] = dict(tags)
    if layer_id:
        body["layerId"] = layer_id
    return body


def _serialized_wire_bytes(payload: Mapping[str, Any]) -> int:
    """Measure exact HTTPX compact UTF-8 JSON wire size and fail closed on non-finite floats."""
    try:
        encoded = json.dumps(
            payload,
            ensure_ascii=False,
            separators=(",", ":"),
            allow_nan=False,
        ).encode("utf-8")
    except ValueError as exc:
        raise SpeckleClientError(
            "invalid_transform_matrix",
            f"Serialized /create payload contains non-finite numeric values: {exc}",
        ) from exc
    return len(encoded)


def _row_has_transform(row: Mapping[str, Any]) -> bool:
    return (
        _parse_transform_matrix(row) is not None
        or _parse_transform_matrix(row, key="placementTransform") is not None
    )


def build_reference_create_specs(
    rows: Sequence[Mapping[str, Any]],
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    version_id: str,
    slice_id: str,
    generation_id: str,
    layer_id: str | None,
    doc_units: str,
    truncated: bool = False,
    use_axis_boxes: bool = False,
    allow_empty: bool = False,
    detail: str = "lightweight",
    reader_format: str | None = None,
    trusted_full_geometries: Mapping[int, TrustedFullGeometry] | None = None,
    out_fallback_specs: dict[int, dict[str, Any]] | None = None,
) -> list[dict[str, Any]]:
    """Validate slice completeness and translate elements into `/create` bodies."""
    if truncated:
        raise SpeckleClientError(
            "incomplete_slice_manifest",
            "Refusing to pull truncated slice manifest into Rhino; narrow filters or increase limit",
        )

    is_full = str(detail).strip().lower() == "full"
    use_trusted_full = (
        is_full
        and reader_format == "parquet_v4"
        and trusted_full_geometries is not None
    )
    if is_full and reader_format != "parquet_v4":
        raise SpeckleClientError(
            "unsupported_mode",
            "detail='full' requires a Speckle Parquet v4 bundle; use detail='lightweight' for legacy GraphQL versions",
        )

    seen_app_ids: set[str] = set()
    doc_m = unit_to_meters(doc_units)
    doc_units_canon = canonical_unit_name(doc_units)
    specs: list[dict[str, Any]] = []

    def _apply_affine_pt_scaled(
        pt: tuple[float, float, float],
        m_geom: Sequence[float] | None,
        scale: float,
    ) -> tuple[float, float, float]:
        x, y, z = pt
        if m_geom is not None:
            ox = (m_geom[0] * x + m_geom[1] * y + m_geom[2] * z + m_geom[3]) * scale
            oy = (m_geom[4] * x + m_geom[5] * y + m_geom[6] * z + m_geom[7]) * scale
            oz = (m_geom[8] * x + m_geom[9] * y + m_geom[10] * z + m_geom[11]) * scale
        else:
            ox, oy, oz = x * scale, y * scale, z * scale
        if not (math.isfinite(ox) and math.isfinite(oy) and math.isfinite(oz)):
            raise SpeckleClientError(
                "invalid_transform_matrix",
                "Transformed geometry coordinate overflowed to non-finite value",
            )
        return (ox, oy, oz)

    for row_idx, row in enumerate(rows):
        trusted = trusted_full_geometries.get(row_idx) if use_trusted_full and trusted_full_geometries else None
        if is_full and trusted is None:
            raw_app_id = row.get("applicationId") or f"row:{row_idx}"
            raise SpeckleClientError(
                "unsupported_slice_geometry",
                f"Element {raw_app_id!r} yielded no trusted full-fidelity geometry under detail='full'",
            )

        raw_app_id = row.get("applicationId")
        if not isinstance(raw_app_id, str) or not raw_app_id.strip():
            raise SpeckleClientError(
                "ambiguous_slice_manifest",
                "Refusing pull: slice element missing required applicationId",
            )
        app_id = raw_app_id.strip()
        if app_id in seen_app_ids:
            raise SpeckleClientError(
                "ambiguous_slice_manifest",
                f"Refusing pull: duplicate applicationId {app_id!r} in slice manifest",
            )
        seen_app_ids.add(app_id)

        if not (use_trusted_full and trusted is not None) and row.get("_unsupportedBbox") is True:
            raise SpeckleClientError(
                "unsupported_slice_geometry",
                f"Element {app_id!r} contains an unsupported bounding-box structure",
            )

        legacy_oid = row.get("legacyObjectId")
        bundle_rid = row.get("bundleRowId")
        if isinstance(legacy_oid, str) and legacy_oid.strip():
            object_id = legacy_oid.strip()
        elif bundle_rid is not None:
            object_id = str(bundle_rid)
        else:
            object_id = app_id

        tags = {
            TAG_ROLE: "reference",
            TAG_PRINCIPAL_KEY: storage.principal_key,
            TAG_ORIGIN: storage.canonical_origin,
            TAG_PROJECT_ID: project_id,
            TAG_MODEL_ID: model_id,
            TAG_VERSION_ID: version_id,
            TAG_OBJECT_ID: object_id,
            TAG_APPLICATION_ID: app_id,
            TAG_SLICE_ID: slice_id,
            TAG_GENERATION_ID: generation_id,
        }
        name = str(row.get("name") or app_id)

        def _with_layer(spec_body: dict[str, Any]) -> dict[str, Any]:
            if layer_id:
                spec_body["layerId"] = layer_id
            return spec_body

        transform_mat = _parse_transform_matrix(row)
        transform_units = str(row["transformUnits"]).strip() if row.get("transformUnits") else None
        place_mat = _parse_transform_matrix(row, key="placementTransform")
        place_units = str(row["placementTransformUnits"]).strip() if row.get("placementTransformUnits") else None

        if use_trusted_full and trusted is not None:
            if transform_mat is not None:
                transform_mat = _validate_canonical_affine(transform_mat)
            if place_mat is not None:
                place_mat = _validate_canonical_affine(place_mat)

            if trusted.kind == "opennurbs_3dm":
                assert trusted.dm_bytes is not None
                eav_u = str(trusted.eav_units or trusted.source_units or "").strip() or None
                fb_u_3dm = str(trusted.fallback_units or "").strip() or None
                has_any_tf = transform_mat is not None or place_mat is not None
                if (
                    eav_u is None
                    and transform_mat is not None
                    and place_mat is not None
                    and (transform_units is None) != (place_units is None)
                ):
                    raise SpeckleClientError(
                        "missing_element_units",
                        f"Object {app_id!r} combines an implicit-unit transform with an explicit-unit transform without explicit object units",
                    )
                tf_basis: str | None = eav_u
                if has_any_tf and not tf_basis:
                    tf_basis = place_units or transform_units or fb_u_3dm
                    if not tf_basis:
                        raise SpeckleClientError(
                            "missing_element_units",
                            f"Transformed element {app_id!r} requires explicit length units",
                        )
                m_geom = (
                    _compose_row_transform_in_units(
                        source_units=tf_basis,
                        obj_tf=transform_mat,
                        obj_tf_units=transform_units,
                        place_tf=place_mat,
                        place_tf_units=place_units,
                    )
                    if has_any_tf and tf_basis
                    else None
                )
                body_3dm: dict[str, Any] = {
                    "type": "OPENNURBS_3DM",
                    "dataBase64": base64.b64encode(trusted.dm_bytes).decode("ascii"),
                    "expectedDocUnits": doc_units_canon,
                    "name": name,
                    "userStrings": tags,
                }
                if eav_u:
                    body_3dm["sourceUnits"] = canonical_unit_name(eav_u)
                if fb_u_3dm:
                    body_3dm["fallbackSourceUnits"] = canonical_unit_name(fb_u_3dm)
                if m_geom is not None:
                    body_3dm["transform"] = m_geom
                    if tf_basis:
                        body_3dm["transformUnits"] = canonical_unit_name(tf_basis)
                spec_idx = len(specs)
                specs.append(_with_layer(body_3dm))

                if trusted.fallback_display_mesh is not None and out_fallback_specs is not None:
                    fb_mesh = trusted.fallback_display_mesh
                    fb_u = str(fb_mesh.get("units") or eav_u or fb_u_3dm or "").strip()
                    if fb_u:
                        m_fb = (
                            _compose_row_transform_in_units(
                                source_units=fb_u,
                                obj_tf=transform_mat,
                                obj_tf_units=transform_units,
                                place_tf=place_mat,
                                place_tf_units=place_units,
                            )
                            if (transform_mat is not None or place_mat is not None)
                            else None
                        )
                        out_fallback_specs[spec_idx] = _build_mesh_create_spec(
                            fb_mesh,
                            source_units=fb_u,
                            doc_units=doc_units_canon,
                            m_geom=m_fb,
                            name=name,
                            layer_id=layer_id,
                            tags=tags,
                        )
                continue

            if trusted.kind == "mesh":
                assert trusted.mesh is not None
                mesh_u = str(trusted.mesh.get("units") or row.get("units") or trusted.source_units or "").strip()
                if not mesh_u:
                    raise SpeckleClientError(
                        "missing_element_units",
                        f"Mesh element {app_id!r} has no explicit length units",
                    )
                m_geom = (
                    _compose_row_transform_in_units(
                        source_units=mesh_u,
                        obj_tf=transform_mat,
                        obj_tf_units=transform_units,
                        place_tf=place_mat,
                        place_tf_units=place_units,
                    )
                    if (transform_mat is not None or place_mat is not None)
                    else None
                )
                specs.append(
                    _build_mesh_create_spec(
                        trusted.mesh,
                        source_units=mesh_u,
                        doc_units=doc_units_canon,
                        m_geom=m_geom,
                        name=name,
                        layer_id=layer_id,
                        tags=tags,
                    )
                )
                continue

            if trusted.kind == "lightweight" and trusted.lightweight is not None:
                lw = trusted.lightweight
                lw_u = str(lw.get("units") or trusted.source_units or row.get("units") or "").strip()
                if not lw_u:
                    raise SpeckleClientError(
                        "missing_element_units",
                        f"Refusing pull: element {app_id!r} has no explicit length units",
                    )
                lw_scale = unit_to_meters(lw_u) / doc_m
                m_geom = (
                    _compose_row_transform_in_units(
                        source_units=lw_u,
                        obj_tf=transform_mat,
                        obj_tf_units=transform_units,
                        place_tf=place_mat,
                        place_tf_units=place_units,
                    )
                    if (transform_mat is not None or place_mat is not None)
                    else None
                )
                lw_kind = lw.get("kind")
                if lw_kind == "line":
                    s_raw = lw["start"]
                    e_raw = lw["end"]
                    s_pt = _apply_affine_pt_scaled(
                        (float(s_raw[0]), float(s_raw[1]), float(s_raw[2])), m_geom, lw_scale
                    )
                    e_pt = _apply_affine_pt_scaled(
                        (float(e_raw[0]), float(e_raw[1]), float(e_raw[2])), m_geom, lw_scale
                    )
                    specs.append(
                        _with_layer(
                            {
                                "type": "LINE",
                                "start": [s_pt[0], s_pt[1], s_pt[2]],
                                "end": [e_pt[0], e_pt[1], e_pt[2]],
                                "expectedDocUnits": doc_units_canon,
                                "name": name,
                                "userStrings": tags,
                            }
                        )
                    )
                    continue
                if lw_kind == "polyline":
                    cpts = lw.get("curvePoints") or []
                    if len(cpts) < 2:
                        raise SpeckleClientError(
                            "unsupported_slice_geometry",
                            f"Element {app_id!r} decoded polyline has fewer than 2 points",
                        )
                    pts_out: list[list[float]] = []
                    for pt in cpts:
                        tp = _apply_affine_pt_scaled(
                            (float(pt[0]), float(pt[1]), float(pt[2])), m_geom, lw_scale
                        )
                        pts_out.append([tp[0], tp[1], tp[2]])
                    specs.append(
                        _with_layer(
                            {
                                "type": "POLYLINE",
                                "points": pts_out,
                                "expectedDocUnits": doc_units_canon,
                                "name": name,
                                "userStrings": tags,
                            }
                        )
                    )
                    continue
                if lw_kind == "bbox":
                    x0 = float(lw["minX"])
                    y0 = float(lw["minY"])
                    z0 = float(lw["minZ"])
                    x1 = float(lw["maxX"])
                    y1 = float(lw["maxY"])
                    z1 = float(lw["maxZ"])
                    raw_corners = [
                        (x0, y0, z0),
                        (x1, y0, z0),
                        (x1, y1, z0),
                        (x0, y1, z0),
                        (x0, y0, z1),
                        (x1, y0, z1),
                        (x1, y1, z1),
                        (x0, y1, z1),
                    ]
                    t_corners = [_apply_affine_pt_scaled(c, m_geom, lw_scale) for c in raw_corners]
                    if use_axis_boxes and _is_axis_aligned_corners(t_corners):
                        c0, c6 = t_corners[0], t_corners[6]
                        if abs(c6[0] - c0[0]) > 1e-6 and abs(c6[1] - c0[1]) > 1e-6 and abs(c6[2] - c0[2]) > 1e-6:
                            specs.append(
                                _with_layer(
                                    {
                                        "type": "BOX",
                                        "corner1": [c0[0], c0[1], c0[2]],
                                        "corner2": [c6[0], c6[1], c6[2]],
                                        "expectedDocUnits": doc_units_canon,
                                        "name": name,
                                        "userStrings": tags,
                                    }
                                )
                            )
                            continue
                    wf_pts = _wireframe_box_points(t_corners, preserve_precision=True)
                    if len(wf_pts) >= 2:
                        specs.append(
                            _with_layer(
                                {
                                    "type": "POLYLINE",
                                    "points": wf_pts,
                                    "expectedDocUnits": doc_units_canon,
                                    "name": name,
                                    "userStrings": tags,
                                }
                            )
                        )
                        continue
                raise SpeckleClientError(
                    "unsupported_slice_geometry",
                    f"Element {app_id!r} trusted geometry kind {lw_kind!r} cannot be materialized",
                )

        raw_elem_units = row.get("units")
        if raw_elem_units is None or not str(raw_elem_units).strip():
            raise SpeckleClientError(
                "missing_element_units",
                f"Refusing pull: element {app_id!r} has no explicit length units",
            )
        elem_units_str = str(raw_elem_units).strip()
        scale = unit_to_meters(elem_units_str) / doc_m

        # 1. Explicit line/grid segments (supports direct arrays or flattened `.x/.y/.z`)
        line_pair: tuple[tuple[float, float, float], tuple[float, float, float]] | None = None
        for skey, ekey in (("start", "end"), ("baseLine.start", "baseLine.end"), ("line.start", "line.end")):
            s_pt = _extract_vec3_from_row(row, skey)
            e_pt = _extract_vec3_from_row(row, ekey)
            if s_pt is not None and e_pt is not None:
                line_pair = (s_pt, e_pt)
                break
        if line_pair is not None:
            s_pt, e_pt = line_pair
            s_pt = _apply_row_transforms(
                s_pt,
                elem_units=elem_units_str,
                obj_tf=transform_mat,
                obj_tf_units=transform_units,
                place_tf=place_mat,
                place_tf_units=place_units,
            )
            e_pt = _apply_row_transforms(
                e_pt,
                elem_units=elem_units_str,
                obj_tf=transform_mat,
                obj_tf_units=transform_units,
                place_tf=place_mat,
                place_tf_units=place_units,
            )
            specs.append(
                _with_layer(
                    {
                        "type": "LINE",
                        "start": [round(s_pt[0] * scale, 6), round(s_pt[1] * scale, 6), round(s_pt[2] * scale, 6)],
                        "end": [round(e_pt[0] * scale, 6), round(e_pt[1] * scale, 6), round(e_pt[2] * scale, 6)],
                        "name": name,
                        "userStrings": tags,
                    }
                )
            )
            continue

        if isinstance(row.get("curvePoints"), Sequence) and not isinstance(row["curvePoints"], (str, bytes)) and len(row["curvePoints"]) >= 2:
            pts: list[list[float]] = []
            for p in row["curvePoints"]:
                if isinstance(p, Mapping) and {"x", "y", "z"} <= set(p):
                    raw_pt = (float(p["x"]), float(p["y"]), float(p["z"]))
                else:
                    raw_pt = (float(p[0]), float(p[1]), float(p[2]))
                raw_pt = _apply_row_transforms(
                    raw_pt,
                    elem_units=elem_units_str,
                    obj_tf=transform_mat,
                    obj_tf_units=transform_units,
                    place_tf=place_mat,
                    place_tf_units=place_units,
                )
                pts.append([round(raw_pt[0] * scale, 6), round(raw_pt[1] * scale, 6), round(raw_pt[2] * scale, 6)])
            specs.append(
                _with_layer(
                    {
                        "type": "POLYLINE",
                        "points": pts,
                        "name": name,
                        "userStrings": tags,
                    }
                )
            )
            continue

        # 2. Level outline at exact elevation
        if row.get("elevation") is not None:
            x0y0 = None
            if {"minX", "minY", "maxX", "maxY"} <= set(row):
                x0y0 = (
                    float(row["minX"]),
                    float(row["minY"]),
                    float(row["maxX"]),
                    float(row["maxY"]),
                )
            elif (
                row.get("bbox.min.x") is not None
                and row.get("bbox.min.y") is not None
                and row.get("bbox.max.x") is not None
                and row.get("bbox.max.y") is not None
            ):
                x0y0 = (
                    float(row["bbox.min.x"]),
                    float(row["bbox.min.y"]),
                    float(row["bbox.max.x"]),
                    float(row["bbox.max.y"]),
                )
            if x0y0 is not None:
                z_raw = float(row["elevation"])
                if row.get("elevationUnits") and str(row["elevationUnits"]).strip():
                    z_raw *= unit_to_meters(str(row["elevationUnits"])) / unit_to_meters(elem_units_str)
                raw_verts = [
                    (x0y0[0], x0y0[1], z_raw),
                    (x0y0[2], x0y0[1], z_raw),
                    (x0y0[2], x0y0[3], z_raw),
                    (x0y0[0], x0y0[3], z_raw),
                ]
                raw_verts = [
                    _apply_row_transforms(
                        v,
                        elem_units=elem_units_str,
                        obj_tf=transform_mat,
                        obj_tf_units=transform_units,
                        place_tf=place_mat,
                        place_tf_units=place_units,
                    )
                    for v in raw_verts
                ]
                level_pts = [
                    [round(v[0] * scale, 6), round(v[1] * scale, 6), round(v[2] * scale, 6)]
                    for v in raw_verts
                ]
                level_pts.append(list(level_pts[0]))
                specs.append(
                    _with_layer(
                        {
                            "type": "POLYLINE",
                            "points": level_pts,
                            "name": name,
                            "userStrings": tags,
                        }
                    )
                )
                continue

        # 3. Oriented or axis-aligned bounds -> 3D closed wireframe POLYLINE or optional axis BOX
        corners = _oriented_corners_from_box_row(
            row,
            scale,
            elem_units=elem_units_str,
            transform_matrix=transform_mat,
            transform_units=transform_units,
            placement_transform=place_mat,
            placement_transform_units=place_units,
        )
        if corners is not None:
            if use_axis_boxes and _is_axis_aligned_corners(corners):
                c0, c6 = corners[0], corners[6]
                if abs(c6[0] - c0[0]) > 1e-6 and abs(c6[1] - c0[1]) > 1e-6 and abs(c6[2] - c0[2]) > 1e-6:
                    specs.append(
                        _with_layer(
                            {
                                "type": "BOX",
                                "corner1": [round(c0[0], 6), round(c0[1], 6), round(c0[2], 6)],
                                "corner2": [round(c6[0], 6), round(c6[1], 6), round(c6[2], 6)],
                                "name": name,
                                "userStrings": tags,
                            }
                        )
                    )
                    continue
            wf_pts = _wireframe_box_points(corners)
            if len(wf_pts) >= 2:
                specs.append(
                    _with_layer(
                        {
                            "type": "POLYLINE",
                            "points": wf_pts,
                            "name": name,
                            "userStrings": tags,
                        }
                    )
                )
                continue

        # Fail closed instead of silently dropping unsupported leaf elements
        raise SpeckleClientError(
            "unsupported_slice_geometry",
            f"Element {app_id!r} (type={row.get('speckleType') or 'unknown'!r}) has no pullable lightweight geometry",
        )

    if not specs and not allow_empty:
        raise SpeckleClientError(
            "no_pullable_geometry",
            "No pullable bounding boxes, level outlines, or curves matched the requested slice",
        )
    return specs


def build_lightweight_create_specs(
    rows: Sequence[Mapping[str, Any]],
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    version_id: str,
    slice_id: str,
    generation_id: str,
    layer_id: str | None,
    doc_units: str,
    truncated: bool = False,
    use_axis_boxes: bool = False,
    allow_empty: bool = False,
) -> list[dict[str, Any]]:
    """Compatibility wrapper for Phase 2A lightweight `/create` spec construction."""
    return build_reference_create_specs(
        rows,
        storage=storage,
        project_id=project_id,
        model_id=model_id,
        version_id=version_id,
        slice_id=slice_id,
        generation_id=generation_id,
        layer_id=layer_id,
        doc_units=doc_units,
        truncated=truncated,
        use_axis_boxes=use_axis_boxes,
        allow_empty=allow_empty,
        detail="lightweight",
    )


async def _ensure_owned_layer(
    bridge: RhinoCustodyBridge,
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    slice_id: str,
    preferred_layer_id: str | None = None,
) -> dict[str, Any]:
    layers = await bridge.get_layers()

    async def _verify_layer_ownership(layer: dict[str, Any]) -> dict[str, Any]:
        lid = str(layer.get("id") or "")
        objs = await bridge.get_objects_on_layer(lid)
        for obj in objs:
            tags = obj.get("userStrings")
            if not _matches_slice_provenance(
                tags,
                principal_key=storage.principal_key,
                canonical_origin=storage.canonical_origin,
                project_id=project_id,
                model_id=model_id,
                slice_id=slice_id,
            ):
                raise SpeckleClientError(
                    "layer_ownership_conflict",
                    f"Existing layer {layer.get('fullPath') or lid!r} contains foreign or untagged objects",
                )
        return layer

    if preferred_layer_id:
        for layer in layers:
            if str(layer.get("id") or "") == preferred_layer_id:
                return await _verify_layer_ownership(layer)

    root_exists = any(str(l.get("fullPath") or "") == SPECKLE_REF_ROOT_LAYER for l in layers)
    if not root_exists:
        await bridge.create_layer(name=SPECKLE_REF_ROOT_LAYER)

    leaf_name = _owned_layer_leaf_name(
        storage, project_id=project_id, model_id=model_id, slice_id=slice_id
    )
    expected_full_path = f"{SPECKLE_REF_ROOT_LAYER}::{leaf_name}"
    for layer in layers:
        if str(layer.get("fullPath") or "") == expected_full_path:
            return await _verify_layer_ownership(layer)

    created = await bridge.create_layer(name=leaf_name, parent=SPECKLE_REF_ROOT_LAYER)
    if not created.get("id"):
        # Re-read layers to obtain immutable GUID
        refreshed = await bridge.get_layers()
        for layer in refreshed:
            if str(layer.get("fullPath") or "") == expected_full_path:
                return await _verify_layer_ownership(layer)
        raise SpeckleClientError("layer_creation_failed", f"Created layer {expected_full_path!r} returned no id")
    return created


def _object_manifest_entry(obj: Mapping[str, Any]) -> dict[str, str]:
    raw = obj.get("userStrings")
    tags = raw if isinstance(raw, Mapping) else {}
    return {
        "id": str(obj.get("id") or ""),
        "applicationId": str(tags.get(TAG_APPLICATION_ID) or "").strip(),
        "objectId": str(tags.get(TAG_OBJECT_ID) or "").strip(),
        "versionId": str(tags.get(TAG_VERSION_ID) or "").strip(),
    }


def _manifest_tags(entry: Mapping[str, Any]) -> dict[str, str]:
    out: dict[str, str] = {}
    for field_name, tag_key in (
        ("applicationId", TAG_APPLICATION_ID),
        ("objectId", TAG_OBJECT_ID),
        ("versionId", TAG_VERSION_ID),
    ):
        val = str(entry.get(field_name) or "").strip()
        if val:
            out[tag_key] = val
    return out


def _matches_object_manifest(
    live_objs: Sequence[Mapping[str, Any]],
    recorded_entries: Sequence[Mapping[str, Any]],
) -> bool:
    if len(live_objs) != len(recorded_entries):
        return False
    rec_by_id: dict[str, dict[str, str]] = {}
    for entry in recorded_entries:
        oid = str(entry.get("id") or "")
        if not oid or oid in rec_by_id:
            return False
        rec_by_id[oid] = {
            "applicationId": str(entry.get("applicationId") or "").strip(),
            "objectId": str(entry.get("objectId") or "").strip(),
            "versionId": str(entry.get("versionId") or "").strip(),
        }
    for obj in live_objs:
        live = _object_manifest_entry(obj)
        expected = rec_by_id.get(live["id"])
        if expected is None:
            return False
        if (
            not live["applicationId"]
            or not live["objectId"]
            or not live["versionId"]
            or live["applicationId"] != expected["applicationId"]
            or live["objectId"] != expected["objectId"]
            or live["versionId"] != expected["versionId"]
        ):
            return False
    return True


def _object_cutover_tags(obj: Mapping[str, Any]) -> dict[str, str]:
    raw = obj.get("userStrings")
    if not isinstance(raw, Mapping):
        return {}
    out: dict[str, str] = {}
    for key in (TAG_APPLICATION_ID, TAG_OBJECT_ID, TAG_VERSION_ID):
        val = str(raw.get(key) or "").strip()
        if val:
            out[key] = val
    return out


async def _delete_with_retry(
    bridge: RhinoCustodyBridge,
    ids: Sequence[str],
    *,
    expected_layer_id: str | None = None,
    expected_user_strings: Mapping[str, str] | None = None,
    expected_user_strings_by_id: Mapping[str, Mapping[str, str]] | None = None,
    require_present_objects: Sequence[Mapping[str, Any]] | None = None,
    max_attempts: int = 3,
) -> None:
    pending = list(dict.fromkeys(i for i in ids if i))
    for _ in range(max_attempts):
        if not pending:
            return
        per_id = (
            {pid: expected_user_strings_by_id[pid] for pid in pending if pid in expected_user_strings_by_id}
            if expected_user_strings_by_id
            else None
        )
        res = await bridge.delete_objects(
            pending,
            include_hidden=True,
            expected_layer_id=expected_layer_id,
            expected_user_strings=expected_user_strings,
            expected_user_strings_by_id=per_id or None,
            require_present_objects=require_present_objects,
        )
        raw_deleted = res.get("deletedCount")
        if isinstance(raw_deleted, bool) or not isinstance(raw_deleted, int) or raw_deleted < 0:
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned malformed deletedCount; mutation outcome is indeterminate",
                retryable=True,
            )
        raw_failed = res.get("failedIds")
        if raw_failed is None:
            raw_failed = []
        if not isinstance(raw_failed, list) or any(
            not isinstance(x, str) or not x.strip() for x in raw_failed
        ):
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned malformed failedIds; mutation outcome is indeterminate",
                retryable=True,
            )
        raw_reasons = res.get("failureReasons")
        if raw_reasons is None:
            raw_reasons = {}
        if not isinstance(raw_reasons, Mapping):
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned malformed failureReasons; mutation outcome is indeterminate",
                retryable=True,
            )
        failed = [x.strip() for x in raw_failed]
        pending_set = set(pending)
        failed_set = set(failed)
        if len(failed_set) != len(failed) or not (failed_set <= pending_set):
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned duplicate or unrequested failedIds; mutation outcome is indeterminate",
                retryable=True,
            )
        reason_keys = {str(k).strip() for k in raw_reasons.keys()}
        if reason_keys != failed_set:
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned mismatched failureReasons keys vs failedIds; mutation outcome is indeterminate",
                retryable=True,
            )
        for fid in failed:
            reason_val = raw_reasons.get(fid)
            if not isinstance(reason_val, str) or not reason_val.strip():
                raise SpeckleClientError(
                    "indeterminate_mutation",
                    f"POST /delete omitted failureReason for failedId {fid!r}; mutation outcome is indeterminate",
                    retryable=True,
                )
        if raw_deleted + len(failed) != len(pending):
            raise SpeckleClientError(
                "indeterminate_mutation",
                f"POST /delete returned inconsistent accounting (deletedCount={raw_deleted}, failedIds={len(failed)}, requested={len(pending)})",
                retryable=True,
            )
        env_success = res.get("_envelopeSuccess")
        if env_success is True and raw_deleted <= 0:
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned success=true with deletedCount=0; mutation outcome is indeterminate",
                retryable=True,
            )
        if env_success is False and (raw_deleted != 0 or len(failed) != len(pending)):
            raise SpeckleClientError(
                "indeterminate_mutation",
                "POST /delete returned success=false with contradictory partial/nonzero deletion count; mutation outcome is indeterminate",
                retryable=True,
            )
        failure_reasons = raw_reasons
        ownership_mismatches = [
            fid for fid in failed if str(failure_reasons.get(fid) or "").strip() == "ownership_mismatch"
        ]
        if ownership_mismatches:
            raise SpeckleClientError(
                "cutover_delete_ownership_mismatch",
                f"Refused to delete {len(ownership_mismatches)} object(s) whose layer or provenance tags changed",
            )
        retryable = [
            fid for fid in failed if str(failure_reasons.get(fid) or "").strip() != "not_found"
        ]
        if not retryable:
            return
        pending = retryable
    if pending:
        raise SpeckleClientError(
            "cutover_delete_incomplete",
            f"Failed to delete {len(pending)} superseded reference object(s) on owned layer",
        )


def _provenance_filter_map(
    *,
    principal_key: str,
    canonical_origin: str,
    project_id: str,
    model_id: str,
    slice_id: str,
    generation_id: str,
) -> dict[str, str]:
    return {
        TAG_ROLE: "reference",
        TAG_PRINCIPAL_KEY: principal_key,
        TAG_ORIGIN: canonical_origin,
        TAG_PROJECT_ID: project_id,
        TAG_MODEL_ID: model_id,
        TAG_SLICE_ID: slice_id,
        TAG_GENERATION_ID: generation_id,
    }


async def _recover_unfinished_journal(
    storage: PrincipalStorage,
    bridge: RhinoCustodyBridge,
    custody: PinnedDocumentCustody,
    journal: Mapping[str, Any],
    j_path: Path,
) -> dict[str, Any] | None:
    phase = str(journal.get("phase") or "")
    if phase not in {"staging_new", "cutover_started"}:
        return None

    layer_id = str(journal.get("ownedLayerId") or "")
    slice_id = str(journal.get("sliceId") or DEFAULT_SLICE_ID)
    project_id = str(journal.get("projectId") or "")
    model_id = str(journal.get("modelId") or "")
    j_version = str(journal.get("versionId") or "").strip()
    new_gen = str(journal.get("newGenerationId") or "")
    old_gen = str(journal.get("oldGenerationId") or "")
    j_principal = str(journal.get("principalKey") or storage.principal_key)
    j_origin = str(journal.get("canonicalOrigin") or storage.canonical_origin)
    prior_locked = bool(journal.get("priorLockState", True))
    target_locked = bool(journal.get("targetLockState", prior_locked))
    expected_app_ids = {
        str(x).strip() for x in (journal.get("expectedNewApplicationIds") or []) if str(x).strip()
    }
    raw_expected_count = journal.get("expectedCount")
    expected_count = int(raw_expected_count) if raw_expected_count is not None else len(expected_app_ids)
    is_verified_clear = (
        bool(journal.get("verifiedClear", False)) and expected_count == 0 and not expected_app_ids
    )

    layers = await bridge.get_layers()
    live_layer = next((l for l in layers if str(l.get("id") or "") == layer_id), None)
    if live_layer is None:
        if str(journal.get("localDocId") or "") != custody.local_doc_id:
            return None
        updated = dict(journal)
        updated["phase"] = "layer_missing_aborted"
        updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, updated, storage.speckle_root)
        return {"action": "aborted_missing_layer", "priorPhase": phase}

    # Verify layer ownership AND compute all recovery preconditions BEFORE touching layer lock!
    objs = await bridge.get_objects_on_layer(layer_id)
    for o in objs:
        if not _matches_slice_provenance(
            o.get("userStrings"),
            principal_key=j_principal,
            canonical_origin=j_origin,
            project_id=project_id,
            model_id=model_id,
            slice_id=slice_id,
        ):
            raise SpeckleClientError(
                "layer_ownership_conflict",
                f"Cannot recover layer {layer_id!r} containing foreign or untagged objects",
            )

    def _require_present_from_manifest(
        entries: Sequence[Mapping[str, Any]],
        *,
        generation_id: str,
    ) -> list[dict[str, Any]]:
        prov = _provenance_filter_map(
            principal_key=j_principal,
            canonical_origin=j_origin,
            project_id=project_id,
            model_id=model_id,
            slice_id=slice_id,
            generation_id=generation_id,
        )
        return [
            {
                "id": str(entry["id"]),
                "expectedLayerId": layer_id,
                "expectedUserStrings": {**prov, **_manifest_tags(entry)},
            }
            for entry in entries
            if entry.get("id")
        ]

    def _require_present_specs(req_objs: Sequence[Mapping[str, Any]]) -> list[dict[str, Any]]:
        return [
            {
                "id": str(o["id"]),
                "expectedLayerId": layer_id,
                "expectedUserStrings": {
                    str(k): str(v) for k, v in dict(o.get("userStrings") or {}).items()
                },
            }
            for o in req_objs
            if o.get("id")
        ]

    raw_expected_old_objs = journal.get("expectedOldObjects")
    has_old_manifest = isinstance(raw_expected_old_objs, list)
    old_manifest_by_id: dict[str, dict[str, Any]] = (
        {str(e.get("id") or ""): dict(e) for e in raw_expected_old_objs if isinstance(e, Mapping) and e.get("id")}
        if has_old_manifest
        else {}
    )
    raw_expected_new_objs = journal.get("expectedNewObjects")
    has_new_manifest = isinstance(raw_expected_new_objs, list)
    new_manifest_by_id: dict[str, dict[str, Any]] = (
        {str(e.get("id") or ""): dict(e) for e in raw_expected_new_objs if isinstance(e, Mapping) and e.get("id")}
        if has_new_manifest
        else {}
    )

    to_delete_objs: list[dict[str, Any]]
    delete_generation_id: str
    require_present: list[dict[str, Any]]
    per_obj_tags_override: dict[str, dict[str, str]] | None = None
    final_locked: bool
    next_phase: str
    action_report: dict[str, Any]

    if phase == "staging_new":
        to_delete_objs = [
            o
            for o in objs
            if str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen and o.get("id")
        ]
        delete_generation_id = new_gen
        require_present = []
        final_locked = prior_locked
        next_phase = "rolled_back"
        action_report = {
            "action": "rolled_back_staging_new",
            "deletedCount": len(to_delete_objs),
            "priorPhase": phase,
        }
    else:
        # phase == "cutover_started": verify COMPLETE replacement generation (all new_gen objects,
        # exact manifest IDs + versionId + object_id + app_ids, or verifiedClear) BEFORE deleting old_gen!
        all_new_gen_objs = [
            o
            for o in objs
            if str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen
        ]
        found_new_app_list = [
            str(o["userStrings"].get(TAG_APPLICATION_ID) or "").strip() for o in all_new_gen_objs
        ]
        new_version_and_id_ok = all(
            str(o["userStrings"].get(TAG_VERSION_ID) or "") == j_version
            and bool(str(o["userStrings"].get(TAG_OBJECT_ID) or "").strip())
            for o in all_new_gen_objs
        )
        new_manifest_ok = (
            _matches_object_manifest(all_new_gen_objs, raw_expected_new_objs)
            if has_new_manifest
            else True
        )
        if is_verified_clear:
            new_complete = len(all_new_gen_objs) == 0
        else:
            new_complete = (
                bool(j_version)
                and bool(expected_app_ids)
                and new_version_and_id_ok
                and new_manifest_ok
                and len(all_new_gen_objs) == expected_count
                and len(all_new_gen_objs) == len(expected_app_ids)
                and len(set(found_new_app_list)) == len(all_new_gen_objs)
                and set(found_new_app_list) == expected_app_ids
            )
        if not new_complete:
            raw_old_expected = journal.get("expectedOldApplicationIds")
            old_objs = [
                o
                for o in objs
                if old_gen and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == old_gen
            ]
            if has_old_manifest:
                old_intact = _matches_object_manifest(old_objs, raw_expected_old_objs)
            elif isinstance(raw_old_expected, list):
                expected_old_sorted = sorted(str(x).strip() for x in raw_old_expected if str(x).strip())
                found_old_sorted = sorted(
                    str(o["userStrings"].get(TAG_APPLICATION_ID) or "").strip() for o in old_objs
                )
                old_intact = (
                    (not old_gen and not expected_old_sorted)
                    or (
                        bool(old_gen)
                        and len(expected_old_sorted) == len(raw_old_expected)
                        and found_old_sorted == expected_old_sorted
                    )
                )
            else:
                old_intact = not old_gen and not old_objs

            if not old_intact:
                raise SpeckleClientError(
                    "partial_cutover_recovery_conflict",
                    f"Interrupted cutover on slice {slice_id!r} has neither a complete new generation nor a verified intact old generation; "
                    "leaving existing Rhino objects untouched to prevent data loss.",
                )

            to_delete_objs = [o for o in all_new_gen_objs if o.get("id")]
            delete_generation_id = new_gen
            if has_new_manifest:
                per_obj_tags_override = {}
                for o in to_delete_objs:
                    oid = str(o["id"])
                    rec = new_manifest_by_id.get(oid)
                    if rec is None:
                        raise SpeckleClientError(
                            "cutover_delete_ownership_mismatch",
                            f"Refused rollback: unexpected object {oid!r} not present in recorded new generation manifest",
                        )
                    per_obj_tags_override[oid] = _manifest_tags(rec)
            require_present = (
                _require_present_from_manifest(raw_expected_old_objs, generation_id=old_gen)
                if has_old_manifest
                else _require_present_specs(old_objs)
            )
            final_locked = prior_locked
            next_phase = "rolled_back_missing_new_gen"
            action_report = {
                "action": "preserved_old_gen_missing_new",
                "deletedPartialNewCount": len(to_delete_objs),
                "priorPhase": phase,
            }
        else:
            to_delete_objs = [
                o
                for o in objs
                if old_gen and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == old_gen and o.get("id")
            ]
            delete_generation_id = old_gen
            if has_old_manifest:
                per_obj_tags_override = {}
                for o in to_delete_objs:
                    oid = str(o["id"])
                    rec = old_manifest_by_id.get(oid)
                    if rec is None:
                        raise SpeckleClientError(
                            "cutover_delete_ownership_mismatch",
                            f"Refused cutover delete: unexpected old object {oid!r} not in recorded old generation manifest",
                        )
                    per_obj_tags_override[oid] = _manifest_tags(rec)
            require_present = (
                []
                if is_verified_clear
                else (
                    _require_present_from_manifest(raw_expected_new_objs, generation_id=new_gen)
                    if has_new_manifest
                    else _require_present_specs(all_new_gen_objs)
                )
            )
            final_locked = target_locked
            next_phase = "committed"
            action_report = {
                "action": "completed_cutover_started",
                "deletedCount": len(to_delete_objs),
                "priorPhase": phase,
            }

    layer_name = str(live_layer.get("name") or "")
    did_unlock = False
    try:
        if bool(live_layer.get("locked", False)):
            did_unlock = True
            await bridge.set_layer_lock(layer_id=layer_id, locked=False, name=layer_name)
        to_delete_ids = [str(o["id"]) for o in to_delete_objs]
        if to_delete_ids:
            per_obj_tags = (
                per_obj_tags_override
                if per_obj_tags_override is not None
                else {
                    str(o["id"]): tags
                    for o in to_delete_objs
                    if (tags := _object_cutover_tags(o))
                }
            )
            await _delete_with_retry(
                bridge,
                to_delete_ids,
                expected_layer_id=layer_id,
                expected_user_strings=_provenance_filter_map(
                    principal_key=j_principal,
                    canonical_origin=j_origin,
                    project_id=project_id,
                    model_id=model_id,
                    slice_id=slice_id,
                    generation_id=delete_generation_id,
                ),
                expected_user_strings_by_id=per_obj_tags or None,
                require_present_objects=require_present or None,
            )
        await bridge.set_layer_lock(layer_id=layer_id, locked=final_locked, name=layer_name)
        did_unlock = False
        updated = dict(journal)
        updated["phase"] = next_phase
        updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, updated, storage.speckle_root)
        return action_report
    except BaseException:
        if did_unlock:
            try:
                await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=layer_name)
            except BaseException:
                pass
        raise


def _same_session_unsaved_id(custody: PinnedDocumentCustody) -> str:
    return f"unsaved:{opaque_key(custody.host_generation_id)[:12]}:{custody.document_serial_number}"


def _live_slice_lock_key(
    storage: PrincipalStorage,
    custody: PinnedDocumentCustody,
    *,
    project_id: str,
    model_id: str,
    slice_id: str,
) -> str:
    return opaque_key(
        f"live\0{storage.principal_key}\0{storage.canonical_origin}\0"
        f"{custody.host_generation_id}\0{custody.document_serial_number}\0"
        f"{project_id}\0{model_id}\0{slice_id}"
    )


def _journal_matches_live_doc(
    jdata: Mapping[str, Any],
    custody: PinnedDocumentCustody,
    live_layer_ids: set[str],
) -> bool:
    if str(jdata.get("localDocId") or "") == custody.local_doc_id:
        return True
    owned_lid = str(jdata.get("ownedLayerId") or "")
    if not owned_lid or owned_lid not in live_layer_ids:
        return False
    # Save / Save As continuity on the SAME live Rhino listener + documentSerialNumber
    # (supports Untitled -> A.3dm AND A.3dm -> B.3dm; excludes copied .3dm files on new serials/hosts).
    if str(jdata.get("localDocId") or "") == _same_session_unsaved_id(custody):
        return True
    j_host = str(jdata.get("hostGenerationId") or "")
    j_sn = jdata.get("documentSerialNumber")
    return bool(
        j_host
        and j_host == custody.host_generation_id
        and j_sn == custody.document_serial_number
    )


def _scan_matching_unfinished_journal(
    storage: PrincipalStorage,
    *,
    j_path: Path,
    custody: PinnedDocumentCustody,
    project_id: str,
    model_id: str,
    slice_id: str,
    live_layer_ids: set[str],
) -> tuple[Path, dict[str, Any]] | tuple[None, None]:
    if _lstat_exists(j_path):
        jdata = read_json_file(
            assert_contained_regular_file(j_path, storage.speckle_root),
            storage.speckle_root,
        )
        return (j_path, jdata)
    journals_dir = _sync_journals_dir(storage)
    if not journals_dir.is_dir():
        return (None, None)
    for item in sorted(journals_dir.glob("*.json")):
        try:
            canon = assert_contained_regular_file(item, storage.speckle_root)
            jdata = read_json_file(canon, storage.speckle_root)
        except (SpecklePathError, SpeckleClientError, OSError):
            continue
        if (
            str(jdata.get("phase") or "") in {"staging_new", "cutover_started"}
            and str(jdata.get("projectId") or "") == project_id
            and str(jdata.get("modelId") or "") == model_id
            and str(jdata.get("sliceId") or "") == slice_id
            and _journal_matches_live_doc(jdata, custody, live_layer_ids)
        ):
            return (canon, jdata)
    return (None, None)


async def _acquire_journal_locks_with_saveas_continuity(
    storage: PrincipalStorage,
    *,
    bridge: RhinoCustodyBridge,
    custody: PinnedDocumentCustody,
    project_id: str,
    model_id: str,
    slice_id: str,
) -> tuple[list[SliceLock], Path, dict[str, Any] | None, list[dict[str, Any]]]:
    """Acquire common live-session lock BEFORE reading layers, then lock journal key(s)."""
    ensure_contained_dir(_sync_journals_dir(storage), storage.speckle_root)
    live_key = _live_slice_lock_key(
        storage,
        custody,
        project_id=project_id,
        model_id=model_id,
        slice_id=slice_id,
    )
    s_key = slice_journal_key(
        storage,
        project_id=project_id,
        model_id=model_id,
        local_doc_id=custody.local_doc_id,
        slice_id=slice_id,
    )
    primary_j_path = _journal_path(storage, s_key)

    held: list[SliceLock] = [acquire_slice_lock(storage, live_key, slice_id=slice_id)]
    try:
        doc_layers = await bridge.get_layers()
        live_layer_ids = {str(l.get("id") or "") for l in doc_layers if l.get("id")}
        primary_lock = acquire_slice_lock(storage, s_key, slice_id=slice_id)
        held.append(primary_lock)
        found_jpath, prior_journal = _scan_matching_unfinished_journal(
            storage,
            j_path=primary_j_path,
            custody=custody,
            project_id=project_id,
            model_id=model_id,
            slice_id=slice_id,
            live_layer_ids=live_layer_ids,
        )
        if found_jpath is not None and found_jpath.stem != s_key:
            # Release primary journal lock (keep live_lock held!), acquire BOTH journal locks in sorted order
            found_key = found_jpath.stem
            release_slice_lock(storage, primary_lock)
            held = held[:1]
            for lock_k in sorted({s_key, found_key}):
                held.append(acquire_slice_lock(storage, lock_k, slice_id=slice_id))
            found_jpath, prior_journal = _scan_matching_unfinished_journal(
                storage,
                j_path=found_jpath,
                custody=custody,
                project_id=project_id,
                model_id=model_id,
                slice_id=slice_id,
                live_layer_ids=live_layer_ids,
            )
        return held, (found_jpath or primary_j_path), prior_journal, doc_layers
    except BaseException:
        for lk in reversed(held):
            release_slice_lock(storage, lk)
        raise


async def recover_local_slice_journal_if_pending(
    *,
    storage: PrincipalStorage,
    bridge: RhinoCustodyBridge,
    project_id: str,
    model_id: str,
    slice_id: str,
    out_journal: dict[str, Any] | None = None,
) -> dict[str, Any] | None:
    """Execute deterministic local recovery for an unfinished slice journal before upstream fetch."""
    custody = bridge.custody
    if custody is None:
        raise RuntimeError("recover_local_slice_journal_if_pending called before pin_document")
    valid_slice_id = validate_operation_id(slice_id)
    held_locks, j_path, prior_journal, _doc_layers = await _acquire_journal_locks_with_saveas_continuity(
        storage,
        bridge=bridge,
        custody=custody,
        project_id=project_id,
        model_id=model_id,
        slice_id=valid_slice_id,
    )
    try:
        if prior_journal is not None and prior_journal.get("phase") in {"staging_new", "cutover_started"}:
            report = await _recover_unfinished_journal(storage, bridge, custody, prior_journal, j_path)
            if out_journal is not None:
                out_journal.clear()
                out_journal.update(prior_journal)
            return report
        return None
    finally:
        for lk in reversed(held_locks):
            release_slice_lock(storage, lk)


async def pull_rhino_ref_context(
    *,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    version_id: str,
    slice_id: str,
    elements: Sequence[Mapping[str, Any]],
    truncated: bool,
    authorization_state: str,
    call_rhino_fn: CallRhinoFn | None = None,
    bridge: RhinoCustodyBridge | None = None,
    expected_host_generation_id: str | None = None,
    expected_document_serial_number: int | None = None,
    lock_layer: bool = True,
    use_axis_boxes: bool = False,
    pre_recovered_report: dict[str, Any] | None = None,
    pre_recovered_journal: Mapping[str, Any] | None = None,
    detail: str = "lightweight",
    reader_format: str | None = None,
    trusted_full_geometries: Mapping[int, TrustedFullGeometry] | None = None,
) -> dict[str, Any]:
    """Execute crash-recoverable two-generation sync of validated reference elements onto owned Rhino layer."""
    valid_slice_id = validate_operation_id(slice_id)
    if bridge is None:
        bridge = RhinoCustodyBridge(call_rhino_fn)
    if bridge.custody is None:
        custody = await bridge.pin_document(
            expected_host_generation_id=expected_host_generation_id,
            expected_document_serial_number=expected_document_serial_number,
        )
    else:
        custody = bridge.custody

    new_gen_id = f"gen-{uuid.uuid4().hex[:12]}"
    fallback_specs: dict[int, dict[str, Any]] = {}
    # Validate complete slice manifest & build specs BEFORE creating/adopting any Rhino layer!
    create_specs = build_reference_create_specs(
        elements,
        storage=storage,
        project_id=project_id,
        model_id=model_id,
        version_id=version_id,
        slice_id=valid_slice_id,
        generation_id=new_gen_id,
        layer_id=None,
        doc_units=custody.units,
        truncated=truncated,
        use_axis_boxes=use_axis_boxes,
        allow_empty=True,
        detail=detail,
        reader_format=reader_format,
        trusted_full_geometries=trusted_full_geometries,
        out_fallback_specs=fallback_specs,
    )
    expected_app_ids = [str(s["userStrings"][TAG_APPLICATION_ID]) for s in create_specs]
    expected_app_id_set = set(expected_app_ids)

    held_locks, j_path, prior_journal, doc_layers = await _acquire_journal_locks_with_saveas_continuity(
        storage,
        bridge=bridge,
        custody=custody,
        project_id=project_id,
        model_id=model_id,
        slice_id=valid_slice_id,
    )
    unlocked_for_sync = False
    owned_layer_id = ""
    owned_layer_name = ""
    prior_locked = False
    try:
        recovery_report: dict[str, Any] | None = pre_recovered_report
        if prior_journal is not None and prior_journal.get("phase") in {"staging_new", "cutover_started"}:
            recovery_report = await _recover_unfinished_journal(storage, bridge, custody, prior_journal, j_path)
            doc_layers = await bridge.get_layers()

        effective_prior_journal: Mapping[str, Any] | None = (
            prior_journal if prior_journal is not None else pre_recovered_journal
        )
        preferred_layer_id = (
            str(effective_prior_journal.get("ownedLayerId") or "") if effective_prior_journal else ""
        )
        # If upstream returned a verified empty set, only proceed if an owned layer already has elements to clear
        # OR this retry just finished recovering the exact interrupted verifiedClear cutover!
        if not create_specs:
            leaf_path = (
                f"{SPECKLE_REF_ROOT_LAYER}::"
                f"{_owned_layer_leaf_name(storage, project_id=project_id, model_id=model_id, slice_id=valid_slice_id)}"
            )
            candidate_layer = next(
                (
                    l
                    for l in doc_layers
                    if (preferred_layer_id and str(l.get("id") or "") == preferred_layer_id)
                    or str(l.get("fullPath") or "") == leaf_path
                ),
                None,
            )
            if (
                recovery_report is not None
                and recovery_report.get("action") == "completed_cutover_started"
                and effective_prior_journal is not None
                and bool(effective_prior_journal.get("verifiedClear", False))
                and str(effective_prior_journal.get("versionId") or "") == version_id
                and candidate_layer is not None
            ):
                rec_lid = str(candidate_layer["id"])
                rec_objects = await bridge.get_objects_on_layer(rec_lid)
                if not rec_objects:
                    rec_name = str(candidate_layer.get("name") or "")
                    await bridge.set_layer_lock(layer_id=rec_lid, locked=bool(lock_layer), name=rec_name)
                    return {
                        "principalKey": storage.principal_key,
                        "canonicalOrigin": storage.canonical_origin,
                        "authorizationState": authorization_state,
                        "mode": "rhino_ref",
                        "detail": detail,
                        "projectId": project_id,
                        "modelId": model_id,
                        "versionId": version_id,
                        "sliceId": valid_slice_id,
                        "ownedLayerId": rec_lid,
                        "ownedLayerPath": candidate_layer.get("fullPath") or leaf_path,
                        "layerLocked": bool(lock_layer),
                        "oldGenerationId": None,
                        "newGenerationId": None,
                        "createdCount": 0,
                        "fallbackMeshCount": 0,
                        "deletedOldCount": int(recovery_report.get("deletedCount") or 0),
                        "createdIds": [],
                        "recoveredPriorJournal": recovery_report,
                        "custody": {
                            "hostGenerationId": custody.host_generation_id,
                            "documentSerialNumber": custody.document_serial_number,
                            "localDocId": custody.local_doc_id,
                            "units": custody.units,
                        },
                    }
            if candidate_layer is None:
                raise SpeckleClientError(
                    "no_pullable_geometry",
                    "No pullable bounding boxes, level outlines, or curves matched the requested slice",
                )
            existing_empty_check = await bridge.get_objects_on_layer(str(candidate_layer["id"]))
            if not existing_empty_check:
                raise SpeckleClientError(
                    "no_pullable_geometry",
                    "No pullable bounding boxes, level outlines, or curves matched the requested slice",
                )

        owned_layer = await _ensure_owned_layer(
            bridge,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            slice_id=valid_slice_id,
            preferred_layer_id=preferred_layer_id or None,
        )
        owned_layer_id = str(owned_layer["id"])
        owned_layer_name = str(owned_layer.get("name") or "")
        prior_locked = bool(owned_layer.get("locked", False))
        is_full_detail = str(detail).strip().lower() == "full"
        total_wire_bytes = 0
        for spec_idx, spec in enumerate(create_specs):
            spec["layerId"] = owned_layer_id
            wire_bytes = _serialized_wire_bytes(bridge._pinned_payload(spec))
            if wire_bytes > MAX_CREATE_WIRE_BYTES:
                raise SpeckleClientError(
                    "payload_limit_exceeded",
                    f"Serialized /create request body ({wire_bytes} bytes) exceeds 48 MiB wire limit",
                )
            total_wire_bytes += wire_bytes
            fb_spec = fallback_specs.get(spec_idx)
            if fb_spec is not None:
                fb_spec["layerId"] = owned_layer_id
                fb_wire_bytes = _serialized_wire_bytes(bridge._pinned_payload(fb_spec))
                if fb_wire_bytes > MAX_CREATE_WIRE_BYTES:
                    raise SpeckleClientError(
                        "payload_limit_exceeded",
                        f"Serialized fallback /create request body ({fb_wire_bytes} bytes) exceeds 48 MiB wire limit",
                    )
                total_wire_bytes += fb_wire_bytes
            if is_full_detail and total_wire_bytes > MAX_FULL_PULL_BYTES:
                raise SpeckleClientError(
                    "payload_limit_exceeded",
                    f"Cumulative serialized full pull wire payload ({total_wire_bytes} bytes) exceeds 64 MiB limit",
                )

        # Discover old generation IDs on owned layer strictly matching full provenance
        existing_objs = await bridge.get_objects_on_layer(owned_layer_id)
        old_objs: list[dict[str, Any]] = []
        for o in existing_objs:
            tags = o.get("userStrings")
            if not _matches_slice_provenance(
                tags,
                principal_key=storage.principal_key,
                canonical_origin=storage.canonical_origin,
                project_id=project_id,
                model_id=model_id,
                slice_id=valid_slice_id,
            ):
                raise SpeckleClientError(
                    "layer_ownership_conflict",
                    f"Owned layer {owned_layer_id!r} contains foreign or untagged object {o.get('id')!r}",
                )
            old_objs.append(o)

        old_gens = sorted({str(o["userStrings"][TAG_GENERATION_ID]) for o in old_objs})
        if len(old_gens) > 1:
            raise SpeckleClientError(
                "ambiguous_old_generations",
                f"Owned layer {owned_layer_id!r} contains multiple existing generations {old_gens!r}; "
                "refusing automatic cutover",
            )
        old_gen_id = old_gens[0] if old_gens else ""
        expected_old_app_ids = sorted(
            str(o["userStrings"].get(TAG_APPLICATION_ID) or "").strip() for o in old_objs
        )
        if len(set(expected_old_app_ids)) != len(old_objs) or any(not x for x in expected_old_app_ids):
            raise SpeckleClientError(
                "ambiguous_old_generations",
                f"Owned layer {owned_layer_id!r} contains missing or duplicate applicationIds in existing generation; "
                "refusing automatic cutover",
            )
        target_lock = bool(lock_layer)

        journal_doc: dict[str, Any] = {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "versionId": version_id,
            "hostGenerationId": custody.host_generation_id,
            "documentSerialNumber": custody.document_serial_number,
            "localDocId": custody.local_doc_id,
            "sliceId": valid_slice_id,
            "ownedLayerId": owned_layer_id,
            "priorLockState": prior_locked,
            "targetLockState": target_lock,
            "oldGenerationId": old_gen_id,
            "expectedOldApplicationIds": expected_old_app_ids,
            "expectedOldObjects": [_object_manifest_entry(o) for o in old_objs],
            "newGenerationId": new_gen_id,
            "expectedCount": len(create_specs),
            "expectedNewApplicationIds": expected_app_ids,
            "verifiedClear": len(create_specs) == 0,
            "phase": "staging_new",
            "updatedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        if prior_locked:
            unlocked_for_sync = True
            await bridge.set_layer_lock(layer_id=owned_layer_id, locked=False, name=owned_layer_name)

        created_ids: list[str] = []
        fallback_mesh_count = 0
        expected_new_manifest: list[dict[str, str]] = []
        for spec_idx, spec in enumerate(create_specs):
            try:
                created = await bridge.create_object(spec)
            except SpeckleClientError as exc:
                fb_spec = fallback_specs.get(spec_idx)
                if (
                    exc.code in {"unsupported_3dm_geometry_type", "invalid_3dm_geometry"}
                    and fb_spec is not None
                ):
                    created = await bridge.create_object(fb_spec)
                    fallback_mesh_count += 1
                else:
                    raise
            cid = str(created.get("id") or "").strip()
            if not cid:
                raise SpeckleClientError(
                    "indeterminate_mutation",
                    "POST /create did not return an object id for staged reference object",
                    retryable=True,
                )
            created_ids.append(cid)
            spec_tags = spec["userStrings"]
            expected_new_manifest.append(
                {
                    "id": cid,
                    "applicationId": str(spec_tags[TAG_APPLICATION_ID]).strip(),
                    "objectId": str(spec_tags[TAG_OBJECT_ID]).strip(),
                    "versionId": str(spec_tags[TAG_VERSION_ID]).strip(),
                }
            )

        # Verify created objects & exact spec-derived provenance tags on owned layer before cutover
        post_create_objs = await bridge.get_objects_on_layer(owned_layer_id)
        verified_new_objs: list[dict[str, Any]] = []
        if create_specs:
            verified_new_objs = [
                o
                for o in post_create_objs
                if _matches_slice_provenance(
                    o.get("userStrings"),
                    principal_key=storage.principal_key,
                    canonical_origin=storage.canonical_origin,
                    project_id=project_id,
                    model_id=model_id,
                    slice_id=valid_slice_id,
                )
                and str(o["userStrings"].get(TAG_VERSION_ID) or "") == version_id
                and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen_id
            ]
            found_app_ids = {str(o["userStrings"].get(TAG_APPLICATION_ID) or "") for o in verified_new_objs}
            if (
                len(verified_new_objs) != len(create_specs)
                or found_app_ids != expected_app_id_set
                or not _matches_object_manifest(verified_new_objs, expected_new_manifest)
            ):
                raise SpeckleClientError(
                    "staging_verification_failed",
                    f"Expected {len(create_specs)} verified staged objects matching requested specs on layer "
                    f"{owned_layer_id!r}, verified {len(verified_new_objs)}",
                )

        # Persist cutover_started (including exact spec-derived replacement manifest) BEFORE deleting old objects!
        journal_doc["expectedNewObjects"] = expected_new_manifest
        journal_doc["phase"] = "cutover_started"
        journal_doc["updatedAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        # Select ONLY objects still on owned_layer_id matching full provenance + old_gen_id right before cutover delete
        old_obj_ids: list[str] = []
        if old_gen_id:
            old_cutover_objs = [
                o
                for o in post_create_objs
                if str(o.get("layerId") or owned_layer_id) == owned_layer_id
                and _matches_slice_provenance(
                    o.get("userStrings"),
                    principal_key=storage.principal_key,
                    canonical_origin=storage.canonical_origin,
                    project_id=project_id,
                    model_id=model_id,
                    slice_id=valid_slice_id,
                )
                and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == old_gen_id
                and o.get("id")
            ]
            old_obj_ids = [str(o["id"]) for o in old_cutover_objs]
            if old_obj_ids:
                recorded_old_tags_by_id = {
                    str(e["id"]): _manifest_tags(e)
                    for e in (journal_doc.get("expectedOldObjects") or [])
                    if isinstance(e, Mapping) and e.get("id")
                }
                for oid in old_obj_ids:
                    if oid not in recorded_old_tags_by_id:
                        raise SpeckleClientError(
                            "cutover_delete_ownership_mismatch",
                            f"Refused cutover delete: unexpected old object {oid!r} missing from pre-staging manifest",
                        )
                old_cutover_tags_by_id = {
                    oid: recorded_old_tags_by_id[oid]
                    for oid in old_obj_ids
                    if recorded_old_tags_by_id[oid]
                }
                new_prov = _provenance_filter_map(
                    principal_key=storage.principal_key,
                    canonical_origin=storage.canonical_origin,
                    project_id=project_id,
                    model_id=model_id,
                    slice_id=valid_slice_id,
                    generation_id=new_gen_id,
                )
                require_present = (
                    [
                        {
                            "id": str(entry["id"]),
                            "expectedLayerId": owned_layer_id,
                            "expectedUserStrings": {**new_prov, **_manifest_tags(entry)},
                        }
                        for entry in expected_new_manifest
                    ]
                    if create_specs
                    else None
                )
                await _delete_with_retry(
                    bridge,
                    old_obj_ids,
                    expected_layer_id=owned_layer_id,
                    expected_user_strings=_provenance_filter_map(
                        principal_key=storage.principal_key,
                        canonical_origin=storage.canonical_origin,
                        project_id=project_id,
                        model_id=model_id,
                        slice_id=valid_slice_id,
                        generation_id=old_gen_id,
                    ),
                    expected_user_strings_by_id=old_cutover_tags_by_id or None,
                    require_present_objects=require_present or None,
                )

        await bridge.set_layer_lock(layer_id=owned_layer_id, locked=target_lock, name=owned_layer_name)
        unlocked_for_sync = False

        journal_doc["phase"] = "committed"
        journal_doc["updatedAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        return {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "authorizationState": authorization_state,
            "mode": "rhino_ref",
            "detail": detail,
            "projectId": project_id,
            "modelId": model_id,
            "versionId": version_id,
            "sliceId": valid_slice_id,
            "ownedLayerId": owned_layer_id,
            "ownedLayerPath": owned_layer.get("fullPath") or f"{SPECKLE_REF_ROOT_LAYER}::{owned_layer_name}",
            "layerLocked": target_lock,
            "oldGenerationId": old_gen_id or None,
            "newGenerationId": new_gen_id,
            "createdCount": len(created_ids),
            "fallbackMeshCount": fallback_mesh_count,
            "deletedOldCount": len(old_obj_ids),
            "createdIds": created_ids,
            "recoveredPriorJournal": recovery_report,
            "custody": {
                "hostGenerationId": custody.host_generation_id,
                "documentSerialNumber": custody.document_serial_number,
                "localDocId": custody.local_doc_id,
                "units": custody.units,
            },
        }
    except BaseException:
        if unlocked_for_sync and owned_layer_id:
            try:
                await bridge.set_layer_lock(
                    layer_id=owned_layer_id, locked=prior_locked, name=owned_layer_name
                )
            except BaseException:
                pass
        raise
    finally:
        for lk in reversed(held_locks):
            release_slice_lock(storage, lk)
