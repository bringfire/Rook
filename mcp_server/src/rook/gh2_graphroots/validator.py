"""GraphRoots Schema v2 validator, UUIDv5 helpers, and GraphQL encoder matching GraphRootsApi."""

from __future__ import annotations

import hashlib
import re
import uuid
from typing import Any

from .models import (
    ALL_SNAPSHOT_SECTIONS,
    KNOWN_DIRECTIONS,
    KNOWN_KINDS,
    MAX_DENSE_GRAPH_ENTITIES,
    ORIGIN_DYNAMO,
    ORIGIN_GRAPHROOTS,
    ORIGIN_GRASSHOPPER,
    SUPPORTED_IMPORT_ORIGINS,
)

_KEY_RE = re.compile(r"^[a-z][a-z0-9]*\.[A-Za-z0-9][A-Za-z0-9._-]*$")

_RESERVED_EXTENSION_NAMES = frozenset({
    "schemaversion",
    "createdat",
    "updatedat",
    "elementid",
    "labels",
    "type",
    "startnodeelementid",
    "endnodeelementid",
    "extensions",
})

_CORE_PROPERTY_NAMES: dict[str, frozenset[str]] = {
    "Document": frozenset({
        "documentid", "versionid", "origin", "filename", "filepath", "isnested",
        "filecreationtimeutc", "filelastwritetimeutc", "committed",
    }) | _RESERVED_EXTENSION_NAMES,
    "Node": frozenset({
        "versionid", "nodeid", "origin", "typeid", "name", "nickname", "kind",
        "locked", "x", "y", "source", "language", "text",
    }) | _RESERVED_EXTENSION_NAMES,
    "Port": frozenset({
        "versionid", "portid", "name", "direction", "access",
    }) | _RESERVED_EXTENSION_NAMES,
    "Edge": frozenset({
        "versionid", "sourceportid", "targetportid", "sourcename", "targetname",
    }) | _RESERVED_EXTENSION_NAMES,
    "Library": frozenset({
        "origin", "libraryid", "name", "author",
    }) | _RESERVED_EXTENSION_NAMES,
    "LibraryVersion": frozenset({
        "origin", "libraryid", "version", "assemblyversion", "name", "author",
    }) | _RESERVED_EXTENSION_NAMES,
    "NodeType": frozenset({
        "origin", "typeid", "name",
    }) | _RESERVED_EXTENSION_NAMES,
}


class GraphRootsValidationError(ValueError):
    """Structured GraphRoots validation failure."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message

    @classmethod
    def invalid_argument(cls, message: str) -> "GraphRootsValidationError":
        return cls("invalid_argument", message)

    @classmethod
    def result_too_large(cls, message: str) -> "GraphRootsValidationError":
        return cls("result_too_large", message)


def uuid5_bytes(namespace: uuid.UUID, name_bytes: bytes) -> str:
    """RFC 4122 SHA-1 UUIDv5 matching GraphRootsApi Uuid5.Generate."""
    digest = hashlib.sha1(namespace.bytes + name_bytes).digest()[:16]
    return str(uuid.UUID(bytes=digest, version=5))


def uuid5_text(namespace: uuid.UUID, name: str) -> str:
    return uuid5_bytes(namespace, name.encode("utf-8"))


class ExtensionPropertiesValidator:
    """Exact Python parity with GraphRoots.GraphDb.DbExtensionProperties."""

    @staticmethod
    def core_property_names(entity_type: str) -> frozenset[str]:
        if entity_type not in _CORE_PROPERTY_NAMES:
            raise ValueError(f"Unknown GraphRoots entity type '{entity_type}'.")
        return _CORE_PROPERTY_NAMES[entity_type]

    @staticmethod
    def is_valid_key(key: object) -> bool:
        return isinstance(key, str) and bool(key.strip()) and bool(_KEY_RE.match(key))

    @classmethod
    def validate_key(cls, key: object, core_names: frozenset[str] | None = None) -> None:
        if not cls.is_valid_key(key):
            raise GraphRootsValidationError.invalid_argument(
                f"Extension key '{key}' must match 'prefix.localName' with a lowercase namespace (e.g. gh.componentGuid)."
            )
        assert isinstance(key, str)
        local_name = key.rsplit(".", 1)[-1]
        if core_names is not None and (key.lower() in core_names or local_name.lower() in core_names):
            raise GraphRootsValidationError.invalid_argument(
                f"Extension key '{key}' collides with a core property name."
            )

    @classmethod
    def normalize_value(cls, value: Any) -> Any:
        if isinstance(value, bool):
            return value
        if isinstance(value, str):
            return value
        if isinstance(value, (int, float)):
            return float(value)
        if isinstance(value, uuid.UUID):
            return str(value)
        if isinstance(value, dict):
            raise GraphRootsValidationError.invalid_argument(
                "Extension values cannot be JSON objects; use a scalar or an array of scalars."
            )
        if isinstance(value, (list, tuple)):
            out: list[Any] = []
            for item in value:
                if item is None:
                    raise GraphRootsValidationError.invalid_argument("Extension arrays cannot contain null.")
                if isinstance(item, (dict, list, tuple)):
                    raise GraphRootsValidationError.invalid_argument(
                        "Extension arrays cannot contain nested objects or arrays."
                    )
                out.append(cls.normalize_value(item))
            return out
        raise GraphRootsValidationError.invalid_argument(
            f"Unsupported extension value type '{type(value).__name__}'."
        )

    @classmethod
    def validate_and_flatten(
        cls,
        extensions: dict[str, Any] | None,
        entity_type: str,
    ) -> dict[str, Any]:
        if not extensions:
            return {}
        if not isinstance(extensions, dict):
            raise GraphRootsValidationError.invalid_argument("Extensions must be a JSON object.")
        core_names = cls.core_property_names(entity_type)
        flat: dict[str, Any] = {}
        for k, v in extensions.items():
            cls.validate_key(k, core_names)
            if v is None:
                continue
            flat[k] = cls.normalize_value(v)
        return flat


def _is_nonempty_str(val: Any) -> bool:
    return isinstance(val, str) and bool(val.strip())


def _require_id(val: Any, label: str) -> str:
    if not _is_nonempty_str(val):
        raise GraphRootsValidationError.invalid_argument(f"{label} is required.")
    return val


def _require_uuid(val: Any, label: str) -> str:
    if not isinstance(val, str) or not val.strip():
        raise GraphRootsValidationError.invalid_argument(f"{label} must be a UUID.")
    try:
        parsed = uuid.UUID(val)
    except ValueError as exc:
        raise GraphRootsValidationError.invalid_argument(f"{label} must be a UUID.") from exc
    if parsed.int == 0:
        raise GraphRootsValidationError.invalid_argument(f"{label} must be a non-empty UUID.")
    return str(parsed)


def _require_import_origin(val: Any, label: str) -> str:
    if isinstance(val, str) and val in SUPPORTED_IMPORT_ORIGINS:
        return val
    raise GraphRootsValidationError.invalid_argument(f"{label} must be grasshopper or dynamo.")


def _require_unique(keys: list[str], label: str) -> None:
    seen: set[str] = set()
    for key in keys:
        if key in seen:
            raise GraphRootsValidationError.invalid_argument(f"Duplicate {label} '{key}'.")
        seen.add(key)


class ImportSnapshotValidator:
    """Complete Python parity with GraphRoots.GraphDb.ImportSnapshotValidator."""

    @staticmethod
    def validate(snapshot: dict[str, Any]) -> None:
        if not isinstance(snapshot, dict):
            raise GraphRootsValidationError.invalid_argument("Snapshot must be a JSON object.")

        sections: dict[str, list[dict[str, Any]]] = {}
        for sec in ALL_SNAPSHOT_SECTIONS:
            val = snapshot.get(sec)
            sections[sec] = val if isinstance(val, list) else []

        documents = sections["documents"]
        nodes = sections["nodes"]
        ports = sections["ports"]
        edges = sections["edges"]
        memberships = sections["groupMemberships"]
        nests = sections["nests"]
        libraries = sections["libraries"]
        library_versions = sections["libraryVersions"]
        node_types = sections["nodeTypes"]
        used_by = sections["usedBy"]

        entity_count = len(nodes) + len(ports) + len(edges)
        if entity_count > MAX_DENSE_GRAPH_ENTITIES:
            raise GraphRootsValidationError.result_too_large(
                f"Import snapshot has {entity_count} nodes, ports, and edges; the limit is {MAX_DENSE_GRAPH_ENTITIES}."
            )

        roots = [d for d in documents if d.get("isNested") is not True]
        if len(roots) != 1:
            raise GraphRootsValidationError.invalid_argument(
                "importSnapshot requires exactly one root document (isNested != true)."
            )

        def doc_key(d_id: Any, v_id: str) -> str:
            return f"{d_id}\x1f{v_id}"

        def node_key(v_id: str, n_id: Any) -> str:
            return f"{v_id}\x1f{n_id}"

        def port_key(v_id: str, p_id: Any) -> str:
            return f"{v_id}\x1f{p_id}"

        def edge_key(v_id: str, s_id: Any, t_id: Any) -> str:
            return f"{v_id}\x1f{s_id}\x1f{t_id}"

        def lib_key(origin: Any, lib_id: Any) -> str:
            return f"{origin}\x1f{lib_id}"

        def lv_key(origin: Any, lib_id: Any, ver: Any, asm: Any) -> str:
            return f"{origin}\x1f{lib_id}\x1f{ver}\x1f{asm or ''}"

        def nt_key(origin: Any, type_id: Any) -> str:
            return f"{origin}\x1f{type_id}"

        doc_ver_by_idx: list[str] = [_require_uuid(d.get("versionId"), "documents.versionId") for d in documents]
        node_ver_by_idx: list[str] = [_require_uuid(n.get("versionId"), "nodes.versionId") for n in nodes]
        port_ver_by_idx: list[str] = [_require_uuid(p.get("versionId"), "ports.versionId") for p in ports]
        edge_ver_by_idx: list[str] = [_require_uuid(e.get("versionId"), "edges.versionId") for e in edges]

        doc_key_list = [doc_key(d.get("documentId", ""), doc_ver_by_idx[i]) for i, d in enumerate(documents)]
        node_key_list = [node_key(node_ver_by_idx[i], n.get("nodeId", "")) for i, n in enumerate(nodes)]
        port_key_list = [port_key(port_ver_by_idx[i], p.get("portId", "")) for i, p in enumerate(ports)]
        edge_key_list = [
            edge_key(edge_ver_by_idx[i], e.get("sourcePortId", ""), e.get("targetPortId", ""))
            for i, e in enumerate(edges)
        ]
        lib_key_list = [lib_key(l.get("origin", ""), l.get("libraryId", "")) for l in libraries]
        lv_key_list = [
            lv_key(v.get("origin", ""), v.get("libraryId", ""), v.get("version", ""), v.get("assemblyVersion"))
            for v in library_versions
        ]
        nt_key_list = [nt_key(t.get("origin", ""), t.get("typeId", "")) for t in node_types]

        _require_unique(doc_key_list, "documents")
        _require_unique(node_key_list, "nodes")
        _require_unique(port_key_list, "ports")
        _require_unique(edge_key_list, "edges")
        _require_unique(lib_key_list, "libraries")
        _require_unique(lv_key_list, "libraryVersions")
        _require_unique(nt_key_list, "nodeTypes")

        doc_keys = set(doc_key_list)
        node_keys = set(node_key_list)
        port_keys = set(port_key_list)
        lib_keys = set(lib_key_list)
        lv_keys = set(lv_key_list)
        nt_keys = set(nt_key_list)
        node_by_key = dict(zip(node_key_list, nodes))

        for i, doc in enumerate(documents):
            _require_id(doc.get("documentId"), "documents.documentId")
            _require_import_origin(doc.get("origin"), "documents.origin")
            ExtensionPropertiesValidator.validate_and_flatten(doc.get("extensions"), "Document")

        for i, node in enumerate(nodes):
            d_id = _require_id(node.get("documentId"), "nodes.documentId")
            v_id = node_ver_by_idx[i]
            n_id = _require_id(node.get("nodeId"), "nodes.nodeId")
            origin = _require_import_origin(node.get("origin"), "nodes.origin")
            t_id = _require_id(node.get("typeId"), "nodes.typeId")
            if doc_key(d_id, v_id) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"Node '{n_id}' references unknown document '{d_id}' version '{v_id}'."
                )
            kind = node.get("kind")
            if kind is not None and kind != "" and kind not in KNOWN_KINDS:
                raise GraphRootsValidationError.invalid_argument(f"Unknown node kind '{kind}'.")
            if nt_key(origin, t_id) not in nt_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"Node '{n_id}' references unknown node type '{t_id}'."
                )
            ExtensionPropertiesValidator.validate_and_flatten(node.get("extensions"), "Node")

        for i, port in enumerate(ports):
            d_id = _require_id(port.get("documentId"), "ports.documentId")
            v_id = port_ver_by_idx[i]
            n_id = _require_id(port.get("nodeId"), "ports.nodeId")
            p_id = _require_id(port.get("portId"), "ports.portId")
            if doc_key(d_id, v_id) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"Port '{p_id}' references unknown document '{d_id}' version '{v_id}'."
                )
            if node_key(v_id, n_id) not in node_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"Port '{p_id}' references unknown node '{n_id}'."
                )
            direction = port.get("direction")
            if direction is not None and direction != "" and direction not in KNOWN_DIRECTIONS:
                raise GraphRootsValidationError.invalid_argument(f"Unknown port direction '{direction}'.")
            ExtensionPropertiesValidator.validate_and_flatten(port.get("extensions"), "Port")

        for i, edge in enumerate(edges):
            d_id = _require_id(edge.get("documentId"), "edges.documentId")
            v_id = edge_ver_by_idx[i]
            s_id = _require_id(edge.get("sourcePortId"), "edges.sourcePortId")
            t_id = _require_id(edge.get("targetPortId"), "edges.targetPortId")
            if s_id == t_id:
                raise GraphRootsValidationError.invalid_argument("edges cannot wire a port to itself.")
            if doc_key(d_id, v_id) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"Edge '{s_id}->{t_id}' references unknown document '{d_id}' version '{v_id}'."
                )
            if port_key(v_id, s_id) not in port_keys:
                raise GraphRootsValidationError.invalid_argument(f"Edge source port '{s_id}' was not found.")
            if port_key(v_id, t_id) not in port_keys:
                raise GraphRootsValidationError.invalid_argument(f"Edge target port '{t_id}' was not found.")
            ExtensionPropertiesValidator.validate_and_flatten(edge.get("extensions"), "Edge")

        for m in memberships:
            v_id = _require_uuid(m.get("versionId"), "groupMemberships.versionId")
            m_id = _require_id(m.get("memberNodeId"), "groupMemberships.memberNodeId")
            g_id = _require_id(m.get("groupNodeId"), "groupMemberships.groupNodeId")
            if m_id == g_id:
                raise GraphRootsValidationError.invalid_argument("A node cannot be a member of itself.")
            if node_key(v_id, m_id) not in node_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"groupMemberships member '{m_id}' was not found."
                )
            grp = node_by_key.get(node_key(v_id, g_id))
            if grp is None:
                raise GraphRootsValidationError.invalid_argument(
                    f"groupMemberships group '{g_id}' was not found."
                )
            if grp.get("kind") != "Group":
                raise GraphRootsValidationError.invalid_argument(
                    f"groupMemberships group '{g_id}' must have kind GROUP."
                )

        for nest in nests:
            pd = _require_id(nest.get("parentDocumentId"), "nests.parentDocumentId")
            pv = _require_uuid(nest.get("parentVersionId"), "nests.parentVersionId")
            cd = _require_id(nest.get("childDocumentId"), "nests.childDocumentId")
            cv = _require_uuid(nest.get("childVersionId"), "nests.childVersionId")
            if doc_key(pd, pv) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"nests parent '{pd}' version '{pv}' was not found."
                )
            if doc_key(cd, cv) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"nests child '{cd}' version '{cv}' was not found."
                )

        for lib in libraries:
            _require_import_origin(lib.get("origin"), "libraries.origin")
            _require_id(lib.get("libraryId"), "libraries.libraryId")
            ExtensionPropertiesValidator.validate_and_flatten(lib.get("extensions"), "Library")

        for ver in library_versions:
            origin = _require_import_origin(ver.get("origin"), "libraryVersions.origin")
            lib_id = _require_id(ver.get("libraryId"), "libraryVersions.libraryId")
            _require_id(ver.get("version"), "libraryVersions.version")
            if lib_key(origin, lib_id) not in lib_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"LibraryVersion '{lib_id}' references unknown library."
                )
            ExtensionPropertiesValidator.validate_and_flatten(ver.get("extensions"), "LibraryVersion")

        for nt in node_types:
            origin = _require_import_origin(nt.get("origin"), "nodeTypes.origin")
            t_id = _require_id(nt.get("typeId"), "nodeTypes.typeId")
            lib_id = nt.get("libraryId")
            if _is_nonempty_str(lib_id):
                ver = _require_id(nt.get("version"), "nodeTypes.version")
                if lv_key(origin, lib_id, ver, nt.get("assemblyVersion")) not in lv_keys:
                    raise GraphRootsValidationError.invalid_argument(
                        f"NodeType '{t_id}' references unknown library version '{lib_id}'."
                    )
            elif _is_nonempty_str(nt.get("version")) or _is_nonempty_str(nt.get("assemblyVersion")):
                raise GraphRootsValidationError.invalid_argument(
                    f"NodeType '{t_id}' library version fields require libraryId."
                )
            ExtensionPropertiesValidator.validate_and_flatten(nt.get("extensions"), "NodeType")

        for link in used_by:
            origin = _require_import_origin(link.get("origin"), "usedBy.origin")
            lib_id = _require_id(link.get("libraryId"), "usedBy.libraryId")
            ver = _require_id(link.get("version"), "usedBy.version")
            d_id = _require_id(link.get("documentId"), "usedBy.documentId")
            v_id = _require_uuid(link.get("versionId"), "usedBy.versionId")
            if lv_key(origin, lib_id, ver, link.get("assemblyVersion")) not in lv_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"usedBy references unknown library version '{lib_id}'."
                )
            if doc_key(d_id, v_id) not in doc_keys:
                raise GraphRootsValidationError.invalid_argument(
                    f"usedBy references unknown document '{d_id}' version '{v_id}'."
                )


class GraphQlSnapshotEncoder:
    """Encode portable ImportSnapshot JSON dict to GraphRootsApi GraphQL ImportSnapshotInput."""

    @staticmethod
    def _origin(origin: str) -> str:
        mapping = {
            ORIGIN_GRASSHOPPER: "GRASSHOPPER",
            ORIGIN_DYNAMO: "DYNAMO",
            ORIGIN_GRAPHROOTS: "GRAPHROOTS",
        }
        if origin not in mapping:
            raise GraphRootsValidationError.invalid_argument(f"Unknown origin '{origin}'.")
        return mapping[origin]

    @staticmethod
    def _kind(kind: str) -> str:
        mapping = {
            "Operator": "OPERATOR",
            "Parameter": "PARAMETER",
            "Group": "GROUP",
            "Annotation": "ANNOTATION",
            "Cluster": "CLUSTER",
        }
        if kind not in mapping:
            raise GraphRootsValidationError.invalid_argument(f"Unknown kind '{kind}'.")
        return mapping[kind]

    @staticmethod
    def _direction(direction: str) -> str:
        mapping = {"In": "IN", "Out": "OUT", "Both": "BOTH"}
        if direction not in mapping:
            raise GraphRootsValidationError.invalid_argument(f"Unknown direction '{direction}'.")
        return mapping[direction]

    @staticmethod
    def _set_if_nonempty(dst: dict[str, Any], key: str, value: Any) -> None:
        if isinstance(value, str) and value != "":
            dst[key] = value

    @staticmethod
    def _set_extensions(dst: dict[str, Any], exts: dict[str, Any] | None, entity_type: str) -> None:
        flat = ExtensionPropertiesValidator.validate_and_flatten(exts, entity_type)
        if flat:
            dst["extensions"] = [{"key": k, "equals": v} for k, v in flat.items()]

    @classmethod
    def encode(cls, snapshot: dict[str, Any]) -> dict[str, list[dict[str, Any]]]:
        ImportSnapshotValidator.validate(snapshot)

        def enc_doc(d: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "documentId": d["documentId"],
                "versionId": str(uuid.UUID(d["versionId"])),
                "origin": cls._origin(d["origin"]),
            }
            cls._set_if_nonempty(m, "fileName", d.get("fileName"))
            cls._set_if_nonempty(m, "filePath", d.get("filePath"))
            if d.get("isNested") is not None:
                m["isNested"] = bool(d["isNested"])
            cls._set_if_nonempty(m, "fileCreationTimeUtc", d.get("fileCreationTimeUtc"))
            cls._set_if_nonempty(m, "fileLastWriteTimeUtc", d.get("fileLastWriteTimeUtc"))
            cls._set_extensions(m, d.get("extensions"), "Document")
            return m

        def enc_node(n: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "documentId": n["documentId"],
                "versionId": str(uuid.UUID(n["versionId"])),
                "nodeId": n["nodeId"],
                "origin": cls._origin(n["origin"]),
            }
            cls._set_if_nonempty(m, "typeId", n.get("typeId"))
            cls._set_if_nonempty(m, "name", n.get("name"))
            cls._set_if_nonempty(m, "nickName", n.get("nickName"))
            if _is_nonempty_str(n.get("kind")):
                m["kind"] = cls._kind(n["kind"])
            if n.get("locked") is not None:
                m["locked"] = bool(n["locked"])
            if n.get("x") is not None:
                m["x"] = float(n["x"])
            if n.get("y") is not None:
                m["y"] = float(n["y"])
            cls._set_if_nonempty(m, "source", n.get("source"))
            cls._set_if_nonempty(m, "language", n.get("language"))
            cls._set_if_nonempty(m, "text", n.get("text"))
            cls._set_extensions(m, n.get("extensions"), "Node")
            return m

        def enc_port(p: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "documentId": p["documentId"],
                "versionId": str(uuid.UUID(p["versionId"])),
                "nodeId": p["nodeId"],
                "portId": p["portId"],
            }
            cls._set_if_nonempty(m, "name", p.get("name"))
            if _is_nonempty_str(p.get("direction")):
                m["direction"] = cls._direction(p["direction"])
            cls._set_if_nonempty(m, "access", p.get("access"))
            cls._set_extensions(m, p.get("extensions"), "Port")
            return m

        def enc_edge(e: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "documentId": e["documentId"],
                "versionId": str(uuid.UUID(e["versionId"])),
                "sourcePortId": e["sourcePortId"],
                "targetPortId": e["targetPortId"],
            }
            cls._set_if_nonempty(m, "sourceName", e.get("sourceName"))
            cls._set_if_nonempty(m, "targetName", e.get("targetName"))
            cls._set_extensions(m, e.get("extensions"), "Edge")
            return m

        def enc_membership(gm: dict[str, Any]) -> dict[str, Any]:
            return {
                "versionId": str(uuid.UUID(gm["versionId"])),
                "memberNodeId": gm["memberNodeId"],
                "groupNodeId": gm["groupNodeId"],
            }

        def enc_nest(ns: dict[str, Any]) -> dict[str, Any]:
            return {
                "parentDocumentId": ns["parentDocumentId"],
                "parentVersionId": str(uuid.UUID(ns["parentVersionId"])),
                "childDocumentId": ns["childDocumentId"],
                "childVersionId": str(uuid.UUID(ns["childVersionId"])),
            }

        def enc_lib(lb: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "origin": cls._origin(lb["origin"]),
                "libraryId": lb["libraryId"],
            }
            cls._set_if_nonempty(m, "name", lb.get("name"))
            cls._set_if_nonempty(m, "author", lb.get("author"))
            cls._set_extensions(m, lb.get("extensions"), "Library")
            return m

        def enc_lv(lv: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "origin": cls._origin(lv["origin"]),
                "libraryId": lv["libraryId"],
                "version": lv["version"],
            }
            cls._set_if_nonempty(m, "assemblyVersion", lv.get("assemblyVersion"))
            cls._set_if_nonempty(m, "name", lv.get("name"))
            cls._set_if_nonempty(m, "author", lv.get("author"))
            cls._set_extensions(m, lv.get("extensions"), "LibraryVersion")
            return m

        def enc_nt(nt: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "origin": cls._origin(nt["origin"]),
                "typeId": nt["typeId"],
            }
            cls._set_if_nonempty(m, "name", nt.get("name"))
            cls._set_if_nonempty(m, "libraryId", nt.get("libraryId"))
            cls._set_if_nonempty(m, "version", nt.get("version"))
            cls._set_if_nonempty(m, "assemblyVersion", nt.get("assemblyVersion"))
            cls._set_extensions(m, nt.get("extensions"), "NodeType")
            return m

        def enc_ub(ub: dict[str, Any]) -> dict[str, Any]:
            m: dict[str, Any] = {
                "origin": cls._origin(ub["origin"]),
                "libraryId": ub["libraryId"],
                "version": ub["version"],
                "documentId": ub["documentId"],
                "versionId": str(uuid.UUID(ub["versionId"])),
            }
            cls._set_if_nonempty(m, "assemblyVersion", ub.get("assemblyVersion"))
            return m

        return {
            "documents": [enc_doc(d) for d in (snapshot.get("documents") or [])],
            "nodes": [enc_node(n) for n in (snapshot.get("nodes") or [])],
            "ports": [enc_port(p) for p in (snapshot.get("ports") or [])],
            "edges": [enc_edge(e) for e in (snapshot.get("edges") or [])],
            "groupMemberships": [enc_membership(gm) for gm in (snapshot.get("groupMemberships") or [])],
            "nests": [enc_nest(ns) for ns in (snapshot.get("nests") or [])],
            "libraries": [enc_lib(lb) for lb in (snapshot.get("libraries") or [])],
            "libraryVersions": [enc_lv(lv) for lv in (snapshot.get("libraryVersions") or [])],
            "nodeTypes": [enc_nt(nt) for nt in (snapshot.get("nodeTypes") or [])],
            "usedBy": [enc_ub(ub) for ub in (snapshot.get("usedBy") or [])],
        }
