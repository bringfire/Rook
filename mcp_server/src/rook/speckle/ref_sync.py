"""Phase 2A Rhino reference-slice inspection, strict custody bridge, and two-generation sync."""

from __future__ import annotations

import math
import os
import re
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Awaitable, Callable, Mapping, Sequence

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
from .query import _decode_legacy_bbox

SPECKLE_REF_ROOT_LAYER = "_SpeckleRef"
DEFAULT_SLICE_ID = "default"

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
    "cm": 0.01,
    "centimeter": 0.01,
    "centimeters": 0.01,
    "mm": 0.001,
    "millimeter": 0.001,
    "millimeters": 0.001,
    "ft": 0.3048,
    "foot": 0.3048,
    "feet": 0.3048,
    "in": 0.0254,
    "inch": 0.0254,
    "inches": 0.0254,
}

CallRhinoFn = Callable[..., Awaitable[dict[str, Any]]]


def unit_to_meters(unit: str | None) -> float:
    """Resolve Rhino/Speckle unit names to meters (defaults cleanly to meters if absent/unknown)."""
    if not unit:
        return 1.0
    key = unit.strip().lower()
    if key in _UNIT_ALIASES_TO_METERS:
        return _UNIT_ALIASES_TO_METERS[key]
    return 1.0


def _sanitize_layer_segment(value: str, *, max_len: int = 32) -> str:
    cleaned = _SAFE_SEGMENT_RE.sub("_", value.strip()).strip("._-")
    return (cleaned or "slice")[:max_len]


def _local_doc_id(doc_sn: int, doc_path: str | None) -> str:
    cleaned = (doc_path or "").strip()
    if cleaned:
        return f"path:{opaque_key(os.path.normcase(os.path.abspath(cleaned)))}"
    return f"unsaved:{doc_sn}"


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


def acquire_slice_lock(storage: PrincipalStorage, s_key: str, *, slice_id: str) -> Path:
    """Acquire an exclusive per-slice cross-process lock file inside storage.speckle_root."""
    storage.ensure_dirs()
    locks_dir = ensure_contained_dir(_sync_locks_dir(storage), storage.speckle_root)
    lock_path = locks_dir / f"{s_key}.lock"
    assert_contained_path(lock_path, storage.speckle_root)
    assert_not_existing_reparse_leaf(lock_path)
    try:
        fd = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError as exc:
        raise SpeckleClientError(
            "slice_lock_held",
            f"A reference sync operation is already active for slice {slice_id!r}",
            retryable=True,
        ) from exc
    try:
        payload = (
            f"pid={os.getpid()} slice={slice_id} "
            f"acquiredAtUtc={datetime.now(timezone.utc).isoformat()}\n"
        ).encode("utf-8")
        os.write(fd, payload)
    finally:
        os.close(fd)
    return lock_path


def release_slice_lock(storage: PrincipalStorage, lock_path: Path | None) -> None:
    if lock_path is None:
        return
    try:
        canon = assert_contained_regular_file(lock_path, storage.speckle_root)
        canon.unlink(missing_ok=True)
    except (SpecklePathError, OSError):
        pass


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
            cap_resp = await self._call_rhino("/capabilities", method="GET")
            if cap_resp.get("schemaVersion") is not None or cap_resp.get("hostGenerationId"):
                live_gen = str(cap_resp.get("hostGenerationId") or "").strip()
            else:
                cap_data = cap_resp.get("data") if isinstance(cap_resp.get("data"), Mapping) else {}
                live_gen = str(cap_data.get("hostGenerationId") or "").strip()
        if not live_gen:
            raise SpeckleClientError(
                "host_generation_unavailable",
                "RookNative listener did not report hostGenerationId",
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

        path_str = str(doc_data.get("path") or "")
        self.custody = PinnedDocumentCustody(
            host_generation_id=live_gen,
            document_serial_number=sn,
            local_doc_id=_local_doc_id(sn, path_str),
            name=str(doc_data.get("name") or "Untitled"),
            path=path_str,
            units=str(doc_data.get("units") or "Meters"),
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
        if endpoint == "/grasshopper/document":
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
            data = await self.call_pinned(
                "/objects",
                method="GET",
                data={
                    "layerId": layer_id,
                    "includeUnlisted": True,
                    "includeUserStrings": True,
                    "limit": limit,
                    "offset": offset,
                },
            )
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
        return dict(await self.call_pinned("/create", method="POST", data=body))

    async def delete_objects(self, ids: Sequence[str], *, include_hidden: bool = True) -> dict[str, Any]:
        if not ids:
            return {"deletedCount": 0, "failedIds": []}
        payload = self._pinned_payload({"ids": list(ids), "includeHidden": bool(include_hidden)})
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


async def inspect_rhino_session(
    *,
    storage: PrincipalStorage,
    client: SpeckleClient | None = None,
    call_rhino_fn: CallRhinoFn | None = None,
    expected_host_generation_id: str | None = None,
    expected_document_serial_number: int | None = None,
    expected_gh_document_id: str | None = None,
    include_gh: bool = True,
    check_staleness: bool = False,
) -> dict[str, Any]:
    """Strictly read-only live inspection of pinned Rhino/GH custody, `_SpeckleRef` slices, and journals."""
    bridge = RhinoCustodyBridge(call_rhino_fn)
    custody = await bridge.pin_document(
        expected_host_generation_id=expected_host_generation_id,
        expected_document_serial_number=expected_document_serial_number,
    )

    layers = await bridge.get_layers()
    ref_layers = [
        layer
        for layer in layers
        if str(layer.get("fullPath") or "") == SPECKLE_REF_ROOT_LAYER
        or str(layer.get("fullPath") or "").startswith(f"{SPECKLE_REF_ROOT_LAYER}::")
    ]

    slices: list[dict[str, Any]] = []
    seen_model_heads: dict[tuple[str, str], tuple[str | None, bool | str, str | None]] = {}

    for layer in ref_layers:
        full_path = str(layer.get("fullPath") or "")
        if full_path == SPECKLE_REF_ROOT_LAYER:
            continue
        lid = str(layer.get("id") or "")
        objs = await bridge.get_objects_on_layer(lid) if lid else []
        by_slice: dict[tuple[str, str, str], dict[str, Any]] = {}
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
            bucket_key = (pid, mid, sid)
            bucket = by_slice.setdefault(
                bucket_key,
                {
                    "sliceId": sid,
                    "projectId": pid,
                    "modelId": mid,
                    "layerId": lid,
                    "layerPath": full_path,
                    "layerLocked": bool(layer.get("locked", False)),
                    "principalMatch": pkey == storage.principal_key,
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
            if pkey != storage.principal_key:
                bucket["principalMatch"] = False

        for (_pid, _mid, _sid), summary in by_slice.items():
            versions = sorted(summary.pop("versionIds"))
            generations = sorted(summary.pop("generationIds"))
            stale_val: bool | str = "unknown"
            stale_reason: str | None = "unverified_offline"
            head_ver_id: str | None = None
            if check_staleness and client is not None and summary["projectId"] and summary["modelId"]:
                cache_k = (summary["projectId"], summary["modelId"])
                if cache_k not in seen_model_heads:
                    try:
                        vers = await client.list_versions(
                            project_id=summary["projectId"], model_id=summary["modelId"], limit=1
                        )
                        head_ver_id = str(vers[0].get("id")) if vers else None
                        if head_ver_id and len(versions) == 1:
                            if head_ver_id != versions[0]:
                                seen_model_heads[cache_k] = (
                                    head_ver_id,
                                    True,
                                    "upstream_version_advanced",
                                )
                            else:
                                seen_model_heads[cache_k] = (head_ver_id, False, None)
                        else:
                            seen_model_heads[cache_k] = (head_ver_id, "unknown", "ambiguous_slice_version")
                    except SpeckleClientError as exc:
                        seen_model_heads[cache_k] = (None, "unknown", f"upstream_check_failed:{exc.code}")
                head_ver_id, stale_val, stale_reason = seen_model_heads[cache_k]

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
    all_journals = _read_unfinished_journals(storage)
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
        gh_resp = await bridge.call_pinned("/grasshopper/document", method="GET")
        if gh_resp.get("success") is True and isinstance(gh_resp.get("data"), Mapping):
            gh_data = gh_resp["data"]
            gh_doc_id = str(
                gh_data.get("documentId")
                or gh_data.get("ghDocumentId")
                or gh_data.get("id")
                or ""
            ).strip()
            gh_info = {
                "ghAvailable": True,
                "ghDocumentId": gh_doc_id or None,
                "name": gh_data.get("name"),
            }
            if expected_gh_document_id and gh_doc_id != str(expected_gh_document_id):
                raise SpeckleClientError(
                    "gh_document_mismatch",
                    f"Expected ghDocumentId {expected_gh_document_id!r}, got {gh_doc_id!r}",
                )
        elif expected_gh_document_id:
            raise SpeckleClientError(
                "gh_document_unavailable",
                "expected_gh_document_id was supplied but Grasshopper document custody could not be verified",
            )

    return {
        "readOnly": True,
        "principalKey": storage.principal_key,
        "canonicalOrigin": storage.canonical_origin,
        "authorizationState": (
            "verified_online" if (check_staleness and client is not None) else "unverified_offline"
        ),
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
    """Build a single 16-vertex closed 3D polyline traversing all 12 edges of a hexahedron.

    Expects 8 corners ordered:
      0..3 = bottom face (z0): (000), (100), (110), (010)
      4..7 = top face    (z1): (001), (101), (111), (011)
    """
    c = corners
    order = [0, 1, 2, 3, 0, 4, 5, 1, 5, 6, 2, 6, 7, 3, 7, 4]
    return [[round(c[i][0], 6), round(c[i][1], 6), round(c[i][2], 6)] for i in order]


def _oriented_corners_from_box_row(elem: Mapping[str, Any], scale: float) -> list[tuple[float, float, float]] | None:
    if isinstance(elem.get("corners"), Sequence) and len(elem["corners"]) == 8:
        pts: list[tuple[float, float, float]] = []
        for pt in elem["corners"]:
            if not isinstance(pt, Sequence) or len(pt) < 3:
                return None
            pts.append((float(pt[0]) * scale, float(pt[1]) * scale, float(pt[2]) * scale))
        return pts

    if {"minX", "minY", "minZ", "maxX", "maxY", "maxZ"} <= set(elem):
        x0, y0, z0 = float(elem["minX"]) * scale, float(elem["minY"]) * scale, float(elem["minZ"]) * scale
        x1, y1, z1 = float(elem["maxX"]) * scale, float(elem["maxY"]) * scale, float(elem["maxZ"]) * scale
        return [
            (x0, y0, z0),
            (x1, y0, z0),
            (x1, y1, z0),
            (x0, y1, z0),
            (x0, y0, z1),
            (x1, y0, z1),
            (x1, y1, z1),
            (x0, y1, z1),
        ]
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
    layer_id: str,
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

        elem_units = str(row.get("units") or doc_units or "m")
        scale = unit_to_meters(elem_units) / doc_m
        object_id = str(row.get("legacyObjectId") or row.get("bundleRowId") or app_id)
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

        # 1. Explicit polyline/line grid or curve
        if isinstance(row.get("start"), Sequence) and isinstance(row.get("end"), Sequence):
            s = row["start"]
            e = row["end"]
            specs.append(
                {
                    "type": "LINE",
                    "start": [round(float(s[0]) * scale, 6), round(float(s[1]) * scale, 6), round(float(s[2]) * scale, 6)],
                    "end": [round(float(e[0]) * scale, 6), round(float(e[1]) * scale, 6), round(float(e[2]) * scale, 6)],
                    "layerId": layer_id,
                    "name": name,
                    "userStrings": tags,
                }
            )
            continue

        if isinstance(row.get("curvePoints"), Sequence) and len(row["curvePoints"]) >= 2:
            pts = [
                [round(float(p[0]) * scale, 6), round(float(p[1]) * scale, 6), round(float(p[2]) * scale, 6)]
                for p in row["curvePoints"]
            ]
            specs.append(
                {
                    "type": "POLYLINE",
                    "points": pts,
                    "layerId": layer_id,
                    "name": name,
                    "userStrings": tags,
                }
            )
            continue

        # 2. Level outline at exact elevation
        if row.get("elevation") is not None and {"minX", "minY", "maxX", "maxY"} <= set(row):
            z = round(float(row["elevation"]) * scale, 6)
            x0, y0 = round(float(row["minX"]) * scale, 6), round(float(row["minY"]) * scale, 6)
            x1, y1 = round(float(row["maxX"]) * scale, 6), round(float(row["maxY"]) * scale, 6)
            specs.append(
                {
                    "type": "POLYLINE",
                    "points": [[x0, y0, z], [x1, y0, z], [x1, y1, z], [x0, y1, z], [x0, y0, z]],
                    "layerId": layer_id,
                    "name": name,
                    "userStrings": tags,
                }
            )
            continue

        # 3. Oriented or axis-aligned bounds -> 3D wireframe POLYLINE or optional axis BOX
        corners = _oriented_corners_from_box_row(row, scale)
        if corners is not None:
            if use_axis_boxes and _is_axis_aligned_corners(corners):
                c0, c6 = corners[0], corners[6]
                if abs(c6[0] - c0[0]) > 1e-6 and abs(c6[1] - c0[1]) > 1e-6 and abs(c6[2] - c0[2]) > 1e-6:
                    specs.append(
                        {
                            "type": "BOX",
                            "corner1": [round(c0[0], 6), round(c0[1], 6), round(c0[2], 6)],
                            "corner2": [round(c6[0], 6), round(c6[1], 6), round(c6[2], 6)],
                            "layerId": layer_id,
                            "name": name,
                            "userStrings": tags,
                        }
                    )
                    continue
            specs.append(
                {
                    "type": "POLYLINE",
                    "points": _wireframe_box_points(corners),
                    "layerId": layer_id,
                    "name": name,
                    "userStrings": tags,
                }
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
    project_id: str,
    model_id: str,
    slice_id: str,
    preferred_layer_id: str | None = None,
) -> dict[str, Any]:
    layers = await bridge.get_layers()
    if preferred_layer_id:
        for layer in layers:
            if str(layer.get("id") or "") == preferred_layer_id:
                return layer

    root_exists = any(str(l.get("fullPath") or "") == SPECKLE_REF_ROOT_LAYER for l in layers)
    if not root_exists:
        await bridge.create_layer(name=SPECKLE_REF_ROOT_LAYER)

    leaf_name = (
        f"{_sanitize_layer_segment(project_id, max_len=16)}_"
        f"{_sanitize_layer_segment(model_id, max_len=16)}_"
        f"{_sanitize_layer_segment(slice_id, max_len=24)}"
    )
    expected_full_path = f"{SPECKLE_REF_ROOT_LAYER}::{leaf_name}"
    for layer in layers:
        if str(layer.get("fullPath") or "") == expected_full_path:
            return layer

    created = await bridge.create_layer(name=leaf_name, parent=SPECKLE_REF_ROOT_LAYER)
    if not created.get("id"):
        # Re-read layers to obtain immutable GUID
        refreshed = await bridge.get_layers()
        for layer in refreshed:
            if str(layer.get("fullPath") or "") == expected_full_path:
                return layer
        raise SpeckleClientError("layer_creation_failed", f"Created layer {expected_full_path!r} returned no id")
    return created


async def _delete_with_retry(
    bridge: RhinoCustodyBridge,
    ids: Sequence[str],
    *,
    max_attempts: int = 3,
) -> None:
    pending = list(dict.fromkeys(i for i in ids if i))
    for _ in range(max_attempts):
        if not pending:
            return
        res = await bridge.delete_objects(pending, include_hidden=True)
        failed = [str(x) for x in (res.get("failedIds") or []) if x]
        failure_reasons = res.get("failureReasons") if isinstance(res.get("failureReasons"), Mapping) else {}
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


async def _recover_unfinished_journal(
    storage: PrincipalStorage,
    bridge: RhinoCustodyBridge,
    journal: Mapping[str, Any],
    j_path: Path,
) -> dict[str, Any] | None:
    phase = str(journal.get("phase") or "")
    if phase not in {"staging_new", "cutover_started"}:
        return None

    layer_id = str(journal.get("ownedLayerId") or "")
    slice_id = str(journal.get("sliceId") or DEFAULT_SLICE_ID)
    new_gen = str(journal.get("newGenerationId") or "")
    old_gen = str(journal.get("oldGenerationId") or "")
    prior_locked = bool(journal.get("priorLockState", True))

    layers = await bridge.get_layers()
    live_layer = next((l for l in layers if str(l.get("id") or "") == layer_id), None)
    if live_layer is None:
        updated = dict(journal)
        updated["phase"] = "layer_missing_aborted"
        updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, updated, storage.speckle_root)
        return {"action": "aborted_missing_layer", "priorPhase": phase}

    if bool(live_layer.get("locked", False)):
        await bridge.set_layer_lock(layer_id=layer_id, locked=False, name=str(live_layer.get("name") or ""))

    objs = await bridge.get_objects_on_layer(layer_id)
    if phase == "staging_new":
        # Interrupted BEFORE cutover_started -> roll back incomplete new_gen, keep old_gen
        to_delete = [
            str(o["id"])
            for o in objs
            if isinstance(o.get("userStrings"), Mapping)
            and o["userStrings"].get(TAG_SLICE_ID) == slice_id
            and o["userStrings"].get(TAG_GENERATION_ID) == new_gen
        ]
        await _delete_with_retry(bridge, to_delete)
        await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=str(live_layer.get("name") or ""))
        updated = dict(journal)
        updated["phase"] = "rolled_back"
        updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, updated, storage.speckle_root)
        return {"action": "rolled_back_staging_new", "deletedCount": len(to_delete), "priorPhase": phase}

    # phase == "cutover_started" -> complete forward cutover by deleting old_gen
    to_delete = [
        str(o["id"])
        for o in objs
        if isinstance(o.get("userStrings"), Mapping)
        and o["userStrings"].get(TAG_SLICE_ID) == slice_id
        and o["userStrings"].get(TAG_GENERATION_ID) == old_gen
    ]
    await _delete_with_retry(bridge, to_delete)
    await bridge.set_layer_lock(layer_id=layer_id, locked=prior_locked, name=str(live_layer.get("name") or ""))
    updated = dict(journal)
    updated["phase"] = "committed"
    updated["recoveredAtUtc"] = datetime.now(timezone.utc).isoformat()
    atomic_write_json(j_path, updated, storage.speckle_root)
    return {"action": "completed_cutover_started", "deletedCount": len(to_delete), "priorPhase": phase}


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
    expected_host_generation_id: str | None = None,
    expected_document_serial_number: int | None = None,
    lock_layer: bool = True,
    use_axis_boxes: bool = False,
) -> dict[str, Any]:
    """Execute crash-recoverable two-generation sync of validated lightweight elements onto owned Rhino layer."""
    valid_slice_id = validate_operation_id(slice_id)
    bridge = RhinoCustodyBridge(call_rhino_fn)
    custody = await bridge.pin_document(
        expected_host_generation_id=expected_host_generation_id,
        expected_document_serial_number=expected_document_serial_number,
    )

    s_key = slice_journal_key(
        storage,
        project_id=project_id,
        model_id=model_id,
        local_doc_id=custody.local_doc_id,
        slice_id=valid_slice_id,
    )
    ensure_contained_dir(_sync_journals_dir(storage), storage.speckle_root)
    j_path = _journal_path(storage, s_key)

    lock_path: Path | None = None
    try:
        lock_path = acquire_slice_lock(storage, s_key, slice_id=valid_slice_id)
        prior_journal: dict[str, Any] | None = None
        if _lstat_exists(j_path):
            prior_journal = read_json_file(
                assert_contained_regular_file(j_path, storage.speckle_root),
                storage.speckle_root,
            )

        recovery_report: dict[str, Any] | None = None
        if prior_journal is not None and prior_journal.get("phase") in {"staging_new", "cutover_started"}:
            recovery_report = await _recover_unfinished_journal(storage, bridge, prior_journal, j_path)

        preferred_layer_id = str(prior_journal.get("ownedLayerId") or "") if prior_journal else ""
        owned_layer = await _ensure_owned_layer(
            bridge,
            project_id=project_id,
            model_id=model_id,
            slice_id=valid_slice_id,
            preferred_layer_id=preferred_layer_id or None,
        )
        owned_layer_id = str(owned_layer["id"])
        owned_layer_name = str(owned_layer.get("name") or "")
        prior_locked = bool(owned_layer.get("locked", False))

        new_gen_id = f"gen-{uuid.uuid4().hex[:12]}"
        create_specs = build_lightweight_create_specs(
            elements,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            slice_id=valid_slice_id,
            generation_id=new_gen_id,
            layer_id=owned_layer_id,
            doc_units=custody.units,
            truncated=truncated,
            use_axis_boxes=use_axis_boxes,
        )

        # Discover old generation IDs on owned layer before modifying
        existing_objs = await bridge.get_objects_on_layer(owned_layer_id)
        old_objs = [
            o
            for o in existing_objs
            if isinstance(o.get("userStrings"), Mapping)
            and o["userStrings"].get(TAG_SLICE_ID) == valid_slice_id
        ]
        old_obj_ids = [str(o["id"]) for o in old_objs if o.get("id")]
        old_gens = sorted(
            {
                str(o["userStrings"].get(TAG_GENERATION_ID) or "")
                for o in old_objs
                if o["userStrings"].get(TAG_GENERATION_ID)
            }
        )
        old_gen_id = old_gens[0] if old_gens else ""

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
            "oldGenerationId": old_gen_id,
            "newGenerationId": new_gen_id,
            "expectedCount": len(create_specs),
            "phase": "staging_new",
            "updatedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        if prior_locked:
            await bridge.set_layer_lock(layer_id=owned_layer_id, locked=False, name=owned_layer_name)

        created_ids: list[str] = []
        for spec in create_specs:
            created = await bridge.create_object(spec)
            cid = str(created.get("id") or "")
            if cid:
                created_ids.append(cid)

        # Verify created objects & provenance tags on owned layer before cutover
        post_create_objs = await bridge.get_objects_on_layer(owned_layer_id)
        verified_new_count = sum(
            1
            for o in post_create_objs
            if isinstance(o.get("userStrings"), Mapping)
            and o["userStrings"].get(TAG_SLICE_ID) == valid_slice_id
            and o["userStrings"].get(TAG_GENERATION_ID) == new_gen_id
        )
        if verified_new_count != len(create_specs):
            raise SpeckleClientError(
                "staging_verification_failed",
                f"Expected {len(create_specs)} staged objects on layer {owned_layer_id!r}, verified {verified_new_count}",
            )

        # Persist cutover_started BEFORE deleting the first old-generation object!
        journal_doc["phase"] = "cutover_started"
        journal_doc["updatedAtUtc"] = datetime.now(timezone.utc).isoformat()
        atomic_write_json(j_path, journal_doc, storage.speckle_root)

        if old_obj_ids:
            await _delete_with_retry(bridge, old_obj_ids)

        final_lock = bool(lock_layer)
        await bridge.set_layer_lock(layer_id=owned_layer_id, locked=final_lock, name=owned_layer_name)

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
            "layerLocked": final_lock,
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
    finally:
        release_slice_lock(storage, lock_path)
