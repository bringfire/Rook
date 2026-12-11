"""Origin-bound Speckle API client and unauthenticated presigned artifact client."""

from __future__ import annotations

import hashlib
import logging
import os
import re
import stat
import time
from pathlib import Path
from typing import Any, Mapping, Sequence
from urllib.parse import urlsplit

import httpx

from .paths import (
    assert_contained_regular_file,
    assert_not_existing_reparse_leaf,
    ensure_contained_dir,
    make_exclusive_temp_file,
)
from .principals import (
    PrincipalStorage,
    clear_revocation,
    normalize_origin,
    record_revocation,
)

DEFAULT_MAX_ARTIFACT_BYTES = 256 * 1024 * 1024  # 256 MiB per downloaded artifact shard

_TOKEN_AUTH_GQL_CODES = frozenset({"UNAUTHENTICATED", "UNAUTHORIZED_ACCESS_ERROR"})
_RESOURCE_AUTH_GQL_CODES = frozenset({"FORBIDDEN", "UNAUTHORIZED", "STREAM_INVALID_ACCESS_ERROR"})
_SAFE_GQL_CODE_RE = re.compile(r"^[A-Z0-9_]{1,64}$")

_URL_QUERY_RE = re.compile(r"(https?://[^\s?\"'<>]+)\?[^\s\"'<>]+")
_REL_QUERY_RE = re.compile(r"(?P<prefix>(?:^|[\s:'\"=]))(?P<path>/[^\s?\"'<>()\[\]]*)\?[^\s\"'<>()\[\]]+")
_BEARER_RE = re.compile(r"(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]+")
_PREFORMATTED_HEADER_TUPLE_RE = re.compile(
    r"""(\(\s*b?(['"])(?:authorization|proxy-authorization|cookie|set-cookie)\2\s*,\s*)(b?(['"]))(?:\\.|(?!\4).)*\4""",
    re.IGNORECASE,
)
_HEADER_LINE_RE = re.compile(
    r"(?im)^(\s*(?:authorization|proxy-authorization|cookie|set-cookie)\s*:\s*).+$"
)
_SENSITIVE_HEADER_NAMES = frozenset({"authorization", "proxy-authorization", "cookie", "set-cookie"})
_LOOPBACK_HOSTS = frozenset({"localhost", "127.0.0.1", "::1"})
_FORBIDDEN_UPLOAD_HEADER_NAMES = frozenset(
    {
        "authorization",
        "cookie",
        "set-cookie",
        "host",
        "content-length",
        "transfer-encoding",
        "connection",
        "upgrade",
        "te",
    }
)


def validate_presigned_url(
    presigned_url: str,
    *,
    env: Mapping[str, str] | None = None,
) -> str:
    """Validate a presigned object-store URL against SSRF, credential, and TLS rules."""
    if not isinstance(presigned_url, str) or not presigned_url.strip():
        raise SpeckleClientError("invalid_origin", "Presigned URL must be a non-empty string")
    raw = presigned_url.strip()
    if any(ord(ch) < 32 for ch in raw):
        raise SpeckleClientError("invalid_origin", "Presigned URL contains control characters")
    parts = urlsplit(raw)
    scheme = (parts.scheme or "").lower()
    hostname = (parts.hostname or "").lower()
    if scheme not in {"https", "http"} or not hostname:
        raise SpeckleClientError("invalid_origin", "Invalid presigned URL")
    if parts.username is not None or parts.password is not None:
        raise SpeckleClientError("invalid_origin", "Presigned URL must not contain embedded credentials")
    if parts.fragment:
        raise SpeckleClientError("invalid_origin", "Presigned URL must not contain a fragment")

    env_map = env if env is not None else os.environ
    panel_locked = env_map.get("ROOK_MCP_TARGET_MODE", "").strip().lower() == "panel_locked"
    if scheme == "http":
        allow_insecure = (
            False
            if panel_locked
            else env_map.get("ROOK_SPECKLE_ALLOW_INSECURE_HTTP", "").strip() == "1"
        )
        if not allow_insecure or hostname not in _LOOPBACK_HOSTS:
            raise SpeckleClientError(
                "invalid_origin",
                "Non-HTTPS presigned upload URL refused (loopback HTTP requires ROOK_SPECKLE_ALLOW_INSECURE_HTTP=1 and non-panel mode)",
            )

    allowed_hosts_raw = env_map.get("ROOK_SPECKLE_ALLOWED_STORAGE_HOSTS", "").strip()
    if allowed_hosts_raw:
        allowed_hosts = {h.strip().lower() for h in allowed_hosts_raw.split(",") if h.strip()}
        if hostname not in allowed_hosts:
            raise SpeckleClientError(
                "invalid_origin",
                f"Presigned storage host {hostname!r} is not in ROOK_SPECKLE_ALLOWED_STORAGE_HOSTS",
            )
    return raw


def _validate_upload_headers(
    extra_headers: Sequence[Mapping[str, Any]] | None,
) -> dict[str, str]:
    """Validate server-supplied presigned upload headers, preventing spoofing/injection."""
    resolved: dict[str, str] = {}
    seen_lower: set[str] = set()
    content_type_set = False

    for entry in extra_headers or ():
        if not isinstance(entry, Mapping):
            raise SpeckleClientError("invalid_input", "Presigned upload header item must be an object")
        raw_name = entry.get("header")
        raw_val = entry.get("value")
        if not isinstance(raw_name, str) or not isinstance(raw_val, str):
            raise SpeckleClientError("invalid_input", "Presigned upload header requires string header/value")
        if not raw_name or raw_name.strip() != raw_name:
            raise SpeckleClientError("invalid_input", "Presigned upload header name is invalid")
        if any(ord(ch) < 32 or ch in "\r\n\x00" for ch in raw_name) or any(
            ch in "\r\n\x00" for ch in raw_val
        ):
            raise SpeckleClientError("invalid_input", "Presigned upload header contains forbidden control bytes")

        low = raw_name.lower()
        if low in seen_lower:
            raise SpeckleClientError("invalid_input", f"Duplicate presigned upload header {raw_name!r}")
        if (
            low in _FORBIDDEN_UPLOAD_HEADER_NAMES
            or low.startswith("proxy-")
            or low.startswith("x-rook-")
        ):
            raise SpeckleClientError(
                "invalid_input",
                f"Forbidden presigned upload header {raw_name!r}",
            )
        seen_lower.add(low)
        resolved[raw_name] = raw_val
        if low == "content-type":
            content_type_set = True

    if not content_type_set:
        resolved["Content-Type"] = "application/octet-stream"
    return resolved


def _redact_log_text(text: str) -> str:
    redacted = _URL_QUERY_RE.sub(r"\1?<redacted>", text)
    redacted = _REL_QUERY_RE.sub(r"\g<prefix>\g<path>?<redacted>", redacted)
    redacted = _BEARER_RE.sub(r"\1<redacted>", redacted)
    redacted = _PREFORMATTED_HEADER_TUPLE_RE.sub(r"\1\3<redacted>\4", redacted)
    redacted = _HEADER_LINE_RE.sub(r"\1<redacted>", redacted)
    return redacted


class _PresignedUrlRedactingFilter(logging.Filter):
    """Strip query strings, relative signed targets, and bearer tokens from HTTP logs."""

    @classmethod
    def _redact_value(cls, value: Any) -> Any:
        if isinstance(value, str):
            return _redact_log_text(value)
        if isinstance(value, bytes):
            return _redact_log_text(value.decode("latin-1")).encode("latin-1")
        if isinstance(value, httpx.URL):
            return sanitize_url_for_log(str(value))
        if type(value).__module__.startswith(("httpx", "httpcore")):
            return _redact_log_text(repr(value))
        if isinstance(value, tuple):
            if len(value) == 2:
                h_name, h_val = value
                name_norm = (
                    h_name.decode("latin-1").strip().lower()
                    if isinstance(h_name, bytes)
                    else (h_name.strip().lower() if isinstance(h_name, str) else "")
                )
                if name_norm in _SENSITIVE_HEADER_NAMES:
                    return (h_name, b"<redacted>" if isinstance(h_val, bytes) else "<redacted>")
            return tuple(cls._redact_value(item) for item in value)
        if isinstance(value, list):
            return [cls._redact_value(item) for item in value]
        if isinstance(value, dict):
            return {k: cls._redact_value(v) for k, v in value.items()}
        return value

    def filter(self, record: logging.LogRecord) -> bool:
        if record.args:
            if isinstance(record.args, tuple):
                record.args = tuple(self._redact_value(a) for a in record.args)
            elif isinstance(record.args, dict):
                record.args = {k: self._redact_value(v) for k, v in record.args.items()}
            try:
                rendered = record.getMessage()
            except (TypeError, ValueError):
                rendered = f"{record.msg} {record.args!r}"
            record.msg = _redact_log_text(rendered)
            record.args = None
        elif isinstance(record.msg, str):
            record.msg = _redact_log_text(record.msg)
        return True


def _install_http_log_redaction() -> None:
    for logger_name in ("httpx", "httpcore", "httpcore.http11", "httpcore.connection"):
        logger = logging.getLogger(logger_name)
        if not any(isinstance(f, _PresignedUrlRedactingFilter) for f in logger.filters):
            logger.addFilter(_PresignedUrlRedactingFilter())


def sanitize_url_for_log(url: str) -> str:
    """Return `scheme://host/path` (with `?<redacted>` when query parameters exist)."""
    parts = urlsplit(url)
    base = f"{parts.scheme}://{parts.netloc}{parts.path}"
    return f"{base}?<redacted>" if parts.query else base


def is_bare_file_name(name: str | None) -> bool:
    """Validate an artifact filename is a bare single-segment name (no traversal/separators)."""
    return (
        bool(name)
        and name not in (".", "..")
        and not any(ch in name for ch in "/\\:")
        and os.path.basename(name) == name
    )


class SpeckleClientError(RuntimeError):
    """Typed error raised by Speckle HTTP and bundle operations."""

    def __init__(
        self,
        code: str,
        message: str,
        *,
        status_code: int | None = None,
        retryable: bool = False,
        reason: str | None = None,
        extra: Mapping[str, Any] | None = None,
        _internal_partial_data: Any = None,
        _internal_gql_error_paths: Sequence[Sequence[Any]] | None = None,
    ) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.status_code = status_code
        self.retryable = retryable
        self.reason = reason
        self.extra: dict[str, Any] = dict(extra) if extra else {}
        self._internal_partial_data: Any = _internal_partial_data
        self._internal_gql_error_paths: list[list[Any]] = [
            list(p)
            for p in (_internal_gql_error_paths or ())
            if isinstance(p, Sequence) and not isinstance(p, (str, bytes))
        ]
        self._acknowledged_ingestion_id: str | None = None
        self._post_submission_error: bool = False


class SpeckleClient:
    """Speckle client enforcing strict separation between API auth and presigned downloads."""

    def __init__(
        self,
        *,
        canonical_origin: str,
        token: str,
        storage: PrincipalStorage | None = None,
        persist_revocations: bool = True,
        expected_user_id: str | None = None,
        timeout_seconds: float = 30.0,
        max_artifact_bytes: int = DEFAULT_MAX_ARTIFACT_BYTES,
        env: Mapping[str, str] | None = None,
        api_transport: httpx.AsyncBaseTransport | None = None,
        artifact_transport: httpx.AsyncBaseTransport | None = None,
    ) -> None:
        _install_http_log_redaction()
        self.canonical_origin = normalize_origin(canonical_origin, env=env)
        if not token or not token.strip():
            raise SpeckleClientError("unauthorized", "Bearer token is required")
        self._token = token.strip()
        self.storage = storage
        self.persist_revocations = bool(persist_revocations)
        self._env = env
        self._expected_user_id = (
            expected_user_id.strip()
            if isinstance(expected_user_id, str) and expected_user_id.strip()
            else (storage.user_id if storage is not None else None)
        )
        self.max_artifact_bytes = max_artifact_bytes

        self._api_client = httpx.AsyncClient(
            base_url=self.canonical_origin,
            timeout=timeout_seconds,
            follow_redirects=False,
            transport=api_transport,
        )
        self._artifact_client = httpx.AsyncClient(
            timeout=timeout_seconds,
            follow_redirects=False,
            transport=artifact_transport,
        )

    async def aclose(self) -> None:
        await self._api_client.aclose()
        await self._artifact_client.aclose()

    async def __aenter__(self) -> SpeckleClient:
        return self

    async def __aexit__(self, *_: Any) -> None:
        await self.aclose()

    def _record_auth_failure(self, *, project_id: str | None, status_code: int, reason: str) -> None:
        if self.storage is not None and self.persist_revocations and status_code in (401, 403):
            record_revocation(
                self.storage,
                project_id=None if status_code == 401 else project_id,
                reason=reason,
                status_code=status_code,
            )

    def _clear_auth_revocation(
        self,
        *,
        project_id: str | None = None,
        verified_user_id: str | None = None,
    ) -> None:
        if self.storage is not None and self.persist_revocations:
            if verified_user_id is not None and verified_user_id.strip() == self.storage.user_id:
                clear_revocation(self.storage, project_id=None)
            if project_id:
                clear_revocation(self.storage, project_id=project_id)

    def _assert_api_target(self, path: str) -> None:
        if "://" in path:
            raise SpeckleClientError(
                "invalid_origin",
                "API calls must use relative paths against the bound canonical origin",
            )

    @staticmethod
    def _sanitize_gql_code(raw_code: Any, *, default: str = "GRAPHQL_ERROR") -> str:
        text = str(raw_code or "").strip().upper()
        if _SAFE_GQL_CODE_RE.fullmatch(text):
            return text
        return default

    @classmethod
    def _classify_auth_graphql_error(cls, error: Any) -> tuple[int, str] | None:
        if not isinstance(error, Mapping):
            return None
        ext = error.get("extensions")
        if isinstance(ext, Mapping):
            code = cls._sanitize_gql_code(ext.get("code"), default="")
            if code in _TOKEN_AUTH_GQL_CODES:
                return 401, code
            if code in _RESOURCE_AUTH_GQL_CODES:
                return 403, code
            ext_status = ext.get("statusCode")
            if ext_status in (401, 403):
                return int(ext_status), code or ("UNAUTHENTICATED" if ext_status == 401 else "FORBIDDEN")
        msg = str(error.get("message") or "").lower()
        if any(tok in msg for tok in ("unauthenticated", "invalid token", "token expired")):
            return 401, "UNAUTHENTICATED"
        if any(tok in msg for tok in ("unauthorized", "forbidden", "not authorized", "access denied")):
            return 403, "FORBIDDEN"
        return None

    def _raise_graphql_errors(
        self,
        errors: Sequence[Any],
        *,
        project_id: str | None,
        partial_data: Any = None,
        http_status: int = 200,
    ) -> None:
        auth_hits = [hit for hit in (self._classify_auth_graphql_error(e) for e in errors) if hit is not None]
        internal_partial = partial_data if isinstance(partial_data, Mapping) else None
        error_paths = [
            e["path"]
            for e in errors
            if isinstance(e, Mapping) and isinstance(e.get("path"), list)
        ]
        if auth_hits:
            status = 401 if any(code_status == 401 for code_status, _ in auth_hits) else 403
            safe_code = next(
                (c for s, c in auth_hits if s == status),
                auth_hits[0][1],
            )
            self._record_auth_failure(
                project_id=None if status == 401 else project_id,
                status_code=status,
                reason=f"graphql_auth_error:{safe_code}",
            )
            raise SpeckleClientError(
                "unauthorized",
                f"Speckle API denied access ({safe_code})",
                status_code=status,
                extra={"graphqlCode": safe_code, "httpStatus": http_status},
                _internal_partial_data=internal_partial,
                _internal_gql_error_paths=error_paths,
            )
        first_err = errors[0] if isinstance(errors[0], Mapping) else {}
        ext = first_err.get("extensions") if isinstance(first_err, Mapping) else None
        raw_code = ext.get("code") if isinstance(ext, Mapping) else None
        safe_code = self._sanitize_gql_code(
            raw_code,
            default="GRAPHQL_ERROR",
        )
        msg_text = str(first_err.get("message") or "") if isinstance(first_err, Mapping) else ""
        extra: dict[str, Any] = {"graphqlCode": safe_code, "httpStatus": http_status}
        if safe_code in {"BRANCH_NOT_FOUND", "MODEL_NOT_FOUND", "NOT_FOUND"} or (
            "not found" in msg_text.lower() and safe_code in {"INTERNAL_SERVER_ERROR", "GRAPHQL_ERROR"}
        ):
            raise SpeckleClientError(
                "not_found",
                f"Speckle GraphQL resource not found ({safe_code})",
                status_code=404,
                extra=extra,
                _internal_partial_data=internal_partial,
                _internal_gql_error_paths=error_paths,
            )
        if safe_code in {
            "BAD_USER_INPUT",
            "GRAPHQL_VALIDATION_FAILED",
            "GRAPHQL_PARSE_FAILED",
            "USER_INPUT_ERROR",
            "INVALID_INPUT",
            "VALIDATION_ERROR",
        }:
            raise SpeckleClientError(
                "invalid_input",
                f"Speckle GraphQL rejected request ({safe_code})",
                status_code=400,
                retryable=False,
                extra=extra,
                _internal_partial_data=internal_partial,
                _internal_gql_error_paths=error_paths,
            )
        raise SpeckleClientError(
            "network_error",
            f"Speckle GraphQL error ({safe_code})",
            status_code=http_status if http_status >= 400 else None,
            retryable=(http_status >= 500),
            extra=extra,
            _internal_partial_data=internal_partial,
            _internal_gql_error_paths=error_paths,
        )

    async def graphql(
        self,
        query: str,
        variables: Mapping[str, Any] | None = None,
        *,
        project_id: str | None = None,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        """Execute a GraphQL operation strictly against the bound canonical origin."""
        self._assert_api_target("/graphql")
        try:
            response = await self._api_client.post(
                "/graphql",
                json={"query": query, "variables": dict(variables or {})},
                headers={
                    "Authorization": f"Bearer {self._token}",
                    "Content-Type": "application/json",
                },
                timeout=timeout_seconds if timeout_seconds is not None else httpx.USE_CLIENT_DEFAULT,
            )
        except httpx.TimeoutException as exc:
            raise SpeckleClientError(
                "operation_timeout", f"GraphQL request timed out: {type(exc).__name__}", retryable=True
            ) from exc
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error", f"GraphQL request failed: {type(exc).__name__}", retryable=True
            ) from exc

        if 300 <= response.status_code < 400:
            raise SpeckleClientError(
                "invalid_origin",
                f"Refused HTTP redirect ({response.status_code}) on authenticated API endpoint",
                status_code=response.status_code,
            )
        if response.status_code in (401, 403):
            self._record_auth_failure(
                project_id=project_id,
                status_code=response.status_code,
                reason="graphql_http_auth_error",
            )
            partial_data: Any = None
            error_paths: list[Sequence[Any]] = []
            try:
                err_payload = response.json()
            except (ValueError, TypeError):
                err_payload = None
            if isinstance(err_payload, Mapping):
                raw_data = err_payload.get("data")
                if isinstance(raw_data, Mapping):
                    partial_data = raw_data
                raw_errors = err_payload.get("errors")
                if isinstance(raw_errors, list):
                    error_paths = [
                        e["path"]
                        for e in raw_errors
                        if isinstance(e, Mapping) and isinstance(e.get("path"), list)
                    ]
            raise SpeckleClientError(
                "unauthorized",
                f"Speckle API returned {response.status_code}",
                status_code=response.status_code,
                extra={"httpStatus": response.status_code},
                _internal_partial_data=partial_data,
                _internal_gql_error_paths=error_paths,
            )
        if response.status_code == 404:
            raise SpeckleClientError(
                "unauthorized",
                "Speckle API returned 404 (not found or unauthorized)",
                status_code=404,
            )
        if response.status_code >= 400:
            try:
                err_payload = response.json()
            except (ValueError, TypeError):
                err_payload = None
            if isinstance(err_payload, Mapping) and isinstance(err_payload.get("errors"), list) and err_payload["errors"]:
                self._raise_graphql_errors(
                    err_payload["errors"],
                    project_id=project_id,
                    partial_data=err_payload.get("data"),
                    http_status=response.status_code,
                )
            raise SpeckleClientError(
                "network_error",
                f"Speckle API returned HTTP {response.status_code}",
                status_code=response.status_code,
                retryable=response.status_code >= 500,
            )

        try:
            payload = response.json()
        except (ValueError, TypeError) as exc:
            raise SpeckleClientError(
                "network_error",
                "GraphQL response was not valid JSON",
                retryable=True,
            ) from exc
        if not isinstance(payload, Mapping):
            raise SpeckleClientError("network_error", "GraphQL response was not a JSON object", retryable=True)
        errors = payload.get("errors")
        if errors:
            self._raise_graphql_errors(
                errors,
                project_id=project_id,
                partial_data=payload.get("data"),
                http_status=response.status_code,
            )
        data = payload.get("data")
        if not isinstance(data, dict):
            raise SpeckleClientError(
                "network_error", "GraphQL response missing data object", retryable=True
            )
        return data

    def _verify_active_user_identity(self, user: Any) -> str:
        uid = str(user.get("id") or "").strip() if isinstance(user, Mapping) else ""
        if self._expected_user_id is not None:
            if not isinstance(user, Mapping) or not uid or uid != self._expected_user_id:
                self._record_auth_failure(
                    project_id=None,
                    status_code=401,
                    reason=(
                        "principal_identity_mismatch" if uid else "missing_active_user_id"
                    ),
                )
                raise SpeckleClientError(
                    "unauthorized",
                    "Active token identity does not match bound principal",
                    status_code=401,
                    reason="principal_identity_mismatch" if uid else "missing_active_user_id",
                )
            self._clear_auth_revocation(verified_user_id=uid)
            return uid
        if not isinstance(user, Mapping) or not uid:
            raise SpeckleClientError(
                "unauthorized",
                "No active authenticated Speckle user",
                status_code=401,
                reason="missing_active_user_id",
            )
        return uid

    async def get_active_user(self, *, timeout_seconds: float | None = None) -> dict[str, Any]:
        data = await self.graphql("query { activeUser { id email name } }", timeout_seconds=timeout_seconds)
        user = data.get("activeUser")
        self._verify_active_user_identity(user)
        return dict(user)

    async def list_projects(self, *, query: str | None = None, limit: int = 25) -> list[dict[str, Any]]:
        gql = """
        query ($limit: Int!, $filter: UserProjectsFilter) {
          activeUser {
            id
            projects(limit: $limit, filter: $filter) {
              items { id name description visibility updatedAt }
            }
          }
        }
        """
        filt = {"search": query} if query else None
        data = await self.graphql(gql, {"limit": limit, "filter": filt})
        user = data.get("activeUser")
        self._verify_active_user_identity(user)
        items = (user.get("projects") or {}).get("items") or []
        return list(items)

    async def list_models(
        self,
        *,
        project_id: str,
        prefix: str | None = None,
        limit: int = 50,
    ) -> list[dict[str, Any]]:
        gql = """
        query ($projectId: String!, $limit: Int!, $cursor: String, $filter: ProjectModelsFilter) {
          project(id: $projectId) {
            id
            models(limit: $limit, cursor: $cursor, filter: $filter) {
              cursor
              items {
                id
                name
                displayName
                updatedAt
                versions(limit: 1) {
                  items { id referencedObject createdAt message }
                }
              }
            }
          }
        }
        """
        filt = {"search": prefix} if prefix else None
        collected: list[dict[str, Any]] = []
        cursor: str | None = None
        max_pages = 4 if prefix else 1
        for _ in range(max_pages):
            data = await self.graphql(
                gql,
                {"projectId": project_id, "limit": limit, "cursor": cursor, "filter": filt},
                project_id=project_id,
            )
            proj = data.get("project")
            if not isinstance(proj, dict):
                raise SpeckleClientError("unauthorized", f"Project {project_id!r} not accessible", status_code=404)
            self._clear_auth_revocation(project_id=project_id)
            models_conn = proj.get("models") or {}
            raw_items = list(models_conn.get("items") or [])
            if prefix:
                collected.extend(m for m in raw_items if str(m.get("name", "")).startswith(prefix))
                if len(collected) >= limit:
                    break
            else:
                collected.extend(raw_items)
                break
            next_cursor = models_conn.get("cursor")
            if not next_cursor or not raw_items:
                break
            cursor = str(next_cursor)
        return collected[:limit]

    async def list_versions_paginated(
        self,
        *,
        project_id: str,
        model_id: str,
        limit: int = 25,
        max_pages: int = 4,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        """List model versions using cursor pagination, reporting whether further pages exist."""
        gql = """
        query ($projectId: String!, $modelId: String!, $limit: Int!, $cursor: String) {
          project(id: $projectId) {
            model(id: $modelId) {
              id
              name
              versions(limit: $limit, cursor: $cursor) {
                cursor
                items {
                  id
                  referencedObject
                  message
                  sourceApplication
                  createdAt
                }
              }
            }
          }
        }
        """
        collected: list[dict[str, Any]] = []
        cursor: str | None = None
        truncated = False
        for page in range(max(1, max_pages)):
            data = await self.graphql(
                gql,
                {"projectId": project_id, "modelId": model_id, "limit": limit, "cursor": cursor},
                project_id=project_id,
                timeout_seconds=timeout_seconds,
            )
            model = (data.get("project") or {}).get("model")
            if not isinstance(model, dict):
                raise SpeckleClientError(
                    "unauthorized", f"Model {model_id!r} not accessible", status_code=404
                )
            self._clear_auth_revocation(project_id=project_id)
            versions_conn = model.get("versions") or {}
            items = list(versions_conn.get("items") or [])
            collected.extend(items)
            next_cursor = versions_conn.get("cursor")
            if not next_cursor or not items:
                break
            if page == max_pages - 1:
                truncated = True
                break
            cursor = str(next_cursor)

        return {"items": collected, "truncated": truncated}

    async def list_versions(
        self,
        *,
        project_id: str,
        model_id: str,
        limit: int = 25,
        timeout_seconds: float | None = None,
    ) -> list[dict[str, Any]]:
        res = await self.list_versions_paginated(
            project_id=project_id,
            model_id=model_id,
            limit=limit,
            max_pages=1,
            timeout_seconds=timeout_seconds,
        )
        return list(res["items"])

    async def get_version(
        self,
        *,
        project_id: str,
        version_id: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $versionId: String!) {
          project(id: $projectId) {
            version(id: $versionId) {
              id
              referencedObject
              message
              sourceApplication
              createdAt
              authorUser { id }
              model { id name }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"projectId": project_id, "versionId": version_id},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        version = (data.get("project") or {}).get("version")
        if not isinstance(version, dict):
            raise SpeckleClientError("unauthorized", f"Version {version_id!r} not accessible", status_code=404)
        self._clear_auth_revocation(project_id=project_id)
        return version

    async def get_project_publish_info(
        self,
        *,
        project_id: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        query ($projectId: String!) {
          project(id: $projectId) {
            id
            name
            acceptedIngestionFileTypes
            permissions {
              canCreateModel { authorized code message }
              canPublish { authorized code message }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"projectId": project_id},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        proj = data.get("project")
        if not isinstance(proj, dict):
            raise SpeckleClientError("unauthorized", f"Project {project_id!r} not accessible", status_code=404)
        self._clear_auth_revocation(project_id=project_id)
        return proj

    async def get_model(
        self,
        *,
        project_id: str,
        model_id: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $modelId: String!) {
          project(id: $projectId) {
            model(id: $modelId) {
              id
              name
              description
              versions(limit: 1) {
                items {
                  id
                  message
                  createdAt
                }
              }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"projectId": project_id, "modelId": model_id},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        model = (data.get("project") or {}).get("model")
        if not isinstance(model, dict):
            raise SpeckleClientError("not_found", f"Model {model_id!r} not found or not accessible", status_code=404)
        self._clear_auth_revocation(project_id=project_id)
        return model

    async def get_model_by_name(self, *, project_id: str, name: str) -> dict[str, Any] | None:
        gql = """
        query ($projectId: String!, $name: String!) {
          project(id: $projectId) {
            modelByName(name: $name) {
              id
              name
              description
            }
          }
        }
        """
        try:
            data = await self.graphql(gql, {"projectId": project_id, "name": name}, project_id=project_id)
        except SpeckleClientError as exc:
            gql_code = str(exc.extra.get("graphqlCode") or "").upper() if exc.extra else ""
            if (
                exc.status_code == 404
                or exc.code == "not_found"
                or gql_code in {"BRANCH_NOT_FOUND", "MODEL_NOT_FOUND", "NOT_FOUND"}
            ):
                return None
            if exc.code == "graphql_error" and "not found" in str(exc.message).lower():
                return None
            raise
        proj = data.get("project")
        if not isinstance(proj, dict):
            raise SpeckleClientError("unauthorized", f"Project {project_id!r} not accessible", status_code=404)
        self._clear_auth_revocation(project_id=project_id)
        model = proj.get("modelByName")
        return model if isinstance(model, dict) else None

    async def create_model(
        self,
        *,
        project_id: str,
        name: str,
        description: str | None = None,
    ) -> dict[str, Any]:
        gql = """
        mutation ($input: CreateModelInput!) {
          modelMutations {
            create(input: $input) {
              id
              name
              description
            }
          }
        }
        """
        payload: dict[str, Any] = {"projectId": project_id, "name": name}
        if description is not None:
            payload["description"] = description
        data = await self.graphql(gql, {"input": payload}, project_id=project_id)
        model = (data.get("modelMutations") or {}).get("create")
        if not isinstance(model, dict) or not model.get("id"):
            raise SpeckleClientError("graphql_error", "modelMutations.create returned invalid response")
        self._clear_auth_revocation(project_id=project_id)
        return model

    async def generate_file_upload_url(
        self,
        *,
        project_id: str,
        file_name: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        mutation ($input: GenerateFileUploadUrlInput!) {
          fileUploadMutations {
            generateUploadUrl(input: $input) {
              url
              fileId
              additionalRequestHeaders {
                header
                value
              }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"input": {"projectId": project_id, "fileName": file_name}},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        out = (data.get("fileUploadMutations") or {}).get("generateUploadUrl")
        if not isinstance(out, dict) or not out.get("url") or not out.get("fileId"):
            raise SpeckleClientError("upload_failed", "generateUploadUrl returned incomplete response")
        self._clear_auth_revocation(project_id=project_id)
        return out

    async def upload_file_to_presigned_url(
        self,
        *,
        presigned_url: str,
        file_path: Path,
        extra_headers: Sequence[Mapping[str, Any]] = (),
        expected_size: int | None = None,
        expected_sha256: str | None = None,
        timeout_seconds: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> str:
        """Verify size/SHA-256 and stream `file_path` from one pinned read handle without Authorization headers."""
        eff_env = self._env if env is None else env
        safe_raw_url = validate_presigned_url(presigned_url, env=eff_env)
        safe_log_url = sanitize_url_for_log(safe_raw_url)
        headers = _validate_upload_headers(extra_headers)
        if self.storage is not None:
            assert_contained_regular_file(file_path, self.storage.speckle_root)

        def _open_pinned_handle():
            if os.name == "nt":
                import ctypes  # noqa: PLC0415
                import msvcrt  # noqa: PLC0415
                from ctypes import wintypes  # noqa: PLC0415

                k32 = ctypes.WinDLL("kernel32", use_last_error=True)
                k32.CreateFileW.argtypes = [
                    wintypes.LPCWSTR,
                    wintypes.DWORD,
                    wintypes.DWORD,
                    ctypes.c_void_p,
                    wintypes.DWORD,
                    wintypes.DWORD,
                    wintypes.HANDLE,
                ]
                k32.CreateFileW.restype = wintypes.HANDLE
                GENERIC_READ = 0x80000000
                FILE_SHARE_READ = 0x00000001
                OPEN_EXISTING = 3
                FILE_ATTRIBUTE_NORMAL = 0x00000080
                FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000
                INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
                h = k32.CreateFileW(
                    str(file_path),
                    GENERIC_READ,
                    FILE_SHARE_READ,
                    None,
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
                    None,
                )
                if h == INVALID_HANDLE_VALUE or not h:
                    err = ctypes.get_last_error()
                    raise SpeckleClientError(
                        "upload_failed",
                        f"Failed opening staged file exclusively for upload (Win32 {err})",
                    )
                try:
                    fd = msvcrt.open_osfhandle(h, os.O_RDONLY | os.O_BINARY)
                except OSError as exc:
                    k32.CloseHandle(h)
                    raise SpeckleClientError("upload_failed", f"open_osfhandle failed: {exc}") from exc
                return os.fdopen(fd, "rb")
            return file_path.open("rb")

        fp = _open_pinned_handle()
        try:
            st = os.fstat(fp.fileno())
            if not stat.S_ISREG(st.st_mode) or st.st_size <= 0:
                raise SpeckleClientError("upload_failed", "Upload file is empty or not regular")
            file_size = int(st.st_size)
            if expected_size is not None and file_size != int(expected_size):
                raise SpeckleClientError(
                    "staged_file_tampered",
                    f"Staged file size changed before upload ({file_size} != {expected_size})",
                )
            hasher = hashlib.sha256()
            hashed_len = 0
            while True:
                chunk = fp.read(65536)
                if not chunk:
                    break
                hasher.update(chunk)
                hashed_len += len(chunk)
            if hashed_len != file_size:
                raise SpeckleClientError("staged_file_tampered", "Short read verifying staged file digest")
            if expected_sha256 is not None and hasher.hexdigest().lower() != expected_sha256.strip().lower():
                raise SpeckleClientError(
                    "staged_file_tampered",
                    "Staged file SHA-256 changed between prepare and upload",
                )
            fp.seek(0)
            headers["Content-Length"] = str(file_size)

            async def _iter_file_chunks() -> Any:
                while True:
                    chunk = fp.read(65536)
                    if not chunk:
                        break
                    yield chunk

            try:
                response = await self._artifact_client.put(
                    safe_raw_url,
                    content=_iter_file_chunks(),
                    headers=headers,
                    timeout=timeout_seconds if timeout_seconds is not None else httpx.USE_CLIENT_DEFAULT,
                )
            except httpx.TimeoutException as exc:
                raise SpeckleClientError(
                    "network_error",
                    f"Presigned upload timed out for {safe_log_url}",
                    retryable=True,
                ) from exc
            except httpx.HTTPError as exc:
                raise SpeckleClientError(
                    "network_error",
                    f"Presigned upload failed ({type(exc).__name__}) for {safe_log_url}",
                    retryable=True,
                ) from exc
        finally:
            fp.close()

        if 300 <= response.status_code < 400:
            raise SpeckleClientError(
                "invalid_origin",
                f"Refused redirect ({response.status_code}) on presigned upload {safe_log_url}",
                status_code=response.status_code,
            )
        if response.status_code in (401, 403):
            # Storage signed-URL failures NEVER record a Speckle API/project revocation tombstone.
            raise SpeckleClientError(
                "upload_presigned_unauthorized",
                f"Presigned upload rejected by object store ({response.status_code}) for {safe_log_url}",
                status_code=response.status_code,
            )
        if response.status_code < 200 or response.status_code >= 300:
            raise SpeckleClientError(
                "upload_failed",
                f"Presigned upload failed ({response.status_code}) for {safe_log_url}",
                status_code=response.status_code,
            )

        etag = response.headers.get("etag") or response.headers.get("ETag")
        if not etag or not str(etag).strip():
            raise SpeckleClientError(
                "upload_failed",
                f"Presigned upload succeeded without ETag header for {safe_log_url}",
            )
        return str(etag).strip()

    async def start_file_ingestion(
        self,
        *,
        project_id: str,
        model_id: str,
        file_id: str,
        etag: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        mutation ($input: StartFileImportInput!) {
          fileUploadMutations {
            startFileIngestion(input: $input) {
              id
            }
          }
        }
        """
        try:
            data = await self.graphql(
                gql,
                {"input": {"projectId": project_id, "modelId": model_id, "fileId": file_id, "etag": etag}},
                project_id=project_id,
                timeout_seconds=timeout_seconds,
            )
        except SpeckleClientError as exc:
            # Preserve an acknowledged ingestion ID (or post-submission child error path under non-null bubbling).
            partial_data = getattr(exc, "_internal_partial_data", None)
            partial_ing = (
                (partial_data.get("fileUploadMutations") or {}).get("startFileIngestion")
                if isinstance(partial_data, Mapping)
                else None
            )
            ack_id = str(partial_ing.get("id") or "").strip() if isinstance(partial_ing, Mapping) else ""
            if ack_id:
                if exc.code != "unauthorized":
                    self._clear_auth_revocation(project_id=project_id)
                    return dict(partial_ing)
                exc._acknowledged_ingestion_id = ack_id
            elif any(
                len(p) >= 3 and p[0] == "fileUploadMutations" and p[1] == "startFileIngestion"
                for p in getattr(exc, "_internal_gql_error_paths", ())
            ):
                exc._post_submission_error = True
            raise
        ing = (data.get("fileUploadMutations") or {}).get("startFileIngestion")
        if not isinstance(ing, dict) or not ing.get("id"):
            raise SpeckleClientError(
                "ingestion_ack_indeterminate",
                "startFileIngestion returned an incomplete acknowledgement without ingestion id",
                retryable=True,
            )
        self._clear_auth_revocation(project_id=project_id)
        return ing

    async def get_model_ingestion(
        self,
        *,
        project_id: str,
        ingestion_id: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $ingestionId: ID!) {
          project(id: $projectId) {
            ingestion(id: $ingestionId) {
              id
              createdAt
              updatedAt
              cancellationRequested
              projectId
              modelId
              userId
              sourceData {
                fileName
                fileSizeBytes
              }
              statusData {
                __typename
                ... on ModelIngestionQueuedStatus { status progressMessage }
                ... on ModelIngestionProcessingStatus { status progress progressMessage phase attempt }
                ... on ModelIngestionSuccessStatus { status versionId }
                ... on ModelIngestionFailedStatus { status errorReason errorStacktrace }
                ... on ModelIngestionCancelledStatus { status cancellationMessage }
                ... on ModelIngestionInvalidStatus { status validationMessage }
              }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"projectId": project_id, "ingestionId": ingestion_id},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        ing = (data.get("project") or {}).get("ingestion")
        if not isinstance(ing, dict):
            raise SpeckleClientError("not_found", f"Ingestion {ingestion_id!r} not found", status_code=404)
        self._clear_auth_revocation(project_id=project_id)
        return ing

    async def list_model_ingestions(
        self,
        *,
        project_id: str,
        model_id: str,
        limit: int = 50,
        max_pages: int = 10,
        deadline: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $modelId: String!, $input: IngestionHistoryInput) {
          project(id: $projectId) {
            model(id: $modelId) {
              id
              ingestionHistory(input: $input) {
                cursor
                totalCount
                items {
                  id
                  createdAt
                  updatedAt
                  cancellationRequested
                  projectId
                  modelId
                  userId
                  sourceData {
                    fileName
                    fileSizeBytes
                  }
                  statusData {
                    __typename
                    ... on ModelIngestionQueuedStatus { status progressMessage }
                    ... on ModelIngestionProcessingStatus { status progress progressMessage phase attempt }
                    ... on ModelIngestionSuccessStatus { status versionId }
                    ... on ModelIngestionFailedStatus { status errorReason errorStacktrace }
                    ... on ModelIngestionCancelledStatus { status cancellationMessage }
                    ... on ModelIngestionInvalidStatus { status validationMessage }
                  }
                }
              }
            }
          }
        }
        """
        collected: list[dict[str, Any]] = []
        cursor: str | None = None
        truncated = False
        for page in range(max(1, max_pages)):
            req_timeout: float | None = None
            if deadline is not None:
                rem = deadline - time.monotonic()
                if rem <= 0.0:
                    truncated = True
                    break
                req_timeout = min(30.0, rem)
            inp: dict[str, Any] = {"limit": limit}
            if cursor is not None:
                inp["cursor"] = cursor
            data = await self.graphql(
                gql,
                {"projectId": project_id, "modelId": model_id, "input": inp},
                project_id=project_id,
                timeout_seconds=req_timeout,
            )
            model = (data.get("project") or {}).get("model")
            if not isinstance(model, dict):
                raise SpeckleClientError("not_found", f"Model {model_id!r} not accessible", status_code=404)
            self._clear_auth_revocation(project_id=project_id)
            hist = model.get("ingestionHistory") or {}
            items = list(hist.get("items") or [])
            collected.extend(items)
            next_cursor = hist.get("cursor")
            if not next_cursor or not items:
                break
            if page == max_pages - 1:
                truncated = True
                break
            cursor = str(next_cursor)
        return {"items": collected, "truncated": truncated}

    async def update_version_message(
        self,
        *,
        project_id: str,
        version_id: str,
        message: str,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        gql = """
        mutation ($input: UpdateVersionInput!) {
          versionMutations {
            update(input: $input) {
              id
              message
              createdAt
              model { id name }
            }
          }
        }
        """
        data = await self.graphql(
            gql,
            {"input": {"projectId": project_id, "versionId": version_id, "message": message}},
            project_id=project_id,
            timeout_seconds=timeout_seconds,
        )
        ver = (data.get("versionMutations") or {}).get("update")
        if not isinstance(ver, dict) or not ver.get("id"):
            raise SpeckleClientError("graphql_error", "versionMutations.update returned invalid response")
        self._clear_auth_revocation(project_id=project_id)
        return ver

    async def list_version_artifacts(
        self,
        *,
        project_id: str,
        model_id: str,
        version_id: str,
    ) -> list[dict[str, Any]]:
        """List bundle files via `/api/v2/projects/{p}/models/{m}/versions/{v}/artifacts`."""
        path = f"/api/v2/projects/{project_id}/models/{model_id}/versions/{version_id}/artifacts"
        try:
            response = await self._api_client.get(
                path,
                headers={"Authorization": f"Bearer {self._token}"},
            )
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error", f"Artifact listing failed: {type(exc).__name__}", retryable=True
            ) from exc

        if 300 <= response.status_code < 400:
            raise SpeckleClientError(
                "invalid_origin",
                f"Refused HTTP redirect ({response.status_code}) on artifact listing",
                status_code=response.status_code,
            )
        if response.status_code in (401, 403):
            self._record_auth_failure(
                project_id=project_id,
                status_code=response.status_code,
                reason="artifact_list_auth_error",
            )
            raise SpeckleClientError(
                "unauthorized",
                f"Artifact listing denied ({response.status_code})",
                status_code=response.status_code,
            )
        if response.status_code == 404:
            raise SpeckleClientError(
                "bundle_not_found",
                "Artifact listing returned 404 (bundle artifacts not found for this version)",
                status_code=404,
            )
        if response.status_code >= 400:
            raise SpeckleClientError(
                "network_error",
                f"Artifact listing returned HTTP {response.status_code}",
                status_code=response.status_code,
                retryable=response.status_code >= 500,
            )

        self._clear_auth_revocation(project_id=project_id)
        payload = response.json()
        files = payload.get("files") if isinstance(payload, Mapping) else None
        if not isinstance(files, list):
            raise SpeckleClientError("incomplete_bundle", "Artifact listing missing `files` list")
        for entry in files:
            if not isinstance(entry, Mapping) or not is_bare_file_name(entry.get("name")):
                raise SpeckleClientError(
                    "incomplete_bundle", "Artifact listing contains an invalid file name"
                )
        return [dict(f) for f in files]

    async def get_legacy_object(
        self,
        *,
        project_id: str,
        object_id: str,
        max_objects: int = 2000,
    ) -> dict[str, Any]:
        """Fetch a legacy GraphQL root object and paginate all children up to `max_objects`."""
        gql = """
        query ($projectId: String!, $objectId: String!, $limit: Int!, $cursor: String) {
          project(id: $projectId) {
            object(id: $objectId) {
              id
              speckleType
              data
              children(limit: $limit, cursor: $cursor) {
                totalCount
                cursor
                objects { id speckleType data }
              }
            }
          }
        }
        """
        root_meta: dict[str, Any] | None = None
        collected_children: list[dict[str, Any]] = []
        seen_child_ids: set[str] = set()
        cursor: str | None = None
        total_count: int | None = None
        truncated = False

        while True:
            page_limit = min(500, max(1, max_objects - len(collected_children)))
            data = await self.graphql(
                gql,
                {
                    "projectId": project_id,
                    "objectId": object_id,
                    "limit": page_limit,
                    "cursor": cursor,
                },
                project_id=project_id,
            )
            obj = (data.get("project") or {}).get("object")
            if not isinstance(obj, dict):
                raise SpeckleClientError(
                    "unauthorized", f"Object {object_id!r} not accessible", status_code=404
                )
            self._clear_auth_revocation(project_id=project_id)
            if root_meta is None:
                root_meta = {
                    "id": obj.get("id"),
                    "speckleType": obj.get("speckleType"),
                    "data": obj.get("data"),
                }

            raw_children = obj.get("children")
            if not isinstance(raw_children, dict) or not isinstance(raw_children.get("objects"), list):
                truncated = True
                break
            if total_count is None and raw_children.get("totalCount") is not None:
                total_count = int(raw_children["totalCount"])
            page_objs = raw_children["objects"]
            for child in page_objs:
                if not isinstance(child, dict):
                    truncated = True
                    continue
                cid = str(child.get("id") or "").strip()
                if cid:
                    if cid in seen_child_ids:
                        continue
                    seen_child_ids.add(cid)
                collected_children.append(child)
            next_cursor = raw_children.get("cursor")

            if not page_objs:
                if next_cursor:
                    truncated = True
                break
            if not next_cursor:
                break
            if len(collected_children) >= max_objects:
                truncated = True
                break
            cursor = str(next_cursor)

        if total_count is None or len(collected_children) < total_count:
            truncated = True

        assert root_meta is not None
        return {
            **root_meta,
            "children": {
                "totalCount": total_count if total_count is not None else len(collected_children),
                "objects": collected_children,
            },
            "childrenTruncated": truncated,
        }

    async def download_artifact(
        self,
        *,
        presigned_url: str,
        dest_path: Path,
        cache_root: Path,
        expected_sha256: str | None = None,
    ) -> dict[str, Any]:
        """Stream an artifact from a presigned URL WITHOUT Authorization headers or URL leakage."""
        parts = urlsplit(presigned_url)
        if parts.scheme.lower() not in {"https", "http"} or not parts.hostname:
            raise SpeckleClientError("incomplete_bundle", "Invalid presigned artifact URL")
        if parts.scheme.lower() == "http" and parts.hostname.lower() not in {"localhost", "127.0.0.1"}:
            raise SpeckleClientError("invalid_origin", "Non-HTTPS presigned artifact URL refused")

        safe_url = sanitize_url_for_log(presigned_url)
        ensure_contained_dir(dest_path.parent, cache_root)
        assert_not_existing_reparse_leaf(dest_path)

        fd, tmp_path = make_exclusive_temp_file(
            dest_path.parent, cache_root, prefix=".tmp-", suffix=".part"
        )
        hasher = hashlib.sha256()
        total_bytes = 0

        try:
            async with self._artifact_client.stream("GET", presigned_url, headers={}) as response:
                if 300 <= response.status_code < 400:
                    raise SpeckleClientError(
                        "invalid_origin",
                        f"Refused redirect ({response.status_code}) on artifact {safe_url}",
                        status_code=response.status_code,
                    )
                if response.status_code in (401, 403):
                    raise SpeckleClientError(
                        "expired_presigned_url",
                        f"Presigned download rejected ({response.status_code}) for {safe_url}",
                        status_code=response.status_code,
                        retryable=True,
                    )
                if response.status_code >= 400:
                    raise SpeckleClientError(
                        "incomplete_bundle",
                        f"Artifact download failed ({response.status_code}) for {safe_url}",
                        status_code=response.status_code,
                    )

                content_len = response.headers.get("content-length")
                if content_len is not None:
                    try:
                        if int(content_len) > self.max_artifact_bytes:
                            raise SpeckleClientError(
                                "download_limit_exceeded",
                                f"Artifact declared size {content_len} exceeds limit {self.max_artifact_bytes}",
                            )
                    except ValueError:
                        pass

                with os.fdopen(fd, "wb") as handle:
                    fd = -1  # owned by handle now
                    async for chunk in response.aiter_bytes():
                        if not chunk:
                            continue
                        total_bytes += len(chunk)
                        if total_bytes > self.max_artifact_bytes:
                            raise SpeckleClientError(
                                "download_limit_exceeded",
                                f"Artifact stream exceeded limit {self.max_artifact_bytes} bytes",
                            )
                        hasher.update(chunk)
                        handle.write(chunk)
                    handle.flush()
                    os.fsync(handle.fileno())

            if total_bytes == 0:
                raise SpeckleClientError("incomplete_bundle", f"Downloaded artifact is empty ({safe_url})")

            actual_sha256 = hasher.hexdigest()
            if expected_sha256 and actual_sha256.lower() != expected_sha256.lower():
                raise SpeckleClientError(
                    "incomplete_bundle",
                    f"Artifact SHA-256 checksum mismatch for {safe_url}",
                )

            assert_not_existing_reparse_leaf(dest_path)
            os.replace(tmp_path, dest_path)
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error",
                f"Artifact download failed ({type(exc).__name__}) for {safe_url}",
                retryable=True,
            ) from exc
        finally:
            if fd != -1:
                try:
                    os.close(fd)
                except OSError:
                    pass
            if tmp_path.exists():
                try:
                    tmp_path.unlink(missing_ok=True)
                except OSError:
                    pass

        return {"path": str(dest_path), "bytes": total_bytes, "sha256": actual_sha256}
