"""Shared JSON schema primitives and GH script pin schema constants."""

from __future__ import annotations

import copy
from typing import Any

from ..gh_authoring_contract import GH_SCRIPT_LANGUAGE_CONFIGS as _GH_SCRIPT_LANGUAGE_CONFIGS


def _array_schema(
    item_schema: dict[str, Any],
    description: str,
    *,
    min_items: int | None = None,
    max_items: int | None = None,
    schema_type: str | list[str] = "array",
) -> dict[str, Any]:
    schema: dict[str, Any] = {
        "type": schema_type,
        "items": copy.deepcopy(item_schema),
        "description": description,
    }
    if min_items is not None:
        schema["minItems"] = min_items
    if max_items is not None:
        schema["maxItems"] = max_items
    return schema


def _number_array_schema(
    description: str,
    *,
    min_items: int | None = None,
    max_items: int | None = None,
) -> dict[str, Any]:
    return _array_schema(
        {"type": "number"},
        description,
        min_items=min_items,
        max_items=max_items,
    )


def _integer_array_schema(
    description: str,
    *,
    min_items: int | None = None,
    max_items: int | None = None,
) -> dict[str, Any]:
    return _array_schema(
        {"type": "integer"},
        description,
        min_items=min_items,
        max_items=max_items,
    )


def _point3_schema(description: str) -> dict[str, Any]:
    return _number_array_schema(description, min_items=3, max_items=3)


def _vector3_schema(description: str) -> dict[str, Any]:
    return _number_array_schema(description, min_items=3, max_items=3)


def _point3_list_schema(
    description: str,
    *,
    min_items: int | None = None,
) -> dict[str, Any]:
    return _array_schema(
        {
            "type": "array",
            "items": {"type": "number"},
            "minItems": 3,
            "maxItems": 3,
        },
        description,
        min_items=min_items,
    )


def _string_array_schema(
    description: str,
    *,
    min_items: int | None = None,
) -> dict[str, Any]:
    return _array_schema({"type": "string"}, description, min_items=min_items)


def _object_array_schema(
    description: str,
    *,
    min_items: int | None = None,
) -> dict[str, Any]:
    return _array_schema({"type": "object"}, description, min_items=min_items)


def _color_schema(description: str) -> dict[str, Any]:
    return _array_schema(
        {"type": "integer"},
        description,
        min_items=3,
        max_items=3,
        schema_type=["string", "array", "object"],
    )


def _closed_empty_object_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {},
        "required": [],
        "additionalProperties": False,
    }


def _rookbim_port_schema() -> dict[str, Any]:
    return {"type": "integer", "description": "Specific Rhino port to target."}


def _rookbim_empty_input_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "port": _rookbim_port_schema(),
        },
        "required": [],
        "additionalProperties": False,
    }


_GH_SCRIPT_PIN_OBJECT_SCHEMA = {
    "type": "object",
    "properties": {
        "name": {"type": "string", "description": "Pin name"},
        "type": {
            "type": "string",
            "description": "Optional GH/Rhino type hint used for script wrappers and Chirp generation",
        },
        "nick": {"type": "string", "description": "Optional pin nickname override"},
        "access": {
            "type": "string",
            "enum": ["item", "list", "tree"],
            "description": "Grasshopper access mode",
        },
        "optional": {
            "type": "boolean",
            "description": "Whether an input pin is optional",
        },
        "description": {"type": "string", "description": "Pin description"},
        "hidden": {
            "type": "boolean",
            "description": "Hide the pin on the component UI",
        },
    },
    "required": ["name"],
}

_GH_SCRIPT_PIN_ARRAY_SCHEMA = {
    "type": "array",
    "items": {
        "oneOf": [
            {"type": "string"},
            _GH_SCRIPT_PIN_OBJECT_SCHEMA,
        ]
    },
}

_GH_SCRIPT_PIN_UPDATE_SCHEMA = {
    "type": "object",
    "properties": {
        "index": {"type": "integer", "minimum": 0, "description": "Zero-based pin index"},
        "current_name": {
            "type": "string",
            "description": "Match an existing pin by its current name or nickname",
        },
        "name": {"type": "string", "description": "New pin name"},
        "type": {
            "type": "string",
            "description": "Optional GH/Rhino type hint metadata to retain alongside the pin",
        },
        "nick": {"type": "string", "description": "New pin nickname"},
        "access": {
            "type": "string",
            "enum": ["item", "list", "tree"],
            "description": "Grasshopper access mode",
        },
        "optional": {"type": "boolean", "description": "Whether the input pin is optional"},
        "description": {"type": "string", "description": "Pin description"},
        "hidden": {"type": "boolean", "description": "Hide the pin on the component UI"},
    },
}

_GH_SCRIPT_VALID_LANGUAGES: tuple[str, ...] = tuple(_GH_SCRIPT_LANGUAGE_CONFIGS.keys())
