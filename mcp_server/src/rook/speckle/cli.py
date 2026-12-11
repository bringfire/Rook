"""CLI entrypoint for `rook-mcp speckle` (`staging` and `reconcile`)."""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
from collections.abc import Sequence
from pathlib import Path
from typing import Any, Mapping

from .accounts import AccountResolutionError, resolve_accounts, select_account
from .client import SpeckleClientError
from .impl import _bind_account_and_storage, _default_client_factory
from .paths import SpecklePathError, get_speckle_data_root
from .principals import OriginError, PrincipalStorage, normalize_origin
from .staging import (
    authorize_staging_project,
    create_staging_model,
    list_staging_registry,
    register_staging_model,
    unregister_staging_model,
)


def _bind_readonly_storage_for_cli(
    *,
    server: str | None,
    account_id: str | None,
    user_email: str | None,
    env: Mapping[str, str] | None,
    data_root: Path | None,
) -> PrincipalStorage:
    resolved = resolve_accounts(env=env)
    accounts = list(resolved["accounts"])
    norm_server = normalize_origin(server, env=env) if server else None
    has_unresolved_env = any(
        a.source == "env"
        and not a.user_id
        and (norm_server is None or a.canonical_origin == norm_server)
        for a in accounts
    )
    if (account_id or user_email) and has_unresolved_env:
        raise AccountResolutionError(
            "no_principal_binding",
            "Unresolved env-token account requires online activeUser lookup before selector matching.",
        )
    try:
        account = select_account(
            accounts,
            server=server,
            account_id=account_id,
            user_email=user_email,
            env=env,
        )
    except AccountResolutionError as exc:
        if exc.code == "account_not_found" and has_unresolved_env:
            raise AccountResolutionError(
                "no_principal_binding",
                "Unresolved env-token account requires online activeUser lookup before selector matching.",
            ) from exc
        raise
    if not account.user_id:
        raise AccountResolutionError(
            "no_principal_binding",
            "Active env-token account has no resolved userId while offline; provide desktop account or run online.",
        )
    return PrincipalStorage(
        speckle_root=get_speckle_data_root(data_root),
        principal_key=PrincipalStorage.for_principal(
            canonical_origin=account.canonical_origin,
            user_id=account.user_id,
            data_root=data_root,
        ).principal_key,
        canonical_origin=account.canonical_origin,
        user_id=account.user_id,
    )


async def run_cli_async(
    argv: Sequence[str] | None = None,
    *,
    env: Mapping[str, str] | None = None,
    data_root: Path | None = None,
    client_factory: Any = None,
) -> tuple[int, dict[str, Any]]:
    parser = argparse.ArgumentParser(prog="rook-mcp speckle")
    sub = parser.add_subparsers(dest="group", required=True)

    staging_parser = sub.add_parser("staging", help="Manage Rook Speckle staging models")
    staging_sub = staging_parser.add_subparsers(dest="staging_cmd", required=True)

    def _add_account_flags(p: argparse.ArgumentParser, *, server_required: bool = False) -> None:
        p.add_argument("--server", required=server_required, default=None)
        p.add_argument("--account-id", default=None)
        p.add_argument("--user-email", default=None)
        p.add_argument("--json", action="store_true", dest="as_json")

    p_list = staging_sub.add_parser("list")
    _add_account_flags(p_list)
    p_list.add_argument("--project", default=None)

    p_reg = staging_sub.add_parser("register")
    _add_account_flags(p_reg, server_required=True)
    p_reg.add_argument("--project", required=True)
    p_reg.add_argument("--model", required=True)

    p_unreg = staging_sub.add_parser("unregister")
    _add_account_flags(p_unreg, server_required=True)
    p_unreg.add_argument("--project", required=True)
    p_unreg.add_argument("--model", required=True)

    p_auth = staging_sub.add_parser("authorize-project")
    _add_account_flags(p_auth, server_required=True)
    p_auth.add_argument("--project", required=True)
    p_auth.add_argument("--prefix", default="rook/")

    p_create = staging_sub.add_parser("create")
    _add_account_flags(p_create, server_required=True)
    p_create.add_argument("--project", required=True)
    p_create.add_argument("--name", required=True)
    p_create.add_argument("--operation-id", required=True)
    p_create.add_argument("--description", default="")

    p_rec = sub.add_parser("reconcile", help="Reconcile a pending or interrupted speckle_publish operation")
    _add_account_flags(p_rec, server_required=True)
    p_rec.add_argument("--project", required=True)
    p_rec.add_argument("--model", required=True)
    p_rec.add_argument("--operation-id", required=True)
    p_rec.add_argument(
        "--backlink-gh2",
        dest="backlink_gh2",
        action=argparse.BooleanOptionalAction,
        default=True,
    )

    args = parser.parse_args(list(argv) if argv is not None else None)
    eff_env = os.environ if env is None else env
    factory = client_factory or _default_client_factory

    try:
        server_arg = normalize_origin(args.server, env=eff_env) if getattr(args, "server", None) else None
        bind_args = {
            "server": server_arg,
            "account_id": getattr(args, "account_id", None),
            "user_email": getattr(args, "user_email", None),
        }
        if args.group == "staging":
            if args.staging_cmd == "list":
                try:
                    storage = _bind_readonly_storage_for_cli(
                        server=server_arg,
                        account_id=args.account_id,
                        user_email=args.user_email,
                        env=eff_env,
                        data_root=data_root,
                    )
                except AccountResolutionError as exc:
                    if exc.code == "no_principal_binding":
                        _, storage, client = await _bind_account_and_storage(
                            bind_args,
                            env=eff_env,
                            data_root=data_root,
                            client_factory=factory,
                            allow_online_user_lookup=True,
                            bind_client_storage=False,
                        )
                        if client is not None:
                            await client.aclose()
                    else:
                        raise
                payload = list_staging_registry(storage, project_id=args.project)
                return 0, {"success": True, "data": payload}

            if args.staging_cmd == "unregister":
                try:
                    storage = _bind_readonly_storage_for_cli(
                        server=server_arg,
                        account_id=args.account_id,
                        user_email=args.user_email,
                        env=eff_env,
                        data_root=data_root,
                    )
                except AccountResolutionError as exc:
                    if exc.code == "no_principal_binding":
                        _, storage, client = await _bind_account_and_storage(
                            bind_args,
                            env=eff_env,
                            data_root=data_root,
                            client_factory=factory,
                            allow_online_user_lookup=True,
                            bind_client_storage=False,
                        )
                        if client is not None:
                            await client.aclose()
                    else:
                        raise
                res = unregister_staging_model(storage, project_id=args.project, model_id=args.model)
                return 0, {"success": True, "data": res}

            _, storage, client = await _bind_account_and_storage(
                bind_args,
                env=eff_env,
                data_root=data_root,
                client_factory=factory,
                allow_online_user_lookup=True,
                bind_client_storage=True,
            )
            assert client is not None
            try:
                await client.get_active_user()
                if args.staging_cmd == "register":
                    res = await register_staging_model(
                        storage, client, project_id=args.project, model_id=args.model
                    )
                elif args.staging_cmd == "authorize-project":
                    res = await authorize_staging_project(
                        storage, client, project_id=args.project, prefix=args.prefix
                    )
                elif args.staging_cmd == "create":
                    res = await create_staging_model(
                        storage,
                        client,
                        project_id=args.project,
                        name=args.name,
                        operation_id=args.operation_id,
                        description=args.description,
                    )
                else:  # pragma: no cover
                    raise ValueError(f"Unsupported staging command: {args.staging_cmd}")
                return 0, {"success": True, "data": res}
            finally:
                await client.aclose()

        if args.group == "reconcile":
            from .publish import reconcile_cli_operation

            _, storage, client = await _bind_account_and_storage(
                bind_args,
                env=eff_env,
                data_root=data_root,
                client_factory=factory,
                allow_online_user_lookup=True,
                bind_client_storage=True,
            )
            assert client is not None
            try:
                res = await reconcile_cli_operation(
                    storage=storage,
                    client=client,
                    project_id=args.project,
                    model_id=args.model,
                    operation_id=args.operation_id,
                    backlink_gh2=bool(args.backlink_gh2),
                )
                return (0 if res.get("success", True) else 1), res
            finally:
                await client.aclose()

        return 2, {"success": False, "data": {"errorCode": "invalid_input", "error": "Unknown command"}}
    except (AccountResolutionError, OriginError, SpeckleClientError, SpecklePathError, ValueError) as exc:
        code = getattr(exc, "code", "speckle_cli_error")
        return 1, {"success": False, "data": {"errorCode": code, "error": str(exc)}}


def main(argv: Sequence[str] | None = None) -> int:
    exit_code, payload = asyncio.run(run_cli_async(argv))
    print(json.dumps(payload, indent=2, ensure_ascii=False))
    return exit_code
