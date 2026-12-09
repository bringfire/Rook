"""Phase 2A Rhino reference-slice inspection, strict custody bridge, and two-generation sync."""

from __future__ import annotations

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
_UNIT_ALIASES_TO_METERS = {
    "m": 1.0,
    "meter": 1.0,
    "meters": 1.0,
    "metre": 1.0,
    "metres": 1.0,
    "cm": 0.01,
    "centimeter": 0.01,
    "centimeters": 0.01,
    "centimetre": 0.01,
    "centimetres": 0.01,
    "mm": 0.001,
    "millimeter": 0.001,
    "millimeters": 0.001,
    "millimetre": 0.001,
    "millimetres": 0.001,
    "km": 1000.0,
    "kilometer": 1000.0,
    "kilometers": 1000.0,
    "kilometre": 1000.0,
    "kilometres": 1000.0,
    "ft": 0.3048,
    "foot": 0.3048,
    "feet": 0.3048,
    "in": 0.0254,
    "inch": 0.0254,
    "inches": 0.0254,
    "yd": 0.9144,
    "yard": 0.9144,
    "yards": 0.9144,
    "mi": 1609.344,
    "mile": 1609.344,
    "miles": 1609.344,
}

CallRhinoFn = Callable[..., Awaitable[dict[str, Any]]]

_HELD_LOCKS_GUARD = threading.Lock()
_HELD_LOCK_PATHS: set[Path] = set()


def unit_to_meters(unit: str | None) -> float:
    """Resolve a required Rhino/Speckle unit name to meters; fail closed if unknown."""
    if not unit or not str(unit).strip():
        raise SpeckleClientError("missing_units", "Unit name is required for geometric scaling")
    key = str(unit).strip().lower()
    if key in _UNIT_ALIASES_TO_METERS:
        return _UNIT_ALIASES_TO_METERS[key]
    raise SpeckleClientError("unsupported_units", f"Unsupported length unit {unit!r}")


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


def _raise_on_native_error(response: Mapping[str, Any], *, action: str) -> Mapping[str, Any]:
    if response.get("success") is True:
        data = response.get("data")
        return data if isinstance(data, Mapping) else {}
    raw_data = response.get("data")
    if isinstance(raw_data, Mapping):
        code = str(raw_data.get("errorCode") or raw_data.get("code") or "rhino_bridge_error")
        msg = str(raw_data.get("error") or raw_data.get("errorMessage") or raw_data.get("message") or action)
        raise SpeckleClientError(code, msg)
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
    ) -> Mapping[str, Any]:
        payload = self._pinned_payload(data)
        resp = await self._call_rhino(endpoint, method=method, data=payload)
        if endpoint == "/gh/document":
            return resp
        return _raise_on_native_error(resp, action=f"{method} {endpoint}")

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
        created = dict(await self.call_pinned("/create", method="POST", data=body))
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
    ) -> dict[str, Any]:
        if not ids:
            return {"deletedCount": 0, "failedIds": []}
        body: dict[str, Any] = {"ids": list(ids), "includeHidden": bool(include_hidden)}
        if expected_layer_id:
            body["expectedLayerId"] = str(expected_layer_id)
        if expected_user_strings:
            body["expectedUserStrings"] = {str(k): str(v) for k, v in expected_user_strings.items()}
        payload = self._pinned_payload(body)
        resp = await self._call_rhino("/delete", method="POST", data=payload)
        raw_data = resp.get("data")
        if (
            resp.get("success") is not True
            and isinstance(raw_data, Mapping)
            and ("failedIds" in raw_data or "deletedCount" in raw_data)
            and not raw_data.get("errorCode")
            and not raw_data.get("code")
        ):
            return dict(raw_data)
        return dict(_raise_on_native_error(resp, action="POST /delete"))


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

    all_journals = _read_unfinished_journals(storage)
    unfinished_layer_ids = {str(j.get("ownedLayerId") or "") for j in all_journals if j.get("ownedLayerId")}

    layers = await bridge.get_layers()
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

    live_layer_ids = {str(l.get("id") or "") for l in ref_layers if l.get("id")}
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
        for j in all_journals
        if j.get("localDocId") == custody.local_doc_id
        or str(j.get("ownedLayerId") or "") in live_layer_ids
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
        elif expected_gh_document_id:
            err_msg = (
                str(gh_resp["data"].get("error") or gh_resp["data"].get("message") or "")
                if isinstance(gh_resp.get("data"), Mapping)
                else str(gh_resp.get("data") or "")
            )
            raise SpeckleClientError(
                "gh_document_mismatch" if "mismatch" in err_msg.lower() else "gh_document_unavailable",
                err_msg or "expected_gh_document_id was supplied but Grasshopper document custody could not be verified",
            )

    if any_online_auth_failed and not any_online_head_ok:
        auth_state = "auth_failed"
    elif any_online_auth_failed and any_online_head_ok:
        auth_state = "partial_auth_failed"
    elif any_online_head_ok:
        auth_state = "verified_online"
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


def _wireframe_box_points(corners: Sequence[tuple[float, float, float]]) -> list[list[float]]:
    """Build a single 17-vertex closed 3D polyline traversing all 12 edges of a hexahedron.

    Expects 8 corners ordered:
      0..3 = bottom face (z0): (000), (100), (110), (010)
      4..7 = top face    (z1): (001), (101), (111), (011)
    Ends at corner 0 so `points[0] == points[-1]`.
    """
    c = corners
    order = [0, 1, 2, 3, 0, 4, 5, 1, 5, 6, 2, 6, 7, 3, 7, 4, 0]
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


def _apply_matrix4(pt: tuple[float, float, float], mat: Sequence[Any]) -> tuple[float, float, float]:
    m = [float(x) for x in mat]
    x, y, z = pt
    w = m[12] * x + m[13] * y + m[14] * z + m[15]
    if abs(w) < 1e-12:
        w = 1.0
    return (
        (m[0] * x + m[1] * y + m[2] * z + m[3]) / w,
        (m[4] * x + m[5] * y + m[6] * z + m[7]) / w,
        (m[8] * x + m[9] * y + m[10] * z + m[11]) / w,
    )


def _oriented_corners_from_box_row(elem: Mapping[str, Any], scale: float) -> list[tuple[float, float, float]] | None:
    if isinstance(elem.get("corners"), Sequence) and len(elem["corners"]) == 8:
        pts: list[tuple[float, float, float]] = []
        for pt in elem["corners"]:
            if not isinstance(pt, Sequence) or len(pt) < 3:
                return None
            pts.append((float(pt[0]) * scale, float(pt[1]) * scale, float(pt[2]) * scale))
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
        raw_tf = elem.get("transform")
        if isinstance(raw_tf, str):
            stripped_tf = raw_tf.strip()
            if stripped_tf.startswith("["):
                try:
                    import json as _json
                    raw_tf = _json.loads(stripped_tf)
                except Exception:
                    raw_tf = None
            elif "," in stripped_tf:
                try:
                    raw_tf = [float(p.strip()) for p in stripped_tf.split(",") if p.strip()]
                except ValueError:
                    raw_tf = None
        if isinstance(raw_tf, Sequence) and not isinstance(raw_tf, (str, bytes)) and len(raw_tf) == 16:
            corners = [_apply_matrix4(pt, raw_tf) for pt in corners]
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
    """Validate slice completeness and translate elements into lightweight `/create` bodies."""
    if truncated:
        raise SpeckleClientError(
            "incomplete_slice_manifest",
            "Refusing to pull truncated slice manifest into Rhino; narrow filters or increase limit",
        )

    seen_app_ids: set[str] = set()
    doc_m = unit_to_meters(doc_units)
    specs: list[dict[str, Any]] = []

    for row in rows:
        if row.get("_isContainer") is True:
            continue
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

        if row.get("_unsupportedBbox") is True:
            raise SpeckleClientError(
                "unsupported_slice_geometry",
                f"Element {app_id!r} contains an unsupported bounding-box structure",
            )

        raw_elem_units = row.get("units")
        if raw_elem_units is None or not str(raw_elem_units).strip():
            raise SpeckleClientError(
                "missing_element_units",
                f"Refusing pull: element {app_id!r} has no explicit length units",
            )
        scale = unit_to_meters(str(raw_elem_units)) / doc_m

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
                    pts.append([round(float(p["x"]) * scale, 6), round(float(p["y"]) * scale, 6), round(float(p["z"]) * scale, 6)])
                else:
                    pts.append([round(float(p[0]) * scale, 6), round(float(p[1]) * scale, 6), round(float(p[2]) * scale, 6)])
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
                z = round(float(row["elevation"]) * scale, 6)
                x0, y0, x1, y1 = (
                    round(x0y0[0] * scale, 6),
                    round(x0y0[1] * scale, 6),
                    round(x0y0[2] * scale, 6),
                    round(x0y0[3] * scale, 6),
                )
                specs.append(
                    _with_layer(
                        {
                            "type": "POLYLINE",
                            "points": [[x0, y0, z], [x1, y0, z], [x1, y1, z], [x0, y1, z], [x0, y0, z]],
                            "name": name,
                            "userStrings": tags,
                        }
                    )
                )
                continue

        # 3. Oriented or axis-aligned bounds -> 3D closed wireframe POLYLINE or optional axis BOX
        corners = _oriented_corners_from_box_row(row, scale)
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
            specs.append(
                _with_layer(
                    {
                        "type": "POLYLINE",
                        "points": _wireframe_box_points(corners),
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


async def _delete_with_retry(
    bridge: RhinoCustodyBridge,
    ids: Sequence[str],
    *,
    expected_layer_id: str | None = None,
    expected_user_strings: Mapping[str, str] | None = None,
    max_attempts: int = 3,
) -> None:
    pending = list(dict.fromkeys(i for i in ids if i))
    for _ in range(max_attempts):
        if not pending:
            return
        res = await bridge.delete_objects(
            pending,
            include_hidden=True,
            expected_layer_id=expected_layer_id,
            expected_user_strings=expected_user_strings,
        )
        failed = [str(x) for x in (res.get("failedIds") or []) if x]
        failure_reasons = res.get("failureReasons") if isinstance(res.get("failureReasons"), Mapping) else {}
        ownership_mismatches = [
            fid for fid in failed if str(failure_reasons.get(fid) or "") == "ownership_mismatch"
        ]
        if ownership_mismatches:
            raise SpeckleClientError(
                "cutover_delete_ownership_mismatch",
                f"Refused to delete {len(ownership_mismatches)} object(s) whose layer or provenance tags changed",
            )
        retryable = [fid for fid in failed if str(failure_reasons.get(fid) or "") != "not_found"]
        if not retryable:
            if not failed and int(res.get("deletedCount") or 0) >= len(pending):
                return
            if failed and len(retryable) == 0:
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
    expected_count = int(journal.get("expectedCount") or len(expected_app_ids))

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

    # Verify layer ownership on existing objects BEFORE touching layer lock!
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

    layer_name = str(live_layer.get("name") or "")
    did_unlock = False
    if bool(live_layer.get("locked", False)):
        await bridge.set_layer_lock(layer_id=layer_id, locked=False, name=layer_name)
        did_unlock = True

    try:
        if phase == "staging_new":
            to_delete = [
                str(o["id"])
                for o in objs
                if str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen and o.get("id")
            ]
            if to_delete:
                await _delete_with_retry(
                    bridge,
                    to_delete,
                    expected_layer_id=layer_id,
                    expected_user_strings=_provenance_filter_map(
                        principal_key=j_principal,
                        canonical_origin=j_origin,
                        project_id=project_id,
                        model_id=model_id,
                        slice_id=slice_id,
                        generation_id=new_gen,
                    ),
                )
            await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=layer_name)
            did_unlock = False
            updated = dict(journal)
            updated["phase"] = "rolled_back"
            updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
            atomic_write_json(j_path, updated, storage.speckle_root)
            return {"action": "rolled_back_staging_new", "deletedCount": len(to_delete), "priorPhase": phase}

        # phase == "cutover_started": verify COMPLETE replacement generation (including versionId + object_id + app_ids) BEFORE deleting old_gen!
        new_objs = [
            o
            for o in objs
            if str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen
            and (not j_version or str(o["userStrings"].get(TAG_VERSION_ID) or "") == j_version)
        ]
        found_new_app_ids = {
            str(o["userStrings"].get(TAG_APPLICATION_ID) or "").strip() for o in new_objs
        }
        new_complete = (
            bool(j_version)
            and bool(expected_app_ids)
            and len(new_objs) == expected_count
            and len(new_objs) == len(expected_app_ids)
            and found_new_app_ids == expected_app_ids
        )
        if not new_complete:
            # Verify whether old_gen is 100% intact before rolling back any partial new_gen!
            raw_old_expected = journal.get("expectedOldApplicationIds")
            old_objs = [
                o
                for o in objs
                if old_gen and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == old_gen
            ]
            if isinstance(raw_old_expected, list):
                expected_old_set = {str(x).strip() for x in raw_old_expected if str(x).strip()}
                found_old_set = {
                    str(o["userStrings"].get(TAG_APPLICATION_ID) or "").strip() for o in old_objs
                }
                old_intact = (
                    (not old_gen and not expected_old_set)
                    or (len(old_objs) == len(expected_old_set) and found_old_set == expected_old_set)
                )
            else:
                old_intact = not old_gen and not old_objs

            if not old_intact:
                raise SpeckleClientError(
                    "partial_cutover_recovery_conflict",
                    f"Interrupted cutover on slice {slice_id!r} has neither a complete new generation nor a verified intact old generation; "
                    "leaving existing Rhino objects untouched to prevent data loss.",
                )

            # Old generation is 100% intact (e.g. unsaved .3dm reopened before save) -> safely roll back partial new_gen
            partial_new_ids = [
                str(o["id"])
                for o in objs
                if str(o["userStrings"].get(TAG_GENERATION_ID) or "") == new_gen and o.get("id")
            ]
            if partial_new_ids:
                await _delete_with_retry(
                    bridge,
                    partial_new_ids,
                    expected_layer_id=layer_id,
                    expected_user_strings=_provenance_filter_map(
                        principal_key=j_principal,
                        canonical_origin=j_origin,
                        project_id=project_id,
                        model_id=model_id,
                        slice_id=slice_id,
                        generation_id=new_gen,
                    ),
                )
            await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=layer_name)
            did_unlock = False
            updated = dict(journal)
            updated["phase"] = "rolled_back_missing_new_gen"
            updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
            atomic_write_json(j_path, updated, storage.speckle_root)
            return {
                "action": "preserved_old_gen_missing_new",
                "deletedPartialNewCount": len(partial_new_ids),
                "priorPhase": phase,
            }

        to_delete = [
            str(o["id"])
            for o in objs
            if old_gen and str(o["userStrings"].get(TAG_GENERATION_ID) or "") == old_gen and o.get("id")
        ]
        if to_delete:
            await _delete_with_retry(
                bridge,
                to_delete,
                expected_layer_id=layer_id,
                expected_user_strings=_provenance_filter_map(
                    principal_key=j_principal,
                    canonical_origin=j_origin,
                    project_id=project_id,
                    model_id=model_id,
                    slice_id=slice_id,
                    generation_id=old_gen,
                ),
            )
        await bridge.set_layer_lock(layer_id=layer_id, locked=target_locked, name=layer_name)
        did_unlock = False
        updated = dict(journal)
        updated["phase"] = "committed"
        updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, updated, storage.speckle_root)
        return {"action": "completed_cutover_started", "deletedCount": len(to_delete), "priorPhase": phase}
    except Exception:
        if did_unlock:
            try:
                await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=layer_name)
            except Exception:
                pass
        raise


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
    # Only migrate an unfinished journal from the SAME live Rhino listener's prior unsaved doc
    # (Save / Save As continuity), never from a copied .3dm or another Rhino session!
    same_session_unsaved_id = f"unsaved:{opaque_key(custody.host_generation_id)[:12]}:{custody.document_serial_number}"
    for item in sorted(journals_dir.glob("*.json")):
        try:
            canon = assert_contained_regular_file(item, storage.speckle_root)
            jdata = read_json_file(canon, storage.speckle_root)
        except (SpecklePathError, SpeckleClientError, OSError):
            continue
        if (
            str(jdata.get("phase") or "") in {"staging_new", "cutover_started"}
            and str(jdata.get("localDocId") or "") == same_session_unsaved_id
            and str(jdata.get("projectId") or "") == project_id
            and str(jdata.get("modelId") or "") == model_id
            and str(jdata.get("sliceId") or "") == slice_id
            and str(jdata.get("ownedLayerId") or "") in live_layer_ids
        ):
            return (canon, jdata)
    return (None, None)


def _acquire_journal_locks_with_saveas_continuity(
    storage: PrincipalStorage,
    *,
    custody: PinnedDocumentCustody,
    project_id: str,
    model_id: str,
    slice_id: str,
    live_layer_ids: set[str],
) -> tuple[list[SliceLock], Path, dict[str, Any] | None]:
    """Acquire OS slice lock for current doc AND (if Save As migrated) deterministically lock the prior journal key."""
    s_key = slice_journal_key(
        storage,
        project_id=project_id,
        model_id=model_id,
        local_doc_id=custody.local_doc_id,
        slice_id=slice_id,
    )
    ensure_contained_dir(_sync_journals_dir(storage), storage.speckle_root)
    primary_j_path = _journal_path(storage, s_key)

    held: list[SliceLock] = []
    primary_lock = acquire_slice_lock(storage, s_key, slice_id=slice_id)
    held.append(primary_lock)
    try:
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
            # Release primary lock, acquire BOTH locks in sorted order, and re-read under lock
            found_key = found_jpath.stem
            release_slice_lock(storage, primary_lock)
            held.clear()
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
            return held, (found_jpath or primary_j_path), prior_journal
        return held, (found_jpath or primary_j_path), prior_journal
    except Exception:
        for lk in held:
            release_slice_lock(storage, lk)
        raise


async def recover_local_slice_journal_if_pending(
    *,
    storage: PrincipalStorage,
    bridge: RhinoCustodyBridge,
    project_id: str,
    model_id: str,
    slice_id: str,
) -> dict[str, Any] | None:
    """Execute deterministic local recovery for an unfinished slice journal before upstream fetch."""
    custody = bridge.custody
    if custody is None:
        raise RuntimeError("recover_local_slice_journal_if_pending called before pin_document")
    valid_slice_id = validate_operation_id(slice_id)
    doc_layers = await bridge.get_layers()
    live_layer_ids = {str(l.get("id") or "") for l in doc_layers if l.get("id")}
    held_locks, j_path, prior_journal = _acquire_journal_locks_with_saveas_continuity(
        storage,
        custody=custody,
        project_id=project_id,
        model_id=model_id,
        slice_id=valid_slice_id,
        live_layer_ids=live_layer_ids,
    )
    try:
        if prior_journal is not None and prior_journal.get("phase") in {"staging_new", "cutover_started"}:
            return await _recover_unfinished_journal(storage, bridge, custody, prior_journal, j_path)
        return None
    finally:
        for lk in held_locks:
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
) -> dict[str, Any]:
    """Execute crash-recoverable two-generation sync of validated lightweight elements onto owned Rhino layer."""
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
    # Validate complete slice manifest & build specs BEFORE creating/adopting any Rhino layer!
    create_specs = build_lightweight_create_specs(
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
    )
    expected_app_ids = [str(s["userStrings"][TAG_APPLICATION_ID]) for s in create_specs]
    expected_app_id_set = set(expected_app_ids)

    doc_layers = await bridge.get_layers()
    live_layer_ids = {str(l.get("id") or "") for l in doc_layers if l.get("id")}
    held_locks, j_path, prior_journal = _acquire_journal_locks_with_saveas_continuity(
        storage,
        custody=custody,
        project_id=project_id,
        model_id=model_id,
        slice_id=valid_slice_id,
        live_layer_ids=live_layer_ids,
    )
    unlocked_for_sync = False
    owned_layer_id = ""
    owned_layer_name = ""
    prior_locked = False
    try:
        recovery_report: dict[str, Any] | None = pre_recovered_report
        if prior_journal is not None and prior_journal.get("phase") in {"staging_new", "cutover_started"}:
            recovery_report = await _recover_unfinished_journal(storage, bridge, custody, prior_journal, j_path)

        preferred_layer_id = str(prior_journal.get("ownedLayerId") or "") if prior_journal else ""
        # If upstream returned a verified empty set, only proceed if an owned layer already has elements to clear!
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
        for spec in create_specs:
            spec["layerId"] = owned_layer_id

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
            str(o["userStrings"][TAG_APPLICATION_ID]) for o in old_objs
        )
        target_lock = bool(lock_layer)

        journal_doc: dict[str, Any] = {
            "principalKey": storage.principal_key,
            "canonicalOrigin": storage.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "versionId": version_id,
            "localDocId": custody.local_doc_id,
            "sliceId": valid_slice_id,
            "ownedLayerId": owned_layer_id,
            "priorLockState": prior_locked,
            "targetLockState": target_lock,
            "oldGenerationId": old_gen_id,
            "expectedOldApplicationIds": expected_old_app_ids,
            "newGenerationId": new_gen_id,
            "expectedCount": len(create_specs),
            "expectedNewApplicationIds": expected_app_ids,
            "phase": "staging_new",
            "updatedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        if prior_locked:
            await bridge.set_layer_lock(layer_id=owned_layer_id, locked=False, name=owned_layer_name)
            unlocked_for_sync = True

        created_ids: list[str] = []
        for spec in create_specs:
            created = await bridge.create_object(spec)
            cid = str(created.get("id") or "")
            if cid:
                created_ids.append(cid)

        # Verify created objects & full provenance tags on owned layer before cutover
        post_create_objs = await bridge.get_objects_on_layer(owned_layer_id)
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
            if len(verified_new_objs) != len(create_specs) or found_app_ids != expected_app_id_set:
                raise SpeckleClientError(
                    "staging_verification_failed",
                    f"Expected {len(create_specs)} verified staged objects with exact provenance on layer "
                    f"{owned_layer_id!r}, verified {len(verified_new_objs)}",
                )

        # Persist cutover_started BEFORE deleting the first old-generation object!
        journal_doc["phase"] = "cutover_started"
        journal_doc["updatedAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        # Select ONLY objects still on owned_layer_id matching full provenance + old_gen_id right before cutover delete
        old_obj_ids: list[str] = []
        if old_gen_id:
            old_obj_ids = [
                str(o["id"])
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
            if old_obj_ids:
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
            "detail": "lightweight",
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
    except Exception:
        if unlocked_for_sync and owned_layer_id:
            try:
                await bridge.set_layer_lock(
                    layer_id=owned_layer_id, locked=prior_locked, name=owned_layer_name
                )
            except Exception:
                pass
        raise
    finally:
        for lk in held_locks:
            release_slice_lock(storage, lk)
