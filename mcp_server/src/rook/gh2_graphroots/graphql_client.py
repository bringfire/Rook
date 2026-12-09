"""Strict GraphQL importSnapshot client targeting GraphRootsApi."""

from __future__ import annotations

import ipaddress
import os
from typing import Any
from urllib.parse import urlparse

import httpx

from .validator import GraphQlSnapshotEncoder

DEFAULT_GRAPHQL_URL = "http://127.0.0.1:5088/graphql"
_LOOPBACK_HOSTS = frozenset({"localhost", "127.0.0.1", "::1"})

IMPORT_SNAPSHOT_MUTATION = """\
mutation ImportSnapshot($input: ImportSnapshotInput!) {
  importSnapshot(input: $input) {
    document { documentId versionId origin committed }
    nestedDocumentCount
    nodeCount
    portCount
    edgeCount
  }
}"""


class GraphQlClientError(RuntimeError):
    """Structured GraphQL transport or server failure."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


def _is_loopback_host(host: str) -> bool:
    norm = (host or "").strip().lower()
    if not norm:
        return False
    if norm in _LOOPBACK_HOSTS:
        return True
    try:
        return ipaddress.ip_address(norm).is_loopback
    except ValueError:
        return False


def validate_graphql_url(raw_url: str | None) -> str:
    """Enforce loopback HTTP default; remote URLs require ROOK_GRAPHROOTS_ALLOW_REMOTE=1 and HTTPS."""
    url = (raw_url or os.environ.get("ROOK_GRAPHROOTS_URL") or DEFAULT_GRAPHQL_URL).strip()
    parsed = urlparse(url)
    scheme = (parsed.scheme or "").lower()
    host = (parsed.hostname or "").lower()
    if not host or scheme not in {"http", "https"}:
        raise GraphQlClientError("invalid_graphql_url", f"Invalid GraphQL URL '{url}'.")

    is_loopback = _is_loopback_host(host)

    if not is_loopback:
        allow_remote = os.environ.get("ROOK_GRAPHROOTS_ALLOW_REMOTE", "").strip() == "1"
        if not allow_remote:
            raise GraphQlClientError(
                "remote_graphql_blocked",
                f"Remote GraphQL URL '{url}' requires ROOK_GRAPHROOTS_ALLOW_REMOTE=1 and HTTPS.",
            )
        if scheme != "https":
            raise GraphQlClientError(
                "remote_graphql_insecure",
                f"Remote GraphQL URL '{url}' must use HTTPS.",
            )
    return url


async def import_snapshot_graphql(
    snapshot: dict[str, Any],
    *,
    graphql_url: str | None = None,
    timeout: float = 30.0,
) -> dict[str, Any]:
    """Push a portable ImportSnapshot to GraphRootsApi via GraphQL without redirects or native headers."""
    endpoint = validate_graphql_url(graphql_url)
    gql_input = GraphQlSnapshotEncoder.encode(snapshot)
    body = {
        "query": IMPORT_SNAPSHOT_MUTATION,
        "operationName": "ImportSnapshot",
        "variables": {"input": gql_input},
    }

    is_loopback = _is_loopback_host(urlparse(endpoint).hostname or "")
    async with httpx.AsyncClient(
        follow_redirects=False,
        timeout=timeout,
        trust_env=not is_loopback,
    ) as client:
        try:
            response = await client.post(
                endpoint,
                json=body,
                headers={"Content-Type": "application/json"},
            )
        except httpx.TimeoutException as exc:
            raise GraphQlClientError("graphql_timeout", f"GraphApi request to {endpoint} timed out.") from exc
        except httpx.HTTPError as exc:
            raise GraphQlClientError("graphql_unreachable", f"GraphApi is not reachable at {endpoint}: {exc}") from exc

    if 300 <= response.status_code < 400:
        raise GraphQlClientError(
            "graphql_redirect_rejected",
            f"GraphApi at {endpoint} returned unexpected redirect {response.status_code}.",
        )
    if response.status_code < 200 or response.status_code >= 300:
        raise GraphQlClientError(
            "graphql_http_error",
            f"GraphApi returned HTTP {response.status_code} from {endpoint}: {response.text}",
        )

    try:
        payload = response.json()
    except ValueError as exc:
        raise GraphQlClientError("graphql_invalid_json", f"GraphApi returned invalid JSON from {endpoint}.") from exc

    errors = payload.get("errors")
    if isinstance(errors, list) and len(errors) > 0:
        first = errors[0] if isinstance(errors[0], dict) else {}
        msg = first.get("message") or str(errors[0])
        ext = first.get("extensions") if isinstance(first.get("extensions"), dict) else {}
        code = ext.get("code") or "graphql_error"
        raise GraphQlClientError(str(code), f"{code}: {msg}" if ext.get("code") else str(msg))

    data = payload.get("data")
    if not isinstance(data, dict) or not isinstance(data.get("importSnapshot"), dict):
        raise GraphQlClientError("graphql_missing_data", "GraphApi response did not contain data.importSnapshot.")

    return dict(data["importSnapshot"])
