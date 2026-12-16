"""Phase 1 MCP tool handler implementations returning canonical {success, data} envelopes."""

from __future__ import annotations

import asyncio
import json
import os
from pathlib import Path
import time
from typing import Any, Callable, Mapping

from ..mcp_tool_profiles import InvalidProfileError, Profile, resolve_profile
from ..targeting import get_panel_custody_defaults
from .accounts import AccountResolutionError, SpeckleAccount, resolve_accounts, select_account
from .client import SpeckleClient, SpeckleClientError
from .diff import diff_element_sets
from .lineage import inspect_lineage
from .paths import (
    SpecklePathError,
    assert_contained_path,
    assert_contained_regular_file,
    get_speckle_data_root,
    read_json_file,
)
from .principals import (
    OriginError,
    PrincipalStorage,
    compute_principal_key,
    get_revocation,
    record_revocation,
)
from .publish import MAX_PUBLISH_DEADLINE_SECONDS, publish_from_rhino
from .query import (
    DEFAULT_MAX_RESPONSE_BYTES,
    DEFAULT_QUERY_LIMIT,
    MAX_QUERY_LIMIT,
    SUPPORTED_OPERATORS,
    TrustedFullGeometry,
    _import_duckdb,
    enrich_parquet_diff_bounds,
    enrich_parquet_pull_rows,
    query_legacy_objects,
    query_parquet_bundle,
)
from .reader import classify_version_format, ensure_bundle_cached, load_cached_bundle_manifest
from .ref_sync import (
    DEFAULT_SLICE_ID,
    CallRhinoFn,
    RhinoCustodyBridge,
    inspect_rhino_session,
    pull_rhino_ref_context,
    recover_local_slice_journal_if_pending,
)

ClientFactory = Callable[[SpeckleAccount, PrincipalStorage | None], SpeckleClient]
DEFAULT_MAX_PULL_QUERY_BYTES = 16 * 1024 * 1024
DEFAULT_DIFF_ELEMENT_LIMIT = 2000
MAX_DIFF_ELEMENT_LIMIT = 5000
_PULL_FULL_PARQUET_COLUMNS: tuple[str, ...] = (
    "bundleRowId",
    "applicationId",
    "legacyObjectId",
    "layer",
    "layerPath",
    "name",
    "units",
    "transform",
    "transformUnits",
    "placementTransform",
    "placementTransformUnits",
    "elevation",
    "elevationUnits",
)


def _default_client_factory(
    account: SpeckleAccount,
    storage: PrincipalStorage | None,
) -> SpeckleClient:
    return SpeckleClient(
        canonical_origin=account.canonical_origin,
        token=account.token,
        storage=storage,
    )


def _ok(data: dict[str, Any]) -> dict[str, Any]:
    return {"success": True, "data": data}


def _err(code: str, message: str, **extra: Any) -> dict[str, Any]:
    payload: dict[str, Any] = {"errorCode": code, "error": message}
    payload.update(extra)
    return {"success": False, "data": payload}


_PUBLIC_ERROR_EXTRA_KEYS = frozenset(
    {
        "graphqlCode",
        "httpStatus",
        "orphanedObjectId",
        "operationId",
        "reconcileCommand",
    }
)


def _public_client_error_extra(exc: Exception) -> dict[str, Any]:
    """Return only explicitly allowlisted non-secret fields from SpeckleClientError.extra."""
    if not isinstance(exc, SpeckleClientError) or not exc.extra:
        return {}
    return {k: v for k, v in exc.extra.items() if k in _PUBLIC_ERROR_EXTRA_KEYS}


async def _probe_env_accounts(
    accounts: list[SpeckleAccount],
    factory: ClientFactory,
) -> list[SpeckleAccount]:
    """Resolve `user_id` for unresolved env accounts via `activeUser` when online."""
    out: list[SpeckleAccount] = []
    for acct in accounts:
        if acct.source == "env" and not acct.user_id:
            probe = factory(acct, None)
            try:
                user = await probe.get_active_user()
            finally:
                await probe.aclose()
            uid = str(user["id"]).strip()
            out.append(
                SpeckleAccount(
                    canonical_origin=acct.canonical_origin,
                    user_id=uid,
                    email=str(user.get("email") or acct.email),
                    name=str(user.get("name") or acct.name),
                    is_default=acct.is_default,
                    source=acct.source,
                    token=acct.token,
                    principal_key=compute_principal_key(acct.canonical_origin, uid),
                    migrated_from_origin=acct.migrated_from_origin,
                )
            )
        else:
            out.append(acct)
    return out


async def _bind_account_and_storage(
    arguments: Mapping[str, Any],
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    allow_online_user_lookup: bool = True,
    bind_client_storage: bool = True,
) -> tuple[SpeckleAccount, PrincipalStorage, SpeckleClient | None]:
    resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)
    factory = client_factory or _default_client_factory
    accounts = list(resolved["accounts"])
    if allow_online_user_lookup:
        accounts = await _probe_env_accounts(accounts, factory)

    account = select_account(
        accounts,
        server=arguments.get("server"),
        account_id=arguments.get("account_id"),
        user_email=arguments.get("user_email"),
        env=env,
    )

    if not account.user_id:
        raise AccountResolutionError(
            "no_principal_binding",
            "Env-token account has no resolved userId while offline; online lookup required.",
        )

    storage = PrincipalStorage.for_principal(
        canonical_origin=account.canonical_origin,
        user_id=account.user_id,
        data_root=data_root,
    )
    client = (
        factory(account, storage if bind_client_storage else None)
        if allow_online_user_lookup
        else None
    )
    if client is not None:
        client.persist_revocations = bool(bind_client_storage)
        client._expected_user_id = storage.user_id
    return account, storage, client


async def handle_speckle_accounts(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    client_factory: ClientFactory | None = None,
    probe_env: bool | None = None,
) -> dict[str, Any]:
    del ctx
    try:
        resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)
        accounts = list(resolved["accounts"])
        warnings = list(resolved["warnings"])
        should_probe = bool(arguments.get("probe_env", True)) if probe_env is None else bool(probe_env)
        if should_probe and any(a.source == "env" and not a.user_id for a in accounts):
            try:
                accounts = await _probe_env_accounts(
                    accounts, client_factory or _default_client_factory
                )
            except (SpeckleClientError, OriginError) as exc:
                warnings.append(f"env_account_probe_failed:{getattr(exc, 'code', 'speckle_error')}")
        data: dict[str, Any] = {
            "accounts": [a.to_public_dict() for a in accounts],
            "panelLocked": resolved["panelLocked"],
            "envOverrideIgnored": resolved["envOverrideIgnored"],
            "userdataOverrideIgnored": resolved["userdataOverrideIgnored"],
            "supportedSchemas": resolved["supportedSchemas"],
        }
        if arguments.get("include_warnings", True):
            data["warnings"] = warnings
        return _ok(data)
    except (OriginError, AccountResolutionError, SpeckleClientError) as exc:
        return _err(getattr(exc, "code", "invalid_origin"), str(exc))


async def handle_speckle_projects(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=True,
        )
        assert client is not None
        projects = await client.list_projects(
            query=arguments.get("query"),
            limit=int(arguments.get("limit", 25)),
        )
        return _ok(
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": account.canonical_origin,
                "projects": projects,
                "count": len(projects),
            }
        )
    except (AccountResolutionError, SpeckleClientError, OriginError) as exc:
        return _err(getattr(exc, "code", "speckle_error"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_models(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=True,
        )
        assert client is not None
        models = await client.list_models(
            project_id=project_id,
            prefix=arguments.get("prefix"),
            limit=int(arguments.get("limit", 50)),
        )
        return _ok(
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": account.canonical_origin,
                "projectId": project_id,
                "models": models,
                "count": len(models),
            }
        )
    except (KeyError, AccountResolutionError, SpeckleClientError, OriginError) as exc:
        return _err(getattr(exc, "code", "invalid_arguments"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_versions(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        model_id = str(arguments["model_id"])
        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=True,
        )
        assert client is not None
        versions = await client.list_versions(
            project_id=project_id,
            model_id=model_id,
            limit=int(arguments.get("limit", 25)),
        )
        annotated = [
            {
                **v,
                "readerFormat": classify_version_format(
                    v, project_id=project_id, model_id=model_id, version_id=str(v.get("id") or "")
                ),
            }
            for v in versions
        ]
        return _ok(
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": account.canonical_origin,
                "projectId": project_id,
                "modelId": model_id,
                "versions": annotated,
                "count": len(annotated),
            }
        )
    except (KeyError, AccountResolutionError, SpeckleClientError, OriginError) as exc:
        return _err(getattr(exc, "code", "invalid_arguments"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def _fetch_version_elements_for_query(
    *,
    client: SpeckleClient | None,
    storage: PrincipalStorage,
    project_id: str,
    model_id: str,
    version_id: str,
    dataset: str = "objects",
    filters: Any = None,
    columns: Any = None,
    limit: int = DEFAULT_QUERY_LIMIT,
    max_limit: int = MAX_QUERY_LIMIT,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
    envelope_overhead_bytes: int = 0,
    offline_only: bool = False,
    require_online_auth: bool = False,
    for_pull: bool = False,
    detail: str = "lightweight",
    include_diff_bounds: bool = False,
    fallback_units: str | None = None,
) -> dict[str, Any]:
    detail_norm = str(detail).strip().lower()
    if offline_only or client is None:
        if require_online_auth:
            raise SpeckleClientError(
                "unauthorized",
                "require_online_auth=true requires live online authorization",
                status_code=401,
            )
        cached = load_cached_bundle_manifest(
            storage, project_id=project_id, model_id=model_id, version_id=version_id
        )
        if cached is None:
            raise SpeckleClientError(
                "incomplete_bundle",
                f"Version {version_id!r} is not cached locally for this principal",
            )
        bundle_dir = assert_contained_path(
            storage.bundle_cache_dir(project_id, model_id, version_id), storage.speckle_root
        )
        effective_columns = (
            columns
            if columns is not None
            else (_PULL_FULL_PARQUET_COLUMNS if (for_pull and detail_norm == "full") else None)
        )
        result = await asyncio.to_thread(
            query_parquet_bundle,
            cached,
            bundle_dir=bundle_dir,
            dataset=dataset,
            filters=filters,
            columns=effective_columns,
            limit=limit,
            max_limit=max_limit,
            max_response_bytes=max_response_bytes,
            envelope_overhead_bytes=envelope_overhead_bytes,
        )
        if for_pull and (detail_norm == "full" or result.get("rows")):
            if detail_norm == "full":
                enriched_rows, trusted_full = await asyncio.to_thread(
                    enrich_parquet_pull_rows,
                    cached,
                    bundle_dir=bundle_dir,
                    rows=result["rows"],
                    max_rows=max(1, min(int(limit), 500)),
                    detail="full",
                    return_trusted_full=True,
                )
                result["rows"] = enriched_rows
                result["_trustedFullGeometries"] = trusted_full
            else:
                result["rows"] = await asyncio.to_thread(
                    enrich_parquet_pull_rows,
                    cached,
                    bundle_dir=bundle_dir,
                    rows=result["rows"],
                    max_rows=max(1, min(int(limit), 500)),
                )
        elif include_diff_bounds and result.get("rows"):
            result["rows"] = await asyncio.to_thread(
                enrich_parquet_diff_bounds,
                cached,
                bundle_dir=bundle_dir,
                rows=result["rows"],
                fallback_units=fallback_units,
            )
        result["authorizationState"] = "unverified_offline"
        result["stale"] = "unknown"
        result["staleReason"] = "unverified_offline"
        return result

    version_meta = await client.get_version(project_id=project_id, version_id=version_id)
    returned_model_id = (version_meta.get("model") or {}).get("id")
    if not returned_model_id or str(returned_model_id) != model_id:
        raise SpeckleClientError(
            "unauthorized",
            f"Version {version_id!r} does not belong to model {model_id!r}",
            status_code=403,
        )

    fmt = classify_version_format(
        version_meta, project_id=project_id, model_id=model_id, version_id=version_id
    )
    if fmt == "parquet_v4":
        if _import_duckdb() is None:
            raise SpeckleClientError("unsupported_format", "parquet_reader_not_installed")
        manifest = await ensure_bundle_cached(
            client,
            storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            version_meta=version_meta,
            include_geometry=for_pull or include_diff_bounds,
        )
        bundle_dir = assert_contained_path(
            storage.bundle_cache_dir(project_id, model_id, version_id), storage.speckle_root
        )
        effective_columns = (
            columns
            if columns is not None
            else (_PULL_FULL_PARQUET_COLUMNS if (for_pull and detail_norm == "full") else None)
        )
        result = await asyncio.to_thread(
            query_parquet_bundle,
            manifest,
            bundle_dir=bundle_dir,
            dataset=dataset,
            filters=filters,
            columns=effective_columns,
            limit=limit,
            max_limit=max_limit,
            max_response_bytes=max_response_bytes,
            envelope_overhead_bytes=envelope_overhead_bytes,
        )
        if for_pull and (detail_norm == "full" or result.get("rows")):
            if detail_norm == "full":
                enriched_rows, trusted_full = await asyncio.to_thread(
                    enrich_parquet_pull_rows,
                    manifest,
                    bundle_dir=bundle_dir,
                    rows=result["rows"],
                    max_rows=max(1, min(int(limit), 500)),
                    detail="full",
                    return_trusted_full=True,
                )
                result["rows"] = enriched_rows
                result["_trustedFullGeometries"] = trusted_full
            else:
                result["rows"] = await asyncio.to_thread(
                    enrich_parquet_pull_rows,
                    manifest,
                    bundle_dir=bundle_dir,
                    rows=result["rows"],
                    max_rows=max(1, min(int(limit), 500)),
                )
        elif include_diff_bounds and result.get("rows"):
            result["rows"] = await asyncio.to_thread(
                enrich_parquet_diff_bounds,
                manifest,
                bundle_dir=bundle_dir,
                rows=result["rows"],
                fallback_units=fallback_units,
            )
        result["authorizationState"] = "verified_online"
        return result

    if fmt == "graphql_legacy":
        if for_pull and detail_norm == "full":
            raise SpeckleClientError(
                "unsupported_mode",
                "detail='full' requires a Speckle Parquet v4 bundle; use detail='lightweight' for legacy GraphQL versions",
            )
        root_id = str(version_meta["referencedObject"])
        root_obj = await client.get_legacy_object(project_id=project_id, object_id=root_id)
        result = query_legacy_objects(
            root_obj,
            dataset=dataset,
            filters=filters,
            columns=columns,
            limit=limit,
            max_limit=max_limit,
            max_response_bytes=max_response_bytes,
            envelope_overhead_bytes=envelope_overhead_bytes,
            include_pull_geometry=for_pull,
        )
        result["authorizationState"] = "verified_online"
        return result

    raise SpeckleClientError(
        "unsupported_format",
        f"Unsupported version format for version {version_id!r}",
    )


async def handle_speckle_query(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    max_response_bytes: int = DEFAULT_MAX_RESPONSE_BYTES,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        model_id = str(arguments["model_id"])
        version_id = str(arguments["version_id"])
        dataset = str(arguments.get("dataset", "objects"))
        offline_only = bool(arguments.get("offline_only", False))
        require_online = bool(arguments.get("require_online_auth", False))
        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=not offline_only,
        )
        envelope_stub = {
            "principalKey": storage.principal_key,
            "canonicalOrigin": account.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "versionId": version_id,
            "readerFormat": "parquet_v4",
            "dataset": dataset,
            "supportedFilters": sorted(SUPPORTED_OPERATORS),
            "supportedRelations": ["typed_relations"],
            "effectiveLimits": {
                "memory_limit": "512.0 MiB",
                "max_temp_directory_size": "512.0 MiB",
                "threads": "2",
                "enable_external_access": "false",
                "lock_configuration": "true",
            },
            "authorizationState": "unverified_offline" if offline_only else "verified_online",
            "stale": "unknown",
            "staleReason": "unverified_offline",
            "rows": [],
            "count": 500,
            "truncated": True,
            "truncatedReason": "row_exceeds_max_response_bytes",
        }
        envelope_overhead = len(
            json.dumps(envelope_stub, indent=2, default=str, ensure_ascii=True).encode("ascii")
        )
        result = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            dataset=dataset,
            filters=arguments.get("filters"),
            columns=arguments.get("columns"),
            limit=int(arguments.get("limit", DEFAULT_QUERY_LIMIT)),
            max_response_bytes=max_response_bytes,
            envelope_overhead_bytes=envelope_overhead,
            offline_only=offline_only,
            require_online_auth=require_online,
        )
        payload = {
            "principalKey": storage.principal_key,
            "canonicalOrigin": account.canonical_origin,
            "projectId": project_id,
            "modelId": model_id,
            "versionId": version_id,
            **result,
        }
        while (
            payload.get("rows")
            and len(json.dumps(payload, indent=2, default=str, ensure_ascii=True).encode("ascii"))
            > max_response_bytes
        ):
            payload["rows"].pop()
            payload["count"] = len(payload["rows"])
            payload["truncated"] = True
            payload["truncatedReason"] = (
                "row_exceeds_max_response_bytes" if not payload["rows"] else "byte_limit"
            )
        if (
            len(json.dumps(payload, indent=2, default=str, ensure_ascii=True).encode("ascii"))
            > max_response_bytes
        ):
            return _err(
                "response_limit_exceeded",
                "Query response metadata alone exceeds max_response_bytes limit",
            )
        return _ok(payload)
    except (
        KeyError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(getattr(exc, "code", "invalid_arguments"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_diff(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        base_model_id = str(arguments["base_model_id"])
        target_model_id = str(arguments.get("target_model_id") or base_model_id)
        base_version_id = str(arguments["base_version_id"])
        target_version_id = str(arguments["target_version_id"])
        allow_cross = bool(arguments.get("allow_cross_model", False))

        raw_limit = arguments.get("limit")
        if raw_limit is None:
            diff_limit = DEFAULT_DIFF_ELEMENT_LIMIT
        elif (
            isinstance(raw_limit, bool)
            or not isinstance(raw_limit, int)
            or raw_limit < 1
            or raw_limit > MAX_DIFF_ELEMENT_LIMIT
        ):
            return _err(
                "invalid_arguments",
                f"limit must be an integer between 1 and {MAX_DIFF_ELEMENT_LIMIT}",
            )
        else:
            diff_limit = raw_limit

        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=True,
        )
        units = arguments.get("units")
        base_res = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=base_model_id,
            version_id=base_version_id,
            filters=arguments.get("filters"),
            limit=diff_limit,
            max_limit=MAX_DIFF_ELEMENT_LIMIT,
            max_response_bytes=DEFAULT_MAX_PULL_QUERY_BYTES,
            include_diff_bounds=True,
            fallback_units=str(units) if units else None,
        )
        target_res = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=target_model_id,
            version_id=target_version_id,
            filters=arguments.get("filters"),
            limit=diff_limit,
            max_limit=MAX_DIFF_ELEMENT_LIMIT,
            max_response_bytes=DEFAULT_MAX_PULL_QUERY_BYTES,
            include_diff_bounds=True,
            fallback_units=str(units) if units else None,
        )
        diff_res = diff_element_sets(
            base_res["rows"],
            target_res["rows"],
            base_meta={"modelId": base_model_id, "versionId": base_version_id, "units": units},
            target_meta={"modelId": target_model_id, "versionId": target_version_id, "units": units},
            allow_cross_model=allow_cross,
            base_truncated=bool(base_res.get("truncated", False)),
            target_truncated=bool(target_res.get("truncated", False)),
        )
        payload = {
            "principalKey": storage.principal_key,
            "canonicalOrigin": account.canonical_origin,
            "projectId": project_id,
            "baseFormat": base_res["readerFormat"],
            "targetFormat": target_res["readerFormat"],
            **diff_res,
            "detailsTruncated": False,
            "returnedDetailCounts": {
                "added": len(diff_res["added"]),
                "removed": len(diff_res["removed"]),
                "modified": len(diff_res["modified"]),
            },
        }
        # Preserve exact summary counts while bounding returned detail lists within the 256 KiB MCP cap in O(log N)
        def _rendered_bytes(obj: Mapping[str, Any]) -> int:
            return len(json.dumps(obj, indent=2, default=str, ensure_ascii=True).encode("ascii"))

        detail_budget = DEFAULT_MAX_RESPONSE_BYTES - 64
        if _rendered_bytes(payload) > detail_budget:
            orig_mod = payload["modified"]
            orig_add = payload["added"]
            orig_rem = payload["removed"]
            payload["detailsTruncated"] = True
            reasons = list(payload.get("incompletenessReasons") or [])
            if "details_truncated" not in reasons:
                reasons.append("details_truncated")
            payload["incompletenessReasons"] = reasons
            payload["incomplete"] = True
            payload["definitive"] = False

            payload["modified"] = []
            payload["added"] = []
            payload["removed"] = []
            payload["returnedDetailCounts"] = {"added": 0, "removed": 0, "modified": 0}
            if _rendered_bytes(payload) > detail_budget:
                return _err(
                    "response_limit_exceeded",
                    "Diff response metadata alone exceeds max_response_bytes limit",
                )

            lo = 0
            hi = max(len(orig_mod), len(orig_add), len(orig_rem))
            best = 0
            while lo <= hi:
                mid = (lo + hi) // 2
                cand_mod = orig_mod[:mid]
                cand_add = orig_add[:mid]
                cand_rem = orig_rem[:mid]
                payload["modified"] = cand_mod
                payload["added"] = cand_add
                payload["removed"] = cand_rem
                payload["returnedDetailCounts"] = {
                    "added": len(cand_add),
                    "removed": len(cand_rem),
                    "modified": len(cand_mod),
                }
                if _rendered_bytes(payload) <= detail_budget:
                    best = mid
                    lo = mid + 1
                else:
                    hi = mid - 1

            payload["modified"] = orig_mod[:best]
            payload["added"] = orig_add[:best]
            payload["removed"] = orig_rem[:best]
            payload["returnedDetailCounts"] = {
                "added": len(payload["added"]),
                "removed": len(payload["removed"]),
                "modified": len(payload["modified"]),
            }
        return _ok(payload)
    except (
        KeyError,
        ValueError,
        TypeError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(getattr(exc, "code", "invalid_arguments"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_status(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        require_online = bool(arguments.get("require_online_auth", False))
        duckdb_mod = _import_duckdb()
        resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)

        if not resolved["accounts"]:
            if require_online:
                return _err("no_speckle_account", "No active Speckle account found.")
            return _ok(
                {
                    "activePrincipal": None,
                    "authorizationState": "unverified_offline",
                    "identityAuthorizationState": "unverified_offline",
                    "projectAccessState": "unverified_offline",
                    "stale": "unknown",
                    "staleReason": "unverified_offline",
                    "panelLocked": resolved["panelLocked"],
                    "duckdbAvailable": duckdb_mod is not None,
                    "duckdbVersion": getattr(duckdb_mod, "__version__", None),
                    "accountCount": 0,
                    "warnings": resolved["warnings"],
                }
            )

        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=require_online,
        )
        auth_state = "unverified_offline"
        if require_online:
            assert client is not None
            active_user = await client.get_active_user()
            active_uid = str(active_user.get("id") or "").strip()
            if active_uid != account.user_id:
                record_revocation(
                    storage,
                    project_id=None,
                    reason="principal_identity_mismatch",
                    status_code=401,
                )
                return _err(
                    "unauthorized",
                    "Active token identity does not match the bound Speckle principal",
                )
            auth_state = "verified_online"

        principal_revoked = get_revocation(storage) is not None
        cached_count = 0
        if not principal_revoked and storage.cache_dir.is_dir():
            for manifest_path in storage.cache_dir.glob("*/manifest.json"):
                try:
                    canon_manifest = assert_contained_regular_file(
                        manifest_path, storage.speckle_root
                    )
                    m = read_json_file(canon_manifest, storage.speckle_root)
                except (SpecklePathError, OSError, ValueError):
                    continue
                pid = str(m.get("projectId") or "")
                if pid and get_revocation(storage, project_id=pid) is None:
                    cached_count += 1

        staging_file = storage.staging_dir / "registry.json"
        staging_count = 0
        if not principal_revoked and staging_file.is_file():
            try:
                canon_staging = assert_contained_regular_file(staging_file, storage.speckle_root)
                reg = read_json_file(canon_staging, storage.speckle_root)
            except (SpecklePathError, OSError, ValueError):
                reg = {}
            for entry in reg.get("models") or []:
                if isinstance(entry, Mapping):
                    pid = str(entry.get("projectId") or "")
                    if pid and get_revocation(storage, project_id=pid) is None:
                        staging_count += 1

        return _ok(
            {
                "activePrincipal": account.to_public_dict(),
                "authorizationState": auth_state,
                "identityAuthorizationState": auth_state,
                "projectAccessState": "unverified_offline",
                "stale": "unknown",
                "staleReason": (
                    "project_access_unverified_offline" if require_online else "unverified_offline"
                ),
                "revoked": principal_revoked,
                "panelLocked": resolved["panelLocked"],
                "duckdbAvailable": duckdb_mod is not None,
                "duckdbVersion": getattr(duckdb_mod, "__version__", None),
                "cachedBundleCount": cached_count,
                "registeredStagingModelCount": staging_count,
                "speckleDataRoot": str(get_speckle_data_root(data_root)),
                "warnings": resolved["warnings"],
            }
        )
    except (
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(getattr(exc, "code", "speckle_error"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_lineage(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        model_id = str(arguments["model_id"])
        operation_id = str(arguments["operation_id"])
        online = bool(arguments.get("online", True))
        require_online = bool(arguments.get("require_online_auth", False))

        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=online,
        )
        result = await inspect_lineage(
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            operation_id=operation_id,
            client=client if online else None,
            require_online_auth=require_online,
        )
        result["canonicalOrigin"] = account.canonical_origin
        return _ok(result)
    except (
        KeyError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(getattr(exc, "code", "invalid_arguments"), str(exc))
    finally:
        if client is not None:
            await client.aclose()


def _resolve_call_rhino(
    ctx: Any,
    call_rhino_fn: CallRhinoFn | None,
) -> CallRhinoFn | None:
    fn = call_rhino_fn or getattr(ctx, "call_rhino", None)
    if fn is None:
        return None
    port = getattr(ctx, "port", None)
    if port is None:
        return fn

    async def _with_port(
        endpoint: str,
        method: str = "GET",
        data: dict[str, Any] | None = None,
        timeout: Any = None,
    ):
        if timeout is not None:
            return await fn(endpoint, method=method, data=data, port=port, timeout=timeout)
        return await fn(endpoint, method=method, data=data, port=port)

    return _with_port


def _resolve_effective_custody_args(arguments: Mapping[str, Any]) -> tuple[str | None, int | None]:
    panel_gen, panel_sn = get_panel_custody_defaults()
    req_gen_raw = arguments.get("expected_host_generation_id")
    req_gen = str(req_gen_raw).strip() if req_gen_raw is not None else None
    if req_gen == "":
        req_gen = None
    doc_sn_raw = arguments.get("document_serial_number")
    req_sn = int(doc_sn_raw) if doc_sn_raw is not None else None

    if panel_gen is not None and req_gen is not None and req_gen != panel_gen:
        raise SpeckleClientError(
            "host_generation_mismatch",
            f"Panel is locked to hostGenerationId {panel_gen!r}, cannot target {req_gen!r}",
        )
    if panel_sn is not None and req_sn is not None and req_sn != panel_sn:
        raise SpeckleClientError(
            "panel_document_locked",
            f"Panel is locked to documentSerialNumber {panel_sn}, cannot target {req_sn}",
        )
    return (req_gen or panel_gen, req_sn or panel_sn)


async def handle_speckle_session_inspect(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    call_rhino_fn: CallRhinoFn | None = None,
) -> dict[str, Any]:
    client: SpeckleClient | None = None
    try:
        check_staleness = bool(arguments.get("check_staleness", False))
        offline_only = bool(arguments.get("offline_only", False))
        require_online = bool(arguments.get("require_online_auth", False))
        if offline_only and require_online:
            raise SpeckleClientError(
                "unauthorized",
                "require_online_auth=true requires live online authorization",
                status_code=401,
            )
        if offline_only and check_staleness:
            raise ValueError("check_staleness=true cannot be combined with offline_only=true")
        allow_online = check_staleness or require_online
        expected_gen, expected_sn = _resolve_effective_custody_args(arguments)

        # Pin Rhino custody FIRST before any network account probing or upstream staleness checks
        bridge = RhinoCustodyBridge(_resolve_call_rhino(ctx, call_rhino_fn))
        await bridge.pin_document(
            expected_host_generation_id=expected_gen,
            expected_document_serial_number=expected_sn,
        )

        # Bind storage=None / persist_revocations=False so readonly inspect verifies expected_user_id
        # cleanly without writing or clearing revocation tombstones on disk.
        try:
            account, storage, client = await _bind_account_and_storage(
                arguments,
                env=env,
                userdata_dir=userdata_dir,
                data_root=data_root,
                client_factory=client_factory,
                allow_online_user_lookup=allow_online,
                bind_client_storage=False,
            )
        except AccountResolutionError as bind_exc:
            if bind_exc.code != "no_principal_binding" or offline_only or allow_online:
                raise
            # Env-token accounts carry no cached userId on disk; resolve identity once online
            # without triggering staleness queries or revocation writes.
            account, storage, client = await _bind_account_and_storage(
                arguments,
                env=env,
                userdata_dir=userdata_dir,
                data_root=data_root,
                client_factory=client_factory,
                allow_online_user_lookup=True,
                bind_client_storage=False,
            )
        auth_verified = False
        auth_precheck_error: str | None = None
        if allow_online:
            assert client is not None
            try:
                await client.get_active_user()
                auth_verified = True
            except SpeckleClientError as auth_exc:
                if require_online or auth_exc.reason in {
                    "principal_identity_mismatch",
                    "missing_active_user_id",
                }:
                    raise
                auth_precheck_error = auth_exc.code

        result = await inspect_rhino_session(
            storage=storage,
            client=client if (check_staleness and auth_precheck_error is None) else None,
            bridge=bridge,
            expected_host_generation_id=expected_gen,
            expected_document_serial_number=expected_sn,
            expected_gh_document_id=arguments.get("expected_gh_document_id"),
            include_gh=bool(arguments.get("include_gh", True)),
            check_staleness=check_staleness,
            auth_verified_online=auth_verified,
            auth_precheck_error=auth_precheck_error,
        )
        result["canonicalOrigin"] = account.canonical_origin
        return _ok(result)
    except (
        KeyError,
        ValueError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(
            getattr(exc, "code", "invalid_arguments"),
            str(exc),
            **_public_client_error_extra(exc),
        )
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_pull_context(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    call_rhino_fn: CallRhinoFn | None = None,
) -> dict[str, Any]:
    client: SpeckleClient | None = None
    try:
        eff_env = env if env is not None else os.environ
        active_profile = resolve_profile(eff_env)
        if active_profile is Profile.READONLY:
            return _err(
                "tool_profile_blocked",
                "speckle_pull_context is denied under ROOK_MCP_TOOL_PROFILE=readonly",
            )

        mode = str(arguments.get("mode", "rhino_ref")).strip()
        detail = str(arguments.get("detail", "lightweight")).strip()
        if mode != "rhino_ref" or detail not in {"lightweight", "full"}:
            return _err(
                "unsupported_mode",
                "Supported modes: mode='rhino_ref' with detail='lightweight' or detail='full'; "
                "gh_node mode requires Phase 2B-2.",
            )

        project_id = str(arguments["project_id"])
        model_id = str(arguments["model_id"])
        version_id = str(arguments["version_id"])
        slice_id = str(arguments.get("slice_id") or DEFAULT_SLICE_ID)
        offline_only = bool(arguments.get("offline_only", False))
        require_online = bool(arguments.get("require_online_auth", False))
        expected_gen, expected_sn = _resolve_effective_custody_args(arguments)

        # Pin Rhino document custody IMMEDIATELY at tool entry BEFORE downloading Speckle data!
        bridge = RhinoCustodyBridge(_resolve_call_rhino(ctx, call_rhino_fn))
        await bridge.pin_document(
            expected_host_generation_id=expected_gen,
            expected_document_serial_number=expected_sn,
        )

        _account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=not offline_only,
        )

        if offline_only or client is None:
            if require_online:
                raise SpeckleClientError(
                    "unauthorized",
                    "require_online_auth=true requires live online authorization",
                    status_code=401,
                )
            if get_revocation(storage, project_id=project_id) is not None:
                raise SpeckleClientError(
                    "unauthorized",
                    f"Access to project {project_id!r} was revoked for this principal",
                    status_code=403,
                )
        else:
            await client.get_active_user()

        # Recover any local pending slice journal BEFORE upstream fetch (and AFTER online/offline
        # auth & revocation checks) so unauthorized callers cannot trigger mutating recovery while
        # authorized pulls still finish pending transactions before failing on missing/empty versions.
        pre_recovered_journal: dict[str, Any] = {}
        pre_recovered = await recover_local_slice_journal_if_pending(
            storage=storage,
            bridge=bridge,
            project_id=project_id,
            model_id=model_id,
            slice_id=slice_id,
            out_journal=pre_recovered_journal,
        )

        fetched = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            dataset="objects",
            filters=arguments.get("filters"),
            limit=int(arguments.get("limit", 500)),
            max_response_bytes=DEFAULT_MAX_PULL_QUERY_BYTES,
            offline_only=offline_only,
            require_online_auth=require_online,
            for_pull=True,
            detail=detail,
        )
        trusted_full_geoms: dict[int, TrustedFullGeometry] | None = fetched.pop(
            "_trustedFullGeometries", None
        )
        result = await pull_rhino_ref_context(
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            slice_id=slice_id,
            elements=fetched["rows"],
            truncated=bool(fetched.get("truncated", False)),
            authorization_state=str(fetched.get("authorizationState") or "unverified_offline"),
            bridge=bridge,
            expected_host_generation_id=expected_gen,
            expected_document_serial_number=expected_sn,
            lock_layer=bool(arguments.get("lock_layer", True)),
            use_axis_boxes=bool(arguments.get("use_axis_boxes", False)),
            pre_recovered_report=pre_recovered,
            pre_recovered_journal=pre_recovered_journal or None,
            detail=detail,
            reader_format=str(fetched.get("readerFormat") or ""),
            trusted_full_geometries=trusted_full_geoms,
        )
        return _ok(result)
    except (
        KeyError,
        ValueError,
        InvalidProfileError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(
            getattr(exc, "code", "invalid_arguments"),
            str(exc),
            **_public_client_error_extra(exc),
        )
    finally:
        if client is not None:
            await client.aclose()


async def handle_speckle_publish(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    call_rhino_fn: CallRhinoFn | None = None,
    gh2_storage_root: Path | None = None,
) -> dict[str, Any]:
    client: SpeckleClient | None = None
    try:
        eff_env = env if env is not None else os.environ
        active_profile = resolve_profile(eff_env)
        if active_profile is Profile.READONLY:
            return _err(
                "tool_profile_blocked",
                "speckle_publish is denied under ROOK_MCP_TOOL_PROFILE=readonly",
            )

        source = str(arguments.get("source") or "rhino").strip().lower()
        if source == "gh" or source != "rhino" or (
            "mode" in arguments and arguments.get("mode") not in (None, "rhino")
        ):
            return _err(
                "unsupported_mode",
                "Phase 2B-2a supports source='rhino' only; Grasshopper publish requires Phase 2B-2b.",
            )

        offline_replay = bool(arguments.get("_offline_replay_mode", False))
        eff_args = dict(arguments)
        custody_view = dict(eff_args)
        if not custody_view.get("expected_host_generation_id") and eff_args.get("_original_expected_host_generation_id"):
            custody_view["expected_host_generation_id"] = eff_args["_original_expected_host_generation_id"]
        if custody_view.get("document_serial_number") is None and eff_args.get("_original_document_serial_number") is not None:
            custody_view["document_serial_number"] = eff_args["_original_document_serial_number"]
        eff_gen, eff_sn = _resolve_effective_custody_args(custody_view)
        if eff_gen and not eff_args.get("expected_host_generation_id"):
            eff_args["expected_host_generation_id"] = eff_gen
        if eff_sn is not None and eff_args.get("document_serial_number") is None:
            eff_args["document_serial_number"] = eff_sn

        bridge = None if offline_replay else RhinoCustodyBridge(_resolve_call_rhino(ctx, call_rhino_fn))

        deadline = time.monotonic() + MAX_PUBLISH_DEADLINE_SECONDS
        rem_bind = deadline - time.monotonic()
        if rem_bind <= 0:
            raise SpeckleClientError("operation_timeout", "Publish deadline exceeded before account binding", retryable=True)

        _account, storage, client = await asyncio.wait_for(
            _bind_account_and_storage(
                eff_args,
                env=env,
                userdata_dir=userdata_dir,
                data_root=data_root,
                client_factory=client_factory,
                allow_online_user_lookup=True,
                bind_client_storage=True,
            ),
            timeout=rem_bind,
        )
        assert client is not None
        return await publish_from_rhino(
            storage=storage,
            client=client,
            bridge=bridge,
            arguments=eff_args,
            env=eff_env,
            gh2_storage_root=gh2_storage_root,
            offline_replay_mode=offline_replay,
            deadline=deadline,
        )
    except asyncio.TimeoutError:
        return _err(
            "operation_timeout",
            "Publish operation exceeded 50s wall-clock deadline during account/principal binding.",
            retryable=True,
        )
    except (
        KeyError,
        ValueError,
        InvalidProfileError,
        AccountResolutionError,
        SpeckleClientError,
        SpecklePathError,
        OriginError,
    ) as exc:
        return _err(
            getattr(exc, "code", "invalid_arguments"),
            str(exc),
            **_public_client_error_extra(exc),
        )
    finally:
        if client is not None:
            await client.aclose()


PHASE1_HANDLERS = {
    "speckle_accounts": handle_speckle_accounts,
    "speckle_projects": handle_speckle_projects,
    "speckle_models": handle_speckle_models,
    "speckle_versions": handle_speckle_versions,
    "speckle_query": handle_speckle_query,
    "speckle_diff": handle_speckle_diff,
    "speckle_status": handle_speckle_status,
    "speckle_lineage": handle_speckle_lineage,
}

PHASE2A_HANDLERS = {
    **PHASE1_HANDLERS,
    "speckle_session_inspect": handle_speckle_session_inspect,
    "speckle_pull_context": handle_speckle_pull_context,
}

PHASE2B2A_HANDLERS = {
    **PHASE2A_HANDLERS,
    "speckle_publish": handle_speckle_publish,
}
