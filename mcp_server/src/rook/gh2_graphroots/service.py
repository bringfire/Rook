"""Service implementations for gh2_graphroots_snapshot, gh2_graphroots_push, and gh2_provenance."""

from __future__ import annotations

import json
import os
import tempfile
import uuid
from pathlib import Path
from typing import Any, Awaitable, Callable

from rook.bridge import preflight_gh2_target, validate_gh2_target_instance
from rook.dispatch_registry import DispatchContext
from rook.gh2_index.contracts import ensure_gh2_imports
from rook.gh2_index.storage import load_trusted_roots, resolve_data_dir

from . import ledger, offline_adapter, staleness
from .graphql_client import GraphQlClientError, import_snapshot_graphql, validate_graphql_url
from .models import ALL_SNAPSHOT_SECTIONS, normalize_snapshot_dict
from .validator import GraphRootsValidationError, ImportSnapshotValidator


def _err(code: str, message: str, **extra: Any) -> dict[str, Any]:
    return {"success": False, "data": {"error": code, "message": message, **extra}}


def _check_path_containment(
    raw_path: str,
    *,
    for_write: bool = False,
    storage_root: str | os.PathLike[str] | None = None,
) -> tuple[bool, Path | None, dict[str, Any] | None]:
    if not isinstance(raw_path, str) or not raw_path.strip():
        return False, None, _err("invalid_path", "Path must be a non-empty string.")

    ensure_gh2_imports()
    from rook_gh2_support import containment  # noqa: PLC0415

    candidate = Path(raw_path)
    if not candidate.is_absolute():
        return False, None, _err("relative_path_not_allowed", f"Path '{raw_path}' must be an absolute path.")

    data_dir = resolve_data_dir(storage_root).resolve()
    try:
        resolved = candidate.resolve(strict=not for_write)
    except OSError as exc:
        return False, None, _err("path_unresolvable", f"Path '{raw_path}' could not be resolved: {exc}")

    # Rook internal config/state directory is always write-protected.
    if for_write:
        if resolved == data_dir or resolved.is_relative_to(data_dir):
            return (
                False,
                None,
                _err(
                    "protected_rook_path",
                    f"Refusing to write inside protected Rook GH2 data directory '{data_dir}'.",
                ),
            )

    roots_info = load_trusted_roots(storage_root)
    status = roots_info["status"]
    if status == "malformed":
        return (
            False,
            None,
            _err(
                "trusted_roots_malformed",
                roots_info.get("error") or f"Malformed trusted-roots.json at {roots_info['path']}",
            ),
        )
    if status == "configured":
        roots = roots_info["roots"]
        if not roots:
            return (
                False,
                None,
                _err("trusted_roots_empty", "trusted-roots.json is configured with an empty roots list."),
            )
        contained = False
        for root in roots:
            check = containment.is_contained(str(resolved), str(root))
            if check.get("contained"):
                contained = True
                break
        if not contained:
            return (
                False,
                None,
                _err(
                    "path_outside_trusted_roots",
                    f"Path '{resolved}' is outside configured trusted-roots.json directories.",
                ),
            )

    return True, resolved, None


def _atomic_write_json(target_path: Path, payload: Any) -> int:
    target_path.parent.mkdir(parents=True, exist_ok=True)
    raw = (json.dumps(payload, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    fd, tmp_name = tempfile.mkstemp(prefix=".graphroots-", suffix=".tmp", dir=str(target_path.parent))
    try:
        with os.fdopen(fd, "wb") as fh:
            fh.write(raw)
            fh.flush()
        os.replace(tmp_name, target_path)
    except BaseException:
        if os.path.exists(tmp_name):
            try:
                os.unlink(tmp_name)
            except OSError:
                pass
        raise
    return len(raw)


def _resolve_verified_overflow_path(
    raw_path: str,
    expected_dir: Path,
    expected_filename: str,
) -> Path | None:
    if not isinstance(raw_path, str) or not raw_path.strip() or not expected_filename:
        return None
    try:
        base_dir = expected_dir.resolve()
        expected_file = (base_dir / expected_filename).resolve(strict=False)
        candidate = Path(raw_path).resolve(strict=False)
    except OSError:
        return None
    if candidate != expected_file or not candidate.is_relative_to(base_dir):
        return None
    return candidate


def _resolve_live_target(
    ctx: DispatchContext,
    *,
    endpoint: str = "/gh2/graphroots-snapshot",
) -> tuple[dict[str, Any] | None, str | None, int | None, dict[str, Any] | None]:
    if ctx.verified_instance is not None:
        return validate_gh2_target_instance(
            ctx.verified_instance,
            endpoint=endpoint,
            instances=ctx.discovered_instances,
            fallback_port=ctx.port,
        )

    return preflight_gh2_target(endpoint=endpoint, port=ctx.port)


async def _fetch_live_snapshot(
    doc_identity: str,
    *,
    include_extensions: bool,
    version_basis: str,
    ctx: DispatchContext,
) -> dict[str, Any]:
    err_res, host_gen, selected_port, selected_instance = _resolve_live_target(ctx)
    if err_res is not None:
        return err_res

    base_payload: dict[str, Any] = {
        "doc_identity": doc_identity,
        "include_extensions": include_extensions,
        "version_basis": version_basis,
    }
    if host_gen:
        base_payload["host_generation_id"] = host_gen

    assembled: dict[str, list[dict[str, Any]]] = {sec: [] for sec in ALL_SNAPSHOT_SECTIONS}
    cursor: str | None = None
    snapshot_token: str | None = None
    meta: dict[str, Any] = {}
    pages_fetched = 0

    while True:
        payload = dict(base_payload)
        if cursor is not None:
            payload["cursor"] = cursor
            payload["snapshot_token"] = snapshot_token

        res = await ctx.call_rhino(
            "/gh2/graphroots-snapshot",
            "POST",
            payload,
            port=selected_port,
            timeout=45.0,
            verified_instance=selected_instance,
        )
        if not res.get("success"):
            return res

        data = res.get("data")
        if not isinstance(data, dict):
            return _err("invalid_snapshot_response", "Rhino 9 returned malformed /gh2/graphroots-snapshot payload.")

        pages_fetched += 1
        snapshot_token = data.get("snapshotToken") or snapshot_token
        meta = {
            "docIdentity": data.get("docIdentity", doc_identity),
            "versionId": data.get("versionId"),
            "epoch": data.get("epoch"),
            "versionBasis": data.get("versionBasis"),
            "extractionSource": data.get("extractionSource", "live_rhino9"),
            "snapshotToken": snapshot_token,
        }

        overflow_path = data.get("overflowFilePath")
        if isinstance(overflow_path, str) and overflow_path.strip():
            safe_token = "".join(ch for ch in str(snapshot_token or "") if ch.isalnum() or ch in "-_")
            expected_dir = resolve_data_dir() / "snapshot-overflow"
            verified_ov = _resolve_verified_overflow_path(
                overflow_path,
                expected_dir,
                f"{safe_token}.json" if safe_token else "",
            )
            if verified_ov is None:
                return _err(
                    "invalid_overflow_path",
                    f"Refusing untrusted snapshot overflowFilePath '{overflow_path}'.",
                )
            parsed_ok = False
            try:
                raw_text = verified_ov.read_text(encoding="utf-8-sig")
                assembled = normalize_snapshot_dict(json.loads(raw_text))
                parsed_ok = True
            except (OSError, ValueError) as exc:
                return _err("overflow_snapshot_read_failed", f"Failed to read snapshot overflow file '{verified_ov}': {exc}")
            finally:
                if parsed_ok:
                    try:
                        if verified_ov.is_file():
                            verified_ov.unlink()
                    except OSError:
                        pass
            break

        section = data.get("section")
        items = data.get("items") or []
        if isinstance(section, str) and section in assembled:
            assembled[section].extend(items)

        has_more = bool(data.get("hasMore"))
        next_cursor = data.get("nextCursor")
        if not has_more or not next_cursor:
            break
        cursor = str(next_cursor)

    try:
        ImportSnapshotValidator.validate(assembled)
    except GraphRootsValidationError as exc:
        return _err(exc.code, exc.message)

    return {
        "success": True,
        "data": {
            **meta,
            "pagesFetched": pages_fetched,
            "snapshot": assembled,
        },
    }


async def handle_graphroots_snapshot(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    include_extensions = arguments.get("include_extensions")
    include_ext = True if include_extensions is None else bool(include_extensions)
    version_basis = str(arguments.get("version_basis") or "auto")

    doc_identity = arguments.get("doc_identity")
    raw_path = arguments.get("path")

    if isinstance(raw_path, str) and raw_path.strip():
        ok, resolved, err_res = _check_path_containment(raw_path, for_write=False)
        if not ok or resolved is None:
            return err_res or _err("invalid_path", "Path validation failed.")
        ensure_gh2_imports()
        from rook_gh2_reader import Refusal as GhzRefusal  # noqa: PLC0415

        try:
            extracted = offline_adapter.extract_ghz_snapshot(resolved, include_extensions=include_ext)
            return {"success": True, "data": extracted}
        except GhzRefusal as exc:
            return _err("ghz_reader_refused", exc.cause, refusalCode=exc.code, path=str(resolved))
        except GraphRootsValidationError as exc:
            return _err(exc.code, exc.message, path=str(resolved))
        except OSError as exc:
            return _err("file_read_failed", str(exc), path=str(resolved))

    if isinstance(doc_identity, str) and doc_identity.strip():
        return await _fetch_live_snapshot(
            doc_identity.strip(),
            include_extensions=include_ext,
            version_basis=version_basis,
            ctx=ctx,
        )

    return _err(
        "invalid_arguments",
        "gh2_graphroots_snapshot requires exactly one of 'doc_identity' or 'path'.",
    )


async def handle_graphroots_push(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    action = str(arguments.get("action") or "export")
    if action == "recover_receipt":
        return await _handle_recover_receipt(arguments, ctx)
    if action != "export":
        return _err("invalid_action", f"Unsupported action '{action}' for gh2_graphroots_push.")

    include_extensions = arguments.get("include_extensions")
    include_ext = True if include_extensions is None else bool(include_extensions)
    version_basis = str(arguments.get("version_basis") or "auto")

    snapshot: dict[str, Any] | None = None
    source_meta: dict[str, Any] = {}

    if "snapshot" in arguments and arguments["snapshot"] is not None:
        try:
            snapshot = normalize_snapshot_dict(arguments["snapshot"])
            ImportSnapshotValidator.validate(snapshot)
            source_meta = {"sourceKind": "inline_snapshot"}
        except (ValueError, GraphRootsValidationError) as exc:
            code = exc.code if isinstance(exc, GraphRootsValidationError) else "invalid_snapshot"
            return _err(code, str(exc))
    elif isinstance(arguments.get("snapshot_path"), str) and arguments["snapshot_path"].strip():
        ok, resolved, err_res = _check_path_containment(arguments["snapshot_path"], for_write=False)
        if not ok or resolved is None:
            return err_res or _err("invalid_path", "Path validation failed.")
        if not resolved.is_file():
            return _err("file_not_found", f"Snapshot file '{resolved}' does not exist.")
        try:
            raw_obj = json.loads(resolved.read_text(encoding="utf-8"))
            snapshot = normalize_snapshot_dict(raw_obj)
            ImportSnapshotValidator.validate(snapshot)
            source_meta = {"sourceKind": "snapshot_path", "snapshotPath": str(resolved)}
        except (OSError, ValueError, GraphRootsValidationError) as exc:
            code = exc.code if isinstance(exc, GraphRootsValidationError) else "invalid_snapshot_file"
            return _err(code, str(exc))
    elif isinstance(arguments.get("path"), str) and arguments["path"].strip():
        ok, resolved, err_res = _check_path_containment(arguments["path"], for_write=False)
        if not ok or resolved is None:
            return err_res or _err("invalid_path", "Path validation failed.")
        ensure_gh2_imports()
        from rook_gh2_reader import Refusal as GhzRefusal  # noqa: PLC0415

        try:
            extracted = offline_adapter.extract_ghz_snapshot(resolved, include_extensions=include_ext)
            snapshot = extracted["snapshot"]
            source_meta = {
                "sourceKind": "offline_ghz",
                "docIdentity": extracted["docIdentity"],
                "versionId": extracted["versionId"],
                "filePath": extracted["filePath"],
                "fileSha256": extracted["fileSha256"],
            }
        except GhzRefusal as exc:
            return _err("ghz_reader_refused", exc.cause, refusalCode=exc.code, path=str(resolved))
        except GraphRootsValidationError as exc:
            return _err(exc.code, exc.message, path=str(resolved))
        except OSError as exc:
            return _err("file_read_failed", str(exc), path=str(resolved))
    elif isinstance(arguments.get("doc_identity"), str) and arguments["doc_identity"].strip():
        snap_res = await _fetch_live_snapshot(
            arguments["doc_identity"].strip(),
            include_extensions=include_ext,
            version_basis=version_basis,
            ctx=ctx,
        )
        if not snap_res.get("success"):
            return snap_res
        snap_data = snap_res["data"]
        snapshot = snap_data["snapshot"]
        source_meta = {
            "sourceKind": "live_rhino9",
            "docIdentity": snap_data.get("docIdentity"),
            "versionId": snap_data.get("versionId"),
            "epoch": snap_data.get("epoch"),
        }
    else:
        return _err(
            "invalid_arguments",
            "gh2_graphroots_push(action='export') requires one source ('doc_identity', 'path', 'snapshot', or 'snapshot_path').",
        )

    assert snapshot is not None
    output_path = arguments.get("output_path")
    push_graphql = bool(arguments.get("push_graphql"))
    graphql_url = arguments.get("graphql_url")
    wants_file = isinstance(output_path, str) and bool(output_path.strip())
    wants_graphql = push_graphql or (isinstance(graphql_url, str) and bool(graphql_url.strip()))

    if not wants_file and not wants_graphql:
        return _err(
            "missing_destination",
            "Specify at least one destination: 'output_path' and/or 'push_graphql=true' / 'graphql_url'.",
        )

    file_result: dict[str, Any] | None = None
    gql_result: dict[str, Any] | None = None
    overall_ok = True

    if wants_file:
        ok_w, resolved_out, w_err = _check_path_containment(str(output_path), for_write=True)
        if not ok_w or resolved_out is None:
            err_payload = (w_err or {}).get("data") or {"error": "invalid_output_path", "message": "Output path rejected."}
            file_result = {"ok": False, **err_payload}
            overall_ok = False
        else:
            try:
                byte_count = _atomic_write_json(resolved_out, snapshot)
                file_result = {"ok": True, "outputPath": str(resolved_out), "byteCount": byte_count}
            except OSError as exc:
                file_result = {"ok": False, "error": "file_write_failed", "message": str(exc)}
                overall_ok = False

    if wants_graphql:
        try:
            resolved_url = validate_graphql_url(graphql_url if isinstance(graphql_url, str) else None)
            imported = await import_snapshot_graphql(snapshot, graphql_url=resolved_url)
            gql_result = {"ok": True, "endpoint": resolved_url, "importSnapshot": imported}
        except (GraphQlClientError, GraphRootsValidationError) as exc:
            gql_result = {"ok": False, "error": exc.code, "message": exc.message}
            overall_ok = False

    root_doc = next((d for d in snapshot.get("documents", []) if d.get("isNested") is not True), {})
    return {
        "success": overall_ok,
        "data": {
            "action": "export",
            **source_meta,
            "documentId": root_doc.get("documentId"),
            "versionId": root_doc.get("versionId"),
            "fileResult": file_result,
            "graphqlResult": gql_result,
        },
    }


def _write_pending_receipt_atomic(execution_id: str, receipt: dict[str, Any]) -> Path:
    target = ledger.pending_receipt_file_path(execution_id)
    _atomic_write_json(target, receipt)
    return target


async def _fetch_live_execution_receipt(
    execution_id: str,
    *,
    port: int | None,
    verified_instance: dict[str, Any] | None,
    host_gen: str | None,
    call_rhino_fn: Callable[..., Awaitable[dict[str, Any]]],
) -> tuple[dict[str, Any] | None, dict[str, Any] | None, dict[str, Any] | None]:
    """
    Fetch full ExecutionReceipt from /gh2/provenance-check(action='fetch_execution_receipt').
    Returns (receipt_dict, summary_only_dict, err_result).
    """
    header_item: dict[str, Any] | None = None
    inputs: list[dict[str, Any]] = []
    rhino_refs: list[dict[str, Any]] = []
    deleted_guids: list[str] = []
    baked_artifacts: list[dict[str, Any]] = []
    preserved_aids: list[str] = []
    preserved_guids: list[str] = []
    cursor: str | None = None

    while True:
        payload: dict[str, Any] = {
            "action": "fetch_execution_receipt",
            "execution_id": execution_id,
        }
        if host_gen:
            payload["host_generation_id"] = host_gen
        if cursor is not None:
            payload["cursor"] = cursor

        res = await call_rhino_fn(
            "/gh2/provenance-check",
            "POST",
            payload,
            port=port,
            timeout=30.0,
            verified_instance=verified_instance,
        )
        if not res.get("success"):
            return None, None, res

        data = res.get("data")
        if not isinstance(data, dict):
            return None, None, _err("invalid_receipt_response", "Malformed /gh2/provenance-check receipt payload.")

        if data.get("summaryOnly") is True:
            return None, data.get("summary") if isinstance(data.get("summary"), dict) else data, None

        overflow_path = data.get("overflowFilePath")
        if isinstance(overflow_path, str) and overflow_path.strip():
            norm_exec_name = f"{uuid.UUID(execution_id)}.json"
            verified_ov = _resolve_verified_overflow_path(
                overflow_path,
                ledger.pending_receipts_dir(),
                norm_exec_name,
            )
            if verified_ov is None:
                return None, None, _err(
                    "invalid_overflow_path",
                    f"Refusing untrusted receipt overflowFilePath '{overflow_path}'.",
                )
            try:
                receipt = json.loads(verified_ov.read_text(encoding="utf-8-sig"))
                return receipt, None, None
            except (OSError, ValueError) as exc:
                return None, None, _err("overflow_receipt_read_failed", f"Failed to read overflow receipt '{verified_ov}': {exc}")

        section = data.get("section")
        items = data.get("items") or []
        if section == "executionHeader" and items:
            if isinstance(items[0], dict):
                header_item = dict(items[0])
        elif section == "inputs":
            inputs.extend(items)
        elif section == "rhinoRefs":
            rhino_refs.extend(items)
        elif section == "deletedRhinoGuids":
            deleted_guids.extend(items)
        elif section == "bakedArtifacts":
            baked_artifacts.extend(items)
        elif section == "preservedArtifactIds":
            preserved_aids.extend(items)
        elif section == "preservedRhinoGuids":
            preserved_guids.extend(items)

        has_more = bool(data.get("hasMore"))
        next_cursor = data.get("nextCursor")
        if not has_more or not next_cursor:
            break
        cursor = str(next_cursor)

    if header_item is None:
        return None, None, _err("incomplete_execution_receipt", f"Live receipt for '{execution_id}' omitted executionHeader.")

    full_receipt = {
        **header_item,
        "inputs": inputs,
        "rhinoRefs": rhino_refs,
        "deletedRhinoGuids": deleted_guids,
        "bakedArtifacts": baked_artifacts,
        "preservedArtifactIds": preserved_aids,
        "preservedRhinoGuids": preserved_guids,
    }
    return full_receipt, None, None


async def _ack_live_execution_receipt(
    execution_id: str,
    *,
    port: int | None,
    verified_instance: dict[str, Any] | None,
    host_gen: str | None,
    call_rhino_fn: Callable[..., Awaitable[dict[str, Any]]],
) -> bool:
    payload: dict[str, Any] = {
        "action": "ack_execution_receipt",
        "execution_id": execution_id,
    }
    if host_gen:
        payload["host_generation_id"] = host_gen
    try:
        res = await call_rhino_fn(
            "/gh2/provenance-check",
            "POST",
            payload,
            port=port,
            timeout=10.0,
            verified_instance=verified_instance,
        )
        if not res.get("success"):
            return False
        rdata = res.get("data")
        if isinstance(rdata, dict) and "acknowledged" in rdata:
            return bool(rdata.get("acknowledged"))
        return True
    except Exception:
        return False


def _try_read_local_pending_receipt(execution_id: str) -> dict[str, Any] | None:
    for p in ledger.list_pending_receipt_files(execution_id=execution_id):
        try:
            data = ledger.read_pending_receipt_file(p)
            if isinstance(data, dict):
                return data
        except (OSError, ValueError):
            continue
    return None


async def dispatch_gh2_bake(
    arguments: dict[str, Any],
    *,
    port: int | None,
    verified_instance: dict[str, Any] | None,
    call_rhino_fn: Callable[..., Awaitable[dict[str, Any]]],
    discovered_instances: list[dict[str, Any]] | None = None,
) -> dict[str, Any]:
    """
    Host-gate and forward gh2_bake with pre-dispatch UUIDv4 execution_id, durable receipt
    retrieval (504/413/truncated/dropped-response recovery), and single-tx SQLite WAL commit.
    """
    if verified_instance is not None:
        err_result, host_gen, selected_port, selected_instance = validate_gh2_target_instance(
            verified_instance,
            endpoint="/gh2/bake",
            instances=discovered_instances,
            fallback_port=port,
        )
    else:
        err_result, host_gen, selected_port, selected_instance = preflight_gh2_target(
            endpoint="/gh2/bake",
            port=port,
        )
    if err_result is not None:
        return err_result

    raw_exec = arguments.get("execution_id")
    if raw_exec is not None:
        if not isinstance(raw_exec, str) or not raw_exec.strip():
            return _err("invalid_execution_id", "'execution_id' must be a valid non-empty UUID string.")
        try:
            parsed_exec = uuid.UUID(raw_exec.strip())
        except ValueError:
            return _err("invalid_execution_id", f"Invalid execution_id '{raw_exec}'.")
        if parsed_exec == uuid.UUID(int=0):
            return _err("invalid_execution_id", "'execution_id' must be non-empty UUID.")
        execution_id = str(parsed_exec)
    else:
        execution_id = str(uuid.uuid4())

    payload = dict(arguments) if arguments else {}
    payload["execution_id"] = execution_id
    if "stamp_provenance" not in payload or payload["stamp_provenance"] is None:
        payload["stamp_provenance"] = True
    if host_gen and "host_generation_id" not in payload:
        payload["host_generation_id"] = host_gen

    timeout_ms = payload.get("timeout_ms")
    if isinstance(timeout_ms, (int, float)) and not isinstance(timeout_ms, bool):
        clamped_ms = min(105_000.0, max(100.0, float(timeout_ms)))
        http_timeout: float = max(30.0, clamped_ms / 1000.0 + 15.0)
    else:
        http_timeout = 45.0

    transport_exception: Exception | None = None
    try:
        res = await call_rhino_fn(
            "/gh2/bake",
            "POST",
            payload,
            port=selected_port,
            timeout=http_timeout,
            verified_instance=selected_instance,
        )
    except Exception as exc:
        transport_exception = exc
        res = _err("bake_transport_error", str(exc), executionId=execution_id, changed=None)

    data = res.get("data") if isinstance(res, dict) and isinstance(res.get("data"), dict) else {}

    # Preserve minimal mock responses used in legacy unit tests (test_gh2_live_tools.py)
    if (
        transport_exception is None
        and res.get("success")
        and "receiptComplete" not in data
        and "executionReceipt" not in data
        and "inFlight" not in data
    ):
        return res

    if transport_exception is None and res.get("success") and data.get("inFlight") is True:
        return res

    receipt: dict[str, Any] | None = None
    summary_only: dict[str, Any] | None = None
    recovery_hint = (
        f"gh2_graphroots_push(action='recover_receipt', execution_id='{execution_id}', recover_live=True)"
    )

    def unresolved(details: dict[str, Any]) -> dict[str, Any]:
        return {"success": False, "data": {
            **details, "executionId": execution_id, "retryable": False,
            "outcome": "indeterminate", "recoveryHint": recovery_hint,
            "next_action": "Check the original bake receipt before baking again.",
        }}

    if res.get("success") and data.get("receiptComplete") is True and isinstance(data.get("executionReceipt"), dict):
        receipt = data["executionReceipt"]
    elif res.get("success") and data.get("summaryOnly") is True:
        summary_only = data
    else:
        # Truncated or lost reply. Only read evidence here, never repeat the bake.
        receipt = _try_read_local_pending_receipt(execution_id)
        if receipt is None:
            try:
                receipt, summary_only, fetch_err = await _fetch_live_execution_receipt(
                    execution_id,
                    port=selected_port,
                    verified_instance=selected_instance,
                    host_gen=host_gen,
                    call_rhino_fn=call_rhino_fn,
                )
            except (OSError, TimeoutError):
                return unresolved({**data, "receiptError": "receipt_lookup_failed"})
            if fetch_err is not None:
                failure = fetch_err.get("data")
                if isinstance(failure, dict) and failure.get("error") == "invalid_overflow_path":
                    return unresolved(failure)
                if (res.get("success") or transport_exception is not None or not data
                        or data.get("outcome") == "indeterminate" or data.get("changed") is True
                        or data.get("error") == "ui_dispatch_in_progress"
                        or data.get("code") == "rook_native_request_timeout"):
                    return unresolved({**data, "receiptError": failure})

    evidence = receipt if receipt is not None else summary_only
    if evidence is not None:
        doc_id = arguments.get("doc_identity")
        if (str(evidence.get("executionId")).lower() != execution_id
                or (doc_id and evidence.get("gh2DocIdentity")
                    and str(evidence["gh2DocIdentity"]).lower() != str(doc_id).lower())):
            return unresolved({"error": "bake_receipt_mismatch"})

    if receipt is not None:
        rec_res = ledger.record_execution_receipt(receipt)
        status = rec_res["ledgerStatus"]
        if status in ("recorded", "already_recorded"):
            ack_ok = await _ack_live_execution_receipt(
                execution_id,
                port=selected_port,
                verified_instance=selected_instance,
                host_gen=host_gen,
                call_rhino_fn=call_rhino_fn,
            )
            if ack_ok:
                ledger.delete_pending_receipt_file(execution_id)
                ledger.delete_execution_intent_file(execution_id)
            if transport_exception is not None or not res.get("success"):
                return {
                    "success": True,
                    "data": {
                        "recoveredFromPendingReceipt": True,
                        "originalError": data.get("error") or str(transport_exception or "http_response_dropped"),
                        "changed": bool(receipt.get("changed", True)),
                        "executionId": execution_id,
                        "operationId": receipt.get("operationId"),
                        "gh2DocIdentity": receipt.get("gh2DocIdentity"),
                        "versionId": receipt.get("versionId"),
                        "rhinoDocSerial": receipt.get("rhinoDocSerial"),
                        "rhinoUndoSerial": receipt.get("rhinoUndoSerial"),
                        "bakedCount": receipt.get("bakedCount", 0),
                        "replacedCount": receipt.get("replacedCount", 0),
                        "unchangedCount": receipt.get("unchangedCount", 0),
                        "removedCount": receipt.get("removedCount", 0),
                        "skippedCount": receipt.get("skippedCount", 0),
                        "receiptComplete": False,
                        "receiptPersisted": True,
                        "ledgerStatus": status,
                        "stampWarnings": receipt.get("stampWarnings") or [],
                        "bakedArtifacts": receipt.get("bakedArtifacts") or [],
                        "preservedArtifactIds": receipt.get("preservedArtifactIds") or [],
                        "preservedRhinoGuids": receipt.get("preservedRhinoGuids") or [],
                    },
                }

            out_data = dict(data)
            out_data["executionId"] = execution_id
            out_data["receiptComplete"] = bool(data.get("receiptComplete"))
            out_data["receiptPersisted"] = True
            out_data["ledgerStatus"] = status
            out_data["artifactCount"] = len(receipt.get("bakedArtifacts") or [])
            return {"success": True, "data": out_data}

        # retryable_busy: ensure pending receipt remains on disk and NEVER acknowledge
        pending_path = _write_pending_receipt_atomic(execution_id, receipt)
        out_data = dict(data)
        out_data["executionId"] = execution_id
        out_data["receiptComplete"] = bool(data.get("receiptComplete"))
        out_data["receiptPersisted"] = False
        out_data["ledgerStatus"] = "retryable_busy"
        out_data["ledgerError"] = rec_res.get("error")
        out_data["pendingReceiptPath"] = str(pending_path)
        out_data["recoveryHint"] = f"gh2_graphroots_push(action='recover_receipt', execution_id='{execution_id}')"
        return {"success": bool(res.get("success")), "data": out_data}

    if summary_only is not None:
        ex_rec, _, _ = ledger.lookup_execution(execution_id)
        out_data = dict(summary_only)
        out_data["summaryOnly"] = True
        out_data["receiptComplete"] = False
        out_data["executionId"] = execution_id
        out_data["ledgerStatus"] = "already_recorded" if ex_rec is not None else "summary_only_unrecorded"
        return {"success": True, "data": out_data}

    if isinstance(res, dict) and isinstance(data, dict) and "executionId" not in data:
        patched = dict(res)
        patched["data"] = {**data, "executionId": execution_id}
        return patched
    return res


async def _handle_recover_receipt(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    raw_exec = arguments.get("execution_id")
    target_exec_id: str | None = None
    if isinstance(raw_exec, str) and raw_exec.strip():
        try:
            target_exec_id = str(uuid.UUID(raw_exec.strip()))
        except ValueError:
            return _err("invalid_execution_id", f"Invalid execution_id '{raw_exec}'.")

    recover_live = bool(arguments.get("recover_live"))
    live_host_gen: str | None = None
    live_port: int | None = None
    live_instance: dict[str, Any] | None = None
    if recover_live:
        err_res, live_host_gen, live_port, live_instance = _resolve_live_target(ctx, endpoint="/gh2/provenance-check")
        if err_res is not None:
            return err_res

    recovered: list[dict[str, Any]] = []
    skipped_count = 0
    errors: list[dict[str, Any]] = []

    pending_files = ledger.list_pending_receipt_files(execution_id=target_exec_id)
    processed_exec_ids: set[str] = set()

    for pf in pending_files:
        try:
            receipt = ledger.read_pending_receipt_file(pf)
        except (OSError, ValueError) as exc:
            errors.append({"pendingFile": str(pf), "error": "pending_receipt_corrupt", "message": str(exc)})
            continue

        exec_id = str(receipt.get("executionId") or pf.stem)
        try:
            exec_id = str(uuid.UUID(exec_id))
        except ValueError:
            errors.append({"pendingFile": str(pf), "error": "invalid_execution_id", "message": f"Invalid executionId '{exec_id}'."})
            continue
        processed_exec_ids.add(exec_id)

        rec_res = ledger.record_execution_receipt(receipt)
        status = rec_res["ledgerStatus"]
        if status in ("recorded", "already_recorded"):
            can_unlink = False
            if recover_live:
                can_unlink = await _ack_live_execution_receipt(
                    exec_id,
                    port=live_port,
                    verified_instance=live_instance,
                    host_gen=live_host_gen,
                    call_rhino_fn=ctx.call_rhino,
                )
            else:
                can_unlink = ledger.ensure_committed_summary_recorded(receipt)

            if can_unlink:
                try:
                    if pf.is_file():
                        pf.unlink()
                except OSError:
                    pass
                ledger.delete_execution_intent_file(exec_id)
            recovered.append(
                {
                    "executionId": exec_id,
                    "ledgerStatus": status,
                    "artifactCount": len(receipt.get("bakedArtifacts") or []),
                }
            )
            if status == "already_recorded":
                skipped_count += 1
        else:
            errors.append(
                {
                    "executionId": exec_id,
                    "pendingFile": str(pf),
                    "ledgerStatus": status,
                    "error": rec_res.get("error") or status,
                }
            )

    if recover_live and target_exec_id and target_exec_id not in processed_exec_ids:
        receipt, summary_only, fetch_err = await _fetch_live_execution_receipt(
            target_exec_id,
            port=live_port,
            verified_instance=live_instance,
            host_gen=live_host_gen,
            call_rhino_fn=ctx.call_rhino,
        )
        if fetch_err is not None:
            err_data = fetch_err.get("data") if isinstance(fetch_err.get("data"), dict) else {}
            errors.append({"executionId": target_exec_id, **err_data})
        elif receipt is not None:
            rec_res = ledger.record_execution_receipt(receipt)
            status = rec_res["ledgerStatus"]
            if status in ("recorded", "already_recorded"):
                ack_ok = await _ack_live_execution_receipt(
                    target_exec_id,
                    port=live_port,
                    verified_instance=live_instance,
                    host_gen=live_host_gen,
                    call_rhino_fn=ctx.call_rhino,
                )
                if ack_ok:
                    ledger.delete_pending_receipt_file(target_exec_id)
                    ledger.delete_execution_intent_file(target_exec_id)
                    recovered.append(
                        {
                            "executionId": target_exec_id,
                            "ledgerStatus": status,
                            "source": "live_rhino9",
                            "artifactCount": len(receipt.get("bakedArtifacts") or []),
                        }
                    )
                    if status == "already_recorded":
                        skipped_count += 1
                else:
                    errors.append(
                        {
                            "executionId": target_exec_id,
                            "ledgerStatus": status,
                            "source": "live_rhino9",
                            "error": "ack_execution_receipt_failed",
                            "message": "SQLite recorded receipt, but Rhino did not acknowledge durable summary; pending file retained.",
                        }
                    )
            else:
                _write_pending_receipt_atomic(target_exec_id, receipt)
                errors.append({"executionId": target_exec_id, "ledgerStatus": status, "error": rec_res.get("error") or status})
        elif summary_only is not None:
            skipped_count += 1

    return {
        "success": len(errors) == 0,
        "data": {
            "action": "recover_receipt",
            "recoveredCount": len(recovered),
            "skippedCount": skipped_count,
            "recovered": recovered,
            "errors": errors,
        },
    }


async def handle_provenance(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    fallback_reason = arguments.pop("_rhino9_fallback_reason", None)
    verify_live = bool(arguments.get("verify_live"))
    action = str(arguments.get("action") or "check_staleness")

    if action == "history":
        execs, db_exists = ledger.list_history(
            doc_id=arguments.get("doc_identity"),
            execution_id=arguments.get("execution_id"),
        )
        out: dict[str, Any] = {
            "action": "history",
            "verifyLive": verify_live,
            "ledgerInitialized": db_exists,
            "count": len(execs),
            "executions": execs,
            "fallbackApplied": fallback_reason is not None,
        }
        if fallback_reason is not None:
            out["fallbackReason"] = fallback_reason
        return {"success": True, "data": out}

    if action not in ("check_staleness", "lookup_artifact"):
        return _err("invalid_action", f"Unsupported provenance action '{action}'.")

    raw_obj_ids = arguments.get("rhino_object_ids")
    query_guids: list[str] = []
    if isinstance(raw_obj_ids, list):
        for g in raw_obj_ids:
            if isinstance(g, str) and g.strip():
                try:
                    query_guids.append(str(uuid.UUID(g.strip())))
                except ValueError:
                    return _err("invalid_rhino_object_id", f"Invalid GUID '{g}' in rhino_object_ids.")

    exec_id_arg = arguments.get("execution_id")
    norm_exec_id: str | None = None
    if isinstance(exec_id_arg, str) and exec_id_arg.strip():
        try:
            norm_exec_id = str(uuid.UUID(exec_id_arg.strip()))
        except ValueError:
            return _err("invalid_execution_id", f"Invalid execution_id '{exec_id_arg}'.")

    art_id_arg = arguments.get("artifact_id")
    norm_art_id: str | None = None
    if isinstance(art_id_arg, str) and art_id_arg.strip():
        try:
            norm_art_id = str(uuid.UUID(art_id_arg.strip()))
        except ValueError:
            return _err("invalid_artifact_id", f"Invalid artifact_id '{art_id_arg}'.")

    doc_id_arg = arguments.get("doc_identity")
    norm_doc_id: str | None = None
    if isinstance(doc_id_arg, str) and doc_id_arg.strip():
        try:
            norm_doc_id = str(uuid.UUID(doc_id_arg.strip()))
        except ValueError:
            return _err("invalid_doc_identity", f"Invalid doc_identity '{doc_id_arg}'.")

    # Read-only pre-harvest of expected Rhino references, bake keys, and doc identities from SQLite (sidecar-free)
    expected_ref_guids: list[str] = []
    seen_ref_guids: set[str] = set()
    expected_bake_keys: list[dict[str, str]] = []
    seen_bake_keys: set[tuple[str, str, str]] = set()
    expected_doc_ids: list[str] = []
    seen_doc_ids: set[str] = set()
    expected_doc_hints: dict[str, dict[str, Any]] = {}
    if norm_doc_id:
        seen_doc_ids.add(norm_doc_id.lower())
        expected_doc_ids.append(norm_doc_id)
    db_exists_any = ledger.provenance_db_path().is_file()

    def _harvest_exec_hints(ex_rec: dict[str, Any] | None, art_rec: dict[str, Any] | None = None) -> None:
        eff_rec = ex_rec
        if isinstance(art_rec, dict):
            verified_by = art_rec.get("verifiedByExecutionId")
            if (
                verified_by
                and not art_rec.get("supersededByExecutionId")
                and not art_rec.get("deletedByExecutionId")
            ):
                ver_rec, _ = ledger.lookup_execution_record(verified_by)
                if ver_rec is not None:
                    eff_rec = ver_rec
        if isinstance(eff_rec, dict):
            ex_doc = eff_rec.get("gh2DocIdentity")
            if isinstance(ex_doc, str) and ex_doc:
                ex_doc_norm = ex_doc.lower()
                if ex_doc_norm not in seen_doc_ids:
                    seen_doc_ids.add(ex_doc_norm)
                    expected_doc_ids.append(ex_doc)
                hint_entry = expected_doc_hints.get(ex_doc_norm)
                if hint_entry is None:
                    hint_entry = {
                        "doc_id": ex_doc,
                        "source_file_path": None,
                        "source_param_ids": [],
                    }
                    expected_doc_hints[ex_doc_norm] = hint_entry
                src_fp = eff_rec.get("sourceFilePath")
                if isinstance(src_fp, str) and src_fp and not hint_entry["source_file_path"]:
                    hint_entry["source_file_path"] = src_fp
                for raw_pid in eff_rec.get("targetParamIds") or []:
                    if isinstance(raw_pid, str) and raw_pid and raw_pid not in hint_entry["source_param_ids"]:
                        hint_entry["source_param_ids"].append(raw_pid)
                if isinstance(art_rec, dict):
                    art_pid = art_rec.get("sourceParamId")
                    if isinstance(art_pid, str) and art_pid and art_pid not in hint_entry["source_param_ids"]:
                        hint_entry["source_param_ids"].append(art_pid)
            for rf in eff_rec.get("rhinoRefs") or []:
                if isinstance(rf, dict) and rf.get("rhinoObjectGuid"):
                    rg = str(rf["rhinoObjectGuid"])
                    if rg not in seen_ref_guids:
                        seen_ref_guids.add(rg)
                        expected_ref_guids.append(rg)
        if isinstance(art_rec, dict) and art_rec.get("bakeKey"):
            tup = (
                str(art_rec.get("gh2DocIdentity") or ""),
                str(art_rec.get("sourceParamId") or ""),
                str(art_rec.get("bakeKey") or ""),
            )
            if all(tup) and tup not in seen_bake_keys:
                seen_bake_keys.add(tup)
                expected_bake_keys.append(
                    {"doc_id": tup[0], "source_param_id": tup[1], "bake_key": tup[2]}
                )

    lookup_art_direct: dict[str, Any] | None = None
    lookup_exec_direct: dict[str, Any] | None = None
    if norm_art_id:
        lookup_art_direct, lookup_exec_direct, _ = ledger.lookup_artifact(artifact_id=norm_art_id)
        _harvest_exec_hints(lookup_exec_direct, lookup_art_direct)
        if lookup_art_direct is not None and not query_guids:
            query_guids.append(lookup_art_direct["rhinoObjectGuid"])

    if norm_exec_id:
        ex_rec, ex_arts, _ = ledger.lookup_execution(norm_exec_id, include_preserved=True)
        populate_from_exec = not query_guids
        for art in ex_arts:
            _harvest_exec_hints(ex_rec, art)
            rg = art.get("rhinoObjectGuid")
            if populate_from_exec and rg and rg not in query_guids:
                query_guids.append(rg)
        if not ex_arts:
            _harvest_exec_hints(ex_rec, None)

    for qg in query_guids:
        art_by_g, ex_by_g, _ = ledger.lookup_artifact(rhino_object_guid=qg)
        _harvest_exec_hints(ex_by_g, art_by_g)

    live_data: dict[str, Any] | None = None
    live_verified = False
    if verify_live and fallback_reason is None:
        err_res, host_gen, selected_port, selected_instance = _resolve_live_target(ctx, endpoint="/gh2/provenance-check")
        if err_res is not None:
            return err_res

        batch_size = 250
        batches = [query_guids[i : i + batch_size] for i in range(0, len(query_guids), batch_size)] if query_guids else [[]]
        merged_live: dict[str, Any] = {
            "objects": [],
            "rhinoRefs": [],
            "bakeKeys": [],
            "documents": [],
            "rhinoDocSerial": None,
            "hostGenerationId": host_gen,
        }
        seen_refs_merged: set[str] = set()
        seen_bake_keys_map: dict[tuple[str, str, str], dict[str, Any]] = {}
        seen_bake_owner_guids: dict[tuple[str, str, str], set[str]] = {}
        seen_docs_map: dict[tuple[str, str], dict[str, Any]] = {}

        for b_idx, batch_guids in enumerate(batches):
            verify_payload: dict[str, Any] = {
                "action": "verify_objects",
                "rhino_object_ids": batch_guids,
                "expected_ref_guids": expected_ref_guids if b_idx == 0 else [],
                "expected_bake_keys": expected_bake_keys if b_idx == 0 else [],
            }
            if b_idx == 0:
                if norm_doc_id:
                    verify_payload["doc_identity"] = norm_doc_id
                if expected_doc_ids:
                    verify_payload["doc_identities"] = expected_doc_ids
                if expected_doc_hints:
                    verify_payload["doc_hints"] = list(expected_doc_hints.values())
            if merged_live["hostGenerationId"]:
                verify_payload["host_generation_id"] = merged_live["hostGenerationId"]

            live_res = await ctx.call_rhino(
                "/gh2/provenance-check",
                "POST",
                verify_payload,
                port=selected_port,
                timeout=30.0,
                verified_instance=selected_instance,
            )
            if not live_res.get("success"):
                return live_res
            chunk = live_res.get("data") if isinstance(live_res.get("data"), dict) else {}

            chunk_serial = chunk.get("rhinoDocSerial")
            if chunk_serial is not None:
                if merged_live["rhinoDocSerial"] is None:
                    merged_live["rhinoDocSerial"] = int(chunk_serial)
                elif int(chunk_serial) != int(merged_live["rhinoDocSerial"]):
                    return _err(
                        "rhino_doc_changed_during_verification",
                        "Active Rhino document changed between provenance verification batches; retry.",
                    )

            chunk_hg = chunk.get("hostGenerationId")
            if isinstance(chunk_hg, str) and chunk_hg:
                if not merged_live["hostGenerationId"]:
                    merged_live["hostGenerationId"] = chunk_hg
                elif chunk_hg != merged_live["hostGenerationId"]:
                    return _err(
                        "host_generation_changed_during_verification",
                        "Rhino host generation changed between provenance verification batches; retry.",
                    )

            merged_live["objects"].extend(chunk.get("objects") or [])

            for rf in chunk.get("rhinoRefs") or []:
                if isinstance(rf, dict) and rf.get("rhinoObjectGuid"):
                    rk = str(rf["rhinoObjectGuid"]).lower()
                    if rk not in seen_refs_merged:
                        seen_refs_merged.add(rk)
                        merged_live["rhinoRefs"].append(rf)

            for bk_entry in (chunk.get("bakeKeys") or chunk.get("bakeKeyOwners") or []):
                if not isinstance(bk_entry, dict):
                    continue
                b_tup = (
                    str(bk_entry.get("docId") or "").lower(),
                    str(bk_entry.get("sourceParamId") or "").lower(),
                    str(bk_entry.get("bakeKey") or ""),
                )
                target_bk = seen_bake_keys_map.get(b_tup)
                if target_bk is None:
                    target_bk = {
                        "docId": bk_entry.get("docId"),
                        "sourceParamId": bk_entry.get("sourceParamId"),
                        "bakeKey": bk_entry.get("bakeKey"),
                        "aliveOwners": [],
                    }
                    seen_bake_keys_map[b_tup] = target_bk
                    seen_bake_owner_guids[b_tup] = set()
                    merged_live["bakeKeys"].append(target_bk)
                for ow in bk_entry.get("aliveOwners") or []:
                    og = str(ow.get("rhinoObjectGuid") or "").lower() if isinstance(ow, dict) else ""
                    if og and og not in seen_bake_owner_guids[b_tup]:
                        seen_bake_owner_guids[b_tup].add(og)
                        target_bk["aliveOwners"].append(ow)

            for doc_entry in chunk.get("documents") or []:
                if not isinstance(doc_entry, dict) or not doc_entry.get("docIdentity"):
                    continue
                dk = (
                    str(doc_entry.get("resolvedForDocIdentity") or doc_entry["docIdentity"]).lower(),
                    str(doc_entry["docIdentity"]).lower(),
                )
                existing_d = seen_docs_map.get(dk)
                if existing_d is None:
                    seen_docs_map[dk] = doc_entry
                elif not existing_d.get("isLoaded") and doc_entry.get("isLoaded"):
                    seen_docs_map[dk] = doc_entry
        merged_live["documents"] = list(seen_docs_map.values())
        live_data = merged_live
        live_verified = True

    live_rhino_doc_serial = live_data.get("rhinoDocSerial") if isinstance(live_data, dict) else None
    live_host_gen_id = live_data.get("hostGenerationId") if isinstance(live_data, dict) else None

    if action == "lookup_artifact":
        if not norm_art_id and not query_guids:
            return _err("invalid_arguments", "lookup_artifact requires 'artifact_id' or 'rhino_object_ids'.")
        art_out, ex_out, db_exists = ledger.lookup_artifact(
            artifact_id=norm_art_id,
            rhino_object_guid=query_guids[0] if query_guids else None,
        )
        objects_by_guid, refs_by_guid, bake_owners, docs_by_id = staleness._index_live_data(live_data)
        target_guid = (art_out or {}).get("rhinoObjectGuid") or (query_guids[0] if query_guids else None)
        eval_obj = (
            staleness.evaluate_object_provenance(
                target_guid,
                live_obj=objects_by_guid.get(target_guid),
                refs_by_guid=refs_by_guid,
                bake_owners=bake_owners,
                docs_by_id=docs_by_id,
                live_verified=live_verified,
                live_rhino_doc_serial=live_rhino_doc_serial,
                live_host_generation_id=live_host_gen_id,
                fallback_reason=fallback_reason,
                expected_artifact_id=norm_art_id or (art_out or {}).get("artifactId"),
            )
            if target_guid
            else None
        )
        data_out: dict[str, Any] = {
            "action": "lookup_artifact",
            "verifyLive": verify_live,
            "liveVerified": live_verified,
            "ledgerInitialized": db_exists,
            "artifact": art_out,
            "execution": ex_out,
            "evaluation": eval_obj,
            "status": eval_obj["status"] if eval_obj else ("unknown_ledger_missing" if not db_exists else "unknown_not_tracked"),
            "fallbackApplied": fallback_reason is not None,
        }
        if fallback_reason is not None:
            data_out["fallbackReason"] = fallback_reason
        return {"success": True, "data": data_out}

    # action == "check_staleness"
    if norm_exec_id and not raw_obj_ids:
        exec_eval = staleness.evaluate_execution_staleness(
            norm_exec_id,
            live_data=live_data,
            live_verified=live_verified,
            fallback_reason=fallback_reason,
        )
        data_out = {
            "action": "check_staleness",
            "verifyLive": verify_live,
            "liveVerified": live_verified,
            "ledgerInitialized": db_exists_any,
            **exec_eval,
            "fallbackApplied": fallback_reason is not None,
        }
        if fallback_reason is not None:
            data_out["fallbackReason"] = fallback_reason
        return {"success": True, "data": data_out}

    objects_by_guid, refs_by_guid, bake_owners, docs_by_id = staleness._index_live_data(live_data)
    eval_list = [
        staleness.evaluate_object_provenance(
            qg,
            live_obj=objects_by_guid.get(qg),
            refs_by_guid=refs_by_guid,
            bake_owners=bake_owners,
            docs_by_id=docs_by_id,
            live_verified=live_verified,
            live_rhino_doc_serial=live_rhino_doc_serial,
            live_host_generation_id=live_host_gen_id,
            fallback_reason=fallback_reason,
        )
        for qg in query_guids
    ]

    if not eval_list:
        agg_status = "unknown_ledger_missing" if not db_exists_any else "unknown_not_tracked"
        agg_reasons = [fallback_reason] if fallback_reason else (
            ["provenance_ledger_not_initialized"] if not db_exists_any else ["no_matching_objects_specified"]
        )
    else:
        statuses = {o["status"] for o in eval_list}
        if "stale" in statuses:
            agg_status = "stale"
        elif "unknown_source_unloaded" in statuses:
            agg_status = "unknown_source_unloaded"
        elif "unknown_ledger_missing" in statuses:
            agg_status = "unknown_ledger_missing"
        elif "unknown_not_tracked" in statuses:
            agg_status = "unknown_not_tracked"
        elif statuses == {"fresh"}:
            agg_status = "fresh"
        else:
            agg_status = "unknown_not_tracked"
        agg_reasons = []
        for item in eval_list:
            for r in item.get("reasons") or []:
                if r not in agg_reasons:
                    agg_reasons.append(r)

    data_out = {
        "action": "check_staleness",
        "verifyLive": verify_live,
        "liveVerified": live_verified,
        "ledgerInitialized": db_exists_any,
        "status": agg_status,
        "reasons": agg_reasons,
        "objects": eval_list,
        "fallbackApplied": fallback_reason is not None,
    }
    if fallback_reason is not None:
        data_out["fallbackReason"] = fallback_reason
    return {"success": True, "data": data_out}
