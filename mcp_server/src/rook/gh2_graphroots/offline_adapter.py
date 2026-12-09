"""Clean-room offline .ghz topology -> GraphRoots v2 ImportSnapshot adapter (no Rhino required)."""

from __future__ import annotations

import base64
import decimal
import hashlib
import json
import math
import struct
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from rook.gh2_index.contracts import ensure_gh2_imports, load_contracts

from .models import (
    CLUSTER_VERSION_NAMESPACE,
    DOCUMENT_VERSION_NAMESPACE,
    ORIGIN_GRASSHOPPER,
    WELL_KNOWN_CLUSTER_PARAM_MAP,
    WELL_KNOWN_CLUSTER_SOURCE_PORT_ID,
    WELL_KNOWN_CLUSTER_TARGET_PORT_ID,
    WELL_KNOWN_CLUSTER_VERSION_ID,
)
from .validator import ImportSnapshotValidator

_ZERO_GUID = "00000000-0000-0000-0000-000000000000"


def _uuid5_bytes(namespace: uuid.UUID, payload: bytes) -> str:
    digest = hashlib.sha1(namespace.bytes + payload).digest()
    raw = bytearray(digest[:16])
    raw[6] = (raw[6] & 0x0F) | 0x50
    raw[8] = (raw[8] & 0x3F) | 0x80
    return str(uuid.UUID(bytes=bytes(raw)))


def _hash_utf8_or_empty(text: str | None) -> str:
    if not text:
        return ""
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _canon_double_hex(val: float | None) -> str:
    if val is None:
        return ""
    f = float(val)
    if f == 0.0:
        f = 0.0
    return struct.pack(">d", f).hex()


def _hash_portable_widget_state(obj_el: dict[str, Any]) -> str:
    w_el = obj_el.get("widget")
    if not isinstance(w_el, dict):
        return ""
    kind = w_el.get("kind")
    if kind == "slider":
        low = _canon_double_hex(_decode_decimal96_hex(w_el.get("lower_hex")))
        upp = _canon_double_hex(_decode_decimal96_hex(w_el.get("upper_hex")))
        val = _canon_double_hex(_decode_decimal96_hex(w_el.get("value_hex")))
        return hashlib.sha256(f"slider:{low}:{upp}:{val}".encode("utf-8")).hexdigest()
    if kind == "panel":
        txt = "\n".join(str(x) for x in (w_el.get("lines") or []))
        return hashlib.sha256(f"panel:{txt}".encode("utf-8")).hexdigest()
    if kind == "toggle":
        val = w_el.get("value")
        if isinstance(val, bool):
            return hashlib.sha256(("toggle:1" if val else "toggle:0").encode("utf-8")).hexdigest()
        return ""
    if kind == "colour_swatch":
        hex_str = _decode_colour_portable_rgba_hex(w_el)
        if not hex_str:
            return ""
        return hashlib.sha256(f"colour:{hex_str.strip().upper()}".encode("utf-8")).hexdigest()
    return ""


def _hash_portable_modifiers(mods: Any) -> str:
    if not isinstance(mods, dict):
        return ""
    graft = bool(mods.get("graft"))
    flatten = bool(mods.get("flatten"))
    simplify = bool(mods.get("simplify"))
    reverse = bool(mods.get("reverse"))
    remove_nulls = bool(mods.get("remove_nulls"))
    remove_empty_twigs = bool(mods.get("remove_empty_twigs"))
    remove_invalid_items = bool(mods.get("remove_invalid_items"))
    sort = bool(mods.get("sort"))
    expr_enabled = bool(mods.get("expression_enabled"))
    expr_text = mods.get("expression_text")
    if not isinstance(expr_text, str) or expr_text == "":
        expr_text = None
    has_expr_text = bool(expr_text)
    if not (graft or flatten or simplify or reverse or remove_nulls or remove_empty_twigs or remove_invalid_items or sort or has_expr_text):
        return ""
    effective_expr_enabled = bool(expr_enabled and has_expr_text)
    raw = (
        f"g={1 if graft else 0};f={1 if flatten else 0};s={1 if simplify else 0};r={1 if reverse else 0};"
        f"rn={1 if remove_nulls else 0};re={1 if remove_empty_twigs else 0};ri={1 if remove_invalid_items else 0};"
        f"so={1 if sort else 0};ee={1 if effective_expr_enabled else 0};et={_hash_utf8_or_empty(expr_text)}"
    )
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()


def _compute_portable_cluster_version_id(
    d_el: dict[str, Any],
    resolve_child_ver_fn: Any,
) -> str:
    """
    Compute shared Cluster VersionId matching C# CanonicalVersionHasher.ComputePortableClusterVersionId byte-for-byte.
    """
    raw_objs = d_el.get("objects") or []
    doc_obj_ids = {str(o.get("id") or "") for o in raw_objs if isinstance(o, dict)}

    nodes_list: list[dict[str, Any]] = []
    ports_list: list[dict[str, Any]] = []
    groups_list: list[dict[str, Any]] = []

    for obj_el in raw_objs:
        if not isinstance(obj_el, dict):
            continue
        node_id = str(obj_el.get("id") or "")
        type_id = str(obj_el.get("type_id") or "")
        kind = str(obj_el.get("kind") or "Operator")
        node_name = obj_el.get("name")
        raw_nick = obj_el.get("nick_name")
        node_nick = raw_nick if isinstance(raw_nick, str) and raw_nick.strip() else None
        locked = bool(obj_el.get("locked"))
        hidden = bool(obj_el.get("hidden"))
        widget_sha = _hash_portable_widget_state(obj_el)

        script_source: str | None = None
        script_lang: str | None = None
        sc_el = obj_el.get("script")
        if isinstance(sc_el, dict):
            script_lang = sc_el.get("language")
            src_b64 = sc_el.get("source_base64")
            if isinstance(src_b64, str):
                try:
                    script_source = base64.b64decode(src_b64.encode("ascii"), validate=True).decode("utf-8")
                except (ValueError, UnicodeDecodeError):
                    script_source = src_b64

        child_ver = ""
        cl_el = obj_el.get("cluster")
        if isinstance(cl_el, dict):
            inner_path = str(cl_el.get("inner_doc") or "")
            if inner_path:
                resolved_child = resolve_child_ver_fn(inner_path)
                if resolved_child:
                    child_ver = resolved_child

        if script_source is None:
            source_sha = ""
        else:
            source_sha = hashlib.sha256(script_source.encode("utf-8")).hexdigest()

        nodes_list.append(
            {
                "clusterVersionId": child_ver,
                "hidden": hidden,
                "kind": kind,
                "language": script_lang or "",
                "locked": locked,
                "nameSha256": _hash_utf8_or_empty(node_name if isinstance(node_name, str) else None),
                "nickNameSha256": _hash_utf8_or_empty(node_nick),
                "nodeId": node_id,
                "sourceSha256": source_sha,
                "typeId": type_id,
                "widgetStateSha256": widget_sha,
            }
        )

        gr_el = obj_el.get("group")
        if isinstance(gr_el, dict):
            raw_mids = [m for m in (gr_el.get("member_ids") or []) if isinstance(m, str) and m and m != node_id and m in doc_obj_ids]
            groups_list.append(
                {
                    "groupNodeId": node_id,
                    "memberIds": sorted(set(raw_mids)),
                }
            )

        for p_el in obj_el.get("ports") or []:
            if not isinstance(p_el, dict):
                continue
            p_name = p_el.get("name")
            ref_ids = sorted(
                {
                    str(r).strip().lower()
                    for r in (p_el.get("rhino_ref_ids") or [])
                    if isinstance(r, str) and r.strip()
                }
            )
            ports_list.append(
                {
                    "access": str(p_el.get("access") or ""),
                    "direction": str(p_el.get("direction") or "In"),
                    "modifiersSha256": _hash_portable_modifiers(p_el.get("modifiers")),
                    "nameSha256": _hash_utf8_or_empty(p_name if isinstance(p_name, str) else None),
                    "nodeId": node_id,
                    "portId": str(p_el.get("port_id") or ""),
                    "rhinoRefIds": ref_ids,
                }
            )

    edges_list: list[dict[str, Any]] = []
    for w_el in d_el.get("wires") or []:
        if not isinstance(w_el, dict):
            continue
        edges_list.append(
            {
                "clusterSourcePortId": str(w_el.get("cluster_source_port_id") or ""),
                "clusterTargetPortId": str(w_el.get("cluster_target_port_id") or ""),
                "sourcePortId": str(w_el.get("source_port_id") or ""),
                "targetPortId": str(w_el.get("target_port_id") or ""),
                "wireOrder": int(w_el.get("wire_order") or 0),
            }
        )

    nodes_list.sort(key=lambda n: n["nodeId"])
    ports_list.sort(key=lambda p: (p["nodeId"], p["portId"]))
    edges_list.sort(key=lambda e: (e["sourcePortId"], e["targetPortId"], e["wireOrder"]))
    groups_list.sort(key=lambda g: g["groupNodeId"])

    payload = {
        "edges": edges_list,
        "groups": groups_list,
        "nodes": nodes_list,
        "ports": ports_list,
    }
    canon_bytes = json.dumps(payload, separators=(",", ":"), ensure_ascii=False, sort_keys=True).encode("utf-8")
    return _uuid5_bytes(CLUSTER_VERSION_NAMESPACE, canon_bytes)


def _decode_float32_hex(hex_str: str | None) -> float | None:
    if not isinstance(hex_str, str) or len(hex_str) != 8:
        return None
    try:
        val = struct.unpack("<f", bytes.fromhex(hex_str))[0]
        return float(val) if math.isfinite(val) else None
    except (ValueError, struct.error):
        return None


def _decode_float64_hex(hex_str: str | None) -> float | None:
    if not isinstance(hex_str, str) or len(hex_str) != 16:
        return None
    try:
        val = struct.unpack("<d", bytes.fromhex(hex_str))[0]
        return float(val) if math.isfinite(val) else None
    except (ValueError, struct.error):
        return None


def _decode_decimal96_hex(hex_str: str | None) -> float | None:
    if not isinstance(hex_str, str) or len(hex_str) != 32:
        return None
    try:
        lo, mid, hi, flags = struct.unpack("<IIII", bytes.fromhex(hex_str))
        scale = (flags >> 16) & 0x7F
        negative = bool(flags & 0x80000000)
        mantissa = (hi << 64) | (mid << 32) | lo
        d = decimal.Decimal(mantissa).scaleb(-scale)
        if negative:
            d = -d
        return float(d)
    except (ValueError, struct.error, decimal.InvalidOperation):
        return None


def _round_away_from_zero_byte(v: float) -> int:
    q = int(decimal.Decimal(str(v * 255.0)).quantize(decimal.Decimal("1"), rounding=decimal.ROUND_HALF_UP))
    return max(0, min(255, q))


def _decode_colour_portable_rgba_hex(widget: dict[str, Any]) -> str | None:
    channels = [
        d for d in (_decode_float64_hex(h) for h in (widget.get("channels_hex") or []))
        if d is not None
    ]
    if len(channels) < 3:
        return None
    r = _round_away_from_zero_byte(channels[0])
    g = _round_away_from_zero_byte(channels[1])
    b = _round_away_from_zero_byte(channels[2])
    a_float = _decode_float32_hex(widget.get("alpha_hex"))
    a = _round_away_from_zero_byte(a_float) if a_float is not None else 255
    return f"#{r:02X}{g:02X}{b:02X}{a:02X}"


def _json_compact(obj: Any) -> str:
    # Filter out None values at top level to match C# JsonIgnoreCondition.WhenWritingNull
    if isinstance(obj, dict):
        obj = {k: v for k, v in obj.items() if v is not None}
    return json.dumps(obj, separators=(",", ":"), ensure_ascii=False)


def _apply_port_modifiers_and_refs(port_el: dict[str, Any], target_exts: dict[str, Any]) -> None:
    mods = port_el.get("modifiers")
    if isinstance(mods, dict):
        mapped = {
            "graft": bool(mods.get("graft")),
            "flatten": bool(mods.get("flatten")),
            "simplify": bool(mods.get("simplify")),
            "reverse": bool(mods.get("reverse")),
            "removeNulls": bool(mods.get("remove_nulls")),
            "removeEmptyTwigs": bool(mods.get("remove_empty_twigs")),
            "removeInvalidItems": bool(mods.get("remove_invalid_items")),
            "sort": bool(mods.get("sort")),
            "expressionEnabled": bool(mods.get("expression_enabled")),
            "expressionText": mods.get("expression_text"),
        }
        target_exts["gh2.modifiersJson"] = _json_compact(mapped)

    refs = [r for r in (port_el.get("rhino_ref_ids") or []) if isinstance(r, str) and r]
    if refs:
        target_exts["gh2.rhinoReferenceIds"] = refs


def _apply_widget_extensions(widget: dict[str, Any] | None, node_exts: dict[str, Any]) -> None:
    if not isinstance(widget, dict):
        return
    kind = widget.get("kind")
    if kind == "slider":
        node_exts["gh2.sliderConfigJson"] = _json_compact(
            {
                "kind": "slider",
                "decimals": widget.get("decimals"),
                "lower": _decode_decimal96_hex(widget.get("lower_hex")),
                "upper": _decode_decimal96_hex(widget.get("upper_hex")),
                "value": _decode_decimal96_hex(widget.get("value_hex")),
            }
        )
    elif kind == "panel":
        node_exts["gh2.panelText"] = "\n".join(str(x) for x in (widget.get("lines") or []))
    elif kind == "toggle":
        val = widget.get("value")
        if isinstance(val, bool):
            node_exts["gh2.toggleValue"] = val
    elif kind == "colour_swatch":
        hex_str = _decode_colour_portable_rgba_hex(widget)
        if hex_str:
            node_exts["gh2.colourHex"] = hex_str
    elif kind == "value_list":
        node_exts["gh2.sliderConfigJson"] = _json_compact(
            {
                "kind": "value_list",
                "mode": widget.get("mode"),
                "itemNames": widget.get("item_names") or [],
                "itemTexts": widget.get("item_texts") or [],
                "selection": widget.get("selection") or [],
            }
        )


def map_topology_to_snapshot(
    topology_json_bytes: bytes,
    raw_file_bytes: bytes,
    *,
    file_path: str | None = None,
    file_creation_time_utc: str | None = None,
    file_last_write_time_utc: str | None = None,
    include_extensions: bool = True,
    document_id_override: str | None = None,
) -> dict[str, Any]:
    """Convert canonical rook.gh2.topology/1 bytes into a validated GraphRoots Schema v2 ImportSnapshot."""
    ensure_gh2_imports()
    topo = json.loads(topology_json_bytes.decode("utf-8"))
    if not isinstance(topo, dict) or topo.get("schema") != "rook.gh2.topology/1":
        raise ValueError(f"Unsupported topology schema '{topo.get('schema') if isinstance(topo, dict) else None}'.")

    archive_meta = topo.get("archive") or {}
    archive_sha256 = str(archive_meta.get("sha256") or hashlib.sha256(raw_file_bytes).hexdigest())
    root_version_id = _uuid5_bytes(
        DOCUMENT_VERSION_NAMESPACE,
        raw_file_bytes if raw_file_bytes else archive_sha256.encode("utf-8"),
    )
    root_doc_id = document_id_override.strip() if isinstance(document_id_override, str) and document_id_override.strip() else root_version_id

    plugins_by_id: dict[str, dict[str, str]] = {}
    for p in topo.get("plugins") or []:
        pid = p.get("id")
        pver = p.get("version")
        if isinstance(pid, str) and pid and isinstance(pver, str) and pver:
            plugins_by_id[pid.lower()] = {"id": pid.lower(), "name": str(p.get("name") or ""), "version": pver}

    doc_elements = topo.get("documents") or []
    if not doc_elements:
        raise ValueError("Topology payload must contain at least one document.")

    # Pass 1: resolve deterministic (documentId, versionId) depth-first using portable cluster hashing
    doc_by_path: dict[str, dict[str, Any]] = {
        str(d_el.get("doc") or ""): d_el for d_el in doc_elements
    }
    doc_resolutions: dict[str, dict[str, Any]] = {}
    visiting: set[str] = set()

    def _resolve_doc(doc_path: str) -> dict[str, Any]:
        if doc_path in doc_resolutions:
            return doc_resolutions[doc_path]
        d_el = doc_by_path.get(doc_path)
        if d_el is None:
            raise ValueError(f"Cluster target document path '{doc_path}' not found.")
        is_nested = bool(d_el.get("is_nested"))
        inner_hash = d_el.get("inner_hash")
        if not is_nested and doc_path == "":
            info = {
                "path": doc_path,
                "documentId": root_doc_id,
                "versionId": root_version_id,
                "isNested": False,
                "innerHash": None,
            }
            doc_resolutions[doc_path] = info
            return info

        if doc_path in visiting:
            raise ValueError(f"Cycle detected in nested cluster hierarchy at '{doc_path}'.")
        visiting.add(doc_path)
        try:
            def _child_ver(target_path: str) -> str | None:
                if target_path in doc_by_path:
                    return _resolve_doc(target_path)["versionId"]
                return None

            child_ver = _compute_portable_cluster_version_id(d_el, _child_ver)
            info = {
                "path": doc_path,
                "documentId": child_ver,
                "versionId": child_ver,
                "isNested": True,
                "innerHash": inner_hash,
            }
            doc_resolutions[doc_path] = info
            return info
        finally:
            visiting.remove(doc_path)

    for d_el in doc_elements:
        _resolve_doc(str(d_el.get("doc") or ""))
    emitted_doc_keys: set[tuple[str, str]] = set()

    documents: list[dict[str, Any]] = []
    nodes: list[dict[str, Any]] = []
    ports: list[dict[str, Any]] = []
    edges: list[dict[str, Any]] = []
    group_memberships: list[dict[str, Any]] = []
    nests: list[dict[str, Any]] = []
    libraries: dict[str, dict[str, Any]] = {}
    library_versions: dict[str, dict[str, Any]] = {}
    node_types: dict[str, dict[str, Any]] = {}
    used_by: dict[str, dict[str, Any]] = {}
    seen_nest_keys: set[tuple[str, str, str, str]] = set()

    def _register_type_and_library(
        type_id: str,
        type_name: str | None,
        plugin_id: str | None,
        plugin_name: str | None,
        cur_doc: dict[str, Any],
    ) -> None:
        has_lib = bool(plugin_id and plugin_id.lower() != _ZERO_GUID)
        lib_id: str | None = None
        lib_name: str | None = None
        lib_ver: str | None = None
        if has_lib:
            lib_id = plugin_id.lower()
            p_info = plugins_by_id.get(lib_id)
            if p_info:
                lib_ver = p_info["version"]
                lib_name = p_info["name"] or plugin_name or None
            else:
                lib_ver = "0.0.0.0"
                lib_name = plugin_name or None

            if lib_id not in libraries:
                libraries[lib_id] = {
                    "origin": ORIGIN_GRASSHOPPER,
                    "libraryId": lib_id,
                    "name": lib_name,
                }
            lv_key = f"{lib_id}\x1f{lib_ver}"
            if lv_key not in library_versions:
                library_versions[lv_key] = {
                    "origin": ORIGIN_GRASSHOPPER,
                    "libraryId": lib_id,
                    "version": lib_ver,
                    "assemblyVersion": lib_ver,
                    "name": lib_name,
                }
            ub_key = f"{lib_id}\x1f{lib_ver}\x1f{cur_doc['documentId']}\x1f{cur_doc['versionId']}"
            if ub_key not in used_by:
                used_by[ub_key] = {
                    "origin": ORIGIN_GRASSHOPPER,
                    "libraryId": lib_id,
                    "version": lib_ver,
                    "assemblyVersion": lib_ver,
                    "documentId": cur_doc["documentId"],
                    "versionId": cur_doc["versionId"],
                }

        if type_id not in node_types:
            nt: dict[str, Any] = {
                "origin": ORIGIN_GRASSHOPPER,
                "typeId": type_id,
                "name": type_name,
            }
            if lib_id is not None:
                nt["libraryId"] = lib_id
                nt["version"] = lib_ver
                nt["assemblyVersion"] = lib_ver
            node_types[type_id] = nt

    # Pass 2: emit ImportSnapshot entities (deduplicating identical nested documents)
    for d_el in doc_elements:
        doc_path = str(d_el.get("doc") or "")
        cur_doc = doc_resolutions[doc_path]
        doc_dedup_key = (cur_doc["documentId"], cur_doc["versionId"])
        if doc_dedup_key in emitted_doc_keys:
            continue
        emitted_doc_keys.add(doc_dedup_key)
        is_nested = cur_doc["isNested"]

        doc_exts: dict[str, Any] = {}
        if include_extensions:
            doc_exts["gh2.majorVersion"] = 2.0
            doc_exts["gh2.extractionSource"] = "offline_ghz"
            doc_exts["gh2.formatVersion"] = 2.0
            if not is_nested:
                doc_exts["gh2.versionBasis"] = "file_bytes"
                doc_exts["gh2.fileSha256"] = archive_sha256
            else:
                doc_exts["gh2.versionBasis"] = "canonical_live_graph"
                if cur_doc["innerHash"]:
                    doc_exts["gh2.innerHash"] = cur_doc["innerHash"]

        doc_obj: dict[str, Any] = {
            "documentId": cur_doc["documentId"],
            "versionId": cur_doc["versionId"],
            "origin": ORIGIN_GRASSHOPPER,
            "isNested": is_nested,
        }
        if not is_nested:
            if file_path:
                doc_obj["fileName"] = Path(file_path).name
                doc_obj["filePath"] = file_path
            if file_creation_time_utc:
                doc_obj["fileCreationTimeUtc"] = file_creation_time_utc
            if file_last_write_time_utc:
                doc_obj["fileLastWriteTimeUtc"] = file_last_write_time_utc
        if doc_exts:
            doc_obj["extensions"] = doc_exts
        documents.append(doc_obj)

        doc_obj_ids: set[str] = set()
        port_names_by_id: dict[str, str] = {}
        pending_groups: list[tuple[str, list[str]]] = []

        for obj_el in d_el.get("objects") or []:
            node_id = str(obj_el.get("id") or "")
            type_id = str(obj_el.get("type_id") or "")
            type_name = obj_el.get("type_name")
            obj_name = obj_el.get("name")
            nick_name = obj_el.get("nick_name")
            kind = str(obj_el.get("kind") or "Operator")
            locked = bool(obj_el.get("locked"))
            hidden = bool(obj_el.get("hidden"))
            plugin_id = obj_el.get("plugin_id")
            plugin_name = obj_el.get("plugin_name")

            doc_obj_ids.add(node_id)
            _register_type_and_library(type_id, obj_name or type_name, plugin_id, plugin_name, cur_doc)

            px: float | None = None
            py: float | None = None
            piv = obj_el.get("pivot_hex")
            if isinstance(piv, list) and len(piv) == 2:
                px = _decode_float32_hex(piv[0])
                py = _decode_float32_hex(piv[1])

            script_source: str | None = None
            script_lang: str | None = None
            node_exts: dict[str, Any] = {}

            sc_el = obj_el.get("script")
            if isinstance(sc_el, dict):
                script_lang = sc_el.get("language")
                src_b64 = sc_el.get("source_base64")
                if isinstance(src_b64, str):
                    try:
                        script_source = base64.b64decode(src_b64.encode("ascii"), validate=True).decode("utf-8")
                    except (ValueError, UnicodeDecodeError):
                        script_source = src_b64
                if include_extensions:
                    taxon = sc_el.get("language_taxon")
                    if taxon:
                        node_exts["gh2.scriptSignatureJson"] = _json_compact({"languageSpec": taxon})

            cl_el = obj_el.get("cluster")
            if isinstance(cl_el, dict):
                inner_path = str(cl_el.get("inner_doc") or "")
                target_doc = doc_resolutions.get(inner_path)
                if target_doc is not None:
                    # Well-known gh.clusterVersionId is always retained even when include_extensions=False
                    node_exts[WELL_KNOWN_CLUSTER_VERSION_ID] = target_doc["versionId"]
                    nest_key = (cur_doc["documentId"], cur_doc["versionId"], target_doc["documentId"], target_doc["versionId"])
                    if nest_key not in seen_nest_keys:
                        seen_nest_keys.add(nest_key)
                        nests.append(
                            {
                                "parentDocumentId": cur_doc["documentId"],
                                "parentVersionId": cur_doc["versionId"],
                                "childDocumentId": target_doc["documentId"],
                                "childVersionId": target_doc["versionId"],
                            }
                        )
                if include_extensions and isinstance(cl_el.get("param_map"), dict):
                    pm_pairs = [f"{k}={v}" for k, v in sorted(cl_el["param_map"].items()) if v]
                    if pm_pairs:
                        node_exts[WELL_KNOWN_CLUSTER_PARAM_MAP] = ";".join(pm_pairs)

            gr_el = obj_el.get("group")
            if isinstance(gr_el, dict):
                if include_extensions and gr_el.get("colour"):
                    node_exts["gh2.groupColour"] = gr_el["colour"]
                pending_groups.append((node_id, [m for m in (gr_el.get("member_ids") or []) if isinstance(m, str) and m]))

            if include_extensions:
                if hidden:
                    node_exts["gh2.hidden"] = True
                ls_el = obj_el.get("listen")
                if isinstance(ls_el, dict):
                    node_exts["gh2.listenSlotsJson"] = _json_compact(
                        {
                            "clusterBoundary": ls_el.get("cluster_boundary"),
                            "dependencyIndex": ls_el.get("dependency_index"),
                            "shoutId": ls_el.get("shout_id"),
                        }
                    )
                sh_el = obj_el.get("shout")
                if isinstance(sh_el, dict):
                    node_exts["gh2.shoutConfigJson"] = _json_compact(
                        {
                            "clusterBoundary": sh_el.get("cluster_boundary"),
                            "streamData": sh_el.get("stream_data"),
                            "streamPath": sh_el.get("stream_path"),
                            "streamBackup": sh_el.get("stream_backup"),
                        }
                    )
                _apply_widget_extensions(obj_el.get("widget"), node_exts)

            for port_el in obj_el.get("ports") or []:
                port_id = str(port_el.get("port_id") or "")
                port_name = port_el.get("name")
                direction = str(port_el.get("direction") or "In")
                access = port_el.get("access")
                if port_name:
                    port_names_by_id[port_id] = port_name

                port_dict: dict[str, Any] = {
                    "documentId": cur_doc["documentId"],
                    "versionId": cur_doc["versionId"],
                    "nodeId": node_id,
                    "portId": port_id,
                    "direction": direction,
                }
                if port_name is not None:
                    port_dict["name"] = port_name
                if access is not None:
                    port_dict["access"] = access

                if kind == "Parameter":
                    if include_extensions:
                        _apply_port_modifiers_and_refs(port_el, node_exts)
                else:
                    p_exts: dict[str, Any] = {}
                    if include_extensions:
                        _apply_port_modifiers_and_refs(port_el, p_exts)
                    if p_exts:
                        port_dict["extensions"] = p_exts

                ports.append(port_dict)

            node_dict: dict[str, Any] = {
                "documentId": cur_doc["documentId"],
                "versionId": cur_doc["versionId"],
                "nodeId": node_id,
                "origin": ORIGIN_GRASSHOPPER,
                "typeId": type_id,
                "kind": kind,
                "locked": locked,
            }
            if obj_name is not None:
                node_dict["name"] = obj_name
            if nick_name is not None:
                node_dict["nickName"] = nick_name
            if px is not None:
                node_dict["x"] = px
            if py is not None:
                node_dict["y"] = py
            if script_source is not None:
                node_dict["source"] = script_source
            if script_lang is not None:
                node_dict["language"] = script_lang
            if node_exts:
                node_dict["extensions"] = node_exts
            nodes.append(node_dict)

        for grp_id, member_ids in pending_groups:
            for mid in member_ids:
                if mid != grp_id and mid in doc_obj_ids:
                    group_memberships.append(
                        {
                            "versionId": cur_doc["versionId"],
                            "memberNodeId": mid,
                            "groupNodeId": grp_id,
                        }
                    )

        for w_el in d_el.get("wires") or []:
            s_id = str(w_el.get("source_port_id") or "")
            t_id = str(w_el.get("target_port_id") or "")
            cs_id = w_el.get("cluster_source_port_id")
            ct_id = w_el.get("cluster_target_port_id")
            wire_order = int(w_el.get("wire_order") or 0)

            e_exts: dict[str, Any] = {}
            if cs_id:
                e_exts[WELL_KNOWN_CLUSTER_SOURCE_PORT_ID] = cs_id
            if ct_id:
                e_exts[WELL_KNOWN_CLUSTER_TARGET_PORT_ID] = ct_id
            if include_extensions:
                e_exts["gh2.wireOrder"] = float(wire_order)

            edge_dict: dict[str, Any] = {
                "documentId": cur_doc["documentId"],
                "versionId": cur_doc["versionId"],
                "sourcePortId": s_id,
                "targetPortId": t_id,
            }
            if s_id in port_names_by_id:
                edge_dict["sourceName"] = port_names_by_id[s_id]
            if t_id in port_names_by_id:
                edge_dict["targetName"] = port_names_by_id[t_id]
            if e_exts:
                edge_dict["extensions"] = e_exts
            edges.append(edge_dict)

    snapshot: dict[str, list[dict[str, Any]]] = {
        "documents": documents,
        "nodes": nodes,
        "ports": ports,
        "edges": edges,
        "groupMemberships": group_memberships,
        "nests": nests,
        "libraries": [libraries[k] for k in sorted(libraries)],
        "libraryVersions": [library_versions[k] for k in sorted(library_versions)],
        "nodeTypes": [node_types[k] for k in sorted(node_types)],
        "usedBy": [used_by[k] for k in sorted(used_by)],
    }
    ImportSnapshotValidator.validate(snapshot)
    return snapshot


def extract_ghz_snapshot(
    ghz_path: Path | str,
    *,
    include_extensions: bool = True,
    document_id_override: str | None = None,
) -> dict[str, Any]:
    """Extract and validate a GraphRoots Schema v2 ImportSnapshot from an offline .ghz file."""
    ghz_path = Path(ghz_path)
    rook_gh2_reader, _ = ensure_gh2_imports()
    from rook_gh2_reader._refusal import refusal  # noqa: PLC0415

    table, limits, _rev = load_contracts()
    max_archive_bytes = int(limits.get("archive_bytes") or 64 * 1024 * 1024)

    stat = ghz_path.stat()
    if stat.st_size > max_archive_bytes:
        raise refusal("work_limit_exceeded", limit_name="archive_bytes", limit=max_archive_bytes)

    with ghz_path.open("rb") as fh:
        raw_bytes = fh.read(max_archive_bytes + 1)
    if len(raw_bytes) > max_archive_bytes:
        raise refusal("work_limit_exceeded", limit_name="archive_bytes", limit=max_archive_bytes)

    created_utc = datetime.fromtimestamp(stat.st_ctime, tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    written_utc = datetime.fromtimestamp(stat.st_mtime, tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    topo_bytes = rook_gh2_reader.extract_topology(raw_bytes, table, limits)
    snapshot = map_topology_to_snapshot(
        topo_bytes,
        raw_bytes,
        file_path=str(ghz_path),
        file_creation_time_utc=created_utc,
        file_last_write_time_utc=written_utc,
        include_extensions=include_extensions,
        document_id_override=document_id_override,
    )
    root_doc = next(d for d in snapshot["documents"] if d.get("isNested") is not True)
    file_sha256 = hashlib.sha256(raw_bytes).hexdigest()
    return {
        "docIdentity": root_doc["documentId"],
        "versionId": root_doc["versionId"],
        "versionBasis": "file_bytes",
        "extractionSource": "offline_ghz",
        "fileSha256": file_sha256,
        "filePath": str(ghz_path),
        "snapshot": snapshot,
    }
