"""Origin-bound Speckle API client and unauthenticated presigned artifact client."""

from __future__ import annotations

import hashlib
import os
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import urlsplit

import httpx

from .paths import ensure_contained_dir
from .principals import OriginError, PrincipalStorage, normalize_origin, record_revocation

DEFAULT_MAX_ARTIFACT_BYTES = 256 * 1024 * 1024  # 256 MiB per downloaded artifact shard


class SpeckleClientError(RuntimeError):
    """Typed error raised by Speckle HTTP and bundle operations."""

    def __init__(
        self,
        code: str,
        message: str,
        *,
        status_code: int | None = None,
        retryable: bool = False,
    ) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.status_code = status_code
        self.retryable = retryable


class SpeckleClient:
    """Speckle client enforcing strict separation between API auth and presigned downloads."""

    def __init__(
        self,
        *,
        canonical_origin: str,
        token: str,
        storage: PrincipalStorage | None = None,
        timeout_seconds: float = 30.0,
        max_artifact_bytes: int = DEFAULT_MAX_ARTIFACT_BYTES,
        api_transport: httpx.AsyncBaseTransport | None = None,
        artifact_transport: httpx.AsyncBaseTransport | None = None,
    ) -> None:
        self.canonical_origin = normalize_origin(canonical_origin)
        if not token or not token.strip():
            raise SpeckleClientError("unauthorized", "Bearer token is required")
        self._token = token.strip()
        self.storage = storage
        self.max_artifact_bytes = max_artifact_bytes

        # Isolated API client: sends bearer token ONLY to self.canonical_origin, never follows redirects.
        self._api_client = httpx.AsyncClient(
            base_url=self.canonical_origin,
            timeout=timeout_seconds,
            follow_redirects=False,
            transport=api_transport,
        )
        # Isolated artifact client: NEVER attaches Authorization headers and never follows redirects.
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
        if self.storage is not None and status_code in (401, 403):
            record_revocation(
                self.storage,
                project_id=None if status_code == 401 else project_id,
                reason=reason,
                status_code=status_code,
            )

    def _assert_api_target(self, path: str) -> None:
        if "://" in path:
            raise SpeckleClientError(
                "invalid_origin",
                "API calls must use relative paths against the bound canonical origin",
            )

    async def graphql(
        self,
        query: str,
        variables: Mapping[str, Any] | None = None,
        *,
        project_id: str | None = None,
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
            )
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error", f"GraphQL request failed: {exc}", retryable=True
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
            raise SpeckleClientError(
                "unauthorized",
                f"Speckle API returned {response.status_code}",
                status_code=response.status_code,
            )
        if response.status_code == 404:
            raise SpeckleClientError(
                "unauthorized",
                "Speckle API returned 404 (not found or unauthorized)",
                status_code=404,
            )
        if response.status_code >= 400:
            raise SpeckleClientError(
                "network_error",
                f"Speckle API returned HTTP {response.status_code}",
                status_code=response.status_code,
                retryable=response.status_code >= 500,
            )

        payload = response.json()
        errors = payload.get("errors")
        if errors:
            msg = "; ".join(str(e.get("message", e)) for e in errors)
            low = msg.lower()
            if "unauthorized" in low or "forbidden" in low or "not authorized" in low:
                self._record_auth_failure(project_id=project_id, status_code=403, reason=msg)
                raise SpeckleClientError("unauthorized", msg, status_code=403)
            raise SpeckleClientError("network_error", f"GraphQL error: {msg}")
        data = payload.get("data")
        if not isinstance(data, dict):
            raise SpeckleClientError("network_error", "GraphQL response missing data object")
        return data

    async def get_active_user(self) -> dict[str, Any]:
        data = await self.graphql("query { activeUser { id email name } }")
        user = data.get("activeUser")
        if not isinstance(user, dict) or not user.get("id"):
            raise SpeckleClientError("unauthorized", "No active authenticated Speckle user")
        return user

    async def list_projects(self, *, query: str | None = None, limit: int = 25) -> list[dict[str, Any]]:
        gql = """
        query ($query: String, $limit: Int!) {
          activeUser {
            projects(query: $query, limit: $limit) {
              items { id name description visibility updatedAt }
            }
          }
        }
        """
        data = await self.graphql(gql, {"query": query, "limit": limit})
        items = (data.get("activeUser") or {}).get("projects", {}).get("items") or []
        return list(items)

    async def list_models(
        self,
        *,
        project_id: str,
        prefix: str | None = None,
        limit: int = 50,
    ) -> list[dict[str, Any]]:
        gql = """
        query ($projectId: String!, $limit: Int!, $filter: ProjectModelsFilter) {
          project(id: $projectId) {
            id
            models(limit: $limit, filter: $filter) {
              items {
                id
                name
                displayName
                updatedAt
                versions(limit: 1) {
                  items { id referencedObject schemaVersion createdAt message }
                }
              }
            }
          }
        }
        """
        filt = {"search": prefix} if prefix else None
        data = await self.graphql(
            gql, {"projectId": project_id, "limit": limit, "filter": filt}, project_id=project_id
        )
        proj = data.get("project")
        if not isinstance(proj, dict):
            raise SpeckleClientError("unauthorized", f"Project {project_id!r} not accessible", status_code=404)
        items = (proj.get("models") or {}).get("items") or []
        if prefix:
            items = [m for m in items if str(m.get("name", "")).startswith(prefix)]
        return list(items)

    async def list_versions(
        self,
        *,
        project_id: str,
        model_id: str,
        limit: int = 25,
    ) -> list[dict[str, Any]]:
        gql = """
        query ($projectId: String!, $modelId: String!, $limit: Int!) {
          project(id: $projectId) {
            model(id: $modelId) {
              id
              name
              versions(limit: $limit) {
                items {
                  id
                  referencedObject
                  schemaVersion
                  message
                  sourceApplication
                  createdAt
                }
              }
            }
          }
        }
        """
        data = await self.graphql(
            gql, {"projectId": project_id, "modelId": model_id, "limit": limit}, project_id=project_id
        )
        model = (data.get("project") or {}).get("model")
        if not isinstance(model, dict):
            raise SpeckleClientError("unauthorized", f"Model {model_id!r} not accessible", status_code=404)
        return list((model.get("versions") or {}).get("items") or [])

    async def get_version(self, *, project_id: str, version_id: str) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $versionId: String!) {
          project(id: $projectId) {
            version(id: $versionId) {
              id
              referencedObject
              schemaVersion
              message
              sourceApplication
              createdAt
              model { id name }
            }
          }
        }
        """
        data = await self.graphql(
            gql, {"projectId": project_id, "versionId": version_id}, project_id=project_id
        )
        version = (data.get("project") or {}).get("version")
        if not isinstance(version, dict):
            raise SpeckleClientError("unauthorized", f"Version {version_id!r} not accessible", status_code=404)
        return version

    async def list_version_artifacts(
        self,
        *,
        project_id: str,
        version_id: str,
    ) -> list[dict[str, Any]]:
        """List bundle artifacts via authenticated API endpoint (404 treated as unauthorized/missing)."""
        path = f"/api/v2/projects/{project_id}/versions/{version_id}/artifacts"
        try:
            response = await self._api_client.get(
                path,
                headers={"Authorization": f"Bearer {self._token}"},
            )
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error", f"Artifact listing failed: {exc}", retryable=True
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
                "unauthorized",
                "Artifact listing returned 404 (unauthorized or bundle missing)",
                status_code=404,
            )
        if response.status_code >= 400:
            raise SpeckleClientError(
                "network_error",
                f"Artifact listing returned HTTP {response.status_code}",
                status_code=response.status_code,
                retryable=response.status_code >= 500,
            )

        payload = response.json()
        items = payload.get("items") if isinstance(payload, dict) else payload
        if not isinstance(items, list):
            raise SpeckleClientError("incomplete_bundle", "Unexpected artifact listing shape")
        return items

    async def get_legacy_object(self, *, project_id: str, object_id: str) -> dict[str, Any]:
        gql = """
        query ($projectId: String!, $objectId: String!) {
          project(id: $projectId) {
            object(id: $objectId) {
              id
              speckleType
              data
              children(limit: 500) {
                objects { id speckleType data }
              }
            }
          }
        }
        """
        data = await self.graphql(
            gql, {"projectId": project_id, "objectId": object_id}, project_id=project_id
        )
        obj = (data.get("project") or {}).get("object")
        if not isinstance(obj, dict):
            raise SpeckleClientError("unauthorized", f"Object {object_id!r} not accessible", status_code=404)
        return obj

    async def download_artifact(
        self,
        *,
        presigned_url: str,
        dest_path: Path,
        cache_root: Path,
        expected_sha256: str | None = None,
    ) -> dict[str, Any]:
        """Download an artifact from a presigned URL WITHOUT any Authorization header."""
        parts = urlsplit(presigned_url)
        if parts.scheme.lower() not in {"https", "http"} or not parts.hostname:
            raise SpeckleClientError("incomplete_bundle", "Invalid presigned artifact URL")
        if parts.scheme.lower() == "http" and parts.hostname.lower() not in {"localhost", "127.0.0.1"}:
            raise SpeckleClientError("invalid_origin", "Non-HTTPS presigned artifact URL refused")

        ensure_contained_dir(dest_path.parent, cache_root)
        try:
            response = await self._artifact_client.get(presigned_url, headers={})
        except httpx.HTTPError as exc:
            raise SpeckleClientError(
                "network_error", f"Artifact download failed: {exc}", retryable=True
            ) from exc

        if 300 <= response.status_code < 400:
            raise SpeckleClientError(
                "invalid_origin",
                f"Refused redirect ({response.status_code}) during presigned artifact download",
                status_code=response.status_code,
            )
        if response.status_code in (401, 403):
            raise SpeckleClientError(
                "expired_presigned_url",
                f"Presigned artifact download rejected ({response.status_code})",
                status_code=response.status_code,
                retryable=True,
            )
        if response.status_code >= 400:
            raise SpeckleClientError(
                "incomplete_bundle",
                f"Artifact download failed with HTTP {response.status_code}",
                status_code=response.status_code,
            )

        content = response.content
        if not content:
            raise SpeckleClientError("incomplete_bundle", "Downloaded artifact shard is empty")
        if len(content) > self.max_artifact_bytes:
            raise SpeckleClientError(
                "download_limit_exceeded",
                f"Artifact size {len(content)} exceeds limit {self.max_artifact_bytes}",
            )

        actual_sha256 = hashlib.sha256(content).hexdigest()
        if expected_sha256 and actual_sha256.lower() != expected_sha256.lower():
            raise SpeckleClientError(
                "incomplete_bundle",
                "Downloaded artifact SHA-256 checksum mismatch",
            )

        tmp_path = dest_path.with_suffix(dest_path.suffix + ".tmp")
        try:
            with tmp_path.open("wb") as handle:
                handle.write(content)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(tmp_path, dest_path)
        except BaseException:
            tmp_path.unlink(missing_ok=True)
            raise

        return {"path": str(dest_path), "bytes": len(content), "sha256": actual_sha256}
