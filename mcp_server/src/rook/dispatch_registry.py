"""Strangler Fig dispatch & schema registry for Rook MCP Server.

Allows extracted domain handler modules and schema providers to register
without adding inline `Tool(...)` definitions or `match name:` cases to
`rook.server`. Keeps runtime dependencies minimal (stdlib + `mcp.types.Tool`)
so import time stays negligible and external static AST audits can parse
registrations without importing `rook.server`.
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable, Iterable, Mapping
from dataclasses import dataclass
from typing import Any

from mcp.types import Tool

# Internal sentinel keys returned in handler result dicts and stripped before
# serialization. Key presence (`TAIL_EFFECTIVE_NAME_KEY in result`) distinguishes
# an explicit `None` override from an absent override.
SKIP_POST_TAIL_KEY = "_skip_post_tail"
TAIL_EFFECTIVE_NAME_KEY = "_tail_effective_name"


@dataclass(frozen=True, slots=True)
class DispatchContext:
    """Server-bound dependencies injected into extracted tool handlers."""

    tool_name: str
    port: int | None
    call_rhino: Callable[..., Awaitable[dict[str, Any]]]
    record_gh_to_session: Callable[..., None] | None = None
    verified_instance: dict[str, Any] | None = None
    discovered_instances: list[dict[str, Any]] | None = None


ToolHandler = Callable[[dict[str, Any], DispatchContext], Awaitable[dict[str, Any]]]
SchemaProvider = Callable[[], Iterable[Tool]]

TOOL_HANDLERS: dict[str, ToolHandler] = {}
EXTRACTED_SCHEMA_PROVIDERS: list[SchemaProvider] = []
_REGISTRY_REVISION: int = 0


def registry_revision() -> int:
    """Monotonic counter bumped on handler/schema registry mutations."""
    return _REGISTRY_REVISION


def _validate_tool_name(name: object) -> str:
    if not isinstance(name, str) or not name.strip():
        raise ValueError(f"Tool name must be a non-empty string, got {name!r}")
    return name


def register_handler(*names: str) -> Callable[[ToolHandler], ToolHandler]:
    """Decorator registering an async handler for one or more tool names."""
    if not names:
        raise ValueError("register_handler requires at least one tool name")
    validated = [_validate_tool_name(name) for name in names]
    if len(set(validated)) != len(validated):
        raise ValueError(f"Duplicate tool names in register_handler: {validated!r}")

    def decorator(func: ToolHandler) -> ToolHandler:
        global _REGISTRY_REVISION
        for name in validated:
            if name in TOOL_HANDLERS:
                raise ValueError(f"Duplicate handler registration for tool {name!r}")
        for name in validated:
            TOOL_HANDLERS[name] = func
        _REGISTRY_REVISION += 1
        return func

    return decorator


def register_handlers(mapping: Mapping[str, ToolHandler]) -> None:
    """Register multiple `(tool_name, handler)` entries atomically."""
    global _REGISTRY_REVISION
    validated: list[tuple[str, ToolHandler]] = []
    seen: set[str] = set()
    for raw_name, handler in mapping.items():
        name = _validate_tool_name(raw_name)
        if name in seen or name in TOOL_HANDLERS:
            raise ValueError(f"Duplicate handler registration for tool {name!r}")
        seen.add(name)
        validated.append((name, handler))
    for name, handler in validated:
        TOOL_HANDLERS[name] = handler
    if validated:
        _REGISTRY_REVISION += 1


def register_schema_provider(provider: SchemaProvider) -> SchemaProvider:
    """Register a schema provider callable once (preserving insertion order)."""
    global _REGISTRY_REVISION
    if provider not in EXTRACTED_SCHEMA_PROVIDERS:
        EXTRACTED_SCHEMA_PROVIDERS.append(provider)
        _REGISTRY_REVISION += 1
    return provider


def collect_extracted_schemas() -> list[Tool]:
    """Materialize independent deep copies of schemas from registered providers."""
    schemas: list[Tool] = []
    for provider in EXTRACTED_SCHEMA_PROVIDERS:
        schemas.extend(tool.model_copy(deep=True) for tool in provider())
    return schemas
