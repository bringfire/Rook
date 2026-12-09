"""Portable GraphRoots Schema v2 constants and snapshot helpers."""

from __future__ import annotations

import json
import uuid
from typing import Any

ORIGIN_GRASSHOPPER = "grasshopper"
ORIGIN_DYNAMO = "dynamo"
ORIGIN_GRAPHROOTS = "graphroots"

SUPPORTED_IMPORT_ORIGINS = frozenset({ORIGIN_GRASSHOPPER, ORIGIN_DYNAMO})

KNOWN_KINDS = frozenset({"Operator", "Parameter", "Group", "Annotation", "Cluster"})
KNOWN_DIRECTIONS = frozenset({"In", "Out", "Both"})

MAX_DENSE_GRAPH_ENTITIES = 100_000
DEFAULT_MAX_PAGE_BYTES = 524_288

DOCUMENT_VERSION_NAMESPACE = uuid.UUID("65ba840b-4fc0-4ec0-86d4-cf9226b23895")
CLUSTER_VERSION_NAMESPACE = uuid.UUID("e375a37e-75cd-4384-9506-ba3ff670a199")
ARTIFACT_VERSION_NAMESPACE = uuid.UUID("7d5f47f2-1c29-42b0-9f5c-09b38df2a8d1")
PROVENANCE_ARTIFACT_NAMESPACE = uuid.UUID("a4f78b56-4d87-4d6d-9b72-52d4f63b1e44")
PROVENANCE_USER_STRING_KEY = "rook.provenance.v1"

WELL_KNOWN_CLUSTER_VERSION_ID = "gh.clusterVersionId"
WELL_KNOWN_CLUSTER_PARAM_MAP = "gh.clusterParamMap"
WELL_KNOWN_CLUSTER_SOURCE_PORT_ID = "gh.clusterSourcePortId"
WELL_KNOWN_CLUSTER_TARGET_PORT_ID = "gh.clusterTargetPortId"

ALL_SNAPSHOT_SECTIONS: tuple[str, ...] = (
    "documents",
    "nodes",
    "ports",
    "edges",
    "groupMemberships",
    "nests",
    "libraries",
    "libraryVersions",
    "nodeTypes",
    "usedBy",
)


def empty_snapshot() -> dict[str, list[dict[str, Any]]]:
    return {section: [] for section in ALL_SNAPSHOT_SECTIONS}


def normalize_snapshot_dict(raw: dict[str, Any]) -> dict[str, list[dict[str, Any]]]:
    """Ensure all 10 ImportSnapshot sections exist as lists without dropping fields."""
    if not isinstance(raw, dict):
        raise ValueError("ImportSnapshot must be a JSON object.")
    out: dict[str, list[dict[str, Any]]] = {}
    for section in ALL_SNAPSHOT_SECTIONS:
        val = raw.get(section)
        if val is None:
            out[section] = []
        elif isinstance(val, list):
            out[section] = list(val)
        else:
            raise ValueError(f"ImportSnapshot.{section} must be a JSON array.")
    return out


def compute_artifact_id(execution_id: str | uuid.UUID, rhino_object_guid: str | uuid.UUID) -> str:
    """Compute deterministic artifact UUIDv5 matching C# ProvenanceStamp.ComputeArtifactId."""
    exec_norm = str(uuid.UUID(str(execution_id)))
    obj_norm = str(uuid.UUID(str(rhino_object_guid)))
    return str(uuid.uuid5(PROVENANCE_ARTIFACT_NAMESPACE, f"{exec_norm}:{obj_norm}"))


def parse_provenance_stamp(raw_json: str | None) -> dict[str, Any] | None:
    """Parse rook.provenance.v1 JSON pointer safely, returning normalized dict or None."""
    if not isinstance(raw_json, str) or not raw_json.strip():
        return None
    try:
        obj = json.loads(raw_json)
    except ValueError:
        return None
    if not isinstance(obj, dict) or obj.get("v") != 1:
        return None
    normalized: dict[str, Any] = {"v": 1}
    for key in ("doc", "ver", "exec", "aid"):
        val = obj.get(key)
        if not isinstance(val, str) or not val.strip():
            return None
        try:
            parsed = uuid.UUID(val)
        except ValueError:
            return None
        if parsed == uuid.UUID(int=0):
            return None
        normalized[key] = str(parsed)
    for opt_guid in ("node", "port"):
        val = obj.get(opt_guid)
        if isinstance(val, str) and val.strip():
            normalized[opt_guid] = val
    for opt_str in ("path", "bk"):
        val = obj.get(opt_str)
        if isinstance(val, str):
            normalized[opt_str] = val
    idx = obj.get("idx")
    if isinstance(idx, int) and not isinstance(idx, bool):
        normalized["idx"] = idx
    return normalized
