"""Canonical ``rook.gh2.topology/1`` extraction matching C# TopologyExtractor byte-for-byte."""

from __future__ import annotations

from . import _archive, _canon
from ._inspect import _read_bag
from ._nodes import (
    BOOLEAN,
    DECIMAL96,
    FLOAT32,
    FLOAT64,
    GUID128,
    INTEGER32,
    STRING,
    guid_text,
    iter_children,
    iter_items,
    node_name,
    read_int32,
    read_string,
)

SCHEMA = "rook.gh2.topology/1"

_GROUP_TYPE_ID = "00000000-a510-4750-84a8-2494cf1a3b17"
_CLUSTER_TYPE_ID = "00000000-5b8c-4ffa-b0d9-38e86ca1f51d"
_ZERO_GUID = "00000000-0000-0000-0000-000000000000"


def _find_child(tree, parent_node: int, target_name: bytes) -> int:
    for ch in iter_children(tree, parent_node):
        if node_name(tree, ch) == target_name:
            return ch
    return -1


def _read_item_str(tree, node: int, target_name: bytes) -> str | None:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == STRING and name == target_name:
            return read_string(data, pos).decode("utf-8")
    return None


def _read_item_int32(tree, node: int, target_name: bytes) -> int | None:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == INTEGER32 and name == target_name:
            return read_int32(data, pos)
    return None


def _read_item_bool(tree, node: int, target_name: bytes) -> bool | None:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == BOOLEAN and name == target_name:
            return data[pos] != 0
    return None


def _read_item_guid(tree, node: int, target_name: bytes) -> str | None:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == GUID128 and name == target_name:
            return guid_text(data, pos)
    return None


def _read_fixed_item_hex(tree, node: int, target_name: bytes, target_code: int, byte_count: int) -> str | None:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == target_code and name == target_name:
            return bytes(data[pos:pos + byte_count]).hex()
    return None


def _read_indexed_fixed_hex(tree, node: int, target_name: bytes, target_code: int, byte_count: int) -> list[str]:
    data = tree.data
    found: list[tuple[int, str]] = []
    for name, index, code, pos in iter_items(tree, node):
        if index >= 0 and code == target_code and name == target_name:
            found.append((index, bytes(data[pos:pos + byte_count]).hex()))
    found.sort(key=lambda pair: pair[0])
    return [h for _, h in found]


def _read_guid_array(tree, node: int, target_name: bytes) -> list[str]:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == -GUID128 and name == target_name:
            count = read_int32(data, pos)
            p = pos + 4
            out: list[str] = []
            for _ in range(count):
                g = guid_text(data, p)
                p += 16
                if g != _ZERO_GUID:
                    out.append(g)
            return out
    return []


def _read_string_array(tree, node: int, target_name: bytes) -> list[str]:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == -STRING and name == target_name:
            count = read_int32(data, pos)
            p = pos + 4
            out: list[str] = []
            for _ in range(count):
                raw = read_string(data, p)
                out.append(raw.decode("utf-8"))
                # advance past length prefix + bytes using _read_length equivalent
                ln_byte = data[p]
                if ln_byte < 0x80:
                    p += 1 + len(raw)
                else:
                    from ._nodes import _length_at  # noqa: PLC0415
                    _, p2 = _length_at(data, p)
                    p = p2 + len(raw)
            return out
    return []


def _read_bool_array(tree, node: int, target_name: bytes) -> list[bool]:
    data = tree.data
    for name, index, code, pos in iter_items(tree, node):
        if index == -1 and code == -BOOLEAN and name == target_name:
            count = read_int32(data, pos)
            p = pos + 4
            return [data[p + i] != 0 for i in range(count)]
    return []


def _read_nomen_name(tree, owner_node: int) -> str | None:
    nomen = _find_child(tree, owner_node, b"Nomen")
    return _read_item_str(tree, nomen, b"Name") if nomen >= 0 else None


def _read_port_link_ids(tree, owner_node: int, child_name: bytes) -> list[str]:
    child = _find_child(tree, owner_node, child_name)
    return _read_guid_array(tree, child, b"Ids") if child >= 0 else []


def _read_modifiers(tree, owner_node: int) -> dict | None:
    expr_text = _read_item_str(tree, owner_node, b"ExpressionText")
    expr_enabled = bool(_read_item_bool(tree, owner_node, b"ExpressionEnabled") or False)
    mods = _find_child(tree, owner_node, b"Modifiers")

    flatten = bool(mods >= 0 and (_read_item_bool(tree, mods, b"Flatten") or False))
    graft = bool(mods >= 0 and (_read_item_bool(tree, mods, b"Graft") or False))
    simplify = bool(mods >= 0 and (_read_item_bool(tree, mods, b"Simplify") or False))
    reverse = bool(mods >= 0 and (_read_item_bool(tree, mods, b"Reverse") or False))
    remove_nulls = bool(mods >= 0 and (_read_item_bool(tree, mods, b"RemoveNullItems") or False))
    remove_empty = bool(mods >= 0 and (_read_item_bool(tree, mods, b"RemoveEmptyTwigs") or False))
    remove_invalid = bool(mods >= 0 and (_read_item_bool(tree, mods, b"RemoveInvalidItems") or False))
    sort = bool(mods >= 0 and (_read_item_bool(tree, mods, b"Sort") or False))

    has_any = any((flatten, graft, simplify, reverse, remove_nulls, remove_empty, remove_invalid, sort)) or bool(expr_text)
    if not has_any:
        return None

    return {
        "expression_enabled": expr_enabled,
        "expression_text": expr_text if expr_text else None,
        "flatten": flatten,
        "graft": graft,
        "remove_empty_twigs": remove_empty,
        "remove_invalid_items": remove_invalid,
        "remove_nulls": remove_nulls,
        "reverse": reverse,
        "simplify": simplify,
        "sort": sort,
    }


def _collect_rhino_ref_ids(tree, owner_node: int) -> list[str]:
    pd = _find_child(tree, owner_node, b"PersistentData")
    if pd < 0:
        return []
    data = tree.data
    pd_end = tree.next[pd]
    desc = pd + 1
    seen: set[str] = set()
    from ._nodes import _length_at  # noqa: PLC0415

    while desc < pd_end:
        if node_name(tree, desc) == b"InnerDocument":
            desc = tree.next[desc]
            continue
        if node_name(tree, desc) == b"\xce\xbc":  # UTF-8 'μ'
            is_rhino_id = False
            ref_guid: str | None = None
            for name, _idx, code, pos in iter_items(tree, desc):
                if name == b"n" and code == -STRING:
                    count = read_int32(data, pos)
                    if count == 2:
                        p = pos + 4
                        l0, p = _length_at(data, p)
                        b0 = bytes(data[p:p + l0])
                        p += l0
                        l1, p = _length_at(data, p)
                        b1 = bytes(data[p:p + l1])
                        is_rhino_id = (b0 == b"Rhino" and b1 == b"Id")
                elif name == b"v" and code == GUID128:
                    g = guid_text(data, pos)
                    if g != _ZERO_GUID:
                        ref_guid = g
            if is_rhino_id and ref_guid is not None:
                seen.add(ref_guid)
        desc += 1
    return sorted(seen)


def _collect_panel_lines(tree, obj_node: int) -> list[str]:
    pd = _find_child(tree, obj_node, b"PersistentData")
    if pd < 0:
        return []
    data = tree.data
    twigs: list[tuple[int, int]] = []
    for ch in iter_children(tree, pd):
        if node_name(tree, ch) == b"\xce\xb2":  # UTF-8 'β'
            twigs.append((tree.index[ch], ch))
    twigs.sort(key=lambda pair: pair[0])

    from ._nodes import _length_at  # noqa: PLC0415

    lines: list[str] = []
    for _, twig_node in twigs:
        for name, _idx, code, pos in iter_items(tree, twig_node):
            if name != b"\xce\xb9":  # UTF-8 'ι'
                continue
            if code == -STRING:
                count = read_int32(data, pos)
                p = pos + 4
                for _ in range(count):
                    ln, p = _length_at(data, p)
                    lines.append(bytes(data[p:p + ln]).decode("utf-8"))
                    p += ln
            elif code == STRING:
                lines.append(read_string(data, pos).decode("utf-8"))
    return lines


def _read_cluster_mediator_guid(tree, param_node: int) -> str | None:
    cv = _find_child(tree, param_node, b"CustomValues")
    if cv < 0:
        return None
    bag = _read_bag(tree, cv)
    if bag is None:
        return None
    held = bag.get(b"__cluster")
    if held is None or held[1] != GUID128:
        return None
    g = guid_text(tree.data, held[2])
    return None if g == _ZERO_GUID else g


def _read_pivot_hex(tree, obj_node: int) -> list[str] | None:
    cv = _find_child(tree, obj_node, b"CustomValues")
    if cv < 0:
        return None
    bag = _read_bag(tree, cv)
    if bag is None:
        return None
    held = bag.get(b"Attr.Pivot")
    if held is None or held[1] != -FLOAT32:
        return None
    data = tree.data
    pos = held[2]
    if read_int32(data, pos) != 2:
        return None
    p = pos + 4
    return [bytes(data[p:p + 4]).hex(), bytes(data[p + 4:p + 8]).hex()]


def _read_item_bool_or_bag(tree, obj_node: int, target_name: bytes) -> bool | None:
    direct = _read_item_bool(tree, obj_node, target_name)
    if direct is not None:
        return direct
    cv = _find_child(tree, obj_node, b"CustomValues")
    if cv < 0:
        return None
    bag = _read_bag(tree, cv)
    if bag is None:
        return None
    held = bag.get(target_name)
    if held is None or held[1] != BOOLEAN:
        return None
    return tree.data[held[2]] != 0


def _map_access(access: int | None) -> str | None:
    if access == 0:
        return "item"
    if access == 1:
        return "list"
    if access == 2:
        return "tree"
    return None


def _classify_kind(type_id: str, type_name: str, blob_kind: str, is_cluster: bool, has_params: bool) -> str:
    if (
        type_id == _GROUP_TYPE_ID
        or type_name == "Grasshopper2.SpecialObjects.GroupObject"
        or blob_kind.startswith("group:")
    ):
        return "Group"
    if (
        is_cluster
        or type_id == _CLUSTER_TYPE_ID
        or type_name == "Grasshopper2.Components.Standard.Cluster"
    ):
        return "Cluster"
    if has_params or blob_kind.startswith("component:"):
        return "Operator"
    if "Scribble" in type_name or "Annotation" in type_name:
        return "Annotation"
    return "Parameter"


def _collect_param_group(tree, group_node: int, direction: str, ports: list[dict], cluster_map: dict[str, str] | None) -> None:
    children = [(tree.index[ch], ch) for ch in iter_children(tree, group_node) if node_name(tree, ch) == b"i"]
    children.sort(key=lambda pair: pair[0])

    for _idx, p_node in children:
        port_id = _read_item_guid(tree, p_node, b"id") or _ZERO_GUID
        user_name = _read_item_str(tree, p_node, b"UserName")
        nomen_name = _read_nomen_name(tree, p_node)
        fallback = _read_item_str(tree, p_node, b"FallbackName")
        port_name = user_name or nomen_name or fallback or None

        mediator = _read_cluster_mediator_guid(tree, p_node)
        if mediator is not None and cluster_map is not None and port_id:
            cluster_map[port_id] = mediator

        ports.append({
            "access": _map_access(_read_item_int32(tree, p_node, b"Access")),
            "cluster_mediator_id": mediator,
            "direction": direction,
            "input_ids": _read_port_link_ids(tree, p_node, b"Inputs"),
            "modifiers": _read_modifiers(tree, p_node),
            "name": port_name,
            "output_ids": _read_port_link_ids(tree, p_node, b"Outputs"),
            "port_id": port_id,
            "rhino_ref_ids": _collect_rhino_ref_ids(tree, p_node),
        })


def _extract_widget(tree, obj_node: int, type_name: str) -> dict | None:
    if type_name == "Grasshopper2.Parameters.Special.NumberSliderObject":
        inner = _find_child(tree, obj_node, b"InternalNumber")
        return {
            "decimals": _read_item_int32(tree, inner, b"Decimals") if inner >= 0 else None,
            "kind": "slider",
            "lower_hex": _read_fixed_item_hex(tree, inner, b"Lower", DECIMAL96, 16) if inner >= 0 else None,
            "upper_hex": _read_fixed_item_hex(tree, inner, b"Upper", DECIMAL96, 16) if inner >= 0 else None,
            "value_hex": _read_fixed_item_hex(tree, inner, b"Value", DECIMAL96, 16) if inner >= 0 else None,
        }
    if type_name == "Grasshopper2.Parameters.Special.DataPanelObject":
        return {"kind": "panel", "lines": _collect_panel_lines(tree, obj_node)}
    if type_name == "Grasshopper2.Parameters.Special.ToggleObject":
        return {"kind": "toggle", "value": _read_item_bool(tree, obj_node, b"ToggleState")}
    if type_name == "Grasshopper2.Parameters.Special.ColourSwatchObject":
        col = _find_child(tree, obj_node, b"Colour")
        return {
            "alpha_hex": _read_fixed_item_hex(tree, col, b"Alpha", FLOAT32, 4) if col >= 0 else None,
            "channels_hex": _read_indexed_fixed_hex(tree, col, b"Channel", FLOAT64, 8) if col >= 0 else [],
            "kind": "colour_swatch",
            "space": _read_item_int32(tree, col, b"Space") if col >= 0 else None,
        }
    if type_name == "Grasshopper2.Parameters.Special.ValueListObject":
        return {
            "item_names": _read_string_array(tree, obj_node, b"ItemNames"),
            "item_texts": _read_string_array(tree, obj_node, b"ItemTexts"),
            "kind": "value_list",
            "mode": _read_item_int32(tree, obj_node, b"Mode"),
            "selection": _read_bool_array(tree, obj_node, b"ListSelection"),
        }
    return None


def _extract_plugins(requirements_tree) -> list[dict]:
    if requirements_tree is None:
        return []
    data = requirements_tree.data
    plugins: list[dict] = []
    for child in iter_children(requirements_tree, 0):
        at = [pos for _name, _idx, _code, pos in iter_items(requirements_tree, child)]
        core = bool(data[at[0]])
        pid = guid_text(data, at[1])
        pname = read_string(data, at[2]).decode("utf-8")
        obj_count = read_int32(data, at[3])
        p = at[3] + 4
        obj_types = sorted(guid_text(data, p + 16 * k) for k in range(obj_count))
        ver = "%d.%d.%d.%d" % tuple(read_int32(data, at[4] + 4 * k) for k in range(4))
        plugins.append({
            "core": core,
            "id": pid,
            "name": pname,
            "object_type_ids": obj_types,
            "version": ver,
        })
    plugins.sort(key=lambda item: item["id"])
    return plugins


def extract_topology_dict(result, archive, file_sha256: str) -> dict:
    tree = result.tree
    walk = result.walk
    docs = walk.docs
    bound_to = walk.bound

    out_docs: list[dict] = []
    for doc in docs:
        base = doc.base
        valid_ports: set[str] = set()
        incoming_counts: set[str] = set()
        outgoing_counts: set[str] = set()
        global_boundary_map: dict[str, str] = {}

        prepared_objs: list[dict] = []
        for k in range(doc.no):
            slot = base + k
            obj = walk.obj_node[slot]
            blob = obj - 1  # checked D-4: every blob has single direct child `obj` at blob + 1

            blob_kind = _read_item_str(tree, blob, b"kind") or ""
            plugin_id = _read_item_guid(tree, blob, b"pId") or _ZERO_GUID
            plugin_name = _read_item_str(tree, blob, b"pName") or ""
            type_name = _read_item_str(tree, blob, b"name") or ""
            type_id = guid_text(tree.data, walk.type_pos[slot])
            obj_id = guid_text(tree.data, walk.instance_pos[slot])

            bound = bound_to[slot]
            inner_doc_info = None
            cluster_param_map: dict[str, str] | None = None
            if bound:
                target_doc = docs[(bound - 1) >> 1]
                is_stored = not bool(bound & 1)
                cluster_param_map = {}
                inner_doc_info = {
                    "inner_doc": target_doc.path,
                    "inner_hash": target_doc.inner_hash,
                    "param_map": cluster_param_map,
                    "stored": is_stored,
                }

            params_node = _find_child(tree, obj, b"Parameters")
            kind = _classify_kind(type_id, type_name, blob_kind, bound != 0, params_node >= 0)

            ports: list[dict] = []
            if kind in ("Operator", "Cluster"):
                if params_node >= 0:
                    in_node = _find_child(tree, params_node, b"in")
                    if in_node >= 0:
                        _collect_param_group(tree, in_node, "In", ports, cluster_param_map)
                    out_node = _find_child(tree, params_node, b"out")
                    if out_node >= 0:
                        _collect_param_group(tree, out_node, "Out", ports, cluster_param_map)
            elif kind == "Parameter":
                nick = _read_item_str(tree, obj, b"UserName")
                nom = _read_nomen_name(tree, obj)
                ports.append({
                    "access": _map_access(_read_item_int32(tree, obj, b"Access")),
                    "cluster_mediator_id": None,
                    "direction": "Out",
                    "input_ids": _read_port_link_ids(tree, obj, b"Inputs"),
                    "modifiers": _read_modifiers(tree, obj),
                    "name": nick or nom or None,
                    "output_ids": _read_port_link_ids(tree, obj, b"Outputs"),
                    "port_id": obj_id,
                    "rhino_ref_ids": _collect_rhino_ref_ids(tree, obj),
                })

            if cluster_param_map:
                sorted_map = dict(sorted(cluster_param_map.items()))
                inner_doc_info["param_map"] = sorted_map
                global_boundary_map.update(sorted_map)

            for pm in ports:
                pid = pm["port_id"]
                if pid:
                    valid_ports.add(pid)
                    if pm["input_ids"]:
                        incoming_counts.add(pid)
                    if pm["output_ids"]:
                        outgoing_counts.add(pid)
                for src in pm["input_ids"]:
                    outgoing_counts.add(src)
                for dst in pm["output_ids"]:
                    incoming_counts.add(dst)

            activity = _read_item_int32(tree, obj, b"Activity")
            display = _read_item_int32(tree, obj, b"Display")
            nick_raw = _read_item_str(tree, obj, b"UserName")

            script_node = _find_child(tree, obj, b"Script")
            script_info = None
            if script_node >= 0:
                src_b64 = _read_item_str(tree, script_node, b"Text")
                lang_node = _find_child(tree, script_node, b"LanguageSpec")
                taxon = _read_item_str(tree, lang_node, b"Taxon") if lang_node >= 0 else None
                lang_ver = _read_item_str(tree, lang_node, b"Version") if lang_node >= 0 else None
                lang = "python" if ((taxon and "python" in taxon.lower()) or ("python" in type_name.lower())) else "csharp"
                script_info = {
                    "language": lang,
                    "language_taxon": taxon,
                    "language_version": lang_ver,
                    "source_base64": src_b64,
                }

            listen_info = None
            if type_name == "Grasshopper2.Parameters.Special.Listen":
                shout_g = _read_item_guid(tree, obj, b"ShoutId")
                listen_info = {
                    "cluster_boundary": _read_item_int32(tree, obj, b"ClusterBoundary"),
                    "dependency_index": _read_item_int32(tree, obj, b"DependencyIndex"),
                    "shout_id": None if not shout_g or shout_g == _ZERO_GUID else shout_g,
                }

            shout_info = None
            if type_name == "Grasshopper2.Parameters.Special.Shout":
                shout_info = {
                    "cluster_boundary": _read_item_int32(tree, obj, b"ClusterBoundary"),
                    "stream_backup": _read_item_bool_or_bag(tree, obj, b"StreamBackup"),
                    "stream_data": _read_item_bool_or_bag(tree, obj, b"StreamData"),
                    "stream_path": _read_item_bool_or_bag(tree, obj, b"StreamPath"),
                }

            group_info = None
            if kind == "Group":
                group_info = {
                    "colour": _read_item_str(tree, obj, b"GroupColour"),
                    "member_ids": _read_guid_array(tree, obj, b"Content"),
                }

            prepared_objs.append({
                "blob_index": k,
                "blob_kind": blob_kind,
                "cluster": inner_doc_info,
                "group": group_info,
                "hidden": bool(display is not None and display == 0),
                "id": obj_id,
                "kind": kind,
                "listen": listen_info,
                "locked": bool(activity is not None and activity == 0),
                "name": _read_nomen_name(tree, obj),
                "nick_name": nick_raw if nick_raw else None,
                "pivot_hex": _read_pivot_hex(tree, obj),
                "plugin_id": plugin_id,
                "plugin_name": plugin_name,
                "ports": ports,
                "script": script_info,
                "shout": shout_info,
                "type_id": type_id,
                "type_name": type_name,
                "widget": _extract_widget(tree, obj, type_name),
            })

        # Patch floating Parameter synthetic direction from document-wide wire incidence
        for obj_dict in prepared_objs:
            if obj_dict["kind"] == "Parameter" and len(obj_dict["ports"]) == 1:
                pm = obj_dict["ports"][0]
                has_in = pm["port_id"] in incoming_counts
                has_out = pm["port_id"] in outgoing_counts
                if has_in and has_out:
                    pm["direction"] = "Both"
                elif has_in:
                    pm["direction"] = "In"
                else:
                    pm["direction"] = "Out"

        wires: list[dict] = []
        seen_edges: set[tuple[str, str]] = set()
        for obj_dict in prepared_objs:
            for pm in obj_dict["ports"]:
                dst = pm["port_id"]
                if not dst or dst not in valid_ports:
                    continue
                for idx, src in enumerate(pm["input_ids"]):
                    if src == dst or src not in valid_ports or (src, dst) in seen_edges:
                        continue
                    seen_edges.add((src, dst))
                    wires.append({
                        "cluster_source_port_id": global_boundary_map.get(src),
                        "cluster_target_port_id": global_boundary_map.get(dst),
                        "source_port_id": src,
                        "target_port_id": dst,
                        "wire_order": idx,
                    })

        for obj_dict in prepared_objs:
            for pm in obj_dict["ports"]:
                src = pm["port_id"]
                if not src or src not in valid_ports:
                    continue
                for dst in pm["output_ids"]:
                    if src == dst or dst not in valid_ports or (src, dst) in seen_edges:
                        continue
                    seen_edges.add((src, dst))
                    wires.append({
                        "cluster_source_port_id": global_boundary_map.get(src),
                        "cluster_target_port_id": global_boundary_map.get(dst),
                        "source_port_id": src,
                        "target_port_id": dst,
                        "wire_order": 0,
                    })

        out_docs.append({
            "doc": doc.path,
            "inner_hash": doc.inner_hash,
            "is_nested": bool(doc.path),
            "objects": prepared_objs,
            "wires": wires,
        })

    return {
        "archive": {
            "format_version": _archive.SUPPORTED_FORMAT,
            "sha256": file_sha256,
            "size": archive.size,
        },
        "documents": out_docs,
        "plugins": _extract_plugins(result.requirements_tree),
        "schema": SCHEMA,
    }


def topology_pieces(result, archive, file_sha256: str):
    payload = extract_topology_dict(result, archive, file_sha256)
    yield _canon.dumps(payload)
