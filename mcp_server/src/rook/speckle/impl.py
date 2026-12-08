"""Phase 1 MCP tool handler implementations returning canonical {success, data} envelopes."""

from __future__ import annotations

from pathlib import Path
from typing import Any, Callable, Mapping

from .accounts import AccountResolutionError, SpeckleAccount, resolve_accounts, select_account
from .client import SpeckleClient, SpeckleClientError
from .diff import diff_element_sets
from .lineage import inspect_lineage
from .paths import SpecklePathError, get_speckle_data_root, read_json_file
from .principals import OriginError, PrincipalStorage, compute_principal_key, get_revocation
from .query import (
    DEFAULT_QUERY_LIMIT,
    _import_duckdb,
    query_legacy_objects,
    query_parquet_bundle,
)
from .reader import classify_version_format, ensure_bundle_cached, load_cached_bundle_manifest

ClientFactory = Callable[[SpeckleAccount, PrincipalStorage | None], SpeckleClient]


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


async def _bind_account_and_storage(
    arguments: Mapping[str, Any],
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
    data_root: Path | None = None,
    client_factory: ClientFactory | None = None,
    allow_online_user_lookup: bool = True,
) -> tuple[SpeckleAccount, PrincipalStorage, SpeckleClient | None]:
    resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)
    account = select_account(
        resolved["accounts"],
        server=arguments.get("server"),
        account_id=arguments.get("account_id"),
        user_email=arguments.get("user_email"),
        env=env,
    )
    factory = client_factory or _default_client_factory

    if not account.user_id:
        if not allow_online_user_lookup:
            raise AccountResolutionError(
                "no_principal_binding",
                "Env-token account has no resolved userId while offline; online lookup required.",
            )
        probe_client = factory(account, None)
        try:
            user = await probe_client.get_active_user()
        finally:
            await probe_client.aclose()
        uid = str(user["id"]).strip()
        account = SpeckleAccount(
            canonical_origin=account.canonical_origin,
            user_id=uid,
            email=str(user.get("email") or account.email),
            name=str(user.get("name") or account.name),
            is_default=account.is_default,
            source=account.source,
            token=account.token,
            principal_key=compute_principal_key(account.canonical_origin, uid),
        )

    storage = PrincipalStorage.for_principal(
        canonical_origin=account.canonical_origin,
        user_id=account.user_id,
        data_root=data_root,
    )
    client = factory(account, storage) if allow_online_user_lookup else None
    return account, storage, client


async def handle_speckle_accounts(
    arguments: dict[str, Any],
    ctx: Any = None,
    *,
    env: Mapping[str, str] | None = None,
    userdata_dir: Path | None = None,
) -> dict[str, Any]:
    del ctx
    try:
        resolved = resolve_accounts(env=env, userdata_dir=userdata_dir)
        data: dict[str, Any] = {
            "accounts": [a.to_public_dict() for a in resolved["accounts"]],
            "panelLocked": resolved["panelLocked"],
            "envOverrideIgnored": resolved["envOverrideIgnored"],
            "supportedSchemas": resolved["supportedSchemas"],
        }
        if arguments.get("include_warnings", True):
            data["warnings"] = resolved["warnings"]
        return _ok(data)
    except (OriginError, AccountResolutionError) as exc:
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
        if get_revocation(storage) is not None:
            return _err("unauthorized", "Principal token was revoked; re-authenticate to continue.")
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
        if get_revocation(storage, project_id=project_id) is not None:
            return _err("unauthorized", f"Access to project {project_id!r} was revoked.")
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
        if get_revocation(storage, project_id=project_id) is not None:
            return _err("unauthorized", f"Access to project {project_id!r} was revoked.")
        versions = await client.list_versions(
            project_id=project_id,
            model_id=model_id,
            limit=int(arguments.get("limit", 25)),
        )
        annotated = [{**v, "readerFormat": classify_version_format(v)} for v in versions]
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
    offline_only: bool = False,
    require_online_auth: bool = False,
) -> dict[str, Any]:
    if get_revocation(storage, project_id=project_id) is not None:
        raise SpeckleClientError(
            "unauthorized",
            f"Access to project {project_id!r} was revoked for this principal",
            status_code=403,
        )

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
        result = query_parquet_bundle(
            cached,
            cache_root=storage.cache_dir,
            dataset=dataset,
            filters=filters,
            columns=columns,
            limit=limit,
        )
        result["authorizationState"] = "unverified_offline"
        return result

    version_meta = await client.get_version(project_id=project_id, version_id=version_id)
    fmt = classify_version_format(version_meta)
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
        )
        result = query_parquet_bundle(
            manifest,
            cache_root=storage.cache_dir,
            dataset=dataset,
            filters=filters,
            columns=columns,
            limit=limit,
        )
        result["authorizationState"] = "verified_online"
        return result

    if fmt == "graphql_legacy":
        root_id = str(version_meta["referencedObject"])
        root_obj = await client.get_legacy_object(project_id=project_id, object_id=root_id)
        result = query_legacy_objects(
            root_obj,
            filters=filters,
            columns=columns,
            limit=limit,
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
) -> dict[str, Any]:
    del ctx
    client: SpeckleClient | None = None
    try:
        project_id = str(arguments["project_id"])
        model_id = str(arguments["model_id"])
        version_id = str(arguments["version_id"])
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
        result = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=model_id,
            version_id=version_id,
            dataset=str(arguments.get("dataset", "objects")),
            filters=arguments.get("filters"),
            columns=arguments.get("columns"),
            limit=int(arguments.get("limit", DEFAULT_QUERY_LIMIT)),
            offline_only=offline_only,
            require_online_auth=require_online,
        )
        return _ok(
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": account.canonical_origin,
                "projectId": project_id,
                "modelId": model_id,
                "versionId": version_id,
                **result,
            }
        )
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

        account, storage, client = await _bind_account_and_storage(
            arguments,
            env=env,
            userdata_dir=userdata_dir,
            data_root=data_root,
            client_factory=client_factory,
            allow_online_user_lookup=True,
        )
        base_res = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=base_model_id,
            version_id=base_version_id,
            filters=arguments.get("filters"),
            limit=500,
        )
        target_res = await _fetch_version_elements_for_query(
            client=client,
            storage=storage,
            project_id=project_id,
            model_id=target_model_id,
            version_id=target_version_id,
            filters=arguments.get("filters"),
            limit=500,
        )
        units = arguments.get("units")
        diff_res = diff_element_sets(
            base_res["rows"],
            target_res["rows"],
            base_meta={"modelId": base_model_id, "versionId": base_version_id, "units": units},
            target_meta={"modelId": target_model_id, "versionId": target_version_id, "units": units},
            allow_cross_model=allow_cross,
        )
        return _ok(
            {
                "principalKey": storage.principal_key,
                "canonicalOrigin": account.canonical_origin,
                "projectId": project_id,
                "baseFormat": base_res["readerFormat"],
                "targetFormat": target_res["readerFormat"],
                **diff_res,
            }
        )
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
            await client.get_active_user()
            auth_state = "verified_online"

        revoked = get_revocation(storage)
        cached_manifests = (
            list(storage.cache_dir.glob("*/manifest.json"))
            if storage.cache_dir.is_dir()
            else []
        )
        staging_file = storage.staging_dir / "registry.json"
        staging_count = 0
        if staging_file.is_file() and revoked is None:
            reg = read_json_file(staging_file, storage.speckle_root)
            staging_count = len(reg.get("models") or [])

        return _ok(
            {
                "activePrincipal": account.to_public_dict(),
                "authorizationState": auth_state,
                "revoked": revoked is not None,
                "panelLocked": resolved["panelLocked"],
                "duckdbAvailable": duckdb_mod is not None,
                "duckdbVersion": getattr(duckdb_mod, "__version__", None),
                "cachedBundleCount": 0 if revoked is not None else len(cached_manifests),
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
